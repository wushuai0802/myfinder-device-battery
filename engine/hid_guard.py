"""Runtime HID write firewall and guarded device factory (P0-3).

Wraps hidapi device handles created inside provider poll / set_dpi execution so:
1. Passive listen-only providers (and any unknown/unregistered provider name) can
   NEVER issue write() or send_feature_report().
2. Providers cannot open HID paths outside the exact physical receiver scoped by
   server.scoped_poll() / set_dpi, nor call raw open(vid, pid) bypassing collection
   gates; allowed_paths=None fails closed (deny all) unless UNRESTRICTED_PATHS is
   explicitly passed.
3. Known dangerous / undocumented commands (e.g. MCHOSE V2 0x11 0x0B factory reset,
   0x12 0x06 undocumented status, 0x12 0x57 config write during poll, LEOBOG GM3
   0x04 settings write, HECATE G5 Max non-battery/LED commands, HyperX 0x18/0x19)
   are hard-blocked at the HID boundary regardless of caller bugs.
4. Immutable byte snapshots are validated and forwarded to the underlying hidapi
   handle to eliminate mutable-buffer / single-use-iterator TOCTOU, and only an
   explicit method whitelist is exposed (no blind __getattr__ passthrough).
"""
from __future__ import annotations

from collections import deque
from contextlib import contextmanager
from contextvars import ContextVar
from dataclasses import dataclass, replace
from enum import IntEnum
from types import MappingProxyType
import logging
import sys
import threading
from typing import Callable, Deque, FrozenSet, Iterable, Optional, Tuple, Union

try:
    import hid as _hid_mod
except ImportError:  # pragma: no cover
    _hid_mod = None

_LOG = logging.getLogger("halo_battery")


class ControlValueChanged(Exception):
    """The pre-write read no longer matches a queued automatic control."""


class HidWriteBlockedError(PermissionError):
    """Raised when GuardedHidDevice blocks an unauthorized HID open or write."""


# Explicit sentinel required to allow arbitrary open_path() targets (e.g. in unit
# tests). Passing allowed_paths=None always fails closed (denies every open_path).
UNRESTRICTED_PATHS = object()

# Providers that must NEVER send Output or Feature writes at runtime or in AST.
PASSIVE_READ_ONLY_PROVIDERS: FrozenSet[str] = frozenset({
    "rapoo",
    "rapoo_mt560",
    "rapoo_vt9",
    "fa6x_passive",
    "rainyrt",
    "inphic",
    "jbl",
    "eweadn_x23",
    "sony_gamepad",
    "dareu_headset",
    "incott",
    "hyperx_flight2",
    "betop_t9",
    "standard_hid",
    # These system readers also have a public passive-only contract.
    "airpods_ble",
    "phone_link",
    "lingbao",
    "veekos_shine60",
    "ikbc_1a81",
    "blackshark_joybuds_ble",
})

SYSTEM_NON_HID_PROVIDERS = frozenset({
    "atk_n9_serial",
    "sony_inzone_h9",
    "razer_kraken_v3pro",
    "misiom_scorpio",
    "saitek_rat9",
    "bluetooth",
    "xinput",
})

FrameCheck = Callable[[bytes], Optional[str]]
AllowedPathsArg = Union[None, object, Iterable[Union[str, bytes]]]


class WriteTier(IntEnum):
    """Tiered HID write gate classification (calibrated 2026-12-05).

    - TIER_0_FORBIDDEN: factory reset, pairing/unpairing, firmware flash/bootloader,
      onboard profile wipe, unverified blind writes, or silent background poll config writes.
    - TIER_1_BATTERY_QUERY: documented single-/multi-frame read-only battery queries.
    - TIER_2_EXPLICIT_USER_CONTROL: user-triggered non-destructive controls (e.g. hover-card
      DPI stage switch & custom DPI value edit, and the named `set_control` operations),
      strictly isolated from background poll.
    """

    TIER_0_FORBIDDEN = 0
    TIER_1_BATTERY_QUERY = 1
    TIER_2_EXPLICIT_USER_CONTROL = 2


DEFAULT_USER_CONTROL_WRITE_BUDGET = 8
# The budget counts every Output frame, reads included. One verified onboard sector edit needs
# identity + DPI + profile reads (about 40), 18 write frames and a 16-frame read-back.
MAX_USER_CONTROL_WRITE_BUDGET = 96
LOGITECH_USER_CONTROL_WRITE_BUDGET = 96

# Every operation the `set_control` IPC knows. A provider gets one only by listing it in its
# ProviderWriteCapability.control_ops and by having a reviewed entry in _CONTROL_CHECKS.
CONTROL_OPS: FrozenSet[str] = frozenset({
    "set_polling_rate",
    "set_profile_slot",
    "set_onboard_mode",
    "persist_onboard_dpi",
    "set_key_layout",
    "set_backlight",
})
DPI_MIN_SAFE = 100
DPI_MAX_SAFE = 20000
DPI_DEFAULT_STEP = 50


def validate_dpi_value(
    dpi: object,
    *,
    min_dpi: int = DPI_MIN_SAFE,
    max_dpi: int = DPI_MAX_SAFE,
    step_dpi: int = DPI_DEFAULT_STEP,
) -> Tuple[Optional[int], bool, Optional[str]]:
    """Validate and snap a user-requested DPI value within safe hardware bounds.

    Returns `(aligned_dpi, step_adjusted, error_code)`:
    - Out-of-range or non-integer values return `(None, False, "dpi_out_of_range")`.
    - Values within `[min_dpi, max_dpi]` not aligned to `step_dpi` are snapped to the
      nearest legal step inside `[min_dpi, max_dpi]` and return `(aligned, True, "dpi_step_adjusted")`.
    - Exact legal values return `(dpi, False, None)`.
    """
    if (isinstance(dpi, bool) or not isinstance(dpi, int)
            or isinstance(min_dpi, bool) or not isinstance(min_dpi, int)
            or isinstance(max_dpi, bool) or not isinstance(max_dpi, int)
            or isinstance(step_dpi, bool) or not isinstance(step_dpi, int)
            or step_dpi <= 0 or min_dpi <= 0 or min_dpi > max_dpi):
        return None, False, "dpi_out_of_range"
    if dpi < min_dpi or dpi > max_dpi:
        return None, False, "dpi_out_of_range"
    if step_dpi == 1 or (dpi - min_dpi) % step_dpi == 0:
        return dpi, False, None
    offset = dpi - min_dpi
    steps = round(offset / step_dpi)
    aligned = min_dpi + steps * step_dpi
    if aligned > max_dpi:
        aligned = min_dpi + ((max_dpi - min_dpi) // step_dpi) * step_dpi
    if aligned < min_dpi:
        aligned = min_dpi
    return aligned, aligned != dpi, ("dpi_step_adjusted" if aligned != dpi else None)


def _chain_validators(
    primary: Optional[FrameCheck],
    secondary: Optional[FrameCheck],
) -> Optional[FrameCheck]:
    if primary is None:
        return secondary
    if secondary is None:
        return primary

    def _combined(frame: bytes) -> Optional[str]:
        reason = primary(frame)
        if reason:
            return reason
        return secondary(frame)

    return _combined


@dataclass(frozen=True)
class WritePolicy:
    provider: str = ""
    read_only: bool = True
    allow_write: bool = False
    allow_feature: bool = False
    allowed_paths: FrozenSet[str] = frozenset()
    allow_any_path: bool = False
    blocked_writes: Tuple[bytes, ...] = ()
    blocked_features: Tuple[bytes, ...] = ()
    write_validator: Optional[FrameCheck] = None
    feature_validator: Optional[FrameCheck] = None
    max_writes_per_scope: Optional[int] = None
    tier: WriteTier = WriteTier.TIER_1_BATTERY_QUERY
    explicit_user_control: bool = False
    allow_profile_edit: bool = False
    expected_backlight: Optional[int] = None
    control_op: str = ""         # the one set_control operation this lane was opened for


_UNSCOPED_DENY_POLICY = WritePolicy(
    provider="unscoped",
    read_only=True,
    allowed_paths=frozenset(),
    allow_any_path=False,
    tier=WriteTier.TIER_0_FORBIDDEN,
    explicit_user_control=False,
)


def _snapshot_path(path: object) -> object:
    if type(path) is bytes or type(path) is str:
        return path
    if isinstance(path, bytes):
        return bytes(memoryview(path))
    if isinstance(path, str):
        return str.__str__(path)
    return path


def _normalize_path(path: object) -> str:
    snap = _snapshot_path(path)
    if type(snap) is bytes:
        if b"\x00" in snap:
            return ""
        text = snap.decode("utf-8", "replace").lower()
        return text if text.strip() else ""
    if type(snap) is str:
        if "\x00" in snap:
            return ""
        text = snap.lower()
        return text if text.strip() else ""
    return ""


def _resolve_allowed_paths(allowed_paths: AllowedPathsArg) -> Tuple[FrozenSet[str], bool]:
    if allowed_paths is UNRESTRICTED_PATHS:
        return frozenset(), True
    if allowed_paths is None:
        return frozenset(), False
    if isinstance(allowed_paths, (str, bytes)):
        norm = _normalize_path(allowed_paths)
        return (frozenset({norm}) if norm else frozenset()), False
    normalized = frozenset(p for p in (_normalize_path(item) for item in allowed_paths) if p)
    return normalized, False


MAX_HID_PAYLOAD_BYTES = 4096


def _to_bytes(data: object) -> bytes:
    if type(data) is bytes:
        if len(data) > MAX_HID_PAYLOAD_BYTES:
            raise ValueError(f"HID payload exceeds {MAX_HID_PAYLOAD_BYTES} bytes")
        return data
    if isinstance(data, (bytes, bytearray)):
        raw = bytes(memoryview(data))
        if len(raw) > MAX_HID_PAYLOAD_BYTES:
            raise ValueError(f"HID payload exceeds {MAX_HID_PAYLOAD_BYTES} bytes")
        return raw
    if isinstance(data, memoryview):
        if data.nbytes > MAX_HID_PAYLOAD_BYTES:
            raise ValueError(f"HID payload exceeds {MAX_HID_PAYLOAD_BYTES} bytes")
        return data.tobytes()
    if isinstance(data, (str, dict)):
        raise TypeError("HID payload must be bytes or int iterable, not str/dict")
    if isinstance(data, Iterable):
        out = bytearray()
        for b in data:
            if isinstance(b, bool) or not isinstance(b, int):
                raise TypeError("HID payload elements must be ints")
            if not 0 <= b <= 255:
                raise ValueError("HID payload byte out of range 0..255")
            if len(out) >= MAX_HID_PAYLOAD_BYTES:
                raise ValueError(f"HID payload exceeds {MAX_HID_PAYLOAD_BYTES} bytes")
            out.append(b)
        return bytes(out)
    raise TypeError("HID payload must be bytes or int iterable")


def _mchose_feature_validator(frame: bytes, allow_dpi_write: bool) -> Optional[str]:
    if len(frame) < 2:
        return None
    # Inverted MCHOSE V2 Feature commands on Report 0x11 / 0x12:
    # 0x0B ^ 0xFF = 0xF4 (factory reset), 0x06 ^ 0xFF = 0xF9, 0x57 ^ 0xFF = 0xA8 (config write).
    if frame[0] == 0x11 and frame[1] == (0x0B ^ 0xFF):
        return "MCHOSE V2 factory reset (0x11 0x0B) permanently forbidden"
    if frame[0] == 0x12 and frame[1] == (0x06 ^ 0xFF):
        return "MCHOSE V2 undocumented 0x12 0x06 status query forbidden"
    if not allow_dpi_write and frame[0] == 0x12 and frame[1] == (0x57 ^ 0xFF):
        return "MCHOSE V2 config write (0x12 0x57) forbidden during battery poll"
    return None


def _leobog_feature_validator(frame: bytes) -> Optional[str]:
    if len(frame) >= 3 and frame[0] == 0x09 and frame[2] not in (0x05, 0x07, 0x09):
        return f"LEOBOG GM3 non-readonly command 0x{frame[2]:02X} forbidden"
    return None


def _hecate_g5max_write_validator(frame: bytes) -> Optional[str]:
    # Allowlist: read-only battery query [0xD0|0xE0, 0x35, 0xBB, 0x01, 0x00, ...], or the exact
    # 64-byte HECATE 1.2.0 wake [0xED, 0x01, 0...] that the provider rate-limits (#2850/#2886).
    if len(frame) >= 5 and frame[0] in (0xD0, 0xE0) and frame[1:5] == b"\x35\xbb\x01\x00":
        return None
    if len(frame) == 64 and frame[:2] == b"\xed\x01" and not any(frame[2:]):
        return None
    return "HECATE G5 Max non-battery command forbidden (allowlist: 0xD0/0xE0 35 BB 01 00 or 64B ED 01 00..)"


def _hyperx_flight_s_write_validator(frame: bytes) -> Optional[str]:
    if len(frame) >= 16 and frame[0] == 0x06 and frame[14] == 0xBB and frame[15] != 0x02:
        return f"HyperX FF13 non-battery command 0x{frame[15]:02X} forbidden"
    return None


def _langtu_m8led_forbid_write(_frame: bytes) -> Optional[str]:
    return "langtu_m8led Output write forbidden (Feature 0x06 status query only)"


def _langtu_m8led_feature_validator(frame: bytes) -> Optional[str]:
    if (len(frame) == 41
            and frame[0] == 0x06
            and frame[1] == 0x00
            and frame[3] == 0x81
            and 1 <= frame[4] <= 255
            and frame[5:8] == b"\x00\x00\x00"
            and frame[9:] == b"\x00" * 32
            and (frame[2], frame[8]) in ((0x00, 0x00), (0x00, 0x03), (0x01, 0x03))):
        return None
    return "langtu_m8led non-readonly Feature frame forbidden (allowlist: 41B 06 00 {00|01} 81 <seq> 00 00 00 {00|03} ...)"


def _aula_sc360se_write_validator(frame: bytes) -> Optional[str]:
    # Strict allowlist: only the 33-byte read-only status query [0x00, 0x10, 0x00 * 31].
    if len(frame) != 33 or frame[0] != 0x00 or frame[1] != 0x10 or any(frame[2:]):
        return "AULA SC360SE non-readonly status command forbidden (allowlist: 33B 00 10 ... 00)"
    return None


_LOGITECH_F2_HEADER = bytes((
    0xF2, 0x01, 0x05, 0x1E, 0xFA, 0x82, 0x40, 0xCE,
    0x00, 0x00, 0x00, 0x20, 0x00, 0x00, 0x00, 0x00,
))


def _forbid_output_write(label: str) -> FrameCheck:
    msg = f"{label} Output write() forbidden; provider uses Feature report only"
    return lambda _frame: msg


def _forbid_feature_write(label: str) -> FrameCheck:
    msg = f"{label} send_feature_report() forbidden; provider uses Output report only"
    return lambda _frame: msg


_ATK_AXE_ALLOWED_QUERIES = frozenset((
    bytes.fromhex("66be40709c3598732ed859"),
    bytes.fromhex("643af2b7a0986b63bd97fa"),
))
_ATK_AXE_FORBID_FEATURE = _forbid_feature_write("ATK AXE gamepad")


_GWOLVES_ALLOWED_QUERY = b"\x08\x04" + bytes(14) + b"\x49"


def _gwolves_write_validator(frame: bytes) -> Optional[str]:
    if frame != _GWOLVES_ALLOWED_QUERY:
        return "G-Wolves only permits the 17B CompX battery query (08 04 ... 49)"
    return None


def _atk_axe_gamepad_write_validator(frame: bytes) -> Optional[str]:
    # Strict Tier-1 allowlist: only the two documented 64-byte read-only battery queries:
    # 80 F9 <seq> 00 0B <11-byte query> 00...
    if (len(frame) != 64 or frame[:2] != b"\x80\xf9"
            or frame[2] == 0 or frame[3:5] != b"\x00\x0b"
            or frame[5:16] not in _ATK_AXE_ALLOWED_QUERIES
            or any(frame[16:])):
        return "ATK AXE gamepad only permits the 64B 0x80 0xF9 read-only battery queries"
    return None


def _vaxee_feature_validator(frame: bytes) -> Optional[str]:
    if (len(frame) != 64 or frame[0] != 0x0E or frame[1] != 0xA5
            or frame[2] not in (0x0B, 0x10) or frame[3:5] != b"\x01\x01" or any(frame[5:])):
        return "VAXEE non-readonly feature command forbidden (allowlist: 64B 0E A5 0B|10 01 01 00...)"
    return None


_NUPHY_BATTERY_OFFSETS: FrozenSet[int] = frozenset(mode * 64 + 32 for mode in range(8))


def _nuphy_io_write_validator(frame: bytes) -> Optional[str]:
    if len(frame) != 65 or frame[0] != 0x00 or frame[1] != 0x55:
        return "NuPhy IO non-readonly command forbidden (allowlist: 65B GetMode 0x04 / GetFunc 0x05)"
    if frame[2] == 0x04:
        if frame[3:9] == b"\x00\x10\x10\x00\x00\x00" and not any(frame[9:]):
            return None
    elif frame[2] == 0x05:
        lo, hi = frame[6], frame[7]
        offset = lo | (hi << 8)
        if (offset in _NUPHY_BATTERY_OFFSETS
                and frame[3] == 0x00 and frame[5] == 0x01 and frame[8] == 0x00
                and frame[4] == ((1 + lo + hi) & 0xFF) and not any(frame[9:])):
            return None
    return "NuPhy IO non-readonly command forbidden (allowlist: 65B GetMode 0x04 / GetFunc 0x05)"


def _atk_holtek_feature_validator(frame: bytes) -> Optional[str]:
    if len(frame) != 9 or frame[0] != 0x00 or frame[1] != 0x82 or any(frame[2:]):
        return "ATK Holtek non-readonly feature command forbidden (allowlist: 9B 00 82 00...)"
    return None


# HID++ 2.0 features this app may look up, with the functions that only read. The lookup itself
# is the gate: a feature that is not listed never gets an index, so firmware update
# (0x00C0..0x00D0), device reset (0x1802), pairing and hidden features stay unreachable.
_HIDPP_READS = MappingProxyType({
    0x0000: frozenset((0, 1)),        # root: getFeature, ping
    0x0003: frozenset((0,)),          # device information
    0x0005: frozenset((0, 1, 2)),     # device name and type
    0x1000: frozenset((0,)),          # battery status
    0x1001: frozenset((0,)),          # battery voltage
    0x1004: frozenset((0, 1)),        # unified battery
    0x1F20: frozenset((0,)),          # ADC measurement
    0x2201: frozenset((0, 1, 2)),     # adjustable DPI
    0x2202: frozenset((0, 1, 2, 5)),  # extended adjustable DPI
    0x8060: frozenset((0, 1)),        # report rate: list, current
    0x8061: frozenset((0, 1, 2)),     # extended report rate: capabilities, list, current
    0x8100: frozenset((0, 2, 4, 5)),  # onboard profiles: info, mode, current profile, memory read
})
# The volatile/profile DPI edit lane (set_dpi). It can never change the mode (0x8100 fn 1).
_HIDPP_DPI_WRITES = MappingProxyType({
    0x2201: frozenset((3,)),
    0x2202: frozenset((6,)),
    0x8100: frozenset((11, 12)),
})
# What each set_control operation adds to the reads.
_HIDPP_CONTROL_WRITES = MappingProxyType({
    "set_polling_rate": {0x8060: frozenset((2,)), 0x8061: frozenset((3,))},
    "set_profile_slot": {0x8100: frozenset((3,))},
    "set_onboard_mode": {0x8100: frozenset((1,))},
    "persist_onboard_dpi": {0x8100: frozenset((3, 6, 7, 8, 11, 12))},
})
_HIDPP_MIN_DPI = 50


def _logitech_hard_block(frame: bytes) -> Optional[str]:
    """Tier-0 HID++ blocks for every lane, decided from the frame alone."""
    function = frame[3] >> 4
    if frame[2] == 0:
        if function not in _HIDPP_READS[0]:
            return "HID++ root feature only permits getFeature and ping"
        feature = frame[4] << 8 | frame[5]
        if function == 0 and feature not in _HIDPP_READS:
            return f"HID++ feature 0x{feature:04X} forbidden (firmware, reset and unlisted features)"
        return None
    # 0x8100 memoryAddrWrite is fn 6 [sector, sector, offset, offset, length, length]. The other fn 6
    # in use is 0x2202 setSensorDpi [sensor, x, x, y, y, lod], whose X is never below 50 DPI. Read as
    # an address, X < 50 is sector 0 at any offset below 12800, past the end of every profile sector.
    if function == 6 and frame[4] == 0 and (frame[5] << 8 | frame[6]) < _HIDPP_MIN_DPI:
        return "HID++ onboard directory sector 0 write permanently forbidden"
    return None


class _HidppFeatureMap:
    """Feature indexes negotiated on one handle.

    HID++ function numbers mean different things per feature (fn 1 reads a name but sets the
    onboard mode), so a frame alone cannot tell a read from a write. This learns the indexes
    from the root lookups and their replies, and checks each request against its feature."""

    __slots__ = ("_pending", "_features")

    def __init__(self) -> None:
        self._pending: dict = {}
        self._features: dict = {}

    def sent(self, frame: bytes) -> None:
        if len(frame) == 20 and frame[0] == 0x11 and frame[2] == 0 and frame[3] >> 4 == 0:
            self._pending[(frame[1], frame[3])] = frame[4] << 8 | frame[5]

    def received(self, reply) -> None:
        if len(reply) >= 5 and reply[0] == 0x11 and reply[2] == 0:
            feature = self._pending.pop((reply[1], reply[3]), None)
            if feature is not None and reply[4]:
                self._features[(reply[1], reply[4])] = feature

    def check(self, frame: bytes, policy: "WritePolicy") -> Optional[str]:
        if len(frame) != 20 or frame[0] != 0x11 or frame[2] == 0:
            return None                      # registers and root: the frame checks decide
        feature = self._features.get((frame[1], frame[2]))
        if feature is None:
            # Do not let an unnegotiated index bypass the profile write restrictions.
            return "HID++ control request to a feature that was not looked up" if policy.explicit_user_control else None
        function = frame[3] >> 4
        if function in _HIDPP_READS[feature]:
            return None
        if feature == 0x8100 and function == 6 and frame[4] == frame[5] == 0:
            return "HID++ onboard directory sector 0 write permanently forbidden"
        if policy.explicit_user_control:
            writes = _HIDPP_CONTROL_WRITES.get(policy.control_op, {}) if policy.control_op else _HIDPP_DPI_WRITES
            if policy.allow_profile_edit and not policy.control_op and feature == 0x8100:
                writes = _HIDPP_CONTROL_WRITES["persist_onboard_dpi"]
            if function in writes.get(feature, ()):
                if feature == 0x8100 and function == 1 and frame[4] not in (1, 2):
                    return "HID++ onboard mode must be 1 (onboard) or 2 (host)"
                if (feature == 0x8100 and function == 6
                        and not (frame[4] == 0 and 1 <= frame[5] <= 5)):
                    return "HID++ control may only write profile sectors 1..5"
                return None
        lane = policy.control_op or ("DPI control" if policy.explicit_user_control else "background poll")
        return f"HID++ feature 0x{feature:04X} function {function} forbidden in {lane}"


def _logitech_control_check(op: str) -> FrameCheck:
    allowed = frozenset((0, 1, 2, 4, 5)).union(*_HIDPP_CONTROL_WRITES[op].values())

    def check(frame: bytes) -> Optional[str]:
        if frame[0] != 0x11 or frame[3] >> 4 not in allowed:
            return f"HID++ function not permitted for {op}"
        return None

    return check


def _logitech_write_validator(frame: bytes) -> Optional[str]:
    # HID++ 1.0 is only used for the two battery registers. HID++ 2.0
    # feature indices are negotiated by the provider on the selected device.
    if len(frame) == 7 and frame[0] == 0x10 and frame[2] == 0x81:
        if frame[3] in (0x07, 0x0D) and frame[4:] == bytes(3):
            return None
    if len(frame) == 20 and frame[0] == 0x11 and (frame[3] & 0x0F) >= 0x0A:
        return _logitech_hard_block(frame)
    return "Logitech Output must be a battery register read or a negotiated HID++ long report"


def _logitech_f2_write_validator(frame: bytes) -> Optional[str]:
    if (not 24 <= len(frame) <= 512
            or frame[:16] != _LOGITECH_F2_HEADER
            or frame[17] != 0x0B):
        return "Logitech F2 non-readonly HID++ command forbidden (allowlist: fn 0 sw 0x0B)"
    idx = frame[16]
    if idx == 0x00 and frame[18:20] == b"\x01\x04" and not any(frame[20:]):
        return None
    if 0x01 <= idx <= 0xFE and not any(frame[18:]):
        return None
    return "Logitech F2 non-readonly HID++ command forbidden (allowlist: root 0x0104 or battery fn 0)"


def _nintendo_switch_write_validator(frame: bytes) -> Optional[str]:
    if (not 11 <= len(frame) <= 512
            or frame[0] != 0x01
            or frame[1] > 0x0F
            or frame[2:11] != b"\x00\x01\x40\x40\x00\x01\x40\x40\x02"
            or any(frame[11:])):
        return "Nintendo Switch non-readonly output report forbidden (allowlist: neutral no-rumble subcmd 0x02)"
    return None


_VAXEE_FORBID_WRITE = _forbid_output_write("VAXEE")
_ATK_HOLTEK_FORBID_WRITE = _forbid_output_write("ATK Holtek")
_DAREU_HS_FORBID_WRITE = _forbid_output_write("Dareu HS/TG")
_NUPHY_FORBID_FEATURE = _forbid_feature_write("NuPhy IO")
_LOGITECH_F2_FORBID_FEATURE = _forbid_feature_write("Logitech F2")
_SWITCH_FORBID_FEATURE = _forbid_feature_write("Nintendo Switch")
_X98_FORBID_FEATURE = _forbid_feature_write("EWEADN X98 Pro")
_EIGHTBITDO_FORBID_FEATURE = _forbid_feature_write("8BitDo")
_FLYDIGI_FORBID_FEATURE = _forbid_feature_write("Flydigi")
_ATK_MERCURY_FORBID_WRITE = _forbid_output_write("ATK Mercury")
_VGN_ZHOU_FORBID_FEATURE = _forbid_feature_write("VGN ZHOU")
_VGN_F1_COMPX_FORBID_WRITE = _forbid_output_write("VGN F1 CompX")
_VGN_F1_COMPX_FEATURE_FRAME: bytes = bytes((0x08, 0x04)) + bytes(14) + bytes((0x49,))


def _vgn_f1_compx_feature_validator(frame: bytes) -> Optional[str]:
    if frame != _VGN_F1_COMPX_FEATURE_FRAME:
        return "VGN F1 CompX non-readonly feature command forbidden (allowlist: 17B 08 04 ... 49)"
    return None
_NUT75_FORBID_FEATURE = _forbid_feature_write("WEIKAV/Sonix FEF9")
_NUT75_ALLOWED_WRITES: FrozenSet[bytes] = frozenset({
    bytes.fromhex("00 AA 10 30 00 00 00 01").ljust(65, b"\x00"),
    bytes.fromhex("00 AA 10 38 00 00 00 01").ljust(65, b"\x00"),
    bytes.fromhex("00 AA 10 18 00 00 00 00").ljust(33, b"\x00"),
    bytes.fromhex("00 AA 10 18 18 00 00 00").ljust(33, b"\x00"),
    bytes.fromhex("00 AA 10 08 30 00 00 01").ljust(33, b"\x00"),
})


def _weikav_nut75_write_validator(frame: bytes) -> Optional[str]:
    if frame not in _NUT75_ALLOWED_WRITES:
        return "WEIKAV/Sonix FEF9 non-readonly command forbidden (allowlist: 33B/65B AA 10 device-info)"
    return None

_ATK_MERCURY_ALLOWED_FEATURES: FrozenSet[bytes] = frozenset({
    bytes((0xAA, 0x01)) + bytes(62),
    bytes((0xAA, 0x03, 0x00, 0x01, 0x04, 0x01, 0x00, 0xFE, 0x94)) + bytes(55),
    bytes((0xAA, 0x03, 0x00, 0x01, 0x04, 0x01, 0x00, 0xFE, 0x78)) + bytes(55),
})
_VGN_ZHOU_BATTERY_FRAME: bytes = bytes((0x55, 0x65, 0x01)) + bytes(61)


def _atk_mercury_feature_validator(frame: bytes) -> Optional[str]:
    if frame not in _ATK_MERCURY_ALLOWED_FEATURES:
        return "ATK Mercury non-readonly feature command forbidden (allowlist: AA 01 / AA 03 ptr+cap)"
    return None


def _vgn_zhou_write_validator(frame: bytes) -> Optional[str]:
    if frame != _VGN_ZHOU_BATTERY_FRAME:
        return "VGN ZHOU non-readonly output command forbidden (allowlist: 64B 55 65 01 00...)"
    return None


def _dareu_hs_feature_validator(frame: bytes) -> Optional[str]:
    if (len(frame) != 65
            or (frame[0], frame[1]) not in ((0x0A, 0x10), (0x0A, 0x00), (0x00, 0x10))
            or frame[2:5] != b"\x03\x07\x80" or any(frame[5:])):
        return "Dareu HS/TG non-readonly feature command forbidden (allowlist: 65B [00|0A] [00|10] 03 07 80 00...)"
    return None


def _build_x98_allowed_data_frames() -> FrozenSet[bytes]:
    body = bytearray(64)
    body[0] = 0x09
    body[1] = 0x87
    body[4] = 0x01
    body[63] = (255 - (sum(body[:63]) & 0xFF)) & 0xFF
    chunks = [bytes(body[i:i + 14]) for i in range(0, 64, 14)]
    allowed = set()
    for start_sync in range(8):
        sync = start_sync
        for index, chunk in enumerate(chunks, 1):
            sync = (sync + 1) & 0x07
            b1 = (len(chunks) & 0x7F) | ((sync & 0x04) << 5)
            b2 = (index & 0x7F) | ((sync & 0x02) << 6)
            b3 = (len(chunk) & 0x7F) | ((sync & 0x01) << 7)
            raw = bytes((0x66, b1, b2, b3)) + chunk
            raw += bytes((sum(raw) & 0xFF,))
            allowed.add(bytes((0x09,)) + raw + bytes(20 - 1 - len(raw)))
    return frozenset(allowed)


_X98_ALLOWED_DATA_FRAMES = _build_x98_allowed_data_frames()


def _eweadn_x98_write_validator(frame: bytes) -> Optional[str]:
    if len(frame) != 20 or frame[0] != 0x09 or frame[1] != 0x66:
        return "EWEADN X98 non-readonly command forbidden (allowlist: 20B 09 66 battery/ACK)"
    if frame in _X98_ALLOWED_DATA_FRAMES:
        return None
    # Allow Wireless8K ACK frame: [09, 66, total, cur, len=0|sync, sum(1..4), 00*14]
    if ((frame[4] & 0x7F) == 0
            and 1 <= (frame[2] & 0x7F) <= 8 and 1 <= (frame[3] & 0x7F) <= 8
            and frame[5] == (sum(frame[1:5]) & 0xFF) and not any(frame[6:])):
        return None
    return "EWEADN X98 non-readonly command forbidden (allowlist: 20B 09 66 battery/ACK)"


def _eightbitdo_write_validator(frame: bytes) -> Optional[str]:
    if not 8 <= len(frame) <= 64 or frame[:2] != b"\x81\x04":
        return "8BitDo non-readonly command forbidden (allowlist: 81 04 00 01 / 81 04 21 01 00 00 06)"
    if frame[:4] == b"\x81\x04\x00\x01" and not any(frame[4:]):
        return None
    if frame[:7] == b"\x81\x04\x21\x01\x00\x00\x06" and not any(frame[7:]):
        return None
    return "8BitDo non-readonly command forbidden (allowlist: 81 04 00 01 / 81 04 21 01 00 00 06)"


_ACER_OKR239_QUERY: bytes = bytes((0x00, 0x55, 0x30, 0xA5, 0x0B, 0x2E, 0x01, 0x01, 0x01)) + bytes(56)
_ACER_OKR239_FORBID_FEATURE = _forbid_feature_write("Acer OKR239")

_BLOODY_R72PRO_ALLOWED_FEATURES: FrozenSet[bytes] = frozenset({
    bytes((0x00, 0x80, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x80)),
    bytes((0x00, 0x8B, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x74)),
})
_BLOODY_R72PRO_FORBID_WRITE = _forbid_output_write("Bloody R72 Pro")
_MACHENIKE_L7MIX_FORBID_WRITE = _forbid_output_write("Machenike L7 Mix")
_ATK_NEARLINK_FORBID_FEATURE = _forbid_feature_write("ATK NearLink")


def _atk_nearlink_write_validator(frame: bytes) -> Optional[str]:
    if (len(frame) != 64
            or frame[0] not in (0x04, 0x05)
            or not 1 <= frame[1] <= 0xFE
            or frame[2] != 0x00
            or frame[3] != 0x1A
            or any(frame[4:])):
        return "ATK NearLink non-battery command forbidden (allowlist: 64B 04|05 <1..FE> 00 1A 00...)"
    return None


def _machenike_l7mix_feature_validator(frame: bytes) -> Optional[str]:
    if not 21 <= len(frame) <= 65 or frame[0] != 0x51 or frame[1] != 0x06 or any(frame[2:]):
        return "Machenike L7 Mix non-battery Feature command forbidden (allowlist: 21..65B 51 06 00...)"
    return None


def _acer_okr239_write_validator(frame: bytes) -> Optional[str]:
    if frame != _ACER_OKR239_QUERY:
        return "Acer OKR239 non-battery command forbidden (allowlist: 65B 00 55 30 A5 0B 2E 01 01 01)"
    return None


def _bloody_r72pro_feature_validator(frame: bytes) -> Optional[str]:
    if frame not in _BLOODY_R72PRO_ALLOWED_FEATURES:
        return "Bloody R72 Pro non-battery feature forbidden (allowlist: 9B 00 80 FF / 00 8B)"
    return None


def _flydigi_write_validator(frame: bytes) -> Optional[str]:
    if (not 32 <= len(frame) <= 65
            or frame[0] not in (0x00, 0x03)
            or frame[1:5] != b"\x5a\xa5\x01\x02"
            or frame[5] not in (0x00, 0x03)
            or any(frame[6:])):
        return "Flydigi non-readonly command forbidden (allowlist: GET_INFO 5A A5 01 02 03|00)"
    return None


_AKKO_YZW_FORBID_WRITE = _forbid_output_write("Akko YZW 2.4G")
_AKKO_YZW_ALLOWED_FEATURES: FrozenSet[bytes] = frozenset({
    bytes((0x00, 0x83, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x7C)) + bytes(56),
    bytes((0x00, 0xFD)) + bytes(63),
    bytes((0x00, 0xFB)) + bytes(63),
})


def _akko_yzw_feature_validator(frame: bytes) -> Optional[str]:
    if frame not in _AKKO_YZW_ALLOWED_FEATURES:
        return "Akko YZW 2.4G non-readonly feature command forbidden (allowlist: 65B 00 83..7C|FD|FB 00...)"
    return None


_BIGBIGWON_ALLOWED_WRITES: FrozenSet[bytes] = frozenset({
    bytes((0xA5, 0x04, 0x04, 0xAD)) + bytes(60),
    bytes((0x00, 0xA5, 0x04, 0x04, 0xAD)) + bytes(60),
    bytes((0xA5, 0x04, 0xE2, 0x8B)) + bytes(60),
    bytes((0x00, 0xA5, 0x04, 0xE2, 0x8B)) + bytes(60),
})
_BIGBIGWON_FORBID_FEATURE = _forbid_feature_write("BIGBIG WON / MOJHON")


def _bigbigwon_write_validator(frame: bytes) -> Optional[str]:
    if frame not in _BIGBIGWON_ALLOWED_WRITES:
        return "BIGBIG WON / MOJHON non-readonly command forbidden (allowlist: 64/65B A5 04 04|E2)"
    return None


_LEADJOY_ZHIWAN_FORBID_FEATURE = _forbid_feature_write("LeadJoy zhiwan")
_LEADJOY_ZHIWAN_BATTERY_FRAME: bytes = bytes((0x00, 0xA5, 0x08, 0xCC, 0x81, 0xA1, 0x63, 0x0E, 0x0C)) + bytes(56)


def _leadjoy_zhiwan_write_validator(frame: bytes) -> Optional[str]:
    if frame != _LEADJOY_ZHIWAN_BATTERY_FRAME:
        return "LeadJoy zhiwan non-readonly command forbidden (allowlist: 65B 00 A5 08 CC 81 A1 63 0E 0C)"
    return None


_MACHENIKE_ITON_FORBID_FEATURE = _forbid_feature_write("Machenike ITON")


def _machenike_iton_write_validator(frame: bytes) -> Optional[str]:
    if len(frame) != 64 or frame[0] != 0xA0 or frame[1] not in (0x50, 0x02) or any(frame[2:]):
        return "Machenike ITON non-battery command forbidden (allowlist: 64B A0 50|02 00...)"
    return None


_SONY_INZONE_MOUSE_ALLOWED_WRITES: FrozenSet[bytes] = frozenset({
    bytes((0x00, 0xA0, 0x03, 0x00, 0x00)) + bytes(60),
    bytes((0x00, 0xA0, 0x04, 0x00, 0x00)) + bytes(60),
    bytes((0x00, 0xA0, 0x09, 0x00, 0x00)) + bytes(60),
})
_SONY_INZONE_MOUSE_FORBID_FEATURE = _forbid_feature_write("Sony INZONE Mouse-A")


def _sony_inzone_mouse_write_validator(frame: bytes) -> Optional[str]:
    if frame not in _SONY_INZONE_MOUSE_ALLOWED_WRITES:
        return "Sony INZONE Mouse-A non-readonly command forbidden (allowlist: 65B 0x03A0/0x04A0/0x09A0 GET)"
    return None


_VGN_SIREN_V2_BATTERY_FRAME: bytes = bytes((0x02, 0x0B, 0x01)) + bytes(62)
_VGN_SIREN_V2_FORBID_FEATURE = _forbid_feature_write("VGN Siren V2")


def _vgn_siren_v2_write_validator(frame: bytes) -> Optional[str]:
    if frame != _VGN_SIREN_V2_BATTERY_FRAME:
        return "VGN Siren V2 non-readonly output command forbidden (allowlist: 65B 02 0B 01 00...)"
    return None


_ZOWIE_ALLOWED_WRITES: FrozenSet[bytes] = frozenset({
    bytes((0x08, 0xB4, 0x15)) + bytes(13),
    bytes((0x00, 0xA5, 0x03)) + bytes(62),
})
_ZOWIE_FORBID_FEATURE = _forbid_feature_write("ZOWIE")


def _zowie_write_validator(frame: bytes) -> Optional[str]:
    if frame not in _ZOWIE_ALLOWED_WRITES:
        return "ZOWIE non-readonly command forbidden (allowlist: 16B 08 B4 15 / 65B 00 A5 03)"
    return None


@dataclass(frozen=True)
class ProviderWriteCapability:
    tier: WriteTier
    allow_write: bool
    allow_feature: bool
    supports_explicit_user_control: bool
    write_validator: Optional[FrameCheck] = None
    feature_validator: Optional[FrameCheck] = None
    control_ops: FrozenSet[str] = frozenset()     # set_control operations; independent of DPI control
    control_write_budget: int = DEFAULT_USER_CONTROL_WRITE_BUDGET


def _mchose_poll_feature_validator(frame: bytes) -> Optional[str]:
    from providers.mchose import POLL_FEATURE_FRAMES
    return None if frame in POLL_FEATURE_FRAMES else "not a MCHOSE poll feature query"


def _mchose_poll_output(frame: bytes) -> Optional[str]:
    from providers import mchose
    if frame not in (mchose.G7_REQUEST, mchose.G7_FREQ_C_REQUEST,
                     mchose.EWEADN_FREQ_A_REQUEST, mchose.make_v3_request()):
        return "not a MCHOSE poll output query"
    return None


def _razer_dpi_feature(frame: bytes) -> Optional[str]:
    if len(frame) != 91 or frame[0] or frame[6] > 80:
        return "invalid Razer report length"
    if frame[7:9] == b"\x04\x06":
        from providers.razer_v4 import valid_stage_table
        size = frame[6]
        if (frame[9] != 1 or any(frame[9 + size:89])
                or not valid_stage_table(frame[9:9 + size])):
            return "invalid Razer V4 stage table"
    return None


def _aula_sc580_feature(frame: bytes) -> Optional[str]:
    if (len(frame) == 33 and frame[:4] == b"\x0c\x01\x20\0"
            and frame[4] != 0 and not any(frame[5:])):
        return None
    return "unrecognized SC580 battery read"


def _ninjutso_battery_feature(frame: bytes) -> Optional[str]:
    if frame in (b"\x05\x15\0\0\x01" + bytes(27),
                 b"\x05\x15\0\0\x01\0\0\x04" + bytes(24)):
        return None
    # Existing wired and 8K paths read the active profile, then its settings.
    if frame == b"\x05\x0d\0\0\x01\0\0\x16" + bytes(24):
        return None
    if (len(frame) in (74, 704) and frame[:6] == b"\x04\x26\0\0\x01\0"
            and frame[6] and not any(frame[7:])):
        return None
    return "unrecognized Ninjutso battery read"


_VALKYRIE_BATTERY_REQUEST: bytes = bytes((0x03, 0x22, 0x50, 0x00, 0x02, 0x4F, 0x81)) + bytes(57)
_VALKYRIE_DPI_READ_OFFSETS: FrozenSet[int] = frozenset((0x40, 0x41, 0x42, 0x43, 0x44, 0x45, 0x46, 0x81))


def _valkyrie_feature_validator(frame: bytes, allow_dpi_write: bool) -> Optional[str]:
    # Battery block read, DPI table reads (4F:40 sensor info, 4F:41..4F:46 DPI
    # pages, 4F:81 basics) and, only in the explicit user-control lane, the
    # 3A:0 stage write with its 6 byte [gear<<4|maxGear, X low, X high, R, G, B].
    if frame == _VALKYRIE_BATTERY_REQUEST:
        return None
    if (len(frame) == 64 and frame[0] == 0x03
            and frame[1] == (sum(frame[2:]) & 0xFF) and frame[2] == 0x50):
        if (frame[3] == 0 and frame[4] == 0 and frame[5] == 0x4F
                and frame[6] in _VALKYRIE_DPI_READ_OFFSETS and not any(frame[7:])):
            return None
        if (allow_dpi_write and frame[3] == 6 and frame[4] == 0
                and frame[5] == 0x3A and frame[6] == 0
                and not any(frame[13:])
                and 1 <= (frame[7] >> 4) <= 8 and 1 <= (frame[7] & 0x0F) <= 8
                and (frame[7] >> 4) <= (frame[7] & 0x0F)):
            return None
    return "Valkyrie non-readonly feature command forbidden (allowlist: battery 03 22 50 00 02 4F 81, DPI 4F reads, 3A stage write under explicit user control)"


def _valkyrie_poll_feature_validator(frame: bytes) -> Optional[str]:
    return _valkyrie_feature_validator(frame, False)


_ASUS_FORBID_FEATURE = _forbid_feature_write("ASUS ROG")
_ASUS_OMNI_FORBID_FEATURE = _forbid_feature_write("ASUS OMNI")


def _asus_write_validator(frame: bytes, allow_dpi_write: bool) -> Optional[str]:
    if len(frame) != 65 or frame[0] != 0x00:
        return "ASUS ROG invalid 65B output report format"
    if frame[:3] in (b"\x00\x12\x07", b"\x00\x12\x00") and not any(frame[3:]):
        return None
    if frame[:4] in (b"\x00\x12\x04\x00", b"\x00\x12\x04\x02") and not any(frame[4:]):
        return None
    if allow_dpi_write and frame[:5] == b"\x00\x51\x31\x09\x00" and 1 <= frame[5] <= 4 and not any(frame[6:]):
        return None
    return "ASUS ROG non-readonly output command forbidden (allowlist: 65B battery/DPI query or explicit stage)"


def _asus_poll_write_validator(frame: bytes) -> Optional[str]:
    return _asus_write_validator(frame, False)


def _asus_omni_write_validator(frame: bytes, allow_dpi_write: bool) -> Optional[str]:
    if len(frame) != 64:
        return "ASUS OMNI invalid 64B output report format"
    if frame[:2] == b"\x01\xA0" and not any(frame[2:]):
        return None
    if frame[:3] in (b"\x03\x12\x07", b"\x03\x12\x00") and not any(frame[3:]):
        return None
    if frame[:4] in (b"\x03\x12\x04\x00", b"\x03\x12\x04\x02") and not any(frame[4:]):
        return None
    if allow_dpi_write and frame[:5] == b"\x03\x51\x31\x09\x00" and 1 <= frame[5] <= 4 and not any(frame[6:]):
        return None
    return "ASUS OMNI non-readonly output command forbidden (allowlist: 64B battery/pair/DPI query or explicit stage)"


def _asus_omni_poll_write_validator(frame: bytes) -> Optional[str]:
    return _asus_omni_write_validator(frame, False)


QUERY_OUTPUT = ProviderWriteCapability(WriteTier.TIER_1_BATTERY_QUERY, True, False, False)
QUERY_FEATURE = ProviderWriteCapability(WriteTier.TIER_1_BATTERY_QUERY, False, True, False)
QUERY_BOTH = ProviderWriteCapability(WriteTier.TIER_1_BATTERY_QUERY, True, True, False)
CONTROL_OUTPUT = ProviderWriteCapability(WriteTier.TIER_2_EXPLICIT_USER_CONTROL, True, False, True)
CONTROL_FEATURE = ProviderWriteCapability(WriteTier.TIER_2_EXPLICIT_USER_CONTROL, False, True, True)
CONTROL_BOTH = ProviderWriteCapability(WriteTier.TIER_2_EXPLICIT_USER_CONTROL, True, True, True)

def _unbound_driver(frame: bytes) -> str:
    return "driver transaction not bound"


# Membership grants only these channels. The tier is the highest permitted lane.
PROVIDER_WRITE_CAPABILITIES = MappingProxyType({
    "acer_okr239": replace(QUERY_OUTPUT,
        write_validator=_acer_okr239_write_validator,
        feature_validator=_ACER_OKR239_FORBID_FEATURE),
    "driver_queries": replace(QUERY_BOTH, write_validator=_unbound_driver, feature_validator=_unbound_driver),
    "ajazz_aj179_nlp": QUERY_OUTPUT,
    "ajazz_ak980": QUERY_OUTPUT,
    "akko_yzw": replace(QUERY_FEATURE,
        write_validator=_AKKO_YZW_FORBID_WRITE,
        feature_validator=_akko_yzw_feature_validator),
    "am_infinity": QUERY_FEATURE,
    "am_infinity_97": QUERY_OUTPUT,
    "astro": QUERY_OUTPUT,
    "asus": replace(CONTROL_OUTPUT,
        write_validator=_asus_poll_write_validator,
        feature_validator=_ASUS_FORBID_FEATURE),
    "asus_azoth": QUERY_OUTPUT,
    "asus_headset": QUERY_OUTPUT,
    "asus_omni": replace(CONTROL_OUTPUT,
        write_validator=_asus_omni_poll_write_validator,
        feature_validator=_ASUS_OMNI_FORBID_FEATURE),
    "atk_axe_gamepad": replace(QUERY_OUTPUT,
        write_validator=_atk_axe_gamepad_write_validator,
        feature_validator=_ATK_AXE_FORBID_FEATURE),
    "atk_headset": QUERY_OUTPUT,
    "atk_hechi": QUERY_OUTPUT,
    "atk_hfd_keyboard": QUERY_OUTPUT,
    "atk_holtek": replace(QUERY_FEATURE,
        write_validator=_ATK_HOLTEK_FORBID_WRITE,
        feature_validator=_atk_holtek_feature_validator),
    "atk_mercury": replace(QUERY_FEATURE,
        write_validator=_ATK_MERCURY_FORBID_WRITE,
        feature_validator=_atk_mercury_feature_validator),
    "atk_nearlink": replace(QUERY_OUTPUT,
        write_validator=_atk_nearlink_write_validator,
        feature_validator=_ATK_NEARLINK_FORBID_FEATURE),
    "audeze": QUERY_OUTPUT,
    "aula_f87v2c": replace(QUERY_OUTPUT,
        control_write_budget=9,
        control_ops=frozenset({"set_key_layout", "set_backlight"})),
    "aula_keyboard": QUERY_OUTPUT,
    "aula_mouse": QUERY_OUTPUT,
    "aula_sc360se": replace(QUERY_OUTPUT,
        write_validator=_aula_sc360se_write_validator),
    "aula_sc580se": replace(QUERY_FEATURE, feature_validator=_aula_sc580_feature),
    "barracuda": QUERY_OUTPUT,
    "barracuda_x": QUERY_OUTPUT,
    "betop": QUERY_OUTPUT,
    "bigbigwon": replace(QUERY_OUTPUT,
        write_validator=_bigbigwon_write_validator,
        feature_validator=_BIGBIGWON_FORBID_FEATURE),
    "bloody_r72pro": replace(QUERY_FEATURE,
        write_validator=_BLOODY_R72PRO_FORBID_WRITE,
        feature_validator=_bloody_r72pro_feature_validator),
    "cherry": QUERY_OUTPUT,
    "cherry_mw5500": QUERY_FEATURE,
    "corsair": QUERY_OUTPUT,
    "dareu": QUERY_FEATURE,
    "dareu_hs": replace(QUERY_FEATURE,
        write_validator=_DAREU_HS_FORBID_WRITE,
        feature_validator=_dareu_hs_feature_validator),
    "darkrim_headset": QUERY_OUTPUT,
    "darmoshark_m3": QUERY_FEATURE,
    "delux": QUERY_OUTPUT,
    "edifier_audio": QUERY_OUTPUT,
    "eightbitdo": replace(QUERY_OUTPUT,
        write_validator=_eightbitdo_write_validator,
        feature_validator=_EIGHTBITDO_FORBID_FEATURE),
    "eweadn": QUERY_OUTPUT,
    "eweadn_s9pro": QUERY_FEATURE,
    "eweadn_x87": QUERY_OUTPUT,
    "eweadn_x98_8k": replace(QUERY_OUTPUT,
        write_validator=_eweadn_x98_write_validator,
        feature_validator=_X98_FORBID_FEATURE),
    "families": replace(CONTROL_BOTH,
        control_ops=frozenset({"set_polling_rate", "set_backlight"}),
        control_write_budget=4),
    "flydigi": replace(QUERY_OUTPUT,
        write_validator=_flydigi_write_validator,
        feature_validator=_FLYDIGI_FORBID_FEATURE),
    "g3m": QUERY_OUTPUT,
    "gamesir": QUERY_OUTPUT,
    "gwolves": replace(CONTROL_BOTH, write_validator=_gwolves_write_validator),
    "hecate_g5max": replace(QUERY_OUTPUT,
        write_validator=_hecate_g5max_write_validator),
    "hyperx": QUERY_OUTPUT,
    "hyperx_alpha2": QUERY_OUTPUT,
    "hyperx_cloud3": QUERY_BOTH,
    "hyperx_cloud3s": QUERY_OUTPUT,
    "hyperx_cloud_flight": QUERY_OUTPUT,
    "hyperx_flight_s": replace(QUERY_OUTPUT,
        write_validator=_hyperx_flight_s_write_validator),
    "hyperx_stinger_core": QUERY_FEATURE,
    "ikf_headset": QUERY_OUTPUT,
    "keychron": QUERY_BOTH,
    "lamzu": CONTROL_FEATURE,
    "langtu_m8led": replace(QUERY_FEATURE,
        write_validator=_langtu_m8led_forbid_write,
        feature_validator=_langtu_m8led_feature_validator),
    "leadjoy_zhiwan": replace(QUERY_OUTPUT,
        write_validator=_leadjoy_zhiwan_write_validator,
        feature_validator=_LEADJOY_ZHIWAN_FORBID_FEATURE),
    "leobog_gm3": replace(QUERY_FEATURE,
        feature_validator=_leobog_feature_validator),
    "lofree": QUERY_OUTPUT,
    "logitech": replace(CONTROL_OUTPUT, write_validator=_logitech_write_validator,
        control_ops=frozenset(_HIDPP_CONTROL_WRITES),
        control_write_budget=LOGITECH_USER_CONTROL_WRITE_BUDGET),
    "logitech_centurion": QUERY_OUTPUT,
    "logitech_f2": replace(QUERY_OUTPUT,
        write_validator=_logitech_f2_write_validator,
        feature_validator=_LOGITECH_F2_FORBID_FEATURE),
    "lunafury": QUERY_FEATURE,
    "machenike_iton": replace(QUERY_OUTPUT,
        write_validator=_machenike_iton_write_validator,
        feature_validator=_MACHENIKE_ITON_FORBID_FEATURE),
    "machenike_l7mix": replace(QUERY_FEATURE,
        write_validator=_MACHENIKE_L7MIX_FORBID_WRITE,
        feature_validator=_machenike_l7mix_feature_validator),
    "mchose": replace(CONTROL_BOTH,
        feature_validator=_mchose_poll_feature_validator),
    "mchose_by_keyboard": QUERY_OUTPUT,
    "mchose_g3v2": QUERY_OUTPUT,
    "mchose_glw_keyboard": QUERY_OUTPUT,
    "mchose_headset": QUERY_BOTH,
    "mchose_k99v3": QUERY_OUTPUT,
    "mchose_qhw_keyboard": QUERY_OUTPUT,
    "mchose_v9pro2": QUERY_OUTPUT,
    "moondrop": QUERY_OUTPUT,
    "ninjutso_legacy": replace(QUERY_FEATURE, feature_validator=_ninjutso_battery_feature),
    "nintendo_switch": replace(QUERY_OUTPUT,
        write_validator=_nintendo_switch_write_validator,
        feature_validator=_SWITCH_FORBID_FEATURE),
    "nuphy_io": replace(QUERY_OUTPUT,
        write_validator=_nuphy_io_write_validator,
        feature_validator=_NUPHY_FORBID_FEATURE),
    "nzxt": QUERY_OUTPUT,
    "pmo_keyboard": QUERY_OUTPUT,
    "pulsar": CONTROL_OUTPUT,
    "razer": replace(CONTROL_BOTH, control_ops=frozenset({"set_polling_rate"})),
    "sony_inzone": QUERY_OUTPUT,
    "sony_inzone_mouse": replace(QUERY_OUTPUT,
        write_validator=_sony_inzone_mouse_write_validator,
        feature_validator=_SONY_INZONE_MOUSE_FORBID_FEATURE),
    "steelseries": QUERY_OUTPUT,
    "steelseries_elite": QUERY_OUTPUT,
    "valkyrie": replace(CONTROL_FEATURE,
        feature_validator=_valkyrie_poll_feature_validator),
    "vaxee": replace(QUERY_FEATURE,
        write_validator=_VAXEE_FORBID_WRITE,
        feature_validator=_vaxee_feature_validator),
    "vgn_beiying": QUERY_OUTPUT,
    "vgn_dragonfly3": QUERY_OUTPUT,
    "vgn_f1_compx": replace(QUERY_FEATURE,
        write_validator=_VGN_F1_COMPX_FORBID_WRITE,
        feature_validator=_vgn_f1_compx_feature_validator),
    "vgn_kc2": QUERY_OUTPUT,
    "vgn_keyboard": QUERY_OUTPUT,
    "vgn_keyboard_wired": QUERY_OUTPUT,
    "vgn_ry_ms": QUERY_FEATURE,
    "vgn_siren_v2": replace(QUERY_OUTPUT,
        write_validator=_vgn_siren_v2_write_validator,
        feature_validator=_VGN_SIREN_V2_FORBID_FEATURE),
    "vgn_v4_keyboard": QUERY_OUTPUT,
    "vgn_zhou": replace(QUERY_OUTPUT,
        write_validator=_vgn_zhou_write_validator,
        feature_validator=_VGN_ZHOU_FORBID_FEATURE),
    "weikav_nut75": replace(QUERY_OUTPUT,
        write_validator=_weikav_nut75_write_validator,
        feature_validator=_NUT75_FORBID_FEATURE),
    "wlmouse": CONTROL_BOTH,
    "xiaomi_mouse": QUERY_OUTPUT,
    "zhuaudio": QUERY_OUTPUT,
    "zowie": replace(QUERY_OUTPUT,
        write_validator=_zowie_write_validator,
        feature_validator=_ZOWIE_FORBID_FEATURE),
})


def _logitech_poll(frame: bytes) -> Optional[str]:
    problem = _logitech_write_validator(frame)
    if problem or frame[0] == 0x10:
        return problem
    # HID++ negotiated feature indexes vary by mouse. Poll only uses
    # discovery, identity, battery, DPI reads and profile-sector reads.
    # Excludes fn 3/6 (DPI), fn 6..8 (sector writes) and fn 12 (stage).
    if frame[3] >> 4 in (0, 1, 2, 4, 5) and not any(frame[8:]):
        return None
    return "not a Logitech poll request"


def _pulsar_poll(frame: bytes) -> Optional[str]:
    # Only battery, identity, and reads of the reviewed system/stage rows.
    if frame in (b"\x08\x7d\x72\x02\0\x01\x07\x01" + bytes(56),
                 b"\x08\x85\x72\x02\0\x01\x0f\x01" + bytes(56)):
        return None
    if (len(frame) == 17 and frame[0] == 8 and frame[2] == 0
            and not any(frame[6:16]) and sum(frame) % 256 == 0x55):
        cmd, addr, length = frame[1], int.from_bytes(frame[3:5], "big"), frame[5]
        if cmd in (4, 0x10) and addr == length == 0:
            return None
        if cmd == 8 and ((addr, length) == (0, 6)
                         or (length == 4 and addr in range(12, 44, 4))
                         or (length == 6 and addr in range(0x1B00, 0x1B24, 6))):
            return None
    return "not a Pulsar poll request"


def _razer_poll_output(frame: bytes) -> Optional[str]:
    from providers import blackshark as bs, blackshark_hyperspeed as hs
    if frame in (bs.frame_query(bs.CMD_BATTERY), bs.frame_query(bs.CMD_CHARGING),
                 bs.frame_remote(True), bs.frame_remote(False)):
        return None
    # BlackShark V2 HyperSpeed receiver: the one fixed battery query (control transfer).
    if len(frame) == hs.REPORT_LENGTH and frame == hs.build_request(frame[2] & 0x1F):
        return None
    return "not a BlackShark poll request"


def _razer_poll_feature(frame: bytes) -> Optional[str]:
    from providers import blackshark2020, razer
    if frame == blackshark2020.REQUEST:
        return None
    if len(frame) == 91 and frame[2] in razer.TRANSACTION_IDS:
        tid = frame[2]
        # Match the complete packet including padding, arguments and XOR.
        for cls, cmd, size, args in ((7, 0x80, 2, b""), (7, 0x84, 2, b""),
                                     (0, 0x85, 1, b""), (0, 0xC0, 2, b"\x00"),
                                     (0, 0xC0, 2, b"\x01"),
                                     (4, 0x85, 7, b"\x01"), (4, 0x86, 0x26, b""),
                                     (4, 0x86, 0x50, b"")):
            if size == 0x50 and tid != 0x1F:
                continue
            if frame == b"\0" + razer.build_request(tid, cls, cmd, size, args):
                return None
    return "not a Razer poll request"


def _aula_f87v2c_poll(frame: bytes) -> Optional[str]:
    from providers import aula_f87v2c, aula_keyboard
    allowed = {bytes(aula_f87v2c.make_dongle_request())}
    for cmd, size in ((0x11, 56), (0x13, 16)):
        for _addr, _count, read_frame in aula_keyboard._hfd_frames(cmd, size):
            allowed.add(bytes(read_frame))
    return None if frame in allowed else "not an AULA poll request"


def _unbound_family(frame: bytes) -> str:
    return "family query set not bound"


# --- CompX (LAMZU / WLmouse / G-Wolves) 65B Feature report 0 --------------------------------
# Layout: 00 | 00 00 <target 02> <len> <page> <cmd> <args...>. Only the documented reads may run
# in the background lane; the one write (page 1 cmd 0x02 set active stage) is explicit-control only.
_COMPX_READS = frozenset(((0x00, 0x83), (0x00, 0x85), (0x01, 0x81), (0x01, 0x82)))


def _compx_feature_check(frame: bytes, allow_stage_write: bool) -> Optional[str]:
    if len(frame) == 65 and frame[0] == 0:
        if frame[1:3] == b"\0\0" and frame[3] == 0x02 and not any(frame[9:]):
            length, page, cmd = frame[4], frame[5], frame[6]
            if (page, cmd) in _COMPX_READS and length <= 0x0A:
                return None
            if (allow_stage_write and (page, cmd) == (0x01, 0x02) and length == 0x02
                    and 1 <= frame[7] <= 4 and 1 <= frame[8] <= 16):
                return None
        # Legacy G-Wolves getOldBattery: 00 | 00 02 8F <wired 00|01> 00...
        if frame[1:4] == b"\0\x02\x8f" and frame[4] in (0, 1) and not any(frame[5:]):
            return None
    lane = "explicit control" if allow_stage_write else "background poll"
    return f"CompX feature frame forbidden in {lane} (allowlist: battery/profile/stage reads)"


def _compx_poll_feature(frame: bytes) -> Optional[str]:
    return _compx_feature_check(frame, False)


def _compx_control_feature(frame: bytes) -> Optional[str]:
    return _compx_feature_check(frame, True)


def _wlmouse_poll_output(frame: bytes) -> Optional[str]:
    # The WLmouse 4K receiver's single Report 0x04 battery query (cmd 0x1A).
    if len(frame) == 64 and frame[0] == 0x04 and frame[3] == 0x1A and not any(frame[1:3]) and not any(frame[4:]):
        return None
    return "WLmouse Output frame forbidden (allowlist: 64B 04 00 00 1A 00...)"


# --- Corsair legacy + Bragi/Slipstream get-property requests ---------------------------------
_CORSAIR_PROPS = frozenset((0x0F, 0x10, 0x12, 0x13))   # battery, charge, heartbeat, firmware
_CORSAIR_ROUTES = frozenset((0x08, 0x09))


def _corsair_poll_output(frame: bytes) -> Optional[str]:
    body = frame[1:] if len(frame) == 65 and frame[0] == 0 else frame
    if len(body) == 64:
        # Bragi framed/bare: <route> 02(GET) <prop> 00...
        if body[0] in _CORSAIR_ROUTES and body[1] == 0x02 and body[2] in _CORSAIR_PROPS and not any(body[3:]):
            return None
        # Legacy / SE receiver: 02 <route|endpoint> 02(GET) <prop> 00...
        if (body[0] == 0x02 and body[1] in _CORSAIR_ROUTES and body[2] == 0x02
                and body[3] in _CORSAIR_PROPS and not any(body[4:])):
            return None
    return "Corsair non-readonly command forbidden (allowlist: GET 0x0F/0x10/0x12/0x13 on route 08/09)"


# --- SteelSeries battery/status queries --------------------------------------------------------
_STEELSERIES_QUERIES = frozenset((
    (0x00, 0xB0), (0x00, 0xD2), (0x00, 0x92), (0x00, 0x20),
    (0x06, 0x12), (0x06, 0x14), (0x06, 0x18), (0x06, 0xB0),
    (0x40, 0xAA), (0x41, 0xAA),
))


def _steelseries_poll_output(frame: bytes) -> Optional[str]:
    if 2 <= len(frame) <= 65:
        if (frame[0], frame[1]) in _STEELSERIES_QUERIES and not any(frame[2:]):
            return None
        if frame[:3] == b"\x00\xaa\x01" and not any(frame[3:]):
            return None
    return "SteelSeries non-readonly command forbidden (allowlist: documented battery/status queries)"


def _steelseries_elite_poll_output(frame: bytes) -> Optional[str]:
    if len(frame) == 64 and frame[:2] == b"\x01\xb0" and not any(frame[2:]):
        return None
    return "SteelSeries Arctis Nova Elite non-readonly command forbidden (allowlist: 64B 01 B0 00...)"


# --- v2.4 Pillar 1: reviewed background allowlists for the former _PollFloor readers ------------
# Each check below pins the exact frames (or the exact frame grammar: fixed opcode, bounded
# sequence/length, recomputed checksum, zero padding) that the provider module sends in poll().
# They are independent byte checks, not imports of the provider builders, so a provider change
# must be reviewed here too; engine/tests/test_poll_floor_clearout_v24.py checks both stay equal.
def _q(head: str, length: int) -> bytes:
    """A reviewed query: fixed head bytes zero-padded to one exact report length."""
    return bytes.fromhex(head).ljust(length, b"\0")


def _zero_padded(frame: bytes, head: bytes, min_len: int, max_len: int) -> bool:
    return (min_len <= len(frame) <= max_len and frame[:len(head)] == head
            and not any(frame[len(head):]))


def _exact_poll(label: str, frames: Iterable[bytes]) -> FrameCheck:
    allowed = frozenset(frames)
    msg = f"{label} poll frame forbidden (allowlist: {len(allowed)} reviewed read-only frame(s))"

    def check(frame: bytes) -> Optional[str]:
        return None if frame in allowed else msg

    return check


_SONIX_20_01_33B = _q("00 20 01", 32) + b"\x21"           # Sonix 33B battery channel, checksum 21
_AA1018_DEVICE_INFO_33B = _q("00 AA 10 18", 33)           # Sonix GET_DEVICE_INFO page 0
_BY_IDENTITY_20B = bytes.fromhex("13 05 01") + bytes(16) + b"\x19"
_BY_BATTERY_20B = bytes.fromhex("13 4A 01") + bytes(16) + b"\x5e"
_KEYCHRON_STATUS_64B = _q("B3 06", 64)


def _glw_read(command: int, offset: int, length: int) -> bytes:
    body = bytearray((0x55, command, 0, 0, length, offset & 0xFF, offset >> 8, 0)) + bytes(56)
    body[3] = sum(body[4:]) & 0xFF
    return b"\0" + bytes(body)


# MCHOSE GLW / K99 V3 M HUB page reads: profile page 4 and the two halves of profile 0..3 (cmd 5).
_GLW_READS: FrozenSet[bytes] = frozenset(
    [_glw_read(4, 0, 56)]
    + [_glw_read(5, 64 * p, 56) for p in range(4)]
    + [_glw_read(5, 64 * p + 56, 8) for p in range(4)])

# Audeze Maxwell: HeadsetControl's 14-packet init + 6-packet status tables (15 distinct packets).
_AUDEZE_REQUESTS: FrozenSet[bytes] = frozenset(_q(h, 62) for h in (
    "06 07 00 05 5A 03 00 07 1C", "06 07 80 05 5A 03 00 07 1C", "06 07 80 05 5A 03 00 D6 0C",
    "06 08 80 05 5A 04 00 01 09", "06 08 80 05 5A 04 00 01 09 20", "06 08 80 05 5A 04 00 01 09 22",
    "06 08 80 05 5A 04 00 01 09 24", "06 08 80 05 5A 04 00 01 09 25", "06 08 80 05 5A 04 00 01 09 28",
    "06 08 80 05 5A 04 00 01 09 2C", "06 08 80 05 5A 04 00 01 09 2D", "06 08 80 05 5A 04 00 01 09 2F",
    "06 08 80 05 5A 04 00 83 2C 01", "06 08 80 05 5A 04 00 83 2C 07", "06 08 80 05 5A 04 00 83 2C 0B",
))

_HYPERX_STINGER_PREFIXES = (
    bytes.fromhex("FF 07 00 FD 04 0C F1 02 01 04 F0 0C"),                                 # battery
    bytes.fromhex("FF 07 00 FD 04 00 00 02 82 03 05 29 0F 00 00 03 68 10 00 00"),        # connection
)


def _crc16_xmodem(data: bytes) -> int:
    crc = 0
    for byte in data:
        crc ^= byte << 8
        for _ in range(8):
            crc = ((crc << 1) ^ 0x1021) & 0xFFFF if crc & 0x8000 else (crc << 1) & 0xFFFF
    return crc


def _am_infinity_97_poll_output(frame: bytes) -> Optional[str]:
    if _zero_padded(frame, bytes.fromhex("06 06 80 05 5A 02 00 CF 30"), 62, MAX_HID_PAYLOAD_BYTES):
        return None
    return "AM Infinity .97 poll frame forbidden (allowlist: 06 06 80 05 5A 02 00 CF 30 00..., 62..4096B)"


def _asus_headset_poll_output(frame: bytes) -> Optional[str]:
    # GearLink GET of the battery (07) or charging (08) key, zero-filled to the proven length.
    for key in (b"\xcc\x12\x07", b"\xcc\x12\x08"):
        if _zero_padded(frame, key, 5, MAX_HID_PAYLOAD_BYTES):
            return None
    return "ASUS headset poll frame forbidden (allowlist: CC 12 07|08 00 00 00..., 5..4096B)"


def _barracuda_x_poll_output(frame: bytes) -> Optional[str]:
    # YS-Tech [02 80 len crcLo crcHi payload] 64B, CRC-16/XMODEM over the frame with bytes 3..4 zero.
    if len(frame) == 64 and frame[:2] == b"\x02\x80" and frame[2] in (7, 8):
        end = 5 + frame[2]
        payload, seq = frame[5:end], frame[8]
        zeroed = frame[:3] + b"\0\0" + frame[5:]
        if (not any(frame[end:]) and 1 <= seq <= 127
                and int.from_bytes(frame[3:5], "little") == _crc16_xmodem(zeroed)
                and (payload in (bytes((0x50, 0x41, 0x0E, seq, 0x02, 0xE1, 0x00)),
                                 bytes((0x50, 0x41, 0x0E, seq, 0x02, 0xE1, 0x01)))
                     or payload in (bytes((0x50, 0x41, 0x08, seq, 0x03, 0x21, 0x00, 0x00)),
                                    bytes((0x50, 0x41, 0x08, seq, 0x03, 0x2A, 0x00, 0x00))))):
            return None
    return "Barracuda X poll frame forbidden (allowlist: CRC'd remote-mode on/off or GET 21/2A, seq 1..127)"


def _betop_poll_output(frame: bytes) -> Optional[str]:
    # Report 02 battery query: plain 0x15, its scrambled form 0xAD, or the Asura NS 02 00 00 10 form.
    if 5 <= len(frame) <= 64 and (
            (frame[0] == 0x02 and frame[1] in (0x15, 0xAD) and not any(frame[2:]))
            or _zero_padded(frame, b"\x02\x00\x00\x10", 5, 64)):
        return None
    return "BETOP poll frame forbidden (allowlist: 02 15|AD 00... or 02 00 00 10 00..., 5..64B)"


def _edifier_audio_poll_output(frame: bytes) -> Optional[str]:
    # EC: 2E AA EC <65 enc-mode | D0 | F2 battery> 00 00 <sum(1..5)>, zero-padded; HECATE TWS D0 35 BB 01 00.
    if (64 <= len(frame) <= 512 and frame[:3] == b"\x2e\xaa\xec" and frame[3] in (0x65, 0xD0, 0xF2)
            and frame[4:6] == b"\0\0" and frame[6] == sum(frame[1:6]) & 0xFF and not any(frame[7:])):
        return None
    if _zero_padded(frame, b"\xd0\x35\xbb\x01\x00", 5, 512):
        return None
    return "Edifier poll frame forbidden (allowlist: EC 2E AA EC 65|D0|F2 read or TWS D0 35 BB 01 00)"


def _hyperx_poll_output(frame: bytes) -> Optional[str]:
    if 5 <= len(frame) <= 64 and frame[:3] == b"\x06\xff\xbb" and frame[3] in (0x02, 0x03) \
            and not any(frame[4:]):
        return None
    return "HyperX poll frame forbidden (allowlist: 06 FF BB 02|03 00..., 5..64B)"


def _hyperx_stinger_poll_feature(frame: bytes) -> Optional[str]:
    for prefix in _HYPERX_STINGER_PREFIXES:
        if _zero_padded(frame, prefix, 32, 128):
            return None
    return "HyperX Stinger Core poll feature forbidden (allowlist: FF 07 00 FD battery/connection read, 32..128B)"


def _lofree_poll_output(frame: bytes) -> Optional[str]:
    # Report 04 transaction: start 01, end 02, command AA (online) or 1A (battery); 32 bytes.
    if len(frame) == 32 and frame[:3] == b"\x04\0\0" and frame[3] in (0x01, 0x02, 0xAA, 0x1A) \
            and not any(frame[4:]):
        return None
    return "Lofree poll frame forbidden (allowlist: 32B 04 00 00 01|02|AA|1A 00...)"


def _mchose_qhw_poll_output(frame: bytes) -> Optional[str]:
    # Report 4D QHW battery: 4D 01 03 00 04 09 00 <seq> <0E ^ seq>, zero-filled to the proven length.
    if (9 <= len(frame) <= MAX_HID_PAYLOAD_BYTES and frame[:7] == b"\x4d\x01\x03\x00\x04\x09\x00"
            and frame[8] == 0x0E ^ frame[7] and not any(frame[9:])):
        return None
    return "MCHOSE QHW poll frame forbidden (allowlist: 4D 01 03 00 04 09 00 seq 0E^seq 00...)"


def _moondrop_poll_output(frame: bytes) -> Optional[str]:
    if _zero_padded(frame, b"\x4b\x80\x27", 4, MAX_HID_PAYLOAD_BYTES):
        return None
    return "Moondrop poll frame forbidden (allowlist: 4B 80 27 00 00..., 4..4096B)"


_PMO_READS = {
    65: frozenset(((0x10, 0), (0x10, 56), (0x11, 0), (0x11, 56), (0x12, 56), (0x30, 24))),
    33: frozenset(((0x10, 0), (0x10, 26), (0x11, 0), (0x11, 26), (0x12, 26), (0x30, 24))),
}


def _pmo_keyboard_poll_output(frame: bytes) -> Optional[str]:
    # RDR 00 AA <start 10 | stop 11 | device-info 12 | battery 30> offset 0 <length>.
    reads = _PMO_READS.get(len(frame))
    if (reads is not None and frame[:2] == b"\x00\xaa" and frame[3:5] == b"\0\0"
            and (frame[2], frame[5]) in reads and not any(frame[6:])):
        return None
    return "PMO keyboard poll frame forbidden (allowlist: 33/65B 00 AA 10|11|12|30 RDR reads)"


def _sony_inzone_poll_output(frame: bytes) -> Optional[str]:
    # Battery GET with a 16-bit transaction ID (2..65535) and its byte-sum over 6..12.
    if (len(frame) == 64 and frame[:11] == bytes.fromhex("02 0C 01 00 FC 08 96 C3 41 04 01")
            and int.from_bytes(frame[11:13], "little") >= 2
            and frame[13] == sum(frame[6:13]) & 0xFF and not any(frame[14:])):
        return None
    return "Sony INZONE poll frame forbidden (allowlist: 64B battery GET with valid TID/checksum)"


def _bytech_battery_request(report_id: int) -> bytes:
    body = bytearray(63)
    body[0], body[3] = 0x87, 0x01
    body[62] = 255 - ((report_id + 0x87 + 0x01) % 256)
    return bytes((report_id,)) + bytes(body)


def _vgn_v4_poll_output(frame: bytes) -> Optional[str]:
    # vendor-bytech 0x87 battery read: the direct 64B frame, or the same 64B request carried in
    # Wireless8K 0x66 chunks (5 x <=14B, sum checksum, zero padding) plus 0-length ACK frames.
    if len(frame) in (20, 64) and frame[0]:
        inner = _bytech_battery_request(frame[0])
        if frame == inner:
            return None
        if frame[1] == 0x66:
            total, cur, size = frame[2] & 0x7F, frame[3] & 0x7F, frame[4] & 0x7F
            end = 5 + size
            if end < len(frame) and frame[end] == sum(frame[1:end]) & 0xFF and not any(frame[end + 1:]):
                if size == 0 and 1 <= cur <= total <= 8:
                    return None
                if total == 5 and 1 <= cur <= 5 and frame[5:end] == inner[(cur - 1) * 14:cur * 14]:
                    return None
    return "VGN V4 poll frame forbidden (allowlist: bytech 0x87 battery read, direct or Wireless8K chunk/ACK)"


# Root getFeature lookups: receiver FeatureSet 0001 / bridge 0003, headset FeatureSet 0001 / battery 0104.
_CENTURION_DIRECT_ROOT = (b"\x00\x01", b"\x00\x03")
_CENTURION_BRIDGE_ROOT = (b"\x00\x01", b"\x01\x04")
_CENTURION_LEGACY = _q("51 08 00 03 1A 00 03 00 04 0A", 64)


def _centurion_read(index: int, fn_sw: int, params: bytes, roots: Tuple[bytes, ...]) -> bool:
    """One HID++ 2.0 read with software ID 1. Root (index 0) only takes the listed getFeature
    lookups. Other indexes are negotiated at runtime, so (as in _logitech_poll) the shape is pinned
    instead: fn 0 with no argument (count / battery status) or fn 1 with one feature-table index
    (FeatureSet.getFeatureID). That is narrower than _logitech_poll's fn 0/1/2/4/5 on any index."""
    if index == 0:
        return fn_sw == 0x01 and params in roots
    return (fn_sw == 0x01 and not params) or (fn_sw == 0x11 and len(params) == 1 and params[0] < 0x40)


def _logitech_centurion_poll_output(frame: bytes) -> Optional[str]:
    # 64B `51` or `50 23` frame: <len> 00(flags) <payload> 00...; a direct read, or a bridge send
    # (fn 1, sw 1) whose 12-bit sub-length wraps one headset read. Only functions 0/1, sw ID 1.
    if frame == _CENTURION_LEGACY:
        return None
    head = 2 if frame[:2] == b"\x50\x23" else 1 if frame[:1] == b"\x51" else 0
    if len(frame) == 64 and head and frame[head + 1] == 0 and 3 <= frame[head] <= 10:
        end = head + 1 + frame[head]
        body = frame[head + 2:end]
        if not any(frame[end:]):
            if len(body) <= 4 and _centurion_read(body[0], body[1], body[2:], _CENTURION_DIRECT_ROOT):
                return None
            if (len(body) >= 7 and body[0] and body[1] == 0x11 and body[2] == 0
                    and body[3] == len(body) - 4 and body[4] == 0
                    and _centurion_read(body[5], body[6], body[7:], _CENTURION_BRIDGE_ROOT)):
                return None
    return "Logitech Centurion poll frame forbidden (allowlist: HID++ feature lookup/count/battery reads)"


def _zhuaudio_poll_output(frame: bytes) -> Optional[str]:
    if frame == _q("CD 07 AA 5A CC 80 51 01 02", 64):
        return None
    # Battery request with an 8-bit sequence at byte 7.
    if (len(frame) == 64 and frame[:7] == b"\xcd\xee\x80\x00\x06\x00\xff"
            and frame[8:12] == b"\x02\xfe\x07\xaa" and not any(frame[12:])):
        return None
    return "ZhuAudio poll frame forbidden (allowlist: ZG4 status CD 07 / battery CD EE 80 seq)"


def _poll_lane(label: str, output: Optional[FrameCheck], feature: Optional[FrameCheck]):
    """(Output, Feature) poll pair; a channel the reader never uses is closed explicitly."""
    return (output if output is not None else _forbid_output_write(label),
            feature if feature is not None else _forbid_feature_write(label))


_CLEARED_POLL_CHECKS = {
    "ajazz_aj179_nlp": _poll_lane("AJAZZ AJ179", _exact_poll("AJAZZ AJ179", [_q("06 05", 64)]), None),
    "ajazz_ak980": _poll_lane("AJAZZ AK980", _exact_poll("AJAZZ AK980", [
        _q("00 AA 10 30 00 00 00 01", 65), _AA1018_DEVICE_INFO_33B, _SONIX_20_01_33B]), None),
    "am_infinity": _poll_lane("AM Infinity", None, _exact_poll("AM Infinity", [_q("00 F7", 65), _q("00 F7", 67)])),
    "am_infinity_97": _poll_lane("AM Infinity .97", _am_infinity_97_poll_output, None),
    "astro": _poll_lane("Astro", _exact_poll("Astro", [
        _q("02 0C 03 00 06 0C", 64), _q("02 54", 64), _q("02 7C", 64)]), None),
    "asus_azoth": _poll_lane("ASUS Azoth", _exact_poll("ASUS Azoth", [
        _q("00 12 01", 65), _q("02 12 01", 64), _q("01 A0", 64)]), None),
    "asus_headset": _poll_lane("ASUS headset", _asus_headset_poll_output, None),
    "atk_headset": _poll_lane("ATK headset", _exact_poll("ATK headset", [_q("55 65 01", 64)]), None),
    "atk_hechi": _poll_lane("ATK HECHI", _exact_poll("ATK HECHI", [_q("0B 13", 64)]), None),
    "atk_hfd_keyboard": _poll_lane("ATK HFD", _exact_poll("ATK HFD", [_q("00 02 96 24", 33)]), None),
    "audeze": _poll_lane("Audeze", _exact_poll("Audeze", _AUDEZE_REQUESTS), None),
    "aula_keyboard": _poll_lane("AULA keyboard", _exact_poll("AULA keyboard", [
        _AA1018_DEVICE_INFO_33B, _SONIX_20_01_33B,
        _q("00 AA 10 18", 32), _q("00 AA 10 18 18 00 00 01", 32)]), None),
    "aula_mouse": _poll_lane("AULA mouse", _exact_poll("AULA mouse", [_q("04 00 00 1A", 64)]), None),
    "barracuda": _poll_lane("Barracuda", _exact_poll("Barracuda", [
        _q("01 80 08 50 41 08 08 03 21", 64), _q("01 80 08 50 41 08 08 03 2A", 64),
        _q("01 80 07 50 41 0E 08 02 E1 01", 64), _q("01 80 07 50 41 0E 08 02 E1 00", 64)]), None),
    "barracuda_x": _poll_lane("Barracuda X", _barracuda_x_poll_output, None),
    "betop": _poll_lane("BETOP", _betop_poll_output, None),
    "cherry": _poll_lane("CHERRY", _exact_poll("CHERRY", [_q("04 20 00 1A 06", 64)]), None),
    "cherry_mw5500": _poll_lane("CHERRY MW5500", None, _exact_poll("CHERRY MW5500", [_q("00 82", 9)])),
    "dareu": _poll_lane("Dareu", None, _exact_poll("Dareu", [_GWOLVES_ALLOWED_QUERY])),
    "darkrim_headset": _poll_lane("DARKRIM", _exact_poll("DARKRIM", [
        _q("00 FE 00 10 00 02 00 00 03 00 09 01 00 E2 3C", 65)]), None),
    "darmoshark_m3": _poll_lane("Darmoshark M3", None, _exact_poll("Darmoshark M3", [_q("51 0C 02", 21)])),
    "delux": _poll_lane("Delux", _exact_poll("Delux", [_GWOLVES_ALLOWED_QUERY]), None),
    "edifier_audio": _poll_lane("Edifier", _edifier_audio_poll_output, None),
    "eweadn": _poll_lane("EWEADN S9", _exact_poll("EWEADN S9", [_q("00 30", 33)]), None),
    "eweadn_s9pro": _poll_lane("EWEADN S9 Pro", None, _exact_poll("EWEADN S9 Pro", [
        _q("03 20 50 00 00 4F 81", 64), _q("03 22 50 00 02 4F 81", 64)])),
    "eweadn_x87": _poll_lane("EWEADN X87", _exact_poll("EWEADN X87", [
        _q("00 AA 10 18 00 00 00 01", 33), _q("00 AA 10 18 00 00 00 01", 65), _SONIX_20_01_33B]), None),
    "g3m": _poll_lane("G3M", _exact_poll("G3M", [_q("04 20 00 1A 06", 64)]), None),
    "gamesir": _poll_lane("GameSir", _exact_poll("GameSir", [
        _q("00 01 01", 65), _q("07 03 0A 01", 32),
        _q("0F 03", 64), _q("0F 0B", 64), _q("0F F2", 64)]), None),
    "hyperx": _poll_lane("HyperX", _hyperx_poll_output, None),
    "hyperx_alpha2": _poll_lane("HyperX Alpha 2", _exact_poll("HyperX Alpha 2", [_q("50 02", 64)]), None),
    "hyperx_cloud3": _poll_lane("HyperX Cloud III",
        _exact_poll("HyperX Cloud III", [_q("66 89", 62), _q("66 8A", 62)]),
        _exact_poll("HyperX Cloud III", [_q("66 89", 62), _q("66 8A", 62)])),
    "hyperx_cloud3s": _poll_lane("HyperX Cloud III S", _exact_poll("HyperX Cloud III S", [
        _q("0C 02 03 01 00 06", 64), _q("0C 02 03 01 00 48", 64)]), None),
    "hyperx_cloud_flight": _poll_lane("HyperX Cloud Flight", _exact_poll("HyperX Cloud Flight", [
        _q("21 FF 05", 20)]), None),
    "hyperx_stinger_core": _poll_lane("HyperX Stinger Core", None, _hyperx_stinger_poll_feature),
    "ikf_headset": _poll_lane("IKF", _exact_poll("IKF", [_q("02 55 80 00 06 00 FF 00 02 FA 0C AA", 64)]), None),
    "keychron": _poll_lane("Keychron", _exact_poll("Keychron", [_KEYCHRON_STATUS_64B]),
                           _exact_poll("Keychron", [_KEYCHRON_STATUS_64B])),
    "lofree": _poll_lane("Lofree", _lofree_poll_output, None),
    "logitech_centurion": _poll_lane("Logitech Centurion", _logitech_centurion_poll_output, None),
    "lunafury": _poll_lane("LUNAFURY", None, _exact_poll("LUNAFURY", [_q("00 00 00 02 02 00 83", 65)])),
    "mchose_by_keyboard": _poll_lane("MCHOSE BY", _exact_poll("MCHOSE BY", [_BY_IDENTITY_20B, _BY_BATTERY_20B]), None),
    "mchose_g3v2": _poll_lane("MCHOSE G3 V2", _exact_poll("MCHOSE G3 V2", [
        _q("00 55 ED", 65), _q("00 55 30 A5 0B 2E 01 01 01", 65)]), None),
    "mchose_glw_keyboard": _poll_lane("MCHOSE GLW", _exact_poll("MCHOSE GLW", _GLW_READS), None),
    "mchose_headset": _poll_lane("MCHOSE headset", _exact_poll("MCHOSE headset", [_q("55 65 01", 64)]),
                                 _exact_poll("MCHOSE headset", [_q("AA 01 01", 64)])),
    "mchose_k99v3": _poll_lane("MCHOSE K99 V3", _exact_poll("MCHOSE K99 V3", _GLW_READS), None),
    "mchose_qhw_keyboard": _poll_lane("MCHOSE QHW", _mchose_qhw_poll_output, None),
    "mchose_v9pro2": _poll_lane("MCHOSE V9 Pro 2", _exact_poll("MCHOSE V9 Pro 2", [
        _q("55 AA 01 00 01 00 01 0B 00", 64)]), None),
    "moondrop": _poll_lane("Moondrop", _moondrop_poll_output, None),
    "nzxt": _poll_lane("NZXT", _exact_poll("NZXT", [_q("4E 02 81 00 B0", 64)]), None),
    "pmo_keyboard": _poll_lane("PMO keyboard", _pmo_keyboard_poll_output, None),
    "sony_inzone": _poll_lane("Sony INZONE", _sony_inzone_poll_output, None),
    "vgn_beiying": _poll_lane("VGN BY", _exact_poll("VGN BY", [_BY_BATTERY_20B]), None),
    "vgn_dragonfly3": _poll_lane("VGN Dragonfly3", _exact_poll("VGN Dragonfly3", [_q("00 55 30", 65)]), None),
    "vgn_kc2": _poll_lane("VGN KC2", _exact_poll("VGN KC2", [_KEYCHRON_STATUS_64B]), None),
    "vgn_keyboard": _poll_lane("VGN keyboard", _exact_poll("VGN keyboard", [_q("04 00 00 1A 06", 64)]), None),
    "vgn_keyboard_wired": _poll_lane("VGN wired keyboard", _exact_poll("VGN wired keyboard", [
        _q("04 01 00 1A", 64)]), None),
    "vgn_ry_ms": _poll_lane("VGN ryMs", None, _exact_poll("VGN ryMs", [
        _q("00 F7 00 00 00 00 00 00 08", 65), _q("00 8A 00 00 00 00 00 00 75", 65)])),
    "vgn_v4_keyboard": _poll_lane("VGN V4", _vgn_v4_poll_output, None),
    "xiaomi_mouse": _poll_lane("Xiaomi mouse", _exact_poll("Xiaomi mouse", [_q("00 00 16", 33)]), None),
    "zhuaudio": _poll_lane("ZhuAudio", _zhuaudio_poll_output, None),
}


_POLL_CHECKS = {
    **_CLEARED_POLL_CHECKS,
    "aula_f87v2c": (_aula_f87v2c_poll, None),
    "logitech": (_logitech_poll, None),
    "mchose": (_mchose_poll_output, _mchose_poll_feature_validator),
    "pulsar": (_pulsar_poll, None),
    "razer": (_razer_poll_output, _razer_poll_feature),
    "families": (_unbound_family, _unbound_family),
    "lamzu": (_forbid_output_write("LAMZU"), _compx_poll_feature),
    "wlmouse": (_wlmouse_poll_output, _compx_poll_feature),
    "gwolves": (_gwolves_write_validator, _compx_poll_feature),
    "corsair": (_corsair_poll_output, _forbid_feature_write("Corsair")),
    "steelseries": (_steelseries_poll_output, _forbid_feature_write("SteelSeries")),
    "steelseries_elite": (_steelseries_elite_poll_output, _forbid_feature_write("SteelSeries Elite")),
}


# --- Default-deny background poll floor --------------------------------------------------------
# Since v2.4 every registered reader has a reviewed _POLL_CHECKS allowlist (poll_floor_gap_register()
# is empty). The floor stays as the fail-closed default for any reader registered later without one.
# It was sized while 59 readers still relied on it (measured 2026-12 with a frame probe over
# engine/tests + tests: at most 20 distinct frames in one scope, logitech_centurion's HID++
# identity/battery walk). A channel without a reviewed frame allowlist is held to that shape: a
# bounded number of distinct frames and a bounded total per scope. A blind multi-chunk flash/EEPROM
# sweep, a scanning loop or a runaway retry is stopped at the HID boundary instead of reaching the
# device. 24 = measured maximum + 4 margin.
POLL_FLOOR_MAX_DISTINCT_FRAMES = 24
POLL_FLOOR_MAX_FRAMES = 512
POLL_FLOOR_MAX_FRAME_BYTES = 1024


@dataclass(frozen=True)
class Tier0Signature:
    """One known-destructive command prefix, matched at an exact offset of the raw frame.

    `offsets` lists the frame positions where `prefix` may start: 0 for a numbered report and 1
    for the same payload behind hidapi's leading 0x00 report-ID byte. Only background floor
    channels (no reviewed allowlist) are checked, so a reviewed reader is never second-guessed.
    """

    name: str
    prefix: bytes
    offsets: Tuple[int, ...]
    source: str


# Tier-0 floor denylist. Every entry is a documented factory-reset / pairing-wipe / bootloader /
# firmware-update / flash-erase / flash-write prefix taken from the cited driver analysis. Each was
# checked against every frame a registered floor reader sends in engine/tests + tests (zero hits),
# and the long multi-byte prefixes keep generic battery queries (single opcode bytes) out of reach.
TIER0_FLOOR_DENYLIST: Tuple[Tier0Signature, ...] = (
    # MCHOSE / M HUB RealTek V2 receivers: inverted opcode on Report 0x11 (0x0B ^ 0xFF = 0xF4).
    Tier0Signature("mchose_v2_factory_reset", b"\x11\xf4", (0,), "MCHOSE M HUB setCommand('0x11 0x0B')"),
    Tier0Signature("mchose_v2_factory_reset_raw", b"\x11\x0b", (0,), "MCHOSE M HUB setCommand('0x11 0x0B')"),
    Tier0Signature("mchose_v2_config_write", b"\x12\xa8", (0,), "MCHOSE V2 0x12 0x57 config write"),
    # MCHOSE/ATK N9 V2 headset class (report 0x55): factory reset and firmware-update mode.
    Tier0Signature("v2_headset_factory_reset", b"\x55\x22\x01", (0, 1), "upstream-protocols.md N9 V2 factoryReset"),
    Tier0Signature("v2_headset_enter_update", b"\x55\x55", (0, 1), "upstream-protocols.md N9 V2 enterUpdate"),
    # Nordic dongle class: Output 0x06 'A5 AD 52 3D' = wireless factory reset (init_default_flash).
    Tier0Signature("nordic_factory_reset", b"\x06\xa5\xad\x52\x3d", (0, 1), "upstream-protocols.md Nordic initAllConfigs"),
    Tier0Signature("nordic_factory_reset_body", b"\xa5\xad\x52\x3d", (0, 1), "upstream-protocols.md Nordic initAllConfigs"),
    # RS7 keyboards: factory reset 03 96 15.
    Tier0Signature("rs7_factory_reset", b"\x03\x96\x15", (0, 1), "upstream-protocols.md RS7 (DD 29659)"),
    # ZOWIE receivers: A5 09 reboots/unpairs the receiver or enters the bootloader.
    Tier0Signature("zowie_reboot_unpair", b"\xa5\x09", (0, 1), "zowie_daemon.py / ferloom zowie.rs"),
    # HX headset SDK (report 0x0B): pairing 0x89, factory reset 0x93.
    Tier0Signature("hx_pairing", b"\x0b\x89", (0,), "upstream-protocols.md HX SDK H table"),
    Tier0Signature("hx_factory_reset", b"\x0b\x93", (0,), "upstream-protocols.md HX SDK H table"),
    # Pulsar Link 8K (report 0x08): DongleEnterPair 05, ClearSetting 09, WriteFlashData 07,
    # SetDeviceVidPid 0B, SetDeviceDescriptorString 0C, EnterUsbUpdateMode 0D, EnterMTKMode 11.
    Tier0Signature("pulsar_enter_pair", b"\x08\x05", (0,), "upstream-protocols.md Pulsar ut map"),
    Tier0Signature("pulsar_clear_setting", b"\x08\x09", (0,), "upstream-protocols.md Pulsar ut map"),
    Tier0Signature("pulsar_write_flash", b"\x08\x07", (0,), "upstream-protocols.md Pulsar ut map"),
    Tier0Signature("pulsar_set_vid_pid", b"\x08\x0b", (0,), "upstream-protocols.md Pulsar ut map"),
    Tier0Signature("pulsar_set_descriptor", b"\x08\x0c", (0,), "upstream-protocols.md Pulsar ut map"),
    Tier0Signature("pulsar_usb_update_mode", b"\x08\x0d", (0,), "upstream-protocols.md Pulsar ut map"),
    Tier0Signature("pulsar_mtk_mode", b"\x08\x11", (0,), "upstream-protocols.md Pulsar ut map"),
    # Pulsar `oe` updater map on the same report: B0 Cmd_PrepareDownLoad, B1 Cmd_DownLoadFile.
    Tier0Signature("updater_prepare_download", b"\x08\xb0", (0,), "upstream-protocols.md Pulsar oe updater"),
    Tier0Signature("updater_download_file", b"\x08\xb1", (0,), "upstream-protocols.md Pulsar oe updater"),
    # Logitech receivers (Solaar): HID++ 1.0 short SET_REGISTER 0xB2 (receiver pairing) op 0x03 =
    # unpair a device slot. Reads of 0xB2 use sub-id 0x81 and stay allowed.
    Tier0Signature("hidpp10_receiver_unpair", b"\x10\xff\x80\xb2\x03", (0,), "Solaar HID++1.0 receiver_pairing unpair"),
)


def tier0_denylist_reason(frame: bytes) -> Optional[str]:
    """Name of the Tier-0 signature a raw frame carries at a documented offset, else None."""
    for sig in TIER0_FLOOR_DENYLIST:
        for offset in sig.offsets:
            if offset == 1 and (len(frame) < 1 or frame[0] != 0x00):
                continue
            if frame[offset:offset + len(sig.prefix)] == sig.prefix:
                return sig.name
    return None


def tier0_denylist_summary() -> Tuple[Tuple[str, str, str], ...]:
    """Deterministic (name, hex prefix, source) rows for review and release notes."""
    return tuple((s.name, s.prefix.hex(" "), s.source) for s in TIER0_FLOOR_DENYLIST)


class _PollFloor:
    """Per-scope state for the default-deny poll floor (one instance per policy)."""

    __slots__ = ("_lock", "_seen", "_count", "label")

    def __init__(self, label: str) -> None:
        self._lock = threading.Lock()
        self._seen: set = set()
        self._count = 0
        self.label = label

    def __call__(self, frame: bytes) -> Optional[str]:
        if not frame:
            return f"{self.label} poll floor: empty frame"
        if len(frame) > POLL_FLOOR_MAX_FRAME_BYTES:
            return f"{self.label} poll floor: frame longer than {POLL_FLOOR_MAX_FRAME_BYTES} bytes"
        signature = tier0_denylist_reason(frame)
        if signature is not None:
            return f"{self.label} poll floor: Tier-0 command {signature} permanently forbidden"
        with self._lock:
            if self._count >= POLL_FLOOR_MAX_FRAMES:
                return f"{self.label} poll floor: more than {POLL_FLOOR_MAX_FRAMES} frames in one scope"
            if frame not in self._seen and len(self._seen) >= POLL_FLOOR_MAX_DISTINCT_FRAMES:
                return (f"{self.label} poll floor: more than {POLL_FLOOR_MAX_DISTINCT_FRAMES} distinct frames "
                        "in one scope (blind sweep / flash write pattern)")
            self._seen.add(frame)
            self._count += 1
        return None


def poll_floor_gaps() -> Tuple[str, ...]:
    """Write-capable providers whose background lane relies on the floor (no reviewed allowlist)."""
    return tuple(name for name, _ in poll_floor_gap_register())


def poll_floor_gap_register() -> Tuple[Tuple[str, Tuple[str, ...]], ...]:
    """Deterministic (provider, channels) rows for every background channel held only by the floor.

    Channels are "output" and/or "feature", in that order; rows are sorted by provider. The CI
    ratchet (tools/check_code_hygiene.py FROZEN_POLL_FLOOR_DEBT) compares against this register.
    """
    rows = []
    for name, cap in PROVIDER_WRITE_CAPABILITIES.items():
        out, feat = _POLL_CHECKS.get(name, (cap.write_validator, cap.feature_validator))
        channels = tuple(ch for ch, open_ in (("output", cap.allow_write and out is None),
                                               ("feature", cap.allow_feature and feat is None)) if open_)
        if channels:
            rows.append((name, channels))
    return tuple(sorted(rows))


def poll_floor_gap_summary() -> str:
    """Human-readable gap register: one `provider<TAB>channels` line plus a totals line."""
    rows = poll_floor_gap_register()
    lines = [f"{name}\t{'+'.join(channels)}" for name, channels in rows]
    lines.append(f"total\tpolicies={len(rows)} channels={sum(len(c) for _, c in rows)}")
    return "\n".join(lines)


def _families_control_check(op: str) -> Tuple[Optional[FrameCheck], Optional[FrameCheck]]:
    from families import controls as fam_controls

    return fam_controls.frame_validators(op)


# provider -> (operation -> (Output check, Feature check)). These run after the provider's own
# validators, so they can only narrow a lane. An operation without an entry here stays closed.
_CONTROL_CHECKS: dict[str, Callable[[str], Tuple[Optional[FrameCheck], Optional[FrameCheck]]]] = {
    "families": _families_control_check,
    "logitech": lambda op: (_logitech_control_check(op), None),
    "razer": lambda op: (
        _forbid_output_write("Razer"),
        lambda f: None if len(f) == 91 and f[7] == 0 and f[8] in (0x85, 0x05, 0xC0, 0x40) else "not a Razer polling rate frame",
    ),
    "aula_f87v2c": lambda op: (
        lambda f: None if len(f) == 33 and f[:2] == b"\0\xAA" and f[2] in {"set_key_layout": (0x11, 0x21), "set_backlight": (0x13, 0x23)}.get(op, ()) else "not an AULA control frame",
        None,
    ),
}


def control_ops_for(provider: object) -> FrozenSet[str]:
    """The set_control operations a provider may run; empty for passive and unknown providers."""
    if (not isinstance(provider, str) or provider in PASSIVE_READ_ONLY_PROVIDERS
            or provider in SYSTEM_NON_HID_PROVIDERS or provider not in _CONTROL_CHECKS):
        return frozenset()
    capability = PROVIDER_WRITE_CAPABILITIES.get(provider)
    return capability.control_ops & CONTROL_OPS if capability is not None else frozenset()


def control_write_budget(provider: str) -> int:
    capability = PROVIDER_WRITE_CAPABILITIES.get(provider)
    return capability.control_write_budget if capability is not None else DEFAULT_USER_CONTROL_WRITE_BUDGET


def policy_for(
    provider: str,
    *,
    allowed_paths: AllowedPathsArg = None,
    allow_dpi_write: bool = False,
    max_writes_per_scope: Optional[int] = None,
    control_op: str = "",
) -> WritePolicy:
    name = provider.strip() if isinstance(provider, str) else ""
    paths, allow_any = _resolve_allowed_paths(allowed_paths)
    capability = PROVIDER_WRITE_CAPABILITIES.get(name)
    base = WritePolicy(provider=name, allowed_paths=paths, allow_any_path=allow_any,
                       max_writes_per_scope=max_writes_per_scope, tier=WriteTier.TIER_0_FORBIDDEN)
    if capability is None or name in PASSIVE_READ_ONLY_PROVIDERS or name in SYSTEM_NON_HID_PROVIDERS:
        return base
    if control_op and control_op not in control_ops_for(name):
        return base
    control = bool(control_op) or allow_dpi_write and capability.supports_explicit_user_control
    write_validator = capability.write_validator
    feature_validator = capability.feature_validator
    if not control and name in _POLL_CHECKS:
        write_validator, feature_validator = _POLL_CHECKS[name]
    if not control:
        # Default-deny floor: no background channel is ever left without a frame check.
        floor = None
        if capability.allow_write and write_validator is None:
            floor = _PollFloor(name)
            write_validator = floor
        if capability.allow_feature and feature_validator is None:
            feature_validator = floor if floor is not None else _PollFloor(name)
    if control and name in ("lamzu", "wlmouse", "gwolves"):
        feature_validator = _compx_control_feature
    if control and name == "razer":
        feature_validator = _razer_dpi_feature
    if control and name == "mchose":
        feature_validator = lambda frame: _mchose_feature_validator(frame, True)
    if control and name == "valkyrie":
        feature_validator = lambda frame: _valkyrie_feature_validator(frame, True)
    if control and name == "asus":
        write_validator = lambda frame: _asus_write_validator(frame, True)
    if control and name == "asus_omni":
        write_validator = lambda frame: _asus_omni_write_validator(frame, True)
    if control_op:
        output_check, feature_check = _CONTROL_CHECKS[name](control_op)
        write_validator = _chain_validators(write_validator, output_check)
        feature_validator = _chain_validators(feature_validator, feature_check)
    return replace(base, read_only=False, allow_write=capability.allow_write,
                   allow_feature=capability.allow_feature, write_validator=write_validator,
                   feature_validator=feature_validator, explicit_user_control=control, control_op=control_op,
                   tier=(WriteTier.TIER_2_EXPLICIT_USER_CONTROL if control_op
                         else capability.tier if control else WriteTier.TIER_1_BATTERY_QUERY))


class _WriteBudgetCounter:
    def __init__(self) -> None:
        self._lock = threading.Lock()
        self.count = 0

    def reserve(self, limit: int) -> bool:
        with self._lock:
            if self.count >= limit:
                return False
            self.count += 1
            return True

    def remaining(self, limit: int) -> int:
        with self._lock:
            return max(0, limit - self.count)


class FullscreenFreezeGate:
    """Generation-ordered fullscreen freeze state shared by the worker's threads.

    The host numbers every transition; a stale or repeated generation is ignored, so an
    out-of-order pipe write can never re-freeze (or thaw) after a newer transition.
    """

    __slots__ = ("_lock", "_frozen", "_generation")

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._frozen = False
        self._generation = -1

    def apply(self, frozen: object, generation: object) -> bool:
        if type(frozen) is not bool or type(generation) is not int or generation < 0:
            return False
        with self._lock:
            if generation <= self._generation:
                return False
            self._frozen, self._generation = frozen, generation
            return True

    @property
    def frozen(self) -> bool:
        with self._lock:
            return self._frozen

    @property
    def generation(self) -> int:
        with self._lock:
            return self._generation


# Per-request override (context-scoped like the policy stack): True freezes background writes,
# False is an explicit manual read / user action, None defers to the process-wide state.
FULLSCREEN_FREEZE = FullscreenFreezeGate()
_FULLSCREEN_OVERRIDE: ContextVar[Optional[bool]] = ContextVar("myfinder_fullscreen_freeze", default=None)
# A ContextVar does not follow work into a plain threading.Thread, so a frozen scope also counts
# itself process-wide: a provider helper thread started inside it is frozen too (fail closed).
_frozen_scope_lock = threading.Lock()
_frozen_scope_depth = 0


def fullscreen_io_frozen() -> bool:
    override = _FULLSCREEN_OVERRIDE.get()
    if override is not None:
        return override
    with _frozen_scope_lock:
        scoped = _frozen_scope_depth > 0
    return scoped or FULLSCREEN_FREEZE.frozen


@contextmanager
def fullscreen_freeze_context(frozen: Optional[bool]):
    """Scope the fullscreen freeze for one request; None keeps the process-wide state."""
    global _frozen_scope_depth
    value = None if frozen is None else frozen is True
    token = _FULLSCREEN_OVERRIDE.set(value)
    if value:
        with _frozen_scope_lock:
            _frozen_scope_depth += 1
    try:
        yield
    finally:
        if value:
            with _frozen_scope_lock:
                _frozen_scope_depth -= 1
        _FULLSCREEN_OVERRIDE.reset(token)


class GuardedHidDevice:
    """Explicit-whitelist proxy around a hidapi device enforcing WritePolicy."""

    __slots__ = ("_inner", "_policy", "_budget", "blocked_events", "_opened_path", "_hidpp", "_backlight")

    def __init__(
        self,
        inner,
        policy: WritePolicy,
        *,
        budget_counter: Optional[_WriteBudgetCounter] = None,
        opened_path: object = None,
    ):
        self._inner = inner
        self._policy = policy
        self._budget = budget_counter if budget_counter is not None else _WriteBudgetCounter()
        self.blocked_events: Deque[str] = deque(maxlen=64)
        self._opened_path = _snapshot_path(opened_path) if opened_path is not None else None
        self._backlight = None
        self._hidpp = _HidppFeatureMap() if policy.provider == "logitech" else None

    def _block(self, reason: str) -> None:
        tag = f"[{self._policy.provider or 'unknown'}] {reason}"
        self.blocked_events.append(tag)
        _LOG.warning("hid_guard blocked: %s", tag)
        raise HidWriteBlockedError(tag)

    def open(self, *args, **kwargs):
        self._block("raw hid.device.open(vid, pid) forbidden; use open_path() on proven collection")

    def open_path(self, path):
        exact_path = _snapshot_path(path)
        norm = _normalize_path(exact_path)
        if not norm:
            self._block("open_path received empty or invalid HID path")
        if not self._policy.allow_any_path:
            if norm not in self._policy.allowed_paths:
                self._block("open_path outside scoped physical receiver inventory")
        result = self._inner.open_path(exact_path)
        self._opened_path = exact_path
        return result

    def bind_driver_queries(self, info, *, peers=()):
        """Bind one ordered battery transaction, including any identity nonces."""
        from providers import driver_queries as driver
        pol = self._policy
        if not isinstance(info, dict):
            self._block("invalid or repeated driver binding")
        path = _normalize_path(info.get("path"))
        if (pol.provider != "driver_queries" or pol.explicit_user_control
                or pol.write_validator is not _unbound_driver or not path
                or not (pol.allow_any_path or path in pol.allowed_paths)
                or not driver.reports_proven(info) or not driver.valid_parent(info)
                or not driver.peers_proven(info, peers)):
            self._block("invalid or repeated driver binding")
        protocol = driver.protocol_for(info)
        requests = driver.transaction(protocol)
        pending = deque(requests)

        def validate(frame):
            if not pending or pending[0] != frame:
                return "unexpected driver query or sequence"
            pending.popleft()
            return None

        feature = protocol in driver.FEATURE_PROTOCOLS
        self._policy = replace(pol, allowed_paths=frozenset((path,)), allow_any_path=False,
                               allow_feature=feature, allow_write=not feature,
                               write_validator=validate, feature_validator=validate)
        return requests

    def bind_family_queries(self, path, family, reads, output_length, read_dpi):
        """Narrow a single unbound poll handle, even inside a shared guard scope."""
        from families.runner import query_validators
        pol = self._policy
        norm = _normalize_path(path)
        if (pol.provider != "families" or pol.explicit_user_control or not norm
                or pol.write_validator is not _unbound_family
                or pol.feature_validator is not _unbound_family
                or not (pol.allow_any_path or norm in pol.allowed_paths)):
            self._block("invalid or repeated family binding")
        output, feature = query_validators(family, reads, output_length, read_dpi)
        self._policy = replace(pol, allowed_paths=frozenset((norm,)), allow_any_path=False,
                               write_validator=output, feature_validator=feature)

    def _consume_write_budget(self) -> None:
        limit = self._policy.max_writes_per_scope
        if limit is not None and not self._budget.reserve(limit):
            self._block(f"write budget exceeded ({limit} per scope)")

    def remaining_writes(self) -> Optional[int]:
        """Output frames left in this scope, None without a limit. A multi-frame flash write
        checks this first: running out half way would leave a torn sector."""
        limit = self._policy.max_writes_per_scope
        return None if limit is None else self._budget.remaining(limit)

    def write(self, data):
        frame = self._checked_output(data)
        self._consume_write_budget()
        # Forward immutable snapshot to prevent mutable-buffer / iterator TOCTOU.
        return self._inner.write(frame)

    def _check_fullscreen_freeze(self, op: str) -> None:
        # Fullscreen freeze: background (Tier-0/1) Output/Feature writes and GET_REPORT control
        # transfers never leave the process. Only an explicit user control lane (set_dpi /
        # set_control) stays open.
        if not self._policy.explicit_user_control and fullscreen_io_frozen():
            self._block(f"{op} deferred: fullscreen freeze active (background I/O paused)")

    def _checked_output(self, data) -> bytes:
        self._check_fullscreen_freeze("write()")
        if self._policy.read_only:
            self._block("write() forbidden on read-only/unregistered provider")
        if not self._policy.allow_write:
            self._block("write() forbidden by provider Output capability")
        frame = _to_bytes(data)
        for prefix in self._policy.blocked_writes:
            if frame.startswith(prefix):
                self._block(f"write prefix {prefix.hex()} forbidden")
        if self._policy.write_validator is not None:
            reason = self._policy.write_validator(frame)
            if reason:
                self._block(reason)
        if self._policy.expected_backlight is not None and frame[2] == 0x23:
            if self._backlight != self._policy.expected_backlight:
                raise ControlValueChanged(self._backlight)
            self._backlight = None
        if self._hidpp is not None:
            reason = self._hidpp.check(frame, self._policy)
            if reason:
                self._block(reason)
            self._hidpp.sent(frame)
        return frame

    def set_output_report(self, data):
        """Same Output frame as write(), sent as a control transfer (HidD_SetOutputReport)
        on the already opened, scoped path. Identical validation and write budget."""
        path = self._opened_path
        if path is None:
            self._block("set_output_report() before open_path()")
        frame = self._checked_output(data)
        self._consume_write_budget()
        inner = getattr(self._inner, "set_output_report", None)
        if callable(inner):
            return inner(frame)
        import hid_control
        return len(frame) if hid_control._raw_set_output_report(path, frame) else -1

    def send_feature_report(self, data):
        self._check_fullscreen_freeze("send_feature_report()")
        if self._policy.read_only:
            self._block("send_feature_report() forbidden on read-only/unregistered provider")
        if not self._policy.allow_feature:
            self._block("send_feature_report() forbidden by provider Feature capability")
        frame = _to_bytes(data)
        for prefix in self._policy.blocked_features:
            if frame.startswith(prefix):
                self._block(f"feature prefix {prefix.hex()} forbidden")
        if self._policy.feature_validator is not None:
            reason = self._policy.feature_validator(frame)
            if reason:
                self._block(reason)
        self._consume_write_budget()
        # Forward immutable snapshot to prevent mutable-buffer / iterator TOCTOU.
        return self._inner.send_feature_report(frame)

    def read(self, *args, **kwargs):
        # Fullscreen-freeze invariant: read() is deliberately NOT blocked. It only drains Input
        # reports that the OS HID class driver already pulled from the interrupt-IN pipe, so it
        # never emits a request to the device. Every active transfer (write / set_output_report /
        # send_feature_report / get_feature_report / get_input_report) is blocked while frozen,
        # so a frozen background reader can at most consume an already queued reply.
        reply = self._inner.read(*args, **kwargs)
        # AULA HFD backlight read: the 16-byte block starts at 8, level at offset 9.
        if (self._policy.expected_backlight is not None and reply and len(reply) == 32
                and bytes(reply[:2]) == b"\x55\x13" and reply[2] >= 16 and reply[3] == reply[4] == 0):
            self._backlight = reply[17]
        if self._hidpp is not None and reply:
            self._hidpp.received(reply)
        return reply

    def get_feature_report(self, *args, **kwargs):
        # HidD_GetFeature is an active GET_REPORT control transfer on the device's endpoint 0.
        self._check_fullscreen_freeze("get_feature_report()")
        return self._inner.get_feature_report(*args, **kwargs)

    def get_input_report(self, *args, **kwargs):
        # HidD_GetInputReport is an active GET_REPORT control transfer as well.
        self._check_fullscreen_freeze("get_input_report()")
        return self._inner.get_input_report(*args, **kwargs)

    def get_report_descriptor(self, *args, **kwargs):
        return self._inner.get_report_descriptor(*args, **kwargs)

    def set_nonblocking(self, *args, **kwargs):
        return self._inner.set_nonblocking(*args, **kwargs)

    def get_manufacturer_string(self):
        return self._inner.get_manufacturer_string()

    def get_product_string(self):
        return self._inner.get_product_string()

    def get_serial_number_string(self):
        return self._inner.get_serial_number_string()

    def get_indexed_string(self, index: int):
        return self._inner.get_indexed_string(index)

    def error(self):
        return self._inner.error()

    def close(self):
        self._opened_path = None
        return self._inner.close()

    def __enter__(self):
        return self

    def __exit__(self, exc_type, exc, tb):
        self.close()
        return False


_POLICY_STACK: ContextVar[Tuple[Tuple[WritePolicy, _WriteBudgetCounter], ...]] = ContextVar(
    "myfinder_hid_policy_stack",
    default=(),
)


class _InstalledGuard:
    __slots__ = ("hid_mod", "refcount", "orig_device", "orig_Device", "wrapped_device", "wrapped_Device")

    def __init__(self, hid_mod, orig_device, orig_Device, wrapped_device, wrapped_Device):
        self.hid_mod = hid_mod
        self.refcount = 1
        self.orig_device = orig_device
        self.orig_Device = orig_Device
        self.wrapped_device = wrapped_device
        self.wrapped_Device = wrapped_Device


_install_lock = threading.Lock()
_installed_mods: dict[int, _InstalledGuard] = {}


def _active_entry() -> Optional[Tuple[WritePolicy, _WriteBudgetCounter]]:
    stack = _POLICY_STACK.get()
    return stack[-1] if stack else None


def active_policy() -> Optional[WritePolicy]:
    entry = _active_entry()
    return entry[0] if entry is not None else None


def _resolve_hid_module(*, auto_import: bool = False):
    if "hid" in sys.modules:
        return sys.modules["hid"]
    if _hid_mod is not None:
        return _hid_mod
    if auto_import:
        try:
            import hid as imported_hid  # pragma: no cover
            return imported_hid
        except ImportError:
            return None
    return None


def _make_guarded_factory(raw_factory: Callable, *, is_device_cls: bool = False):
    def _guarded_device(*args, **kwargs):
        entry = _active_entry()
        if entry is None:
            # Fail-closed when invoked from an unscoped thread/context while guard is active.
            pol, budget = _UNSCOPED_DENY_POLICY, _WriteBudgetCounter()
        else:
            pol, budget = entry
        if is_device_cls:
            # Strict whitelist: require path=<scoped_path> unless allow_any_path is explicitly set
            # (no-arg hid.Device() can open vid=0/pid=0 wildcard device in hidapi).
            if args or (kwargs and set(kwargs.keys()) != {"path"}):
                tag = f"[{pol.provider or 'unknown'}] hid.Device() only permits path=<scoped_path>"
                _LOG.warning("hid_guard blocked: %s", tag)
                raise HidWriteBlockedError(tag)
            if "path" in kwargs:
                kwargs["path"] = _snapshot_path(kwargs["path"])
                norm = _normalize_path(kwargs["path"])
                if not norm:
                    tag = f"[{pol.provider or 'unknown'}] hid.Device(path=...) received empty or invalid HID path"
                    _LOG.warning("hid_guard blocked: %s", tag)
                    raise HidWriteBlockedError(tag)
                if not pol.allow_any_path and norm not in pol.allowed_paths:
                    tag = f"[{pol.provider or 'unknown'}] hid.Device(path=...) outside scoped physical receiver inventory"
                    _LOG.warning("hid_guard blocked: %s", tag)
                    raise HidWriteBlockedError(tag)
            elif not pol.allow_any_path:
                tag = f"[{pol.provider or 'unknown'}] no-arg hid.Device() forbidden without scoped path"
                _LOG.warning("hid_guard blocked: %s", tag)
                raise HidWriteBlockedError(tag)
        inner = raw_factory(*args, **kwargs)
        if isinstance(inner, GuardedHidDevice):
            return inner
        opened = kwargs.get("path") if is_device_cls and "path" in kwargs else None
        return GuardedHidDevice(inner, pol, budget_counter=budget, opened_path=opened)

    _guarded_device._myfinder_hid_guard = True  # type: ignore[attr-defined]
    return _guarded_device


def open_device(
    provider: Optional[str] = None,
    *,
    allowed_paths: AllowedPathsArg = None,
    allow_dpi_write: bool = False,
):
    """Standard guarded HID device factory for providers (replaces raw hid.device())."""
    hid_mod = _resolve_hid_module(auto_import=True)
    if hid_mod is None or not callable(getattr(hid_mod, "device", None)):
        raise RuntimeError("hid module unavailable")
    dev = hid_mod.device()
    if isinstance(dev, GuardedHidDevice):
        return dev
    entry = _active_entry()
    if entry is not None:
        pol, budget = entry
    else:
        pol = policy_for(provider or "", allowed_paths=allowed_paths, allow_dpi_write=allow_dpi_write)
        budget = _WriteBudgetCounter()
    return GuardedHidDevice(dev, pol, budget_counter=budget)


@contextmanager
def _install_policy_context(pol: WritePolicy, *, strict: bool = False):
    budget = _WriteBudgetCounter()
    hid_mod = _resolve_hid_module(auto_import=True)
    had_hid_on_entry = hid_mod is not None
    mod_key: Optional[int] = None
    ctx_handle = None

    try:
        if hid_mod is None:
            if strict:
                raise RuntimeError("hid module unavailable under strict guard_hid_context")
        else:
            raw_dev = getattr(hid_mod, "device", None)
            if not callable(raw_dev):
                raise RuntimeError("hid.device is not callable; refusing unguarded HID context")
            with _install_lock:
                key = id(hid_mod)
                existing = _installed_mods.get(key)
                if existing is not None:
                    existing.refcount += 1
                    mod_key = key
                else:
                    orig_dev = getattr(hid_mod, "device")
                    orig_cls = getattr(hid_mod, "Device", None)
                    wrapped_dev = _make_guarded_factory(orig_dev, is_device_cls=False)
                    wrapped_cls = (
                        _make_guarded_factory(orig_cls, is_device_cls=True)
                        if callable(orig_cls)
                        else None
                    )
                    # Register guard record before patching attributes so finally always unwinds cleanly.
                    _installed_mods[key] = _InstalledGuard(
                        hid_mod, orig_dev, orig_cls, wrapped_dev, wrapped_cls
                    )
                    mod_key = key
                    hid_mod.device = wrapped_dev
                    if wrapped_cls is not None:
                        hid_mod.Device = wrapped_cls

        stack = _POLICY_STACK.get()
        ctx_handle = _POLICY_STACK.set(stack + ((pol, budget),))
        yield pol
        if not had_hid_on_entry and sys.modules.get("hid") is not None:
            raise RuntimeError("hid module loaded lazily inside unguarded context")
    finally:
        if ctx_handle is not None:
            _POLICY_STACK.reset(ctx_handle)
        if mod_key is not None:
            with _install_lock:
                rec = _installed_mods.get(mod_key)
                if rec is not None:
                    rec.refcount -= 1
                    if rec.refcount <= 0:
                        if getattr(rec.hid_mod, "device", None) is rec.wrapped_device:
                            rec.hid_mod.device = rec.orig_device
                        if (
                            rec.wrapped_Device is not None
                            and getattr(rec.hid_mod, "Device", None) is rec.wrapped_Device
                        ):
                            rec.hid_mod.Device = rec.orig_Device
                        _installed_mods.pop(mod_key, None)


@contextmanager
def guard_hid_context(
    provider: str,
    *,
    allowed_paths: AllowedPathsArg = None,
    allow_dpi_write: bool = False,
    max_writes_per_scope: Optional[int] = None,
    strict: bool = False,
):
    """Enforce GuardedHidDevice for all hid.device() / hid.Device() calls within this context."""
    pol = policy_for(
        provider,
        allowed_paths=allowed_paths,
        allow_dpi_write=allow_dpi_write,
        max_writes_per_scope=max_writes_per_scope,
    )
    with _install_policy_context(pol, strict=strict) as active_pol:
        yield active_pol


@contextmanager
def explicit_user_control_context(
    provider: str,
    *,
    allowed_paths: AllowedPathsArg,
    max_writes_per_scope: int = DEFAULT_USER_CONTROL_WRITE_BUDGET,
    write_validator: Optional[FrameCheck] = None,
    feature_validator: Optional[FrameCheck] = None,
    strict: bool = False,
    control_op: str = "",
    allow_profile_edit: bool = False,
    expected_backlight: Optional[int] = None,
):
    """Tier-2 explicit user-control write lane, physically isolated from background poll.

    Enforces:
    1. Cannot be entered while a background Tier-1 poll context is active on this task/thread.
    2. Passive read-only and unregistered providers are always rejected (fail-closed).
    3. Concrete non-empty target `allowed_paths` are required (no wildcard opens).
    4. Bounded per-click write budget (`1 <= max_writes_per_scope <= MAX_USER_CONTROL_WRITE_BUDGET`).
    5. All Tier-0 provider hard blocks remain enforced ahead of any caller validator.
    6. With `control_op`, only that one set_control operation's frames pass, and only for a
       provider that registered it (`control_ops_for`).
    """
    current = active_policy()
    if current is not None and not current.explicit_user_control:
        raise HidWriteBlockedError(
            f"[{provider or 'unknown'}] explicit_user_control lane forbidden inside background poll"
        )
    if (isinstance(max_writes_per_scope, bool)
            or not isinstance(max_writes_per_scope, int)
            or not 1 <= max_writes_per_scope <= MAX_USER_CONTROL_WRITE_BUDGET):
        raise HidWriteBlockedError(
            f"[{provider or 'unknown'}] explicit_user_control requires bounded write budget (1..{MAX_USER_CONTROL_WRITE_BUDGET})"
        )
    if allowed_paths is UNRESTRICTED_PATHS:
        raise HidWriteBlockedError(
            f"[{provider or 'unknown'}] explicit_user_control requires concrete target allowed_paths"
        )
    base = policy_for(
        provider,
        allowed_paths=allowed_paths,
        allow_dpi_write=True,
        max_writes_per_scope=max_writes_per_scope,
        control_op=control_op,
    )
    if not base.explicit_user_control or not base.allowed_paths:
        raise HidWriteBlockedError(
            f"[{provider or 'unknown'}] explicit_user_control denied: unregistered/passive provider or empty target paths"
        )
    pol = replace(
        base,
        allow_profile_edit=provider == "logitech" and allow_profile_edit is True,
        expected_backlight=expected_backlight if provider == "aula_f87v2c" and control_op == "set_backlight" else None,
        write_validator=_chain_validators(base.write_validator, write_validator),
        feature_validator=_chain_validators(base.feature_validator, feature_validator),
    )
    with _install_policy_context(pol, strict=strict) as active_pol:
        yield active_pol

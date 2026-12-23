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
      DPI stage switch & custom DPI value edit), strictly isolated from background poll.
    """

    TIER_0_FORBIDDEN = 0
    TIER_1_BATTERY_QUERY = 1
    TIER_2_EXPLICIT_USER_CONTROL = 2


DEFAULT_USER_CONTROL_WRITE_BUDGET = 8
MAX_USER_CONTROL_WRITE_BUDGET = 80
LOGITECH_USER_CONTROL_WRITE_BUDGET = 80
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


def _logitech_write_validator(frame: bytes) -> Optional[str]:
    # HID++ 1.0 is only used for the two battery registers. HID++ 2.0
    # feature indices are negotiated by the provider on the selected device.
    if len(frame) == 7 and frame[0] == 0x10 and frame[2] == 0x81:
        if frame[3] in (0x07, 0x0D) and frame[4:] == bytes(3):
            return None
    if len(frame) == 20 and frame[0] == 0x11 and (frame[3] & 0x0F) >= 0x0A:
        return None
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


def _mchose_poll_feature_validator(frame: bytes) -> Optional[str]:
    return _mchose_feature_validator(frame, False)


def _aula_sc580_feature(frame: bytes) -> Optional[str]:
    if (len(frame) == 33 and frame[:4] == b"\x0c\x01\x20\0"
            and frame[4] != 0 and not any(frame[5:])):
        return None
    return "unrecognized SC580 battery read"


def _ninjutso_battery_feature(frame: bytes) -> Optional[str]:
    if frame == b"\x05\x15\0\0\x01" + bytes(27):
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
    "aula_f87v2c": QUERY_OUTPUT,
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
    "families": CONTROL_BOTH,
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
    "logitech": replace(CONTROL_OUTPUT, write_validator=_logitech_write_validator),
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
    "razer": CONTROL_BOTH,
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
    from providers import blackshark as bs
    if frame in (bs.frame_query(bs.CMD_BATTERY), bs.frame_query(bs.CMD_CHARGING),
                 bs.frame_remote(True), bs.frame_remote(False)):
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
                                     (4, 0x85, 7, b"\x01"), (4, 0x86, 0x26, b""),
                                     (4, 0x86, 0x50, b"")):
            if size == 0x50 and tid != 0x1F:
                continue
            if frame == b"\0" + razer.build_request(tid, cls, cmd, size, args):
                return None
    return "not a Razer poll request"


def _unbound_family(frame: bytes) -> str:
    return "family query set not bound"


_POLL_CHECKS = {
    "logitech": (_logitech_poll, None),
    "pulsar": (_pulsar_poll, None),
    "razer": (_razer_poll_output, _razer_poll_feature),
    "families": (_unbound_family, _unbound_family),
}


def policy_for(
    provider: str,
    *,
    allowed_paths: AllowedPathsArg = None,
    allow_dpi_write: bool = False,
    max_writes_per_scope: Optional[int] = None,
) -> WritePolicy:
    name = provider.strip() if isinstance(provider, str) else ""
    paths, allow_any = _resolve_allowed_paths(allowed_paths)
    capability = PROVIDER_WRITE_CAPABILITIES.get(name)
    base = WritePolicy(provider=name, allowed_paths=paths, allow_any_path=allow_any,
                       max_writes_per_scope=max_writes_per_scope, tier=WriteTier.TIER_0_FORBIDDEN)
    if capability is None or name in PASSIVE_READ_ONLY_PROVIDERS or name in SYSTEM_NON_HID_PROVIDERS:
        return base
    control = allow_dpi_write and capability.supports_explicit_user_control
    write_validator = capability.write_validator
    feature_validator = capability.feature_validator
    if not control and name in _POLL_CHECKS:
        write_validator, feature_validator = _POLL_CHECKS[name]
    if control and name == "mchose":
        feature_validator = lambda frame: _mchose_feature_validator(frame, True)
    if control and name == "valkyrie":
        feature_validator = lambda frame: _valkyrie_feature_validator(frame, True)
    if control and name == "asus":
        write_validator = lambda frame: _asus_write_validator(frame, True)
    if control and name == "asus_omni":
        write_validator = lambda frame: _asus_omni_write_validator(frame, True)
    return replace(base, read_only=False, allow_write=capability.allow_write,
                   allow_feature=capability.allow_feature, write_validator=write_validator,
                   feature_validator=feature_validator, explicit_user_control=control,
                   tier=capability.tier if control else WriteTier.TIER_1_BATTERY_QUERY)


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


class GuardedHidDevice:
    """Explicit-whitelist proxy around a hidapi device enforcing WritePolicy."""

    __slots__ = ("_inner", "_policy", "_budget", "blocked_events", "_opened_path")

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

    def write(self, data):
        frame = self._checked_output(data)
        self._consume_write_budget()
        # Forward immutable snapshot to prevent mutable-buffer / iterator TOCTOU.
        return self._inner.write(frame)

    def _checked_output(self, data) -> bytes:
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
        return len(frame) if hid_control.set_output_report(path, frame) else -1

    def send_feature_report(self, data):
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
        return self._inner.read(*args, **kwargs)

    def get_feature_report(self, *args, **kwargs):
        return self._inner.get_feature_report(*args, **kwargs)

    def get_input_report(self, *args, **kwargs):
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
):
    """Tier-2 explicit user-control write lane, physically isolated from background poll.

    Enforces:
    1. Cannot be entered while a background Tier-1 poll context is active on this task/thread.
    2. Passive read-only and unregistered providers are always rejected (fail-closed).
    3. Concrete non-empty target `allowed_paths` are required (no wildcard opens).
    4. Bounded per-click write budget (`1 <= max_writes_per_scope <= MAX_USER_CONTROL_WRITE_BUDGET`).
    5. All Tier-0 provider hard blocks remain enforced ahead of any caller validator.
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
    )
    if not base.explicit_user_control or not base.allowed_paths:
        raise HidWriteBlockedError(
            f"[{provider or 'unknown'}] explicit_user_control denied: unregistered/passive provider or empty target paths"
        )
    pol = replace(
        base,
        write_validator=_chain_validators(base.write_validator, write_validator),
        feature_validator=_chain_validators(base.feature_validator, feature_validator),
    )
    with _install_policy_context(pol, strict=strict) as active_pol:
        yield active_pol

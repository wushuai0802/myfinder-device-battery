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
from dataclasses import dataclass
from enum import IntEnum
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
    "bluetooth",
    "xinput",
    "airpods_ble",
    "phone_link",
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
MAX_USER_CONTROL_WRITE_BUDGET = 16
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


def _normalize_path(path: object) -> str:
    if isinstance(path, bytes):
        return path.decode("utf-8", "replace").lower()
    if isinstance(path, str):
        return path.lower()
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


def _to_bytes(data: object) -> bytes:
    if isinstance(data, bytes):
        return data
    if isinstance(data, bytearray):
        return bytes(data)
    if isinstance(data, memoryview):
        return data.tobytes()
    if isinstance(data, (str, dict)):
        raise TypeError("HID payload must be bytes or int iterable, not str/dict")
    if isinstance(data, Iterable):
        out = bytearray()
        for b in data:
            if isinstance(b, bool) or not isinstance(b, int):
                raise TypeError("HID payload elements must be ints")
            out.append(b & 0xFF)
        return bytes(out)
    raise TypeError("HID payload must be bytes or int iterable")


def _known_registered_providers() -> FrozenSet[str]:
    srv = sys.modules.get("server")
    if srv is None:
        try:
            import server as srv  # type: ignore[no-redef]
        except Exception:
            return frozenset()
    providers = getattr(srv, "PROVIDERS", ())
    return frozenset(name for name, _ in providers if isinstance(name, str) and name)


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
    # Allowlist: read-only battery query [0xD0|0xE0, 0x35, 0xBB, 0x01, 0x00, ...]
    # or exact silent-batch wake [0xED, 0x01, 0x00, ...] with zero-only padding.
    if len(frame) >= 5 and frame[0] in (0xD0, 0xE0) and frame[1:5] == b"\x35\xbb\x01\x00":
        return None
    if len(frame) >= 2 and frame[0] == 0xED and frame[1] == 0x01 and not any(frame[2:]):
        return None
    return "HECATE G5 Max non-battery command forbidden (allowlist: 0xD0/0xE0 35 BB 01 00 or zero-padded ED 01)"


def _hyperx_flight_s_write_validator(frame: bytes) -> Optional[str]:
    if len(frame) >= 16 and frame[0] == 0x06 and frame[14] == 0xBB and frame[15] != 0x02:
        return f"HyperX FF13 non-battery command 0x{frame[15]:02X} forbidden"
    return None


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


def policy_for(
    provider: str,
    *,
    allowed_paths: AllowedPathsArg = None,
    allow_dpi_write: bool = False,
    max_writes_per_scope: Optional[int] = None,
) -> WritePolicy:
    name = (provider or "").strip()
    paths, allow_any = _resolve_allowed_paths(allowed_paths)
    if not name or name in PASSIVE_READ_ONLY_PROVIDERS:
        return WritePolicy(
            provider=name,
            read_only=True,
            allowed_paths=paths,
            allow_any_path=allow_any,
            max_writes_per_scope=max_writes_per_scope,
            tier=WriteTier.TIER_0_FORBIDDEN,
            explicit_user_control=False,
        )
    if name == "mchose":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            feature_validator=lambda f: _mchose_feature_validator(f, allow_dpi_write),
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "leobog_gm3":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            feature_validator=_leobog_feature_validator,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "hecate_g5max":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_hecate_g5max_write_validator,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "hyperx_flight_s":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_hyperx_flight_s_write_validator,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "aula_sc360se":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_aula_sc360se_write_validator,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "vaxee":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_VAXEE_FORBID_WRITE,
            feature_validator=_vaxee_feature_validator,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "nuphy_io":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_nuphy_io_write_validator,
            feature_validator=_NUPHY_FORBID_FEATURE,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "atk_holtek":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_ATK_HOLTEK_FORBID_WRITE,
            feature_validator=_atk_holtek_feature_validator,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "logitech_f2":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_logitech_f2_write_validator,
            feature_validator=_LOGITECH_F2_FORBID_FEATURE,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "nintendo_switch":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_nintendo_switch_write_validator,
            feature_validator=_SWITCH_FORBID_FEATURE,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "dareu_hs":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_DAREU_HS_FORBID_WRITE,
            feature_validator=_dareu_hs_feature_validator,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "eweadn_x98_8k":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_eweadn_x98_write_validator,
            feature_validator=_X98_FORBID_FEATURE,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "vgn_f1_compx":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_VGN_F1_COMPX_FORBID_WRITE,
            feature_validator=_vgn_f1_compx_feature_validator,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "eightbitdo":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_eightbitdo_write_validator,
            feature_validator=_EIGHTBITDO_FORBID_FEATURE,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "flydigi":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_flydigi_write_validator,
            feature_validator=_FLYDIGI_FORBID_FEATURE,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "atk_axe_gamepad":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_atk_axe_gamepad_write_validator,
            feature_validator=_ATK_AXE_FORBID_FEATURE,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "atk_mercury":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_ATK_MERCURY_FORBID_WRITE,
            feature_validator=_atk_mercury_feature_validator,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "vgn_zhou":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_vgn_zhou_write_validator,
            feature_validator=_VGN_ZHOU_FORBID_FEATURE,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "weikav_nut75":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_weikav_nut75_write_validator,
            feature_validator=_NUT75_FORBID_FEATURE,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "acer_okr239":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_acer_okr239_write_validator,
            feature_validator=_ACER_OKR239_FORBID_FEATURE,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "bloody_r72pro":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_BLOODY_R72PRO_FORBID_WRITE,
            feature_validator=_bloody_r72pro_feature_validator,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "machenike_l7mix":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_MACHENIKE_L7MIX_FORBID_WRITE,
            feature_validator=_machenike_l7mix_feature_validator,
            max_writes_per_scope=max_writes_per_scope,
        )
    if name == "atk_nearlink":
        return WritePolicy(
            provider=name,
            read_only=False,
            allowed_paths=paths,
            allow_any_path=allow_any,
            write_validator=_atk_nearlink_write_validator,
            feature_validator=_ATK_NEARLINK_FORBID_FEATURE,
            max_writes_per_scope=max_writes_per_scope,
        )
    known = _known_registered_providers()
    if name not in known:
        # Fail-closed: unknown/unregistered provider names are read-only by default.
        return WritePolicy(
            provider=name,
            read_only=True,
            allowed_paths=paths,
            allow_any_path=allow_any,
            max_writes_per_scope=max_writes_per_scope,
            tier=WriteTier.TIER_0_FORBIDDEN,
            explicit_user_control=False,
        )
    return WritePolicy(
        provider=name,
        read_only=False,
        allowed_paths=paths,
        allow_any_path=allow_any,
        max_writes_per_scope=max_writes_per_scope,
        tier=WriteTier.TIER_2_EXPLICIT_USER_CONTROL if allow_dpi_write else WriteTier.TIER_1_BATTERY_QUERY,
        explicit_user_control=bool(allow_dpi_write),
    )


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

    __slots__ = ("_inner", "_policy", "_budget", "blocked_events")

    def __init__(
        self,
        inner,
        policy: WritePolicy,
        *,
        budget_counter: Optional[_WriteBudgetCounter] = None,
    ):
        self._inner = inner
        self._policy = policy
        self._budget = budget_counter if budget_counter is not None else _WriteBudgetCounter()
        self.blocked_events: Deque[str] = deque(maxlen=64)

    def _block(self, reason: str) -> None:
        tag = f"[{self._policy.provider or 'unknown'}] {reason}"
        self.blocked_events.append(tag)
        _LOG.warning("hid_guard blocked: %s", tag)
        raise HidWriteBlockedError(tag)

    def open(self, *args, **kwargs):
        self._block("raw hid.device.open(vid, pid) forbidden; use open_path() on proven collection")

    def open_path(self, path):
        if not self._policy.allow_any_path:
            norm = _normalize_path(path)
            if not norm or norm not in self._policy.allowed_paths:
                self._block("open_path outside scoped physical receiver inventory")
        return self._inner.open_path(path)

    def _consume_write_budget(self) -> None:
        limit = self._policy.max_writes_per_scope
        if limit is not None and not self._budget.reserve(limit):
            self._block(f"write budget exceeded ({limit} per scope)")

    def write(self, data):
        if self._policy.read_only:
            self._block("write() forbidden on read-only/unregistered provider")
        frame = _to_bytes(data)
        for prefix in self._policy.blocked_writes:
            if frame.startswith(prefix):
                self._block(f"write prefix {prefix.hex()} forbidden")
        if self._policy.write_validator is not None:
            reason = self._policy.write_validator(frame)
            if reason:
                self._block(reason)
        self._consume_write_budget()
        # Forward immutable snapshot to prevent mutable-buffer / iterator TOCTOU.
        return self._inner.write(frame)

    def send_feature_report(self, data):
        if self._policy.read_only:
            self._block("send_feature_report() forbidden on read-only/unregistered provider")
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
            if "path" not in kwargs:
                if not pol.allow_any_path:
                    tag = f"[{pol.provider or 'unknown'}] no-arg hid.Device() forbidden without scoped path"
                    _LOG.warning("hid_guard blocked: %s", tag)
                    raise HidWriteBlockedError(tag)
            elif not pol.allow_any_path:
                norm = _normalize_path(kwargs["path"])
                if not norm or norm not in pol.allowed_paths:
                    tag = f"[{pol.provider or 'unknown'}] hid.Device(path=...) outside scoped physical receiver inventory"
                    _LOG.warning("hid_guard blocked: %s", tag)
                    raise HidWriteBlockedError(tag)
        inner = raw_factory(*args, **kwargs)
        if isinstance(inner, GuardedHidDevice):
            return inner
        return GuardedHidDevice(inner, pol, budget_counter=budget)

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
    if base.read_only or not base.allowed_paths:
        raise HidWriteBlockedError(
            f"[{provider or 'unknown'}] explicit_user_control denied: unregistered/passive provider or empty target paths"
        )
    pol = WritePolicy(
        provider=base.provider,
        read_only=False,
        allowed_paths=base.allowed_paths,
        allow_any_path=False,
        blocked_writes=base.blocked_writes,
        blocked_features=base.blocked_features,
        write_validator=_chain_validators(base.write_validator, write_validator),
        feature_validator=_chain_validators(base.feature_validator, feature_validator),
        max_writes_per_scope=max_writes_per_scope,
        tier=WriteTier.TIER_2_EXPLICIT_USER_CONTROL,
        explicit_user_control=True,
    )
    with _install_policy_context(pol, strict=strict) as active_pol:
        yield active_pol

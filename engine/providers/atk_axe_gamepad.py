"""Read-only battery reader for the ATK 战斧 / AXE gamepad.

Supports both the 2.4G receiver (413D:2131) and the USB wired controller
(373B:10FC).  Both expose the same FF10:0001 vendor collection and reply to
the same read-only query frames.

Protocol captured from ATK HUB 3.2.34 with USBPcap on the receiver's MI_01
vendor collection (FF10:0001):

  output report 0x80, 64 bytes: 80 F9 <seq> 00 0B <11-byte query> 00 ...
  input  report 0x81, 64 bytes: 81 F9 <seq> 00 0F <15-byte reply> 00 ...

The 15-byte reply is decoded by ATK HUB's own KeyLinkerlib.dll
(receiveDeviceBattery).  That function returns a 1..8 level bucket, not a
percentage: 1..4 charging, 5..8 discharging.  ATK HUB maps the bucket with
round((level - base) / 3 * 100), so level 7 becomes 67%; this reader uses the
same mapping and reproduces the HUB's displayed value.

Only the read-only query above is sent.  No configuration, lighting, remap or
state-changing command is ever written.  If ATK HUB (and its bundled decoder)
is not installed the device is still reported online, but the level stays
unknown instead of inventing a percentage.
"""
from __future__ import annotations

import ctypes
import os
import time
from pathlib import Path
from typing import List, Optional

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x413D
WIRED_VID = 0x373B
WIRED_PID = 0x10FC
PIDS = frozenset((0x2131, WIRED_PID))
DEVICES = frozenset(((VID, 0x2131), (WIRED_VID, WIRED_PID)))
COLLECTION = (0xFF10, 0x0001)

QUERIES = (
    bytes.fromhex("66be40709c3598732ed859"),
    bytes.fromhex("643af2b7a0986b63bd97fa"),
)
REPORT_BYTES = 64
REPLY_HEADER = 5
REPLY_PAYLOAD = 15
READ_WINDOW_MS = 1200
MAX_READS = 24
_sequence = 0x40

_DECODER = None
_DECODER_ERROR = ""
_DLL_DIR_HANDLES = []


def _dll_candidates():
    # A user-local copy (made by the optional one-click bundle step) wins over
    # the installed HUB, so MyFinder keeps working after ATK HUB is removed.
    local = Path(__file__).resolve().parent / "atk_axe_vendor" / "KeyLinkerlib.dll"
    if local.is_file():
        yield local
    roots = []
    for name in ("ProgramFiles", "ProgramFiles(x86)", "LOCALAPPDATA"):
        value = os.environ.get(name)
        if value:
            roots.append(Path(value))
    local = os.environ.get("LOCALAPPDATA")
    if local:
        roots.append(Path(local) / "Programs")
    relative = Path("ATK HUB") / "resources" / "app.asar.unpacked" / "node_modules" / "key-linker-lib" / "KeyLinkerlib.dll"
    for root in roots:
        yield root / relative


def _load_decoder():
    """Load ATK HUB's decoder once.  Returns (library, error text)."""
    global _DECODER, _DECODER_ERROR
    if _DECODER is not None:
        return _DECODER, ""
    if _DECODER_ERROR:
        return None, _DECODER_ERROR
    if os.name != "nt":
        _DECODER_ERROR = "ATK decoder unavailable: not Windows"
        return None, _DECODER_ERROR
    for path in _dll_candidates():
        if not path.is_file():
            continue
        try:
            _DLL_DIR_HANDLES.append(os.add_dll_directory(str(path.parent)))
            library = ctypes.CDLL(str(path))
            library.receiveDeviceBattery.restype = ctypes.c_int
            library.receiveDeviceBattery.argtypes = [ctypes.POINTER(ctypes.c_ubyte), ctypes.c_int]
            _DECODER = library
            return library, ""
        except OSError as exc:
            _DECODER_ERROR = f"ATK decoder load failed: {exc.__class__.__name__}"
            return None, _DECODER_ERROR
    _DECODER_ERROR = "ATK decoder not found (ATK HUB is not installed)"
    return None, _DECODER_ERROR


def _level_to_percent(level: int):
    """ATK HUB's bucket mapping: 1..4 charging, 5..8 discharging."""
    if 1 <= level <= 4:
        return round((level - 1) / 3 * 100), True
    if 5 <= level <= 8:
        return round((level - 5) / 3 * 100), False
    return None, None


def _path_text(path) -> str:
    if isinstance(path, bytes):
        return path.decode("utf-8", "replace")
    return path if isinstance(path, str) else ""


def matches_collection(info: dict) -> bool:
    return (
        (info.get("vendor_id"), info.get("product_id")) in DEVICES
        and (info.get("usage_page"), info.get("usage")) == COLLECTION
    )


def _next_sequence() -> int:
    global _sequence
    _sequence = _sequence % 255 + 1
    return _sequence


def _decode(library, payload: bytes) -> Optional[int]:
    if library is None or len(payload) != REPLY_PAYLOAD:
        return None
    array = (ctypes.c_ubyte * len(payload)).from_buffer_copy(payload)
    try:
        level = int(library.receiveDeviceBattery(array, len(payload)))
    except OSError:
        return None
    return level if 1 <= level <= 8 else None


class AtkAxeGamepadProvider(Provider):
    name = "atk_axe_gamepad"

    def __init__(self):
        self._diag: List[str] = []

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            self._diag.append("ATK AXE gamepad: hidapi unavailable")
            return []
        library, decoder_error = _load_decoder()
        if decoder_error:
            self._diag.append(decoder_error)

        try:
            inventory = []
            for vendor in (VID, WIRED_VID):
                inventory.extend(hidlist.enumerate(vendor))
        except OSError:
            self._diag.append("ATK AXE gamepad enumeration failed")
            return []

        groups = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            physical = info.get("physical_id") or _path_text(info.get("path"))
            if not physical:
                self._diag.append("ATK AXE gamepad collection without identity: skipped")
                continue
            groups.setdefault(physical, []).append(info)

        result = []
        for physical, candidates in groups.items():
            if len(candidates) != 1:
                self._diag.append("ATK AXE gamepad FF10:0001 collection ambiguous: not opened")
                continue
            info = candidates[0]
            path = info.get("path")
            if not isinstance(path, (bytes, str)) or not path:
                self._diag.append("ATK AXE gamepad collection without path: not opened")
                continue
            level = self._read_level(path, library) if library is not None else None
            if level is None:
                if library is not None:
                    self._diag.append("ATK AXE gamepad no valid battery reply within window")
                result.append(DeviceStatus(
                    f"{self.name}:{physical}", "ATK 战斧手柄", None,
                    online=True, source=self.name, kind="gamepad",
                    physical_id=physical, connection_known=False,
                    charging_known=False, level_unavailable=True,
                ))
                continue
            percent, charging = _level_to_percent(level)
            if percent is None:
                self._diag.append(f"ATK AXE gamepad unknown level {level}: ignored")
                continue
            result.append(DeviceStatus(
                f"{self.name}:{physical}", "ATK 战斧手柄", percent,
                charging=charging, online=True, source=self.name,
                kind="gamepad", physical_id=physical,
                connection_known=True, charging_known=True,
                verification_level="C", approx="coarse",
            ))
        return result

    def _read_level(self, path, library) -> Optional[int]:
        for attempt in range(4):
            query = QUERIES[attempt % len(QUERIES)]
            dev = None
            try:
                dev = hid_guard.open_device(self.name, allowed_paths=(path,))
                dev.open_path(path)
                # Drop queued reports from an earlier query before sending.
                # The vendor collection is quiet, but bound the drain so a
                # chatty device can never spin here.
                for _ in range(8):
                    if not dev.read(REPORT_BYTES, 1):
                        break
                sequence = _next_sequence()
                frame = bytes([0x80, 0xF9, sequence, 0x00, len(query)]) + query
                frame += bytes(REPORT_BYTES - len(frame))
                dev.write(list(frame))
                deadline = time.monotonic() + READ_WINDOW_MS / 1000
                for _ in range(MAX_READS):
                    remaining = deadline - time.monotonic()
                    if remaining <= 0:
                        break
                    raw = dev.read(REPORT_BYTES, max(1, int(remaining * 1000)))
                    if not raw or len(raw) < REPLY_HEADER + REPLY_PAYLOAD:
                        continue
                    reply = bytes(raw)
                    if reply[0] != 0x81 or reply[1] != 0xF9 or reply[2] != sequence:
                        continue
                    if reply[4] != REPLY_PAYLOAD:
                        continue
                    payload = reply[REPLY_HEADER:REPLY_HEADER + REPLY_PAYLOAD]
                    # A device-info echo can share the 0x0F length but makes the
                    # vendor decoder read past its buffer; retry instead.
                    if payload[0] == 0x15 and payload[-1] == 0x15:
                        continue
                    level = _decode(library, payload)
                    if level is not None:
                        return level
            except (OSError, RuntimeError):
                self._diag.append("ATK AXE gamepad HID open/write/read failed")
            finally:
                if dev is not None:
                    try:
                        dev.close()
                    except OSError:
                        self._diag.append("ATK AXE gamepad HID close failed")
        return None

    def diagnostics(self) -> List[str]:
        return list(self._diag)

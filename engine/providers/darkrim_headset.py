"""DARKRIM SHADOW (3654:6901) 2.4G wireless headset battery queries.

Protocol facts strictly follow BrimDeck's Darkrim.cs (MIT, commit f1510d09) and
vigil-watt's measured capture (`FE 00 11 00 03 00 00 03 00 01 01 5A 98 B4`, 90%):
- Exact receiver identity: 3654:6901 (`DARKRIM SHADOW`, #1276 / #617 / #860).
- Collection gate: usage page 0xFF02, usage 0x0002, interface 3 (two FF02:0002
  collections exist on the receiver; only interface 3 carries the 65-byte report).
- Descriptor proof: exact bidirectional unnumbered Report ID 0 at 65 bytes
  (`input_report_sizes == {"0": 65}`, `output_report_sizes == {"0": 65}`).
- Single read-only GetBasicInfo query (`00 FE 00 10 00 02 00 00 03 00 09 01 00 E2 3C`,
  padded to 65 bytes). Replies (`FE <seq> 11 ...`) are verified with CRC-16/CCITT-FALSE
  (poly 0x1021, init 0xFFFF, big-endian); payload type 0x01 carries 1..3 cells where
  bit 7 is charging and bits 0..6 are 1..100%. All-zero multi-cell replies indicate
  the headset is asleep/unlinked.
- Conflict guard: the dongle exposes a single answer stream; when the official
  `DARKRIM.exe` client is running on Windows, MyFinder stands aside without opening
  or writing to the receiver so the headset link is never disrupted.
"""
from __future__ import annotations

import ctypes
import math
import re
import sys
import time
from typing import List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import report_proof_summary
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x3654
PIDS = {
    0x6901: "DARKRIM SHADOW",
}
COLLECTION = (0xFF02, 0x0002)
INTERFACE = 3
REPORT_ID = 0
REPORT_BYTES = 65
INPUT_PAYLOAD_BYTES = 64
READ_TIMEOUT_MS = 1000
MAX_READS = 16

REQUEST_BODY = bytes.fromhex("FE 00 10 00 02 00 00 03 00 09 01 00 E2 3C")
REQUEST_FRAME = bytes((REPORT_ID,)) + REQUEST_BODY + bytes(REPORT_BYTES - 1 - len(REQUEST_BODY))
STAND_ASIDE_PROCESS = "darkrim.exe"


def crc16_ccitt_false(data: bytes) -> int:
    crc = 0xFFFF
    for byte in data:
        crc ^= byte << 8
        for _ in range(8):
            crc = ((crc << 1) ^ 0x1021) & 0xFFFF if (crc & 0x8000) else ((crc << 1) & 0xFFFF)
    return crc


def _valid_parent(physical: object, pid: int) -> bool:
    if type(pid) is not int or not isinstance(physical, str) or not physical:
        return False
    if any(ord(ch) < 0x20 or ord(ch) == 0x7F for ch in physical):
        return False
    if physical.casefold().startswith("collection:"):
        return False
    return re.fullmatch(
        rf"pnp:usb\\vid_3654&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?(?:&mi_[0-9a-f]{{2}})?\\[^\\\s]+",
        physical,
        re.I | re.ASCII,
    ) is not None


def matches_collection(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    iface = info.get("interface_number")
    return (
        type(vid) is int
        and vid == VID
        and type(pid) is int
        and pid in PIDS
        and (info.get("usage_page"), info.get("usage")) == COLLECTION
        and type(iface) is int
        and iface == INTERFACE
    )


def reports_proven(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    inp = info.get("input_report_length")
    out = info.get("output_report_length")
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    return (
        type(inp) is int
        and inp == REPORT_BYTES
        and type(out) is int
        and out == REPORT_BYTES
        and isinstance(in_sizes, dict)
        and isinstance(out_sizes, dict)
        and set(in_sizes.keys()) == {"0"}
        and set(out_sizes.keys()) == {"0"}
        and type(in_sizes["0"]) is int
        and in_sizes["0"] == REPORT_BYTES
        and type(out_sizes["0"]) is int
        and out_sizes["0"] == REPORT_BYTES
    )


def build_request() -> bytes:
    return REQUEST_FRAME


def parse_battery_reply(raw: object) -> Optional[Tuple[str, Optional[int], bool]]:
    """Parse one DARKRIM BasicInfo reply.

    Returns:
      - ("ok", percent, charging) on a valid CRC-checked battery notice
      - ("asleep", None, False) when the headset reports all-zero unlinked cells
      - None for echoes (cmd 0x10), unrelated notices, or malformed frames
    """
    if not isinstance(raw, (bytes, bytearray, list, tuple)):
        return None
    if len(raw) not in (INPUT_PAYLOAD_BYTES, REPORT_BYTES):
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    frame = bytes(raw)
    if len(frame) == REPORT_BYTES:
        if frame[0] != REPORT_ID:
            return None
        frame = frame[1:]
    if len(frame) < 13 or frame[0] != 0xFE or frame[2] != 0x11:
        return None
    length = frame[7]
    end = 9 + length
    if length < 3 or end + 2 > len(frame):
        return None
    expected_crc = (frame[end] << 8) | frame[end + 1]
    if crc16_ccitt_false(frame[:end]) != expected_crc:
        return None
    if frame[9] != 0x01:
        return None
    values = min(frame[10], length - 2)
    if values < 1:
        return None
    bud_cells = frame[11:11 + min(values, 2)]
    readings = [cell for cell in bud_cells if 1 <= (cell & 0x7F) <= 100]
    if readings:
        level = min(cell & 0x7F for cell in readings)
        charging = any((cell & 0x80) != 0 for cell in readings)
        return "ok", level, charging
    if values > 1 and all(cell == 0 for cell in frame[11:11 + min(values, 3)]):
        return "asleep", None, False
    return None


def _windows_process_running(target_name: str) -> bool:
    """Read-only kernel32 snapshot check (no subprocess) for official client conflict guard."""
    if sys.platform != "win32":
        return False
    if not isinstance(target_name, str) or not target_name:
        return False
    TH32CS_SNAPPROCESS = 0x00000002
    INVALID_HANDLE_VALUE = ctypes.c_void_p(-1).value
    MAX_PATH = 260

    class PROCESSENTRY32W(ctypes.Structure):
        _fields_ = [
            ("dwSize", ctypes.c_uint32),
            ("cntUsage", ctypes.c_uint32),
            ("th32ProcessID", ctypes.c_uint32),
            ("th32DefaultHeapID", ctypes.c_void_p),
            ("th32ModuleID", ctypes.c_uint32),
            ("cntThreads", ctypes.c_uint32),
            ("th32ParentProcessID", ctypes.c_uint32),
            ("pcPriClassBase", ctypes.c_long),
            ("dwFlags", ctypes.c_uint32),
            ("szExeFile", ctypes.c_wchar * MAX_PATH),
        ]

    try:
        kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel32.CreateToolhelp32Snapshot.restype = ctypes.c_void_p
        kernel32.CreateToolhelp32Snapshot.argtypes = (ctypes.c_uint32, ctypes.c_uint32)
        kernel32.Process32FirstW.restype = ctypes.c_int
        kernel32.Process32FirstW.argtypes = (ctypes.c_void_p, ctypes.POINTER(PROCESSENTRY32W))
        kernel32.Process32NextW.restype = ctypes.c_int
        kernel32.Process32NextW.argtypes = (ctypes.c_void_p, ctypes.POINTER(PROCESSENTRY32W))
        kernel32.CloseHandle.restype = ctypes.c_int
        kernel32.CloseHandle.argtypes = (ctypes.c_void_p,)

        snap = kernel32.CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0)
        if not snap or snap == INVALID_HANDLE_VALUE:
            # Fail closed on Windows if process enumeration fails so we never disrupt DARKRIM.exe.
            return True
        try:
            entry = PROCESSENTRY32W()
            entry.dwSize = ctypes.sizeof(PROCESSENTRY32W)
            needle = target_name.casefold()
            ok = kernel32.Process32FirstW(snap, ctypes.byref(entry))
            while ok:
                if (entry.szExeFile or "").casefold() == needle:
                    return True
                ok = kernel32.Process32NextW(snap, ctypes.byref(entry))
            return False
        finally:
            kernel32.CloseHandle(snap)
    except (OSError, ValueError, AttributeError):
        return True


class DarkrimHeadsetProvider(Provider):
    name = "darkrim_headset"

    def __init__(self):
        self._diag: List[str] = []

    def _client_running(self) -> bool:
        return _windows_process_running(STAND_ASIDE_PROCESS)

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID)
        except (OSError, ValueError):
            self._diag.append("DARKRIM headset enumeration failed: nothing sent")
            return []
        if not inventory:
            return []

        groups = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            pid = info.get("product_id")
            physical = info.get("physical_id")
            if not _valid_parent(physical, pid):
                self._diag.append("DARKRIM headset physical parent unproven: nothing sent")
                continue
            groups.setdefault((physical, pid), []).append(info)

        if not groups:
            return []

        if self._client_running():
            self._diag.append("DARKRIM.exe running: standing aside to avoid receiver link reset")
            return []

        results: List[DeviceStatus] = []
        for (physical, pid), entries in sorted(groups.items()):
            if (len(entries) != 1
                    or not isinstance(entries[0].get("path"), (bytes, str))
                    or not entries[0].get("path")):
                self._diag.append("DARKRIM headset FF02:0002 MI_03 collection ambiguous: nothing sent")
                continue
            info = entries[0]
            if not reports_proven(info):
                self._diag.append(
                    "DARKRIM headset report lengths unproven"
                    + report_proof_summary(info, "input")
                    + report_proof_summary(info, "output")
                    + ": nothing sent"
                )
                continue
            reading = self._query(info["path"])
            if reading is None:
                continue
            level, charging = reading
            results.append(DeviceStatus(
                key=f"{self.name}:{physical}",
                name=PIDS[pid],
                kind="headset",
                source=self.name,
                physical_id=physical,
                level=level,
                charging=charging,
                charging_known=True,
                online=True,
                verification_level="C",
            ))
        return results

    def _query(self, path) -> Optional[Tuple[int, bool]]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            try:
                dev.open_path(path)
            except (OSError, ValueError):
                self._diag.append("DARKRIM headset open failed: nothing sent")
                return None
            req = build_request()
            written = dev.write(req)
            if type(written) is not int or written <= 0 or written < len(req):
                self._diag.append("DARKRIM headset GetBasicInfo write failed")
                return None
            deadline = time.monotonic() + READ_TIMEOUT_MS / 1000.0
            for _ in range(MAX_READS):
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                raw = dev.read(REPORT_BYTES, max(1, min(READ_TIMEOUT_MS, math.ceil(remaining * 1000))))
                if not raw:
                    break
                parsed = parse_battery_reply(raw)
                if parsed is None:
                    continue
                state, level, charging = parsed
                if state == "ok" and level is not None:
                    return level, charging
                if state == "asleep":
                    self._diag.append("DARKRIM headset unlinked or asleep")
                    return None
            self._diag.append("DARKRIM headset did not return a valid battery notice")
            return None
        except (OSError, ValueError):
            self._diag.append("DARKRIM headset I/O failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("DARKRIM headset handle close failed")

    def diagnostics(self) -> List[str]:
        return list(self._diag)

"""Receive-only battery reader for Sony DualSense, DualSense Edge, and DualShock 4.

Protocol facts strictly follow Linux's drivers/hid/hid-playstation.c:
- DualSense (054C:0CE6) and DualSense Edge (054C:0DF2):
  - USB Input Report 0x01 (64 bytes): status[0] at raw[53] (struct offset 52 after 1B report ID).
  - Bluetooth Input Report 0x31 (78 bytes, IEEE CRC32 over 0xA1 + raw[:-4]): status[0] at raw[54].
  - Low nibble = capacity step 0..10 (min(step * 10 + 5, 100)); high nibble = 0 discharging,
    1 charging, 2 full (100%, not charging); error/unknown nibbles (0xA/0xB/0xF) rejected.
- DualShock 4 (054C:05C4, 054C:09CC):
  - USB Input Report 0x01 (64 bytes): status[0] at raw[30].
  - Bluetooth Input Report 0x11 (78 bytes, IEEE CRC32 over 0xA1 + raw[:-4]): status[0] at raw[32].
  - Bit 4 = cable attached; low nibble = 0..9 (step * 10 + 5), 10 (100% discharging/charging),
    11 (100% full when on cable); higher error values rejected.

Zero writes and zero Feature reports are ever sent; the HID handle is opened briefly
per poll and closed immediately so games and Steam are not blocked.
"""
from __future__ import annotations

import math
import re
import time
import zlib
from typing import List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import report_proof_summary
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x054C
DUALSENSE_PIDS = frozenset((0x0CE6, 0x0DF2))
DUALSHOCK4_PIDS = frozenset((0x05C4, 0x09CC))
PIDS = {
    0x0CE6: "Sony DualSense",
    0x0DF2: "Sony DualSense Edge",
    0x05C4: "Sony DualShock 4",
    0x09CC: "Sony DualShock 4",
}
COLLECTION = (0x0001, 0x0005)

PS_INPUT_CRC32_SEED = 0xA1
USB_REPORT_ID = 0x01
USB_REPORT_BYTES = 64
DS_BT_REPORT_ID = 0x31
DS4_BT_REPORT_ID = 0x11
BT_REPORT_BYTES = 78
MAX_REPORT_BYTES = 4096
READ_WINDOW_MS = 250
MAX_READS = 16


def _transport_from_info(info: dict) -> Optional[str]:
    pid = info.get("product_id")
    physical = info.get("physical_id")
    if not isinstance(pid, int) or pid not in PIDS:
        return None
    if not isinstance(physical, str) or not physical:
        return None
    if re.fullmatch(
        rf"pnp:usb\\vid_054c&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?(?:&mi_[0-9a-f]{{2}})?\\[^\\\s]+",
        physical,
        re.I | re.ASCII,
    ):
        return "usb"
    if re.fullmatch(r"pnp:bthenum\\[^\\\s]+\\[^\\\s]+", physical, re.I | re.ASCII):
        return "bluetooth"
    if re.fullmatch(
        rf"collection:\\\\\?\\hid#(?:\{{00001124-0000-1000-8000-00805f9b34fb\}}|bthenum)_?[^\\\s]*vid&[0-9a-f]{{4}}054c_pid&{pid:04x}(?:[#&_][^\\\s]*)?",
        physical,
        re.I | re.ASCII,
    ):
        return "bluetooth"
    if physical.casefold().startswith("collection:"):
        return None
    path = info.get("path")
    if isinstance(path, bytes):
        path_text = path.decode("utf-8", errors="ignore")
    elif isinstance(path, str):
        path_text = path
    else:
        path_text = ""
    if "bthenum" in path_text.casefold() or "{00001124-0000-1000-8000-00805f9b34fb}" in path_text.casefold():
        return "bluetooth"
    return None


def matches_collection(info: dict) -> bool:
    return (
        info.get("vendor_id") == VID
        and info.get("product_id") in PIDS
        and (info.get("usage_page"), info.get("usage")) == COLLECTION
    )


def expected_report(pid: int, transport: str) -> Tuple[int, int]:
    if transport == "usb":
        return USB_REPORT_ID, USB_REPORT_BYTES
    if pid in DUALSENSE_PIDS:
        return DS_BT_REPORT_ID, BT_REPORT_BYTES
    return DS4_BT_REPORT_ID, BT_REPORT_BYTES


def reports_proven(info: dict) -> bool:
    transport = _transport_from_info(info)
    if transport is None:
        return False
    inp = info.get("input_report_length")
    sizes = info.get("input_report_sizes")
    if type(inp) is not int or not USB_REPORT_BYTES <= inp <= MAX_REPORT_BYTES:
        return False
    if not isinstance(sizes, dict):
        return False
    report_id, report_bytes = expected_report(info["product_id"], transport)
    return sizes.get(str(report_id)) == report_bytes and inp >= report_bytes


def valid_bt_crc32(frame: bytes) -> bool:
    if len(frame) != BT_REPORT_BYTES:
        return False
    expected = int.from_bytes(frame[-4:], "little")
    actual = zlib.crc32(bytes((PS_INPUT_CRC32_SEED,)) + frame[:-4]) & 0xFFFFFFFF
    return actual == expected


def parse_report(pid: int, transport: str, raw: object) -> Optional[Tuple[int, bool]]:
    if pid not in PIDS or transport not in ("usb", "bluetooth"):
        return None
    report_id, report_bytes = expected_report(pid, transport)
    if not isinstance(raw, (bytes, bytearray, list, tuple)):
        return None
    if transport == "usb":
        if len(raw) != report_bytes:
            return None
    else:
        if len(raw) < report_bytes or len(raw) > MAX_REPORT_BYTES:
            return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    if transport == "bluetooth" and len(raw) > report_bytes and any(raw[report_bytes:]):
        return None
    frame = bytes(raw[:report_bytes])
    if frame[0] != report_id:
        return None
    if transport == "bluetooth" and not valid_bt_crc32(frame):
        return None

    if pid in DUALSENSE_PIDS:
        status0 = frame[53] if transport == "usb" else frame[54]
        cap = status0 & 0x0F
        state = (status0 >> 4) & 0x0F
        if state == 0x0:
            if cap > 10:
                return None
            return min(cap * 10 + 5, 100), False
        if state == 0x1:
            if cap > 10:
                return None
            return min(cap * 10 + 5, 100), True
        if state == 0x2:
            return 100, False
        return None

    status0 = frame[30] if transport == "usb" else frame[32]
    cable = bool(status0 & 0x10)
    cap = status0 & 0x0F
    if cable:
        if cap < 10:
            return cap * 10 + 5, True
        if cap == 10:
            return 100, True
        if cap == 11:
            return 100, False
        return None
    if cap < 10:
        return cap * 10 + 5, False
    if cap == 10:
        return 100, False
    return None


class SonyGamepadProvider(Provider):
    name = "sony_gamepad"

    def __init__(self):
        self._diag: List[str] = []

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("Sony gamepad enumeration failed: nothing read")
            return []

        groups = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            transport = _transport_from_info(info)
            if transport is None:
                self._diag.append("Sony gamepad parent unresolved: not opened")
                continue
            groups.setdefault((info["physical_id"], info["product_id"], transport), []).append(info)

        result = []
        for (physical, pid, transport), candidates in groups.items():
            if (len(candidates) != 1
                    or not isinstance(candidates[0].get("path"), (bytes, str))
                    or not candidates[0].get("path")):
                self._diag.append("Sony gamepad 0001:0005 collection ambiguous: not opened")
                continue
            info = candidates[0]
            if not reports_proven(info):
                report_id, _ = expected_report(pid, transport)
                self._diag.append(
                    f"input report {report_id:02X} length unproven"
                    + report_proof_summary(info, "input", include_declared=True)
                    + "; not opened"
                )
                continue
            reading = self._listen(info["path"], pid, transport, info["input_report_length"])
            if reading is None:
                continue
            level, charging = reading
            result.append(DeviceStatus(
                f"{self.name}:{physical}",
                PIDS[pid],
                level=level,
                charging=charging,
                online=True,
                source=self.name,
                kind="gamepad",
                via="bluetooth" if transport == "bluetooth" else "",
                physical_id=physical,
                connection_known=True,
                charging_known=True,
                verification_level="C",
            ))
        return result

    def _listen(self, path, pid: int, transport: str, read_length: int) -> Optional[Tuple[int, bool]]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            deadline = time.monotonic() + READ_WINDOW_MS / 1000
            for _ in range(MAX_READS):
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                raw = dev.read(read_length, max(1, min(READ_WINDOW_MS, math.ceil(remaining * 1000))))
                if not raw:
                    break
                parsed = parse_report(pid, transport, raw)
                if parsed is not None:
                    return parsed
            self._diag.append("Sony gamepad no full battery input report within window")
            return None
        except OSError:
            self._diag.append("Sony gamepad passive input read failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except OSError:
                    self._diag.append("HID handle close failed")

    def diagnostics(self) -> List[str]:
        return list(self._diag)

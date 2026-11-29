"""PMO / WOB RDR keyboard battery queries from official PMOHub (pmohub.cn).

Protocol derived from official PMOHub web bundle (app/page-a4a04d6657717ec2.js,
module 79318 RDR protocol, usagePage 0xFF60, usage 0x0061, unnumbered Report ID 0,
64-byte payload / 65 bytes on Windows including the report-ID slot):
- 36B0:3002: shared 2.4G receiver (Aurora 80 / PMO P75 / Wave75 / PMO 80, #1197)
- 36B0:3004 (Aurora 80 USB), 36B0:302B (PMO P75 USB), 36B0:3009 (Wave75 USB), 36B0:3012 (PMO 80 USB)

Disjoint from rainyrt.py (which uses 257-byte passive reports on 36B0:3071/3075).
Requires resolved USB parent, unique FF60:0061, and exact bidirectional unnumbered
65-byte report proof (`{"0": 65}`). On shared receiver 36B0:3002, strictly verifies
device identity via read-only `CMD_GET_DEVICEINFO` (0x12) `keyboardType` in
`{101, 102, 103, 151}` before querying `CMD_GET_BATTERY_STATUS` (0x30), and always
closes the RDR communication session with `CMD_STOP_COMM` (0x11).
"""
from __future__ import annotations

import math
import re
import time
from typing import Dict, List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import report_proof_summary
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x36B0
RECEIVER_PID = 0x3002
PIDS = {
    0x3002: "PMO 2.4G Keyboard",
    0x3004: "PMO Aurora 80",
    0x302B: "PMO P75",
    0x3009: "PMO Wave75",
    0x3012: "PMO 80",
}
KEYBOARD_TYPES = {
    101: "PMO Aurora 80",
    102: "PMO P75",
    103: "PMO Wave75",
    151: "PMO 80",
}
COLLECTION = (0xFF60, 0x0061)
REPORT_ID = 0
REPORT_BYTES = 65
INPUT_PAYLOAD_BYTES = 64
RDR_MAGIC = 0xAA
SUCCESS_FLAG = 0x55
CMD_START_COMM = 0x10
CMD_STOP_COMM = 0x11
CMD_GET_DEVICEINFO = 0x12
CMD_GET_BATTERY_STATUS = 0x30
BUFFER_SIZE = 56
BATTERY_LEN = 24
READ_TIMEOUT_MS = 1000
MAX_READS = 16


def _valid_parent(physical: object, pid: int) -> bool:
    if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    return re.fullmatch(
        rf"pnp:usb\\vid_36b0&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?(?:&mi_[0-9a-f]{{2}})?\\[^\\\s]+",
        physical,
        re.I | re.ASCII,
    ) is not None


def matches_collection(info: dict) -> bool:
    return (
        info.get("vendor_id") == VID
        and info.get("product_id") in PIDS
        and (info.get("usage_page"), info.get("usage")) == COLLECTION
    )


def reports_proven(info: dict) -> bool:
    return (
        info.get("input_report_length") == REPORT_BYTES
        and info.get("output_report_length") == REPORT_BYTES
        and info.get("input_report_sizes") == {"0": REPORT_BYTES}
        and info.get("output_report_sizes") == {"0": REPORT_BYTES}
    )


def build_request(cmd: int, offset: int = 0, length: int = BUFFER_SIZE) -> bytes:
    if cmd not in (CMD_START_COMM, CMD_STOP_COMM, CMD_GET_DEVICEINFO, CMD_GET_BATTERY_STATUS):
        raise ValueError("undocumented PMO RDR command forbidden")
    frame = bytearray(REPORT_BYTES)
    frame[0] = REPORT_ID
    frame[1] = RDR_MAGIC
    frame[2] = cmd
    frame[3] = offset & 0xFF
    frame[4] = (offset >> 8) & 0xFF
    frame[5] = length & 0xFF
    return bytes(frame)


def _valid_rdr_reply(raw: object, cmd: int, offset: int = 0) -> Optional[bytes]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != INPUT_PAYLOAD_BYTES:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    frame = bytes(raw)
    if (frame[0] != RDR_MAGIC or frame[1] != cmd
            or frame[2] != (offset & 0xFF) or frame[3] != ((offset >> 8) & 0xFF)
            or frame[7] != SUCCESS_FLAG):
        return None
    return frame


def parse_device_info_model(raw: object) -> Optional[str]:
    frame = _valid_rdr_reply(raw, CMD_GET_DEVICEINFO, offset=0)
    if frame is None:
        return None
    # e = frame[8:8+56]; keyboardType = e[11] -> frame[19]
    kb_type = frame[19]
    return KEYBOARD_TYPES.get(kb_type)


def parse_battery_reply(raw: object) -> Optional[Tuple[int, bool]]:
    frame = _valid_rdr_reply(raw, CMD_GET_BATTERY_STATUS, offset=0)
    if frame is None:
        return None
    level = frame[8]
    charge = frame[9]
    if not 1 <= level <= 100:
        return None
    if charge not in (0, 1):
        return None
    return level, charge == 1


class PmoKeyboardProvider(Provider):
    name = "pmo_keyboard"

    def __init__(self):
        self._diag: List[str] = []
        # Cache verified model name (or False for rejected non-PMO 36B0:3002) until unplug.
        self._models: Dict[Tuple[str, object], Optional[object]] = {}

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("PMO keyboard enumeration failed: nothing sent")
            return []

        groups = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            pid = info["product_id"]
            physical = info.get("physical_id")
            if not _valid_parent(physical, pid):
                self._diag.append("PMO USB parent unresolved: nothing sent")
                continue
            groups.setdefault((physical, pid), []).append(info)

        seen_keys = set()
        result = []
        for (physical, pid), candidates in groups.items():
            if (len(candidates) != 1
                    or not isinstance(candidates[0].get("path"), (bytes, str))
                    or not candidates[0].get("path")):
                self._diag.append("PMO FF60:0061 collection missing or ambiguous: nothing sent")
                continue
            info = candidates[0]
            if not reports_proven(info):
                self._diag.append(
                    "PMO RDR report 0/65 unproven"
                    + report_proof_summary(info, "input", include_declared=True)
                    + report_proof_summary(info, "output", include_declared=True)
                    + ": nothing sent"
                )
                continue
            key = (physical, info["path"])
            seen_keys.add(key)
            if self._models.get(key) is False:
                self._diag.append("PMO non-matching 36B0:3002 remembered: nothing sent")
                continue
            reading = self._query_device(info["path"], pid, key)
            if reading is None:
                continue
            name, level, charging = reading
            result.append(DeviceStatus(
                f"{self.name}:{physical}",
                name,
                level=level,
                charging=charging,
                online=True,
                source=self.name,
                kind="keyboard",
                physical_id=physical,
                connection_known=True,
                charging_known=True,
                verification_level="C",
            ))

        for cached_key in list(self._models):
            if cached_key not in seen_keys:
                del self._models[cached_key]
        return result

    def _exchange(self, dev, cmd: int, offset: int = 0, length: int = BUFFER_SIZE) -> Optional[bytes]:
        req = build_request(cmd, offset, length)
        if dev.write(req) != REPORT_BYTES:
            return None
        deadline = time.monotonic() + READ_TIMEOUT_MS / 1000
        for _ in range(MAX_READS):
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                break
            raw = dev.read(INPUT_PAYLOAD_BYTES, max(1, math.ceil(remaining * 1000)))
            if not raw:
                break
            frame = _valid_rdr_reply(raw, cmd, offset)
            if frame is not None:
                return frame
        return None

    def _query_device(self, path, pid: int, key: Tuple[str, object]) -> Optional[Tuple[str, int, bool]]:
        dev = None
        started = False
        try:
            dev = hid.device()
            dev.open_path(path)
            if self._exchange(dev, CMD_START_COMM) is None:
                self._diag.append("PMO RDR start-comm no valid reply")
                return None
            started = True

            model_name = self._models.get(key)
            if not isinstance(model_name, str):
                if pid == RECEIVER_PID:
                    info_frame = self._exchange(dev, CMD_GET_DEVICEINFO, offset=0, length=BUFFER_SIZE)
                    if info_frame is None:
                        self._diag.append("PMO RDR device-info no reply")
                        return None
                    identified = parse_device_info_model(info_frame)
                    if identified is None:
                        self._models[key] = False
                        self._diag.append("PMO 36B0:3002 keyboardType not in PMO table")
                        return None
                    model_name = identified
                    self._models[key] = model_name
                else:
                    model_name = PIDS[pid]
                    self._models[key] = model_name

            bat_frame = self._exchange(dev, CMD_GET_BATTERY_STATUS, offset=0, length=BATTERY_LEN)
            if bat_frame is None:
                self._diag.append("PMO RDR battery query no valid reply")
                return None
            parsed = parse_battery_reply(bat_frame)
            if parsed is None:
                self._diag.append("PMO RDR rejected battery reply")
                return None
            level, charging = parsed
            return model_name, level, charging
        except OSError:
            self._diag.append("PMO keyboard battery I/O failed")
            return None
        finally:
            if dev is not None:
                if started:
                    try:
                        dev.write(build_request(CMD_STOP_COMM))
                    except OSError:
                        self._diag.append("PMO RDR stop-comm write failed")
                try:
                    dev.close()
                except OSError:
                    self._diag.append("HID handle close failed")

    def diagnostics(self) -> List[str]:
        return list(self._diag)

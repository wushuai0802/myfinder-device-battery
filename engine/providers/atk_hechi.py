"""ATK HECHI mouse receiver battery queries from ATK HUB's hechi-mouse driver.

Protocol derived from official ATK HUB bundle
(.ai/evidence/atkhub/chunks/demoMode.store-DxbvbikM.js, solutionProvider HECHI,
controller Yo/Zd, usagePage 0xFFA0, usage 0x0002, Report ID 0x0B / 11, 63-byte
payload / 64 bytes on Windows including the numbered report-ID byte):
- 373B:1196: ATK A9 PRO MAX 8K receiver (#1192)
- 373B:1148: ATK HECHI 1K receiver

Sends one read-only getMouseInfo Output report (`0B 13` zero-padded to 64 bytes,
no write retries) and reads Report ID 0x0B Input replies (`raw[0] == 0x0B`,
`raw[1] == 0x13`). Requires `wireless_connected == 1` (`payload[19]` / `raw[20]`)
before reporting `batteryLevel` (`payload[17]` / `raw[18]`, 1..100%) and
`batteryCharge` (`payload[16]` / `raw[17]`, 0=discharging, 1=charging).
"""
from __future__ import annotations

import math
import re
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

VID = 0x373B
PIDS = {
    0x1196: "ATK A9 PRO MAX 8K",
    0x1148: "ATK HECHI 1K Mouse",
}
COLLECTION = (0xFFA0, 0x0002)
REPORT_ID = 0x0B
REPORT_BYTES = 64  # 1-byte numbered Report ID (0x0B) + 63-byte HECHI payload
MAX_REPORT_BYTES = 4096
CMD_GET_MOUSE_INFO = 0x13
BASE_OFFSET = 3
READ_TIMEOUT_MS = 1000
MAX_READS = 16
REQUEST = bytes((REPORT_ID, CMD_GET_MOUSE_INFO)) + bytes(REPORT_BYTES - 2)


def _valid_parent(physical: object, pid: int) -> bool:
    if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    return re.fullmatch(
        rf"pnp:usb\\vid_373b&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?\\[^\\\s]+",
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
    inp = info.get("input_report_length")
    out = info.get("output_report_length")
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    return (
        type(inp) is int
        and type(out) is int
        and REPORT_BYTES <= inp <= MAX_REPORT_BYTES
        and REPORT_BYTES <= out <= MAX_REPORT_BYTES
        and isinstance(in_sizes, dict)
        and isinstance(out_sizes, dict)
        and in_sizes.get(str(REPORT_ID)) == REPORT_BYTES
        and out_sizes.get(str(REPORT_ID)) == REPORT_BYTES
    )


def make_request() -> bytes:
    return REQUEST


def _valid_frame(raw: object) -> Optional[bytes]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != REPORT_BYTES:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    frame = bytes(raw)
    if frame[0] != REPORT_ID or frame == REQUEST:
        return None
    if frame[1] != CMD_GET_MOUSE_INFO:
        return None
    return frame


def parse_reply(raw: object) -> Optional[Tuple[int, bool]]:
    frame = _valid_frame(raw)
    if frame is None:
        return None
    payload = frame[1:]
    charge_raw = payload[BASE_OFFSET + 13]        # payload[16] / raw[17]
    level = payload[BASE_OFFSET + 14]             # payload[17] / raw[18]
    battery_full = payload[BASE_OFFSET + 15]      # payload[18] / raw[19]
    wireless_connected = payload[BASE_OFFSET + 16]  # payload[19] / raw[20]
    if wireless_connected != 1:
        return None
    if charge_raw not in (0, 1) or battery_full not in (0, 1):
        return None
    if not 1 <= level <= 100:
        return None
    return level, charge_raw == 1


class AtkHechiProvider(Provider):
    name = "atk_hechi"

    def __init__(self):
        self._diag: List[str] = []

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("ATK HECHI enumeration failed: nothing sent")
            return []

        groups = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            pid = info["product_id"]
            physical = info.get("physical_id")
            if not _valid_parent(physical, pid):
                self._diag.append("ATK HECHI USB parent unresolved: nothing sent")
                continue
            groups.setdefault((physical, pid), []).append(info)

        result = []
        for (physical, pid), candidates in groups.items():
            if (len(candidates) != 1
                    or not isinstance(candidates[0].get("path"), (bytes, str))
                    or not candidates[0].get("path")):
                self._diag.append("ATK HECHI FFA0:0002 collection missing or ambiguous: nothing sent")
                continue
            info = candidates[0]
            if not reports_proven(info):
                self._diag.append(
                    "ATK HECHI report 0B/64 unproven"
                    + report_proof_summary(info, "input", include_declared=True)
                    + report_proof_summary(info, "output", include_declared=True)
                    + ": nothing sent"
                )
                continue
            reading = self._read(info["path"], info["input_report_length"])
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
                kind="mouse",
                physical_id=physical,
                connection_known=True,
                charging_known=True,
                verification_level="C",
            ))
        return result

    def _read(self, path, read_length: int) -> Optional[Tuple[int, bool]]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            if dev.write(make_request()) != REPORT_BYTES:
                self._diag.append("ATK HECHI short/failed battery query write; no retry")
                return None
            deadline = time.monotonic() + READ_TIMEOUT_MS / 1000
            for _ in range(MAX_READS):
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                raw = dev.read(read_length, max(1, min(READ_TIMEOUT_MS, math.ceil(remaining * 1000))))
                if not raw:
                    break
                frame = _valid_frame(raw)
                if frame is None:
                    continue
                payload = frame[1:]
                if (payload[BASE_OFFSET + 16] == 0
                        and payload[BASE_OFFSET + 13] in (0, 1)
                        and payload[BASE_OFFSET + 15] in (0, 1)
                        and payload[BASE_OFFSET + 14] <= 100):
                    self._diag.append("ATK HECHI mouse offline or asleep")
                    return None
                parsed = parse_reply(frame)
                if parsed is not None:
                    return parsed
                self._diag.append("ATK HECHI rejected battery reply")
                continue
            self._diag.append("ATK HECHI no valid battery reply within bounds")
            return None
        except OSError:
            self._diag.append("ATK HECHI battery I/O failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except OSError:
                    self._diag.append("HID handle close failed")

    def diagnostics(self) -> List[str]:
        return list(self._diag)

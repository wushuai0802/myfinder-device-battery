"""ATK HFD 2.4G keyboard battery queries from ATK HUB's HFD keyboard driver.

Protocol derived from official ATK HUB bundle
(.ai/evidence/atkhub/chunks/demoMode.store-DxbvbikM.js &
keyboard-info.util-BIIiAZ5K.js, solutionProvider HFD, controller ps/P6,
usagePage 0xFF60, usage 0x0061, unnumbered Report ID 0, 32-byte payload /
33 bytes on Windows including the unnumbered report-ID slot):
- 373B:111F: ATK A87 PRO 2.4G (#1206, #1247)
- 373B:114E: ATK A98 2.4G

Never opens sibling collection FF59:0061. Sends one read-only battery query
(`00 02 96 24` zero-padded to 33 bytes, no write retries) and reads the 32-byte
unnumbered Input reply (`raw[0..2] == 02 96 24`, `raw[3] == batteryLevel`,
`raw[4] == batteryCharge`). Following official `ps.getPowerInfo()`:
- `batteryCharge == 0`: discharging, report `batteryLevel` (1..100%).
- `batteryCharge == 1`: charging, official hides percentage (`level_unavailable=True`).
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
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x373B
PIDS = {
    0x111F: "ATK A87 PRO",
    0x114E: "ATK A98",
}
COLLECTION = (0xFF60, 0x0061)
REPORT_ID = 0
REPORT_BYTES = 33        # 1-byte Windows unnumbered report ID slot + 32-byte payload
INPUT_PAYLOAD_BYTES = 32  # hidapi strips leading 0 on unnumbered input reports
CMD_GET_KEYBOARD_VALUE = 0x02
CUSTOM_ID = 0x96
BATTERY_SUBCMD = 0x24
READ_TIMEOUT_MS = 1500
MAX_READS = 32
TRANSIENT_MISS_GRACE = 2
REQUEST = bytes((REPORT_ID, CMD_GET_KEYBOARD_VALUE, CUSTOM_ID, BATTERY_SUBCMD)) + bytes(REPORT_BYTES - 4)


def _valid_parent(physical: object, pid: int) -> bool:
    if type(pid) is not int or not isinstance(physical, str) or not physical:
        return False
    if any(ord(ch) < 0x20 or ord(ch) == 0x7F for ch in physical):
        return False
    if physical.casefold().startswith("collection:"):
        return False
    return re.fullmatch(
        rf"pnp:usb\\vid_373b&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?\\[^\\\s]+",
        physical,
        re.I | re.ASCII,
    ) is not None


def matches_collection(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    return (
        type(vid) is int
        and vid == VID
        and type(pid) is int
        and pid in PIDS
        and (info.get("usage_page"), info.get("usage")) == COLLECTION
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


def make_request() -> bytes:
    return REQUEST


def _to_frame(raw: object) -> Optional[bytes]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != INPUT_PAYLOAD_BYTES:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    return bytes(raw)


def parse_reply(raw: object) -> Optional[Tuple[Optional[int], bool]]:
    frame = _to_frame(raw)
    if frame is None:
        return None
    if frame == REQUEST[1:]:
        return None
    if frame[0] != CMD_GET_KEYBOARD_VALUE or frame[1] != CUSTOM_ID or frame[2] != BATTERY_SUBCMD:
        return None
    level = frame[3]
    charge = frame[4]
    if charge == 0:
        if not 1 <= level <= 100:
            return None
        return level, False
    if charge == 1:
        return None, True
    return None


class AtkHfdKeyboardProvider(Provider):
    name = "atk_hfd_keyboard"

    def __init__(self):
        self._diag: List[str] = []
        self._last: Dict[str, DeviceStatus] = {}
        self._misses: Dict[str, int] = {}

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID)
        except (OSError, ValueError):
            self._diag.append("ATK HFD keyboard enumeration failed: nothing sent")
            return []
        if not inventory:
            inventory = []

        groups = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            pid = info["product_id"]
            physical = info.get("physical_id")
            if not _valid_parent(physical, pid):
                self._diag.append("ATK HFD USB parent unresolved: nothing sent")
                continue
            groups.setdefault((physical, pid), []).append(info)

        present_physicals = {physical for physical, _ in groups}
        for gone in [p for p in self._last if p not in present_physicals]:
            self._last.pop(gone, None)
            self._misses.pop(gone, None)

        result = []
        for (physical, pid), candidates in groups.items():
            if (len(candidates) != 1
                    or not isinstance(candidates[0].get("path"), (bytes, str))
                    or not candidates[0].get("path")):
                self._diag.append("ATK HFD FF60:0061 collection missing or ambiguous: nothing sent")
                continue
            info = candidates[0]
            if not reports_proven(info):
                self._diag.append(
                    "ATK HFD report 0/33 unproven"
                    + report_proof_summary(info, "input", include_declared=True)
                    + report_proof_summary(info, "output", include_declared=True)
                    + ": nothing sent"
                )
                continue
            reading = self._read(info["path"])
            if reading is None:
                misses = self._misses.get(physical, 0) + 1
                self._misses[physical] = misses
                if physical in self._last and misses <= TRANSIENT_MISS_GRACE:
                    self._diag.append(f"ATK HFD transient miss ({misses}/{TRANSIENT_MISS_GRACE}); keeping recent reading")
                    result.append(self._last[physical])
                elif misses > TRANSIENT_MISS_GRACE:
                    self._last.pop(physical, None)
                continue
            self._misses[physical] = 0
            level, charging = reading
            status = DeviceStatus(
                f"{self.name}:{physical}",
                PIDS[pid],
                level=level,
                charging=charging,
                online=True,
                source=self.name,
                kind="keyboard",
                physical_id=physical,
                connection_known=True,
                charging_known=True,
                level_unavailable=(level is None),
                wake_on_input=True,
                verification_level="C",
            )
            self._last[physical] = status
            result.append(status)
        return result

    def _read(self, path) -> Optional[Tuple[Optional[int], bool]]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            if dev.write(make_request()) != REPORT_BYTES:
                self._diag.append("ATK HFD short/failed battery query write; no retry")
                return None
            deadline = time.monotonic() + READ_TIMEOUT_MS / 1000
            for _ in range(MAX_READS):
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                raw = dev.read(INPUT_PAYLOAD_BYTES, max(1, min(READ_TIMEOUT_MS, math.ceil(remaining * 1000))))
                if not raw:
                    break
                parsed = parse_reply(raw)
                if parsed is not None:
                    return parsed
                frame = _to_frame(raw)
                if (frame is not None
                        and frame != REQUEST[1:]
                        and frame[0] == CMD_GET_KEYBOARD_VALUE
                        and frame[1] == CUSTOM_ID
                        and frame[2] == BATTERY_SUBCMD):
                    # Skip zero-level discharging placeholders or transient echoes;
                    # abort only on an explicitly malformed status byte.
                    if frame[4] not in (0, 1):
                        self._diag.append("ATK HFD rejected battery reply")
                        return None
            self._diag.append("ATK HFD no valid battery reply within bounds")
            return None
        except (OSError, ValueError):
            self._diag.append("ATK HFD battery I/O failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("HID handle close failed")

    def diagnostics(self) -> List[str]:
        return list(self._diag)

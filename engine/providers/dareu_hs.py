"""Dareu 2.4G dongles (260D:1131 mouse, 260D:0037 keyboard), HS/TG protocol (#1420).

Reverse-engineered from the official DAREU web driver (dr.dareu.com v1.3.26,
js/device/tgdevice.js, FwType 1 "HS" / FwType 0 "TG" dongles) and hardware-
verified by the community on 2026-12-03 (Grade C):

  mouse    260D:1131  MI_01 Col09 (0x000C:0x0001), Feature report ID 0x0A, 65 bytes
                      real hardware: 95% -> 90%
  keyboard 260D:0037  MI_03       (0x000C:0x0001), unnumbered Feature report 0x00, 65 bytes
                      real hardware: 85% -> 84%

Verified read-only exchanges:
  request  [rid] 10 03 07 80 00*59
  replies  [rid] 11 03 07 80 ...                    (status nibble 1 = forwarding)
           [rid] 12 04 07 80 00 00 00 <lvl> <max>   (status nibble 2 = done)
  parse    level = round(lvl * 100 / max), 0 <= lvl <= max <= 100, max > 0.

Only read-only GET_CMD (0x80) power queries are ever sent; no settings writes.
"""
from __future__ import annotations

import time
from typing import Optional, Tuple

from battery_hid import BatteryHidProvider, report_proof_summary

VID = 0x260D
REPORT_LEN = 65          # including the report-ID slot
TARGET_FIRST = 0x10      # first dongle sub-device: (index + 1) << 4
CLASS_POWER = 0x07
GET_BAT_STATUS = 0x80    # GET_CMD | PWR_CMD_BAT_STATUS(0)
STATUS_DONE = 0x02
MAX_ATTEMPTS = 20

# pid -> (interface_number, report_id, kind, display name)
DEVICES = {
    0x1131: (1, 0x0A, "mouse", "Dareu 2.4G Mouse"),
    0x0037: (3, 0x00, "keyboard", "Dareu 2.4G Keyboard"),
}
PIDS = {
    0x1131: "Dareu 2.4G Mouse",
    0x0037: "Dareu 2.4G Keyboard",
}


def make_request(report_id: int) -> bytes:
    if report_id not in (0x00, 0x0A):
        raise ValueError("undocumented Dareu HS/TG report ID forbidden")
    return bytes([report_id, TARGET_FIRST, 3, CLASS_POWER, GET_BAT_STATUS]) + bytes(REPORT_LEN - 5)


def parse_reply(raw: object, report_id: int) -> Optional[Tuple[int, bool, str]]:
    """Parse one 65-byte Dareu HS/TG feature reply; return None when incomplete or invalid."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != REPORT_LEN:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    buf = bytes(raw)
    if buf[0] != report_id:
        return None
    reply = buf[1:]
    if (reply[0] & 0x0F) != STATUS_DONE:
        return None
    if (reply[0] & 0xF0) != TARGET_FIRST or reply[2] != CLASS_POWER or reply[3] != GET_BAT_STATUS:
        return None
    level, maximum = reply[7], reply[8]
    if maximum == 0 or not 0 <= level <= maximum <= 100:
        return None
    return round(level * 100 / maximum), False, ""


class DareuHsProvider(BatteryHidProvider):
    name = "dareu_hs"
    vid, pids = VID, PIDS
    collection = (0x000C, 0x0001)
    kind = "mouse"
    charging_known = False
    verification_level = "C"
    read_timeout_ms = 1500

    def device_name(self, info):
        return DEVICES.get(info.get("product_id"), (0, 0, "mouse", "Dareu 2.4G Device"))[3]

    def _pick(self, infos):
        candidates = [
            info for info in infos
            if info.get("vendor_id") == VID
            and info.get("product_id") in DEVICES
            and info.get("interface_number") == DEVICES[info["product_id"]][0]
            and (info.get("usage_page"), info.get("usage")) == self.collection
        ]
        proven = []
        for info in candidates:
            report_id = DEVICES[info["product_id"]][1]
            sizes = info.get("feature_report_sizes")
            if (info.get("feature_report_length") == REPORT_LEN
                    and isinstance(sizes, dict)
                    and sizes.get(str(report_id)) == REPORT_LEN
                    and set(sizes.values()) == {REPORT_LEN}
                    and (report_id != 0 or set(sizes) == {"0"})):
                proven.append(info)
        if len(proven) != 1 or not proven[0].get("path"):
            suffix = report_proof_summary(candidates[0], "feature", include_declared=True) if len(candidates) == 1 else ""
            self._diag.append("feature 65B collection not proven: nothing sent" + suffix)
            return None
        self.kind = DEVICES[proven[0]["product_id"]][2]
        return proven[0]

    def _query(self, dev, info):
        report_id = DEVICES[info["product_id"]][1]
        request = make_request(report_id)
        deadline = time.monotonic() + self.read_timeout_ms / 1000
        for _ in range(MAX_ATTEMPTS):
            if time.monotonic() >= deadline:
                break
            try:
                sent = dev.send_feature_report(request)
                if type(sent) is int and sent <= 0:
                    self._diag.append("feature request refused; retrying")
                    time.sleep(0.05)
                    continue
                time.sleep(0.06)   # dongle forwards the GET to the paired device first
                raw = dev.get_feature_report(report_id, REPORT_LEN)
            except OSError:
                self._diag.append("transient feature I/O error")
                time.sleep(0.05)
                continue
            if not raw or len(raw) != REPORT_LEN or raw[0] != report_id:
                self._diag.append("rejected feature reply shape")
                continue
            reply = bytes(raw[1:])
            if (reply[0] & 0x0F) != STATUS_DONE:
                time.sleep(0.04)
                continue           # dongle still fetching; resend the GET
            parsed = parse_reply(raw, report_id)
            if parsed is None:
                self._diag.append("rejected battery reply")
                return None
            return parsed
        self._diag.append("no complete battery reply; connection unknown")
        return None

    def poll(self):
        try:
            return super().poll()
        finally:
            self.kind = "mouse"

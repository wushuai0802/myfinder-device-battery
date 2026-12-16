"""Valkyrie VK mouse battery (374A, USB cable and 2.4G receiver), read-only.

Protocol facts come from static analysis of the official ValkyrieVK 1.0.4.5
installer (config.xml PID table and DeviceDriver.exe GetMouseData) and were then
confirmed on a real device: VK M2 Pro (374A:A308, 2.4G, firmware v111) answers
Feature 03 with a 16 byte frame, not the 64 byte one the static analysis
assumed. The frame is a 5 byte header plus an 11 byte payload::

    03 50 00 0b 02 01 e4 21 07 02 30 75 04 a5 5a 00
    |  |  |  |  |  |  `- byte 6: bit7 charging, low 7 bits percent (0x64 == 100)
    |  |  |  |  |  `--- block index inside the payload
    |  |  |  |  `------ data block 02 == battery (block 01 carries DPI/other state)
    |  |  |  `--------- payload byte count (11 == 16 - 5)
    |  |  `------------ ACK 00 (non-zero means the request failed, e.g. sleeping)
    |  `--------------- command echo 50 (GetMouseData)
    `------------------ report ID 03

The same Feature 03 collection also returns a 5 byte status frame while the
device is cold (`03 00 02 00 0f`) and while the vendor app is driving it; that
is not telemetry and is ignored. Per proven physical parent exactly one Feature
report 03 / 64 bytes on FF00:0001 or FF06:0001 is read: one SET_FEATURE, a
100 ms wait and one GET_FEATURE, never retried. No configuration, pairing, reset
or firmware command exists in this reader.
"""
import re
import time

from battery_hid import BatteryHidProvider, report_proof_summary

VID = 0x374A
PIDS = {
    0xA301: "Valkyrie M1 PRO", 0xA302: "Valkyrie M1 PRO",
    0xA304: "Valkyrie M2", 0xA305: "Valkyrie M2",
    0xA307: "Valkyrie M2 Pro", 0xA308: "Valkyrie M2 Pro",
    0xA312: "Valkyrie M3", 0xA313: "Valkyrie M3",
    0xA315: "Valkyrie M3 PRO", 0xA316: "Valkyrie M3 PRO",
    0xA324: "Valkyrie M5 PRO", 0xA325: "Valkyrie M5 PRO", 0xA327: "Valkyrie M5 PRO",
}
COLLECTIONS = {(0xFF00, 0x0001), (0xFF06, 0x0001)}
REPORT_ID = 0x03
REPORT_BYTES = 64        # proven Feature 03 length, also the SET_FEATURE request size
HEADER_BYTES = 5
REPLY_BYTES = 16         # hardware observation: 5 byte header + 11 byte payload
REPLY_LENGTHS = (REPLY_BYTES, REPORT_BYTES)
COMMAND_ECHO = 0x50      # GetMouseData
BATTERY_BLOCK = 0x02
_PARENT = re.compile(r"pnp:usb\\vid_374a&pid_([0-9a-f]{4})(?:&rev_[0-9a-f]{4})?\\[^\\\x00\s]+", re.I)


def make_request():
    # buf[1] = (0x50 + 0x00 + 0x02 + 0x4F + 0x81) & 0xFF over buf[2..63].
    return [0x03, 0x22, 0x50, 0x00, 0x02, 0x4F, 0x81] + [0] * 57


def parse_reply(reply):
    if not isinstance(reply, (bytes, bytearray, list, tuple)):
        return None
    frame = list(reply)
    if (len(frame) not in REPLY_LENGTHS
            or any(type(value) is not int or not 0 <= value <= 255 for value in frame)):
        return None
    # Report ID, command echo, ACK (EC_SUCCESS == 0), battery block 02 and a payload
    # byte count consistent with the reported length; a request echo is not telemetry.
    if (frame[0] != REPORT_ID or frame[1] != COMMAND_ECHO or frame[2] != 0
            or frame[3] != len(frame) - HEADER_BYTES or frame[4] != BATTERY_BLOCK
            or frame == make_request()):
        return None
    level, charging = frame[6] & 0x7F, bool(frame[6] & 0x80)
    if level > 100 or (level == 0 and not charging):
        return None  # 0% while discharging is the offline/sleep placeholder
    return level, charging, ""


def matches_collection(info):
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    usage_page = info.get("usage_page")
    usage = info.get("usage")
    return (type(vid) is int and vid == VID
            and type(pid) is int and pid in PIDS
            and type(usage_page) is int and type(usage) is int
            and (usage_page, usage) in COLLECTIONS)


def _usb_parent(info):
    if not isinstance(info, dict):
        return False
    pid = info.get("product_id")
    physical = info.get("physical_id")
    match = _PARENT.fullmatch(physical) if isinstance(physical, str) else None
    return type(pid) is int and match is not None and int(match[1], 16) == pid


def _status_frame(reply):
    """True for a short status answer (idle register or refused command), not a battery block.

    Live captures: `03 50 02 00 0f` (command refused, device cold) and
    `03 00 02 00 0f` (idle register after a completed exchange).
    """
    if not isinstance(reply, (bytes, bytearray, list, tuple)):
        return False
    frame = list(reply)
    return (len(frame) <= HEADER_BYTES and len(frame) >= 3
            and frame[0] == REPORT_ID and frame[2] != 0)


class ValkyrieProvider(BatteryHidProvider):
    name = "valkyrie"
    vid, pids = VID, PIDS
    kind = "mouse"
    charging_known = True
    unconfirmed = True
    verification_level = "C"

    def poll(self):
        result = super().poll()
        if not result and not self._diag:
            self._diag.append("no eligible Valkyrie collection or HID backend; not opened; nothing sent")
        return result

    def _pick(self, infos):
        candidates = []
        for info in infos:
            if not matches_collection(info):
                continue
            maximum = info.get("feature_report_length")
            sizes = info.get("feature_report_sizes")
            if (type(maximum) is int and REPORT_BYTES <= maximum <= 4096
                    and isinstance(sizes, dict) and sizes
                    and all(isinstance(k, str) and type(n) is int and 2 <= n <= maximum
                            for k, n in sizes.items())
                    and max(sizes.values()) == maximum
                    and sizes.get(str(REPORT_ID)) == REPORT_BYTES):
                candidates.append(info)
            else:
                self._diag.append(f"{info['usage_page']:04X}:0001 Feature 03 length unproven"
                                  + report_proof_summary(info, "feature") + "; not opened; nothing sent")
        if len(candidates) != 1:
            self._diag.append("missing or ambiguous proven Feature 03 collection; not opened; nothing sent")
            return None
        info = candidates[0]
        path = info.get("path")
        if (not isinstance(path, (bytes, str)) or not path
                or (b"\0" if isinstance(path, bytes) else "\0") in path
                or not _usb_parent(info)):
            self._diag.append("collection path/USB physical parent unresolved; not opened; nothing sent")
            return None
        self._diag.append("selected unique Feature 03/64 collection"
                          + report_proof_summary(info, "feature"))
        return info

    def _query(self, dev, info):
        request = make_request()
        written = dev.send_feature_report(request)
        if type(written) is not int or written <= 0 or written < len(request):
            self._diag.append("short/failed battery read request; no retry")
            return None
        time.sleep(0.100)  # vendor driver's receive delay, without a retry policy
        reply = dev.get_feature_report(REPORT_ID, REPORT_BYTES)
        reading = parse_reply(reply)
        if reading is None:
            if _status_frame(reply):
                self._diag.append("device answered a status frame instead of the battery block;"
                                  " no valid battery reply; no new reading; connection unknown")
            else:
                self._diag.append("no valid battery reply; no new reading; connection unknown")
        return reading

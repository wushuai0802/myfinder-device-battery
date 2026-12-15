"""iKF LinkCodec headset battery queries from official iKF Hub (hub.ikeepfun.com).

Protocol derived from official iKF Hub web bundle (index-Db3a7n1d.js,
DEVICE_CONSTANTS VENDOR_ID 0x38B1, USAGE_PAGE 0xFF00, USAGE 0x0001,
REPORT_ID {OUT: 2, INPUT: 3}, HID_PACKET_SIZE 64):
- 38B1:3419: iKF-V11 Pro 2.0 / Pro+ 2.4G receiver (#1253, #1219, #1086)
- 38B1:3412: iKF LinkCodec default receiver

Never opens sibling FF02:0002 collections. Requires resolved USB parent, unique
FF00:0001, and runtime descriptor proof of Output Report 0x02 (64B) and Input
Report 0x03 (64B). Sends one read-only LinkCodec get_battery frame (`[0xFA, 0x0C]`
wrapped in application frame `FF 00 02 FA 0C AA` and transport packet `55 80 00 06 00 ...`
on Report ID 0x02, no write retries) and parses attribute 12 (`{left, right, case, charging}`).
Charging bit semantics on over-ear headsets await hardware validation (`charging_known=False`).
"""
from __future__ import annotations

import math
import re
import time
from typing import List, Optional

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import report_proof_summary
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x38B1
PIDS = {
    0x3419: "iKF-V11 Pro 2.0",
    0x3412: "iKF Headset",
}
COLLECTION = (0xFF00, 0x0001)
REPORT_ID_OUT = 0x02
REPORT_ID_IN = 0x03
REPORT_BYTES = 64
MAX_REPORT_BYTES = 4096
IKF_PROTOCOL_ID = 0x55
FLAG_LAST_PACKET = 0x80
APP_HEADER = 0xFF
APP_FOOTER = 0xAA
CMD_READ_PROP = 0xFA
PROP_BATTERY = 0x0C
READ_TIMEOUT_MS = 1000
MAX_READS = 16

# buildAppProtocol([0xFA, 0x0C], seq=0) -> FF 00 02 FA 0C AA (6 bytes)
# packCommand -> 55 80 00 06 00 FF 00 02 FA 0C AA, zero-padded to 63 bytes + OUT Report ID 0x02
_APP_QUERY = bytes((APP_HEADER, 0x00, 0x02, CMD_READ_PROP, PROP_BATTERY, APP_FOOTER))
REQUEST = bytes((
    REPORT_ID_OUT,
    IKF_PROTOCOL_ID,
    FLAG_LAST_PACKET,
    0x00,
    len(_APP_QUERY) & 0xFF,
    (len(_APP_QUERY) >> 8) & 0xFF,
)) + _APP_QUERY + bytes(REPORT_BYTES - 6 - len(_APP_QUERY))


def _valid_parent(physical: object, pid: int) -> bool:
    if type(pid) is not int or not isinstance(physical, str) or not physical:
        return False
    if any(ord(ch) < 0x20 or ord(ch) == 0x7F for ch in physical):
        return False
    if physical.casefold().startswith("collection:"):
        return False
    return re.fullmatch(
        rf"pnp:usb\\vid_38b1&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?(?:&mi_[0-9a-f]{{2}})?\\[^\\\s]+",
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
    if not (
        type(inp) is int
        and type(out) is int
        and REPORT_BYTES <= inp <= MAX_REPORT_BYTES
        and REPORT_BYTES <= out <= MAX_REPORT_BYTES
        and isinstance(in_sizes, dict)
        and isinstance(out_sizes, dict)
    ):
        return False
    in_id = in_sizes.get(str(REPORT_ID_IN))
    out_id = out_sizes.get(str(REPORT_ID_OUT))
    return type(in_id) is int and in_id == REPORT_BYTES and type(out_id) is int and out_id == REPORT_BYTES


def make_request() -> bytes:
    return REQUEST


def _normalize_transport(raw: object) -> Optional[bytes]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)):
        return None
    if not 8 <= len(raw) <= MAX_REPORT_BYTES:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    frame = bytes(raw)
    if frame == REQUEST:
        return None
    if frame[0] == REPORT_ID_IN and len(frame) >= REPORT_BYTES and frame[1] == IKF_PROTOCOL_ID:
        return frame[1:REPORT_BYTES]
    if frame[0] == IKF_PROTOCOL_ID and len(frame) >= REPORT_BYTES - 1:
        return frame[:REPORT_BYTES - 1]
    return None


def parse_reply(raw: object) -> Optional[int]:
    packet = _normalize_transport(raw)
    if packet is None or len(packet) < 5 or packet[0] != IKF_PROTOCOL_ID:
        return None
    # Reject echoed query transport payload regardless of Report ID byte.
    if packet == REQUEST[1:]:
        return None
    flags = packet[1]
    seq = flags & 0x7F
    is_last = bool(flags & FLAG_LAST_PACKET)
    if seq != 0 or not is_last:
        return None
    total_len = packet[3] | (packet[4] << 8)
    payload = packet[5:]
    if not 5 <= total_len <= len(payload):
        return None
    app_buf = payload[:total_len]
    pos = 0
    while pos < len(app_buf):
        if app_buf[pos] != APP_HEADER:
            pos += 1
            continue
        if pos + 5 > len(app_buf):
            break
        data_len = app_buf[pos + 2]
        end = pos + 3 + data_len + 1
        if end > len(app_buf):
            break
        if app_buf[end - 1] != APP_FOOTER:
            pos += 1
            continue
        body = app_buf[pos + 3:pos + 3 + data_len]
        pos = end
        if not body:
            continue
        cmd_id = body[0]
        cmd_payload = body[1:]
        if cmd_id == CMD_READ_PROP:
            if len(cmd_payload) < 4 or cmd_payload[0] != PROP_BATTERY:
                continue
            vals = cmd_payload[1:]
        elif cmd_id == PROP_BATTERY:
            if len(cmd_payload) < 3:
                continue
            vals = cmd_payload
        else:
            continue
        left, right = vals[0], vals[1]
        if 1 <= left <= 100:
            return left
        if left == 0 and 1 <= right <= 100:
            return right
    return None


class IkfHeadsetProvider(Provider):
    name = "ikf_headset"

    def __init__(self):
        self._diag: List[str] = []

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID)
        except (OSError, ValueError):
            self._diag.append("iKF headset enumeration failed: nothing sent")
            return []
        if not inventory:
            return []

        groups = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            pid = info["product_id"]
            physical = info.get("physical_id")
            if not _valid_parent(physical, pid):
                self._diag.append("iKF USB parent unresolved: nothing sent")
                continue
            groups.setdefault((physical, pid), []).append(info)

        result = []
        for (physical, pid), candidates in groups.items():
            if (len(candidates) != 1
                    or not isinstance(candidates[0].get("path"), (bytes, str))
                    or not candidates[0].get("path")):
                self._diag.append("iKF FF00:0001 collection missing or ambiguous: nothing sent")
                continue
            info = candidates[0]
            if not reports_proven(info):
                self._diag.append(
                    "iKF LinkCodec report 02/03 (64B) unproven"
                    + report_proof_summary(info, "input", include_declared=True)
                    + report_proof_summary(info, "output", include_declared=True)
                    + ": nothing sent"
                )
                continue
            level = self._read(info["path"], info["input_report_length"])
            if level is None:
                continue
            raw_product = info.get("product_string")
            product_name = (
                re.sub(r"[\x00-\x1f\x7f]+", " ", raw_product).strip()[:64]
                if isinstance(raw_product, str)
                else ""
            )
            name = product_name if product_name else PIDS[pid]
            result.append(DeviceStatus(
                f"{self.name}:{physical}",
                name,
                level=level,
                charging=False,
                online=True,
                source=self.name,
                kind="headset",
                physical_id=physical,
                connection_known=True,
                charging_known=False,
                verification_level="C",
            ))
        return result

    def _read(self, path, read_length: int) -> Optional[int]:
        if type(read_length) is not int or not REPORT_BYTES <= read_length <= MAX_REPORT_BYTES:
            self._diag.append("iKF invalid input report length: nothing sent")
            return None
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            req = make_request()
            written = dev.write(req)
            if type(written) is not int or written <= 0 or written < len(req):
                self._diag.append("iKF short/failed battery query write; no retry")
                return None
            deadline = time.monotonic() + READ_TIMEOUT_MS / 1000
            for _ in range(MAX_READS):
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                raw = dev.read(read_length, max(1, min(READ_TIMEOUT_MS, math.ceil(remaining * 1000))))
                if not raw:
                    break
                level = parse_reply(raw)
                if level is not None:
                    return level
            self._diag.append("iKF no valid battery reply within bounds")
            return None
        except (OSError, ValueError):
            self._diag.append("iKF battery I/O failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("HID handle close failed")

    def diagnostics(self) -> List[str]:
        return list(self._diag)

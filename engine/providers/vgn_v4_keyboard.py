"""VGN V98Pro V4 / TIMI keyboard battery queries via official vendor-bytech SDK protocol.

Protocol derived from live VGN HUB (`hub.vgnlab.com/assets/vendor-bytech-Chc84dq5.js`,
`class xs` -> `nA.getBatteryStatus()` / `un` protocol, corroborated by `#530` real
`391D:2A03` USBPcap configuration descriptor `pkt#22` showing MI_03 FF60:0061
EP 0x84 IN 64B + EP 0x04 OUT 64B):
- 2.4G receivers: 391D:2A03 (#530 V98Pro V4 8K), 391D:2A04 (#702), 391D:2A0A (TIMI)
- Wired USB: 391D:200B, 391D:200C, 391D:201C (TIMI)

Transport and framing:
- Requires resolved `pnp:usb` parent, unique `FF60:0061` collection, and runtime
  descriptor proof of 64-byte Output and Input reports sharing one non-zero numbered
  Report ID `rid` (1..255, matching `Ot(device)` in vendor-bytech SDK: 1B reportId +
  63B `totalPacketSize` = 64B).
- Sends one single 64-byte read-only `getBatteryStatus` Output report
  `[rid, 0x87, 0x00, 0x00, 0x01, 0x00, 0x00, <56 zeros>, crc]` where
  `crc = (255 - ((rid + sum(body[:62])) % 256)) & 0xFF`, with no write retries.
- Reads bounded 64-byte Input reports, skipping unsolicited bubble events
  (`0xFE`, `0x98`, `0x94`) and echoes, validates `cmd=0x87 / param=0 / total=1 / cur=0`
  and `2 <= data_len <= 56`, extracts `level = body[6]` (1..100%) and charging flag
  `bool((body[7] & 0xF0) >> 4)` (kept `charging_known = False` pending `#530`
  real-hardware verification).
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
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x391D
PIDS = {
    0x2A03: "VGN V98Pro V4",
    0x2A04: "VGN V98Pro V4",
    0x2A0A: "VGN V98Pro V4 TIMI",
    0x200B: "VGN V98Pro V4",
    0x200C: "VGN V98Pro V4",
    0x201C: "VGN V98Pro V4 TIMI",
}
COLLECTION = (0xFF60, 0x0061)
REPORT_BYTES = 64
BODY_BYTES = 63
CHECKSUM_INDEX = 62
VALID_DATA_MAX = 56
CMD_BATTERY = 0x87
BUBBLE_CMDS = frozenset((0xFE, 0x98, 0x94))
READ_TIMEOUT_MS = 1000
MAX_READS = 16
MAX_DRAIN_READS = 64


def _valid_parent(physical: object, pid: int) -> bool:
    if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    return re.fullmatch(
        rf"pnp:usb\\vid_391d&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?(?:&mi_[0-9a-f]{{2}})?\\[^\\\s]+",
        physical,
        re.I | re.ASCII,
    ) is not None


def matches_collection(info: dict) -> bool:
    return (
        info.get("vendor_id") == VID
        and info.get("product_id") in PIDS
        and (info.get("usage_page"), info.get("usage")) == COLLECTION
    )


def proven_report_id(info: dict) -> Optional[int]:
    """Extract the unique non-zero numbered Report ID proven at 64B in both directions."""
    if info.get("input_report_length") != REPORT_BYTES or info.get("output_report_length") != REPORT_BYTES:
        return None
    out_sizes = info.get("output_report_sizes")
    in_sizes = info.get("input_report_sizes")
    if not isinstance(out_sizes, dict) or not isinstance(in_sizes, dict) or len(out_sizes) != 1:
        return None
    key, out_len = next(iter(out_sizes.items()))
    if (type(out_len) is not int or out_len != REPORT_BYTES
            or not isinstance(key, str) or not 1 <= len(key) <= 3
            or not key.isascii() or not key.isdecimal()):
        return None
    rid = int(key)
    if not 1 <= rid <= 255 or key != str(rid):
        return None
    if in_sizes.get(key) != REPORT_BYTES:
        return None
    return rid


def reports_proven(info: dict) -> bool:
    return proven_report_id(info) is not None


def calculate_crc(report_id: int, body: bytes) -> int:
    if len(body) != BODY_BYTES:
        raise ValueError("invalid vendor-bytech frame body length")
    total = report_id + sum(body[:CHECKSUM_INDEX])
    return (255 - (total % 256)) & 0xFF


def make_request(report_id: int) -> bytes:
    if type(report_id) is not int or not 1 <= report_id <= 255:
        raise ValueError("invalid vendor-bytech report ID")
    body = bytearray(BODY_BYTES)
    body[0] = CMD_BATTERY
    body[1] = 0x00
    body[2] = 0x00
    body[3] = 0x01
    body[4] = 0x00
    body[5] = 0x00
    body[CHECKSUM_INDEX] = calculate_crc(report_id, bytes(body))
    return bytes((report_id,)) + bytes(body)


def parse_reply(raw: object, report_id: int) -> Optional[Tuple[int, bool]]:
    """Parse one 64-byte vendor-bytech getBatteryStatus Input reply."""
    if type(report_id) is not int or not 1 <= report_id <= 255:
        return None
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != REPORT_BYTES:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    frame = bytes(raw)
    if frame[0] != report_id:
        return None
    if frame == make_request(report_id):
        return None
    body = frame[1:]
    if body[0] in BUBBLE_CMDS:
        return None
    if body[0] != CMD_BATTERY or body[1] != 0x00 or body[3] != 0x01 or body[4] != 0x00:
        return None
    data_len = body[5]
    if not 2 <= data_len <= VALID_DATA_MAX:
        return None
    level = body[6]
    if not 1 <= level <= 100:
        return None
    flags = body[7]
    charging = bool((flags & 0xF0) >> 4)
    return level, charging


class VgnV4KeyboardProvider(Provider):
    name = "vgn_v4_keyboard"

    def __init__(self):
        self._diag: List[str] = []

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("VGN V4 keyboard enumeration failed: nothing sent")
            return []

        groups = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            pid = info["product_id"]
            physical = info.get("physical_id")
            if not _valid_parent(physical, pid):
                self._diag.append("VGN V4 USB parent unresolved: nothing sent")
                continue
            groups.setdefault((physical, pid), []).append(info)

        result = []
        for (physical, pid), candidates in sorted(groups.items()):
            if (len(candidates) != 1
                    or not isinstance(candidates[0].get("path"), (bytes, str))
                    or not candidates[0].get("path")):
                self._diag.append("VGN V4 FF60:0061 collection missing or ambiguous: nothing sent")
                continue
            info = candidates[0]
            rid = proven_report_id(info)
            if rid is None:
                self._diag.append(
                    "VGN V4 64-byte Output/Input report ID unproven"
                    + report_proof_summary(info, "input", include_declared=True)
                    + report_proof_summary(info, "output", include_declared=True)
                    + ": nothing sent"
                )
                continue
            reading = self._read(info["path"], rid)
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
                kind="keyboard",
                physical_id=physical,
                connection_known=True,
                charging_known=False,
                verification_level="C",
            ))
        return result

    def _read(self, path, report_id: int) -> Optional[Tuple[int, bool]]:
        dev = None
        try:
            dev = hid.device()
            dev.open_path(path)
            for _ in range(MAX_DRAIN_READS):
                if not dev.read(REPORT_BYTES, 0):
                    break
            req = make_request(report_id)
            if dev.write(req) != REPORT_BYTES:
                self._diag.append("VGN V4 short/failed battery query write; no retry")
                return None
            deadline = time.monotonic() + READ_TIMEOUT_MS / 1000.0
            for _ in range(MAX_READS):
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                raw = dev.read(REPORT_BYTES, max(1, math.ceil(remaining * 1000)))
                if not raw:
                    break
                parsed = parse_reply(raw, report_id)
                if parsed is not None:
                    return parsed
            self._diag.append("VGN V4 no valid battery reply within deadline")
            return None
        except (OSError, ValueError):
            self._diag.append("VGN V4 battery I/O failed; connection unknown")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except OSError:
                    self._diag.append("HID handle close failed")

    def diagnostics(self) -> List[str]:
        return list(self._diag)

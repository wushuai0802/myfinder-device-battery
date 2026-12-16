"""Grade-C ATK Holtek wireless mouse receiver reader (373B:10F0/10F1/1178).

Protocol evidence (clean-room restatement, no third-party code copied):
- Official ATK web driver (v3-hub.atkgear.com HOLTEK controller) documented in
  battery-hub@aa5a0840 (MIT, `atk-holtek.js`, issue #168 `373B:1178`).
- Communication collection: unique `FF10:0001` under exact `373B` USB parent.
- Read-only `GET_CONFIG` (0x82) via 9-byte unnumbered Feature report 0:
  `[0x00, 0x82, 0, 0, 0, 0, 0, 0, 0]`, then read Input report on `FF10:0001`:
  - `raw[0] == 0x82` (reject echo with all-zero tail)
  - `len(raw) >= 10 and raw[9] == 0` -> mouse offline/asleep (stop, no reading)
  - `level = raw[8] & 0x7F` (`1..100`, `0` -> offline/asleep)
  - `charging = bool(raw[8] & 0x80)`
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

from battery_hid import clamp_timeout_ms, report_proof_summary
from hid_guard import open_device
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x373B
PIDS: Dict[int, str] = {
    0x100F: "MADLIONS MAD G 1K Receiver",
    0x10D8: "ATK X1",
    0x10F0: "ATK Holtek 1K Receiver",
    0x10F1: "ATK Holtek 8K Receiver",
    0x1178: "ATK 8K Nano Receiver",
}
COLLECTION = (0xFF10, 0x0001)
CMD_GET_CONFIG = 0x82
FEATURE_BYTES = 9
MIN_INPUT_BYTES = 10   # Windows Report ID 0 slot + >= 9 payload bytes
READ_TIMEOUT_MS = 1200
MAX_READS = 2048
DRAIN_LIMIT = 16

_PARENT = re.compile(
    r"pnp:usb\\vid_373b&pid_(?:100f|10d8|10f0|10f1|1178)(?:&rev_[0-9a-f]{4})?\\[^\\\x00\s]+",
    re.I,
)


def make_request(feature_length: int = FEATURE_BYTES) -> List[int]:
    if type(feature_length) is not int or feature_length != FEATURE_BYTES:
        raise ValueError("invalid ATK Holtek feature report length")
    return [0x00, CMD_GET_CONFIG] + [0x00] * (feature_length - 2)


def parse_reply(raw, expected_input_length: int) -> Optional[Tuple[str, int, bool]]:
    """Return ('reading', level, charging), ('offline', 0, False), or None to keep reading."""
    if (not isinstance(raw, (bytes, bytearray, list, tuple))
            or type(expected_input_length) is not int
            or expected_input_length < MIN_INPUT_BYTES):
        return None
    if len(raw) != expected_input_length - 1:
        return None
    if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
        return None
    if raw[0] != CMD_GET_CONFIG or not any(raw[1:]):
        return None
    if len(raw) >= 10 and raw[9] == 0:
        return "offline", 0, False
    batt = raw[8]
    level = batt & 0x7F
    if not 1 <= level <= 100:
        return "offline", 0, False
    return "reading", level, bool(batt & 0x80)


def _valid_parent(physical) -> bool:
    return (isinstance(physical, str)
            and not physical.casefold().startswith("collection:")
            and _PARENT.fullmatch(physical) is not None)


class AtkHoltekProvider(Provider):
    name = "atk_holtek"
    vid = VID
    pids = PIDS
    kind = "mouse"

    def __init__(self):
        self._diag: List[str] = []

    def diagnostics(self) -> List[str]:
        return list(self._diag)

    def _pick(self, infos: List[dict]) -> Optional[dict]:
        candidates = [
            d for d in infos
            if isinstance(d, dict)
            and type(d.get("vendor_id")) is int and d["vendor_id"] == self.vid
            and type(d.get("product_id")) is int and d["product_id"] in self.pids
            and type(d.get("usage_page")) is int and type(d.get("usage")) is int
            and (d["usage_page"], d["usage"]) == COLLECTION
        ]
        if len(candidates) != 1:
            self._diag.append("ATK Holtek FF10:0001 missing or ambiguous: nothing sent")
            return None
        info = candidates[0]
        path = info.get("path")
        if (not isinstance(path, (bytes, str)) or not path
                or (b"\0" if isinstance(path, bytes) else "\0") in path):
            self._diag.append("ATK Holtek HID path missing: nothing sent")
            return None
        if not _valid_parent(info.get("physical_id")):
            self._diag.append("ATK Holtek physical parent unresolved: nothing sent")
            return None
        feat_max = info.get("feature_report_length")
        feat_sizes = info.get("feature_report_sizes")
        if (type(feat_max) is not int or feat_max != FEATURE_BYTES
                or not isinstance(feat_sizes, dict) or len(feat_sizes) != 1
                or type(feat_sizes.get("0")) is not int or feat_sizes["0"] != FEATURE_BYTES):
            self._diag.append("ATK Holtek feature 00/9 unproven"
                              + report_proof_summary(info, "feature", include_declared=True) + ": nothing sent")
            return None
        in_max = info.get("input_report_length")
        in_sizes = info.get("input_report_sizes")
        if (type(in_max) is not int or not MIN_INPUT_BYTES <= in_max <= 4096
                or not isinstance(in_sizes, dict) or len(in_sizes) != 1
                or type(in_sizes.get("0")) is not int or in_sizes["0"] != in_max):
            self._diag.append("ATK Holtek input 00 unproven"
                              + report_proof_summary(info, "input", include_declared=True) + ": nothing sent")
            return None
        return info

    def _query(self, info: dict) -> Optional[Tuple[int, bool]]:
        dev = None
        in_len = info["input_report_length"]
        read_len = in_len - 1
        try:
            dev = open_device(self.name, allowed_paths=(info["path"],))
            dev.open_path(info["path"])
            dev.set_nonblocking(1)
            try:
                for _ in range(DRAIN_LIMIT):
                    if not dev.read(read_len):
                        break
            finally:
                dev.set_nonblocking(0)
            req = make_request(info["feature_report_length"])
            written = dev.send_feature_report(req)
            if type(written) is not int or written <= 0 or written < len(req):
                self._diag.append("ATK Holtek feature query short/failed; no retry")
                return None
            start = time.monotonic()
            if not math.isfinite(start):
                self._diag.append("ATK Holtek no valid battery reply within timeout")
                return None
            deadline = start + READ_TIMEOUT_MS / 1000.0
            for _ in range(MAX_READS):
                now = time.monotonic()
                if not math.isfinite(now):
                    break
                rem = deadline - now
                if rem <= 0:
                    break
                raw = dev.read(read_len, clamp_timeout_ms(rem, READ_TIMEOUT_MS))
                if not raw:
                    break
                parsed = parse_reply(raw, in_len)
                if parsed is None:
                    continue
                kind, level, charging = parsed
                if kind == "offline":
                    self._diag.append("ATK Holtek mouse offline/asleep")
                    return None
                return level, charging
            self._diag.append("ATK Holtek no valid battery reply within timeout")
            return None
        except (OSError, ValueError):
            self._diag.append("ATK Holtek I/O failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("ATK Holtek HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(self.vid)
        except (OSError, ValueError):
            self._diag.append("ATK Holtek enumeration failed: nothing sent")
            return []
        groups: Dict[str, List[dict]] = {}
        group_physical: Dict[str, str] = {}
        for info in inventory:
            if (not isinstance(info, dict)
                    or type(info.get("vendor_id")) is not int or info["vendor_id"] != self.vid
                    or type(info.get("product_id")) is not int or info["product_id"] not in self.pids):
                continue
            physical = info.get("physical_id", "")
            if not _valid_parent(physical):
                self._diag.append("ATK Holtek physical parent unresolved: nothing sent")
                continue
            key = physical.casefold()
            group_physical.setdefault(key, physical)
            groups.setdefault(key, []).append(info)
        out: List[DeviceStatus] = []
        for key, infos in groups.items():
            physical = group_physical[key]
            info = self._pick(infos)
            if info is None:
                continue
            reading = self._query(info)
            if reading is None:
                continue
            level, charging = reading
            raw_product = info.get("product_string")
            product = raw_product.strip() if isinstance(raw_product, str) else ""
            name = product or self.pids[info["product_id"]]
            out.append(DeviceStatus(
                f"{self.name}:{physical}", name, level, charging, True, self.name,
                kind=self.kind, physical_id=physical,
                connection_known=True, charging_known=True,
                verification_level="C",
            ))
        return out

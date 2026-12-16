"""Grade-C VAXEE wireless mouse receiver reader (3057:1001/1002/2001/2002).

Protocol evidence (clean-room restatement, no third-party code copied):
- ryanlewis/mousebatt, stuffz/mouse-battery-monitor, HaloBattery vaxee.py (E1 Wireless),
  and battery-hub@aa5a0840 (MIT); MyFinder user diagnostic #1543 (`3057:2001` VAXEE 4K
  exposing unique `FF05:0001`).
- Feature Report 0x0E (64 bytes):
  - Battery query: `[0x0E, 0xA5, 0x0B, 0x01, 0x01, 0..0]` -> GetFeature(0x0E, 64)
    returns `raw[0]==0x0E, raw[1]==0xA5, raw[2]==0x0B`, `raw[5]` in `1..20` -> `raw[5] * 5%`.
  - Charging query (only after valid battery reading):
    `[0x0E, 0xA5, 0x10, 0x01, 0x01, 0..0]` -> `raw[5] != 0` charging.
"""
from __future__ import annotations

import re
import time
from typing import Dict, List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import report_proof_summary
from hid_guard import open_device
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x3057
PIDS: Dict[int, str] = {
    0x1001: "VAXEE Wireless Receiver",
    0x1002: "VAXEE Wireless Receiver",
    0x2001: "VAXEE 4K Wireless Receiver",
    0x2002: "VAXEE 4K Wireless Receiver",
}
COLLECTION = (0xFF05, 0x0001)
REPORT_ID = 0x0E
REPORT_BYTES = 64
CMD_BATTERY = 0x0B
CMD_CHARGING = 0x10
SETTLE_S = 0.10
MAX_TRIES = 3

_PARENT = re.compile(
    r"pnp:usb\\vid_3057&pid_(?:1001|1002|2001|2002)(?:&rev_[0-9a-f]{4})?\\[^\\\x00\s]+",
    re.I,
)


def make_request(command: int, length: int = REPORT_BYTES) -> List[int]:
    if type(command) is not int or command not in (CMD_BATTERY, CMD_CHARGING):
        raise ValueError("unsupported VAXEE read-only command")
    if type(length) is not int or length != REPORT_BYTES:
        raise ValueError("invalid VAXEE feature report length")
    return [REPORT_ID, 0xA5, command, 0x01, 0x01] + [0x00] * (length - 5)


def parse_reply(raw, command: int) -> Optional[int]:
    if type(command) is not int or not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 6:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw[:6]):
            return None
    if raw[0] != REPORT_ID or raw[1] != 0xA5 or raw[2] != command:
        return None
    return raw[5]


def _valid_parent(physical) -> bool:
    return (isinstance(physical, str)
            and not physical.casefold().startswith("collection:")
            and _PARENT.fullmatch(physical) is not None)


class VaxeeProvider(Provider):
    name = "vaxee"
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
            self._diag.append("VAXEE FF05:0001 collection missing or ambiguous: nothing sent")
            return None
        info = candidates[0]
        path = info.get("path")
        if (not isinstance(path, (bytes, str)) or not path
                or (b"\0" if isinstance(path, bytes) else "\0") in path):
            self._diag.append("VAXEE HID path missing: nothing sent")
            return None
        if not _valid_parent(info.get("physical_id")):
            self._diag.append("VAXEE physical parent unresolved: nothing sent")
            return None
        feat_max = info.get("feature_report_length")
        feat_sizes = info.get("feature_report_sizes")
        rep_len = feat_sizes.get(str(REPORT_ID)) if isinstance(feat_sizes, dict) else None
        if (type(feat_max) is not int or feat_max != REPORT_BYTES
                or type(rep_len) is not int or rep_len != REPORT_BYTES):
            self._diag.append("VAXEE feature 0E/64 unproven"
                              + report_proof_summary(info, "feature", include_declared=True) + ": nothing sent")
            return None
        return info

    def _exchange(self, dev, command: int) -> Optional[int]:
        req = make_request(command)
        written = dev.send_feature_report(req)
        if type(written) is not int or written <= 0 or written < len(req):
            return None
        for _ in range(MAX_TRIES):
            time.sleep(SETTLE_S)
            raw = dev.get_feature_report(REPORT_ID, REPORT_BYTES)
            val = parse_reply(raw, command)
            if val is not None:
                return val
        return None

    def _query(self, info: dict) -> Optional[Tuple[int, bool, bool]]:
        dev = None
        try:
            dev = open_device(self.name, allowed_paths=(info["path"],))
            dev.open_path(info["path"])
            step = self._exchange(dev, CMD_BATTERY)
            if step is None or not 1 <= step <= 20:
                self._diag.append("VAXEE no valid battery step (1..20)")
                return None
            level = step * 5
            chg_raw = self._exchange(dev, CMD_CHARGING)
            if chg_raw in (0, 1):
                return level, chg_raw == 1, True
            return level, False, False
        except (OSError, ValueError):
            self._diag.append("VAXEE feature I/O failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("VAXEE HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(self.vid)
        except (OSError, ValueError):
            self._diag.append("VAXEE enumeration failed: nothing sent")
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
                self._diag.append("VAXEE physical parent unresolved: nothing sent")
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
            level, charging, charging_known = reading
            raw_product = info.get("product_string")
            product = raw_product.strip() if isinstance(raw_product, str) else ""
            name = product or self.pids[info["product_id"]]
            out.append(DeviceStatus(
                f"{self.name}:{physical}", name, level, charging, True, self.name,
                kind=self.kind, physical_id=physical,
                connection_known=True, charging_known=charging_known,
                verification_level="C",
            ))
        return out

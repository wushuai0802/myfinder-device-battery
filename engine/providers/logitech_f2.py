"""Grade-C Logitech G735 & ASTRO A30 F2-wrapped HID++ 2.0 reader.

Protocol evidence (clean-room restatement, no third-party code copied):
- TaskbarVitals (`logitech_g735.cpp`), Wireless-Device-Battery-Monitor (`logitech_g735.rs`),
  and battery-hub@aa5a0840 (MIT, `logitech-f2.js`, issues #290 G735 `046D:0AD8` & #279 A30 `9886:0062`).
- Unique `FF03:0001` collection with bidirectional Report `0xF2` (271 bytes) wrapping
  HID++ 2.0 messages after a 16-byte header:
  - Request: `F2 01 05 1E FA 82 40 CE 00 00 00 20 00 00 00 00 | index fn<<4|0x0B params...`
  - Reply:   `F2 00 .. (16B) | index fn<<4|0x0B data...`
  - Error:   `F2 00 .. (16B) | FF index fn<<4|0x0B code`
- Only two read-only calls: Root `getFeature(0x0104)` -> Battery `fn 0` (`level`, `next`, `state`).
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

PIDS: Dict[Tuple[int, int], str] = {
    (0x046D, 0x0AD8): "Logitech G735",
    (0x9886, 0x0062): "ASTRO A30",
}
VIDS = (0x046D, 0x9886)
COLLECTION = (0xFF03, 0x0001)
REPORT_ID = 0xF2
SOFTWARE_ID = 0x0B
HEADER = (
    0xF2, 0x01, 0x05, 0x1E, 0xFA, 0x82, 0x40, 0xCE,
    0x00, 0x00, 0x00, 0x20, 0x00, 0x00, 0x00, 0x00,
)
MIN_REPORT_BYTES = 24
MAX_REPORT_BYTES = 512
READ_TIMEOUT_MS = 1000
MAX_READS = 2048
DRAIN_LIMIT = 16

_PARENT = re.compile(
    r"pnp:usb\\(?:vid_046d&pid_0ad8|vid_9886&pid_0062)(?:&rev_[0-9a-f]{4})?\\[^\\\x00\s]+",
    re.I,
)


def make_request(index: int, fn: int, params: Tuple[int, ...] = (), length: int = 271) -> List[int]:
    if type(index) is not int or type(fn) is not int:
        raise ValueError("invalid Logitech F2 index or function")
    if type(length) is not int or not MIN_REPORT_BYTES <= length <= MAX_REPORT_BYTES:
        raise ValueError("invalid Logitech F2 report length")
    if any(type(p) is not int for p in params):
        raise ValueError("invalid Logitech F2 parameter")
    frame = list(HEADER) + [index & 0xFF, ((fn & 0x0F) << 4) | SOFTWARE_ID] + [p & 0xFF for p in params]
    if len(frame) > length:
        raise ValueError("Logitech F2 payload exceeds report length")
    return frame + [0x00] * (length - len(frame))


def parse_reply(raw, index: int, fn: int) -> Optional[Tuple[str, bytes]]:
    """Return ('data', payload_bytes), ('error', b''), or None for unrelated frames."""
    if (type(index) is not int or type(fn) is not int
            or not isinstance(raw, (bytes, bytearray, list, tuple))
            or len(raw) < len(HEADER) + 4):
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw[: len(HEADER) + 6]):
            return None
    if raw[0] != REPORT_ID or raw[1] != 0x00:
        return None
    m = raw[len(HEADER):]
    fnsw = ((fn & 0x0F) << 4) | SOFTWARE_ID
    if m[0] == index and m[1] == fnsw:
        tail = m[2:]
        if not isinstance(tail, (bytes, bytearray)):
            if any(type(b) is not int or not 0 <= b <= 255 for b in tail):
                return None
        return "data", bytes(tail)
    if m[0] == 0xFF and m[1] == index and m[2] == fnsw:
        return "error", b""
    return None


def parse_battery(data: bytes) -> Optional[Tuple[int, bool, bool]]:
    if not isinstance(data, (bytes, bytearray)) or len(data) < 3:
        return None
    level = data[0]
    if not 1 <= level <= 100:
        return None
    state = data[2]
    if state in (0, 1, 2):
        return level, state in (1, 2), True
    return level, False, False


def _valid_parent(physical) -> bool:
    return (isinstance(physical, str)
            and not physical.casefold().startswith("collection:")
            and _PARENT.fullmatch(physical) is not None)


class LogitechF2Provider(Provider):
    name = "logitech_f2"
    pids = PIDS
    kind = "headset"

    def __init__(self):
        self._diag: List[str] = []

    def diagnostics(self) -> List[str]:
        return list(self._diag)

    def _pick(self, infos: List[dict]) -> Optional[dict]:
        candidates = [
            d for d in infos
            if isinstance(d, dict)
            and type(d.get("vendor_id")) is int and type(d.get("product_id")) is int
            and (d["vendor_id"], d["product_id"]) in self.pids
            and type(d.get("usage_page")) is int and type(d.get("usage")) is int
            and (d["usage_page"], d["usage"]) == COLLECTION
        ]
        if len(candidates) != 1:
            self._diag.append("Logitech F2 FF03:0001 missing or ambiguous: nothing sent")
            return None
        info = candidates[0]
        path = info.get("path")
        if (not isinstance(path, (bytes, str)) or not path
                or (b"\0" if isinstance(path, bytes) else "\0") in path):
            self._diag.append("Logitech F2 HID path missing: nothing sent")
            return None
        if not _valid_parent(info.get("physical_id")):
            self._diag.append("Logitech F2 physical parent unresolved: nothing sent")
            return None
        in_len = info.get("input_report_length")
        out_len = info.get("output_report_length")
        in_sizes = info.get("input_report_sizes")
        out_sizes = info.get("output_report_sizes")
        rid_key = str(REPORT_ID)
        in_rep = in_sizes.get(rid_key) if isinstance(in_sizes, dict) else None
        out_rep = out_sizes.get(rid_key) if isinstance(out_sizes, dict) else None
        if (type(in_len) is not int or type(out_len) is not int
                or in_len != out_len
                or not MIN_REPORT_BYTES <= in_len <= MAX_REPORT_BYTES
                or type(in_rep) is not int or in_rep != in_len
                or type(out_rep) is not int or out_rep != out_len):
            self._diag.append("Logitech F2 report 0xF2 unproven"
                              + report_proof_summary(info, "input", include_declared=True)
                              + report_proof_summary(info, "output", include_declared=True)
                              + ": nothing sent")
            return None
        return info

    def _call(self, dev, length: int, index: int, fn: int, params: Tuple[int, ...] = ()) -> Optional[Tuple[str, bytes]]:
        dev.set_nonblocking(1)
        try:
            for _ in range(DRAIN_LIMIT):
                if not dev.read(length):
                    break
        finally:
            dev.set_nonblocking(0)
        req = make_request(index, fn, params, length)
        written = dev.write(req)
        if type(written) is not int or written <= 0 or written < len(req):
            return None
        start = time.monotonic()
        if not math.isfinite(start):
            return None
        deadline = start + READ_TIMEOUT_MS / 1000.0
        for _ in range(MAX_READS):
            now = time.monotonic()
            if not math.isfinite(now):
                break
            rem = deadline - now
            if rem <= 0:
                break
            raw = dev.read(length, clamp_timeout_ms(rem, READ_TIMEOUT_MS))
            if not raw:
                break
            ans = parse_reply(raw, index, fn)
            if ans is not None:
                return ans
        return None

    def _query(self, info: dict) -> Optional[Tuple[int, bool, bool]]:
        dev = None
        length = info["output_report_length"]
        try:
            dev = open_device(self.name, allowed_paths=(info["path"],))
            dev.open_path(info["path"])
            feat = self._call(dev, length, 0x00, 0, (0x01, 0x04))
            if feat is None or feat[0] != "data" or not feat[1] or not 1 <= feat[1][0] <= 0xFE:
                self._diag.append("Logitech F2 root getFeature(0x0104) unavailable")
                return None
            batt_idx = feat[1][0]
            batt = self._call(dev, length, batt_idx, 0)
            if batt is None or batt[0] != "data":
                self._diag.append("Logitech F2 headset offline or unanswered")
                return None
            parsed = parse_battery(batt[1])
            if parsed is None:
                self._diag.append("Logitech F2 invalid battery payload")
            return parsed
        except (OSError, ValueError):
            self._diag.append("Logitech F2 I/O failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("Logitech F2 HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        inventory: List[dict] = []
        for vid in VIDS:
            try:
                inventory.extend(hidlist.enumerate(vid))
            except (OSError, ValueError):
                self._diag.append(f"Logitech F2 enumeration failed for {vid:04x}")
        groups: Dict[str, List[dict]] = {}
        group_physical: Dict[str, str] = {}
        for info in inventory:
            if (not isinstance(info, dict)
                    or type(info.get("vendor_id")) is not int
                    or type(info.get("product_id")) is not int):
                continue
            pair = (info["vendor_id"], info["product_id"])
            if pair not in self.pids:
                continue
            physical = info.get("physical_id", "")
            if not _valid_parent(physical):
                self._diag.append("Logitech F2 physical parent unresolved: nothing sent")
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
            pair = (info["vendor_id"], info["product_id"])
            raw_product = info.get("product_string")
            product = raw_product.strip() if isinstance(raw_product, str) else ""
            name = product or self.pids[pair]
            out.append(DeviceStatus(
                f"{self.name}:{physical}", name, level, charging, True, self.name,
                kind=self.kind, physical_id=physical,
                connection_known=True, charging_known=charging_known,
                verification_level="C",
            ))
        return out

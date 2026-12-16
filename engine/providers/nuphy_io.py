"""Grade-C NuPhy IO keyboard reader (19F5:1037/2620/8F01/A011).

Protocol evidence (clean-room restatement, no third-party code copied):
- NuPhy IO web driver protocol documented in battery-hub@aa5a0840 (MIT);
  MyFinder user diagnostics #1489 (`19F5:1037` Node 100 LP wired & `19F5:2620` dongle,
  interface 3 `0001:0000`, unnumbered 64B Input + 64B Output) and #1512 (`19F5:8F01`
  NuPhy WH80 Dongle exposing `0001:0000`).
- Read-only two-step query on unnumbered 65-byte (ID 0 + 64B payload) Output/Input:
  1. GetMode: `00 55 04 00 10 10 00 00 00 ...` -> `AA 04 <key> <sum> ... [5]==0 [6]==0`,
     `mode = raw[8] ^ key` (`<= 7`, else 0) -> `offset = mode * 64 + 32` (fallback `0x20`).
  2. GetFunc(offset): `00 55 05 00 ((1 + lo + hi) & 0xFF) 01 lo hi 00 ...`
     -> `AA 05 <key> <sum> 01 lo hi 00 <val>` with exact additive checksum
     `sum(raw[4:]) & 0xFF == raw[3]` over wire bytes and NuPhyIO 2.2.7 XOR payload
     decoding (`raw_batt = raw[8] ^ key`, #1489), `level = raw_batt & 0x7F` (`1..100`),
     `charging = bool(raw_batt & 0x80)`.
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

VID = 0x19F5
PIDS: Dict[int, str] = {
    0x1037: "NuPhy Node 100 LP",
    0x2620: "NuPhy Node 100 LP Dongle",
    0x8F01: "NuPhy WH80 Dongle",
    0x8F0B: "RK T98 2.4G",
    0x8F17: "EVO75s 2.4G",
    0xA011: "NuPhy Keyboard",
}
# #3131: 8F17 shares the 19F5 PID space with other vendors; bind it to its exact name.
PRODUCT_GATES: Dict[int, str] = {0x8F17: "EVO75s 2.4G"}
COLLECTION = (0x0001, 0x0000)
REPORT_BYTES = 65      # Windows Report ID 0 slot + 64-byte payload
PAYLOAD_BYTES = 64
READ_TIMEOUT_MS = 600
MAX_READS = 2048
DRAIN_LIMIT = 16

_PARENT = re.compile(
    r"pnp:usb\\vid_19f5&pid_(?:1037|2620|8f01|8f0b|8f17|a011)(?:&rev_[0-9a-f]{4})?\\[^\\\x00\s]+",
    re.I,
)


def make_mode_request(length: int = REPORT_BYTES) -> List[int]:
    if type(length) is not int or length != REPORT_BYTES:
        raise ValueError("invalid NuPhy IO report length")
    return [0x00, 0x55, 0x04, 0x00, 0x10, 0x10, 0x00, 0x00, 0x00] + [0x00] * (length - 9)


def make_func_request(offset: int, length: int = REPORT_BYTES) -> List[int]:
    if type(length) is not int or length != REPORT_BYTES:
        raise ValueError("invalid NuPhy IO report length")
    if type(offset) is not int or not 0 <= offset <= 0xFFFF:
        raise ValueError("invalid NuPhy IO offset")
    lo = offset & 0xFF
    hi = (offset >> 8) & 0xFF
    csum = (1 + lo + hi) & 0xFF
    return [0x00, 0x55, 0x05, 0x00, csum, 0x01, lo, hi, 0x00] + [0x00] * (length - 9)


def parse_mode_reply(raw) -> Optional[int]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != PAYLOAD_BYTES:
        return None
    if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
        return None
    if raw[0] != 0xAA or raw[1] != 0x04 or raw[5] != 0x00 or raw[6] != 0x00:
        return None
    key = raw[2]
    if key != 0x00 and (sum(raw[4:]) & 0xFF) != raw[3]:
        return None
    mode = raw[8] ^ key
    if mode > 7:
        return None
    return mode


def parse_battery_reply(raw, offset: int) -> Optional[Tuple[int, bool]]:
    if (type(offset) is not int or not 0 <= offset <= 0xFFFF
            or not isinstance(raw, (bytes, bytearray, list, tuple))
            or len(raw) != PAYLOAD_BYTES):
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    lo = offset & 0xFF
    hi = (offset >> 8) & 0xFF
    if (raw[0] != 0xAA or raw[1] != 0x05
            or raw[4] != 0x01 or raw[5] != lo or raw[6] != hi or raw[7] != 0x00):
        return None
    if (sum(raw[4:]) & 0xFF) != raw[3]:
        return None
    raw_batt = raw[8] ^ raw[2]
    level = raw_batt & 0x7F
    if not 1 <= level <= 100:
        return None
    return level, bool(raw_batt & 0x80)


def _valid_parent(physical) -> bool:
    return (isinstance(physical, str)
            and not physical.casefold().startswith("collection:")
            and _PARENT.fullmatch(physical) is not None)


def _write_ok(written, expected: int) -> bool:
    return type(written) is int and written > 0 and written >= expected


class NuPhyIoProvider(Provider):
    name = "nuphy_io"
    vid = VID
    pids = PIDS
    kind = "keyboard"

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
            self._diag.append("NuPhy IO 0001:0000 collection missing/ambiguous: nothing sent")
            return None
        info = candidates[0]
        path = info.get("path")
        if (not isinstance(path, (bytes, str)) or not path
                or (b"\0" if isinstance(path, bytes) else "\0") in path):
            self._diag.append("NuPhy IO HID path missing: nothing sent")
            return None
        if not _valid_parent(info.get("physical_id")):
            self._diag.append("NuPhy IO physical parent unresolved: nothing sent")
            return None
        gate = PRODUCT_GATES.get(info["product_id"])
        if gate is not None and (not isinstance(info.get("product_string"), str) or info["product_string"] != gate):
            self._diag.append("NuPhy IO product string not allowlisted: nothing sent")
            return None
        in_len = info.get("input_report_length")
        out_len = info.get("output_report_length")
        in_sizes = info.get("input_report_sizes")
        out_sizes = info.get("output_report_sizes")
        if (type(in_len) is not int or type(out_len) is not int
                or in_len != REPORT_BYTES or out_len != REPORT_BYTES
                or not isinstance(in_sizes, dict) or len(in_sizes) != 1
                or type(in_sizes.get("0")) is not int or in_sizes["0"] != REPORT_BYTES
                or not isinstance(out_sizes, dict) or len(out_sizes) != 1
                or type(out_sizes.get("0")) is not int or out_sizes["0"] != REPORT_BYTES):
            self._diag.append("NuPhy IO unnumbered 65B reports unproven"
                              + report_proof_summary(info, "input", include_declared=True)
                              + report_proof_summary(info, "output", include_declared=True)
                              + ": nothing sent")
            return None
        return info

    def _drain(self, dev) -> None:
        dev.set_nonblocking(1)
        try:
            for _ in range(DRAIN_LIMIT):
                if not dev.read(PAYLOAD_BYTES):
                    break
        finally:
            dev.set_nonblocking(0)

    def _read_matching(self, dev, parser, observed=None):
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
            raw = dev.read(PAYLOAD_BYTES, clamp_timeout_ms(rem, READ_TIMEOUT_MS))
            if not raw:
                break
            if observed is not None:
                observed.append(raw)
            parsed = parser(raw)
            if parsed is not None:
                return parsed
        return None

    def _classify_battery_failure(self, observed: List[object], offset: int) -> str:
        if not observed:
            return "NuPhy IO no reply within timeout"
        for raw in reversed(observed):
            if (isinstance(raw, (bytes, bytearray, list, tuple))
                    and len(raw) == PAYLOAD_BYTES
                    and (isinstance(raw, (bytes, bytearray))
                         or all(type(b) is int and 0 <= b <= 255 for b in raw))
                    and raw[0] == 0xAA and raw[1] == 0x05):
                if (sum(raw[4:]) & 0xFF) != raw[3]:
                    return "NuPhy IO 05 reply checksum mismatch"
                val = raw[8] ^ raw[2]
                return f"NuPhy IO 05 unparsed off={offset:02X} k={raw[2]:02X} v={val:02X}"
        return "NuPhy IO unexpected reply frame"

    def _query(self, info: dict) -> Optional[Tuple[int, bool]]:
        dev = None
        try:
            dev = open_device(self.name, allowed_paths=(info["path"],))
            dev.open_path(info["path"])
            self._drain(dev)
            mode_req = make_mode_request()
            offset = 0x20
            if _write_ok(dev.write(mode_req), len(mode_req)):
                mode = self._read_matching(dev, parse_mode_reply)
                if mode is not None:
                    offset = mode * 64 + 32
            func_req = make_func_request(offset)
            if not _write_ok(dev.write(func_req), len(func_req)):
                self._diag.append("NuPhy IO GetFunc write short/failed")
                return None
            observed: List[object] = []
            ans = self._read_matching(dev, lambda raw: parse_battery_reply(raw, offset), observed=observed)
            used_offset = offset
            if ans is None and offset != 0x20:
                fallback_req = make_func_request(0x20)
                if _write_ok(dev.write(fallback_req), len(fallback_req)):
                    fallback_obs: List[object] = []
                    ans = self._read_matching(dev, lambda raw: parse_battery_reply(raw, 0x20), observed=fallback_obs)
                    if fallback_obs:
                        observed = fallback_obs
                        used_offset = 0x20
            if ans is None:
                self._diag.append(self._classify_battery_failure(observed, used_offset))
            return ans
        except (OSError, ValueError):
            self._diag.append("NuPhy IO I/O failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("NuPhy IO HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(self.vid)
        except (OSError, ValueError):
            self._diag.append("NuPhy IO enumeration failed: nothing sent")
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
                self._diag.append("NuPhy IO physical parent unresolved: nothing sent")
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

"""HyperX Cloud Flight Wireless battery reader over its 2.4 GHz receiver.

The original Cloud Flight (not Flight S) uses a 20-byte ``21 ff 05`` output
report. The reply contains battery voltage in big-endian bytes 3-4 and is
either 15 or 20 bytes long. This is a read-only protocol; charging is inferred
from the voltage threshold used by HeadsetControl.
"""
from __future__ import annotations

import math
import time
from typing import List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import clamp_timeout_ms
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x0951
HP_VID = 0x03F0
PIDS = {
    (VID, 0x16C4): "HyperX Cloud Flight Wireless",
    (VID, 0x1723): "HyperX Cloud Flight Wireless",
    (VID, 0x1749): "HyperX Cloud Flight Wireless",
    (HP_VID, 0x0E90): "HyperX Cloud Flight Wireless",
}
USAGE = 0x0303
USAGE_PAGES = {0xFF53, 0xFF90}
REQUEST = [0x21, 0xFF, 0x05] + [0x00] * 17
REPLY_LENGTHS = {15, 20}
READ_TIMEOUT_MS = 2000
MAX_READS = 32
CHARGING_THRESHOLD_MV = 0x100B


def estimate_level(voltage: int) -> int:
    if voltage <= 3648:
        return max(0, min(100, round(0.00125 * voltage)))
    if voltage > 3975:
        return 100
    return max(0, min(100, round(
        0.00000002547505 * voltage**4
        - 0.0003900299 * voltage**3
        + 2.238321 * voltage**2
        - 5706.256 * voltage
        + 5452299.0
    )))


def parse_reply(reply) -> Optional[Tuple[Optional[int], bool]]:
    if (not isinstance(reply, (bytes, bytearray, list, tuple))
            or len(reply) not in REPLY_LENGTHS
            or any(type(byte) is not int or not 0 <= byte <= 255 for byte in reply)):
        return None
    voltage = (reply[3] << 8) | reply[4]
    if list(reply[:3]) != REQUEST[:3] or not 2500 <= voltage <= 5000:
        return None
    if voltage > CHARGING_THRESHOLD_MV:
        return None, True
    return estimate_level(voltage), False


def _valid_path(path) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path and bool(path.strip())
    if isinstance(path, str):
        return bool(path) and "\x00" not in path and bool(path.strip())
    return False


class HyperXCloudFlightProvider(Provider):
    name = "hyperx_cloud_flight"

    def __init__(self):
        self._diag: List[str] = []

    def _pick(self, infos: List[dict]) -> Optional[dict]:
        candidates = [info for info in infos
                      if isinstance(info, dict)
                      and type(info.get("usage")) is int and info["usage"] == USAGE
                      and type(info.get("usage_page")) is int and info["usage_page"] in USAGE_PAGES]
        if len(candidates) != 1 or not _valid_path(candidates[0].get("path")):
            self._diag.append("Cloud Flight battery collection missing or ambiguous: nothing sent")
            return None
        info = candidates[0]
        out_len, in_len = info.get("output_report_length"), info.get("input_report_length")
        out_sizes, in_sizes = info.get("output_report_sizes"), info.get("input_report_sizes")
        if (type(out_len) is not int or out_len != 20
                or type(in_len) is not int or in_len != 20
                or not isinstance(out_sizes, dict) or out_sizes != {"33": 20} or type(out_sizes["33"]) is not int
                or not isinstance(in_sizes, dict) or in_sizes != {"33": 20} or type(in_sizes["33"]) is not int):
            self._diag.append("Cloud Flight report sizes unproven: nothing sent")
            return None
        return info

    def _query(self, info: dict) -> Optional[Tuple[Optional[int], bool]]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
            dev.open_path(info["path"])
            written = dev.write(REQUEST)
            if type(written) is not int or written <= 0 or written < len(REQUEST):
                self._diag.append("Cloud Flight battery write short/failed; no retry")
                return None
            start = time.monotonic()
            deadline = start + READ_TIMEOUT_MS / 1000 if math.isfinite(start) else None
            for _ in range(MAX_READS):
                if deadline is not None:
                    now = time.monotonic()
                    if not math.isfinite(now):
                        break
                    remaining = deadline - now
                    if remaining <= 0:
                        break
                    timeout_ms = clamp_timeout_ms(remaining, READ_TIMEOUT_MS)
                else:
                    timeout_ms = READ_TIMEOUT_MS
                reply = dev.read(20, timeout_ms)
                if not reply:
                    break
                parsed = parse_reply(reply)
                if parsed is not None:
                    return parsed
                if deadline is None:
                    break
            self._diag.append("Cloud Flight no valid battery reply within timeout; connection unknown")
            return None
        except (OSError, ValueError, hid_guard.HidWriteBlockedError):
            self._diag.append("Cloud Flight battery I/O failed; connection unknown")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("Cloud Flight HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            infos = []
            for vendor_id in (VID, HP_VID):
                for info in hidlist.enumerate(vendor_id) or ():
                    if isinstance(info, dict) and type(info.get("vendor_id")) is int and info["vendor_id"] == vendor_id:
                        infos.append(info)
        except OSError:
            self._diag.append("Cloud Flight enumeration failed: nothing sent")
            return []
        matching = [info for info in infos
                    if type(info.get("product_id")) is int
                    and (info["vendor_id"], info["product_id"]) in PIDS]
        if any(not isinstance(info.get("physical_id"), str)
               or not info["physical_id"].strip()
               or "\x00" in info["physical_id"]
               or info["physical_id"].casefold().startswith("collection:")
               for info in matching):
            self._diag.append("Cloud Flight physical parent unresolved: nothing sent")
            return []
        groups = {}
        group_physical = {}
        for info in matching:
            phys = info["physical_id"]
            key = phys.casefold()
            group_physical.setdefault(key, phys)
            groups.setdefault(key, []).append(info)
        out = []
        for key, mine in sorted(groups.items()):
            physical = group_physical[key]
            info = self._pick(mine)
            if info is None:
                continue
            parsed = self._query(info)
            if parsed is None:
                continue
            level, charging = parsed
            name = PIDS[(info["vendor_id"], info["product_id"])]
            out.append(DeviceStatus(f"{self.name}:{physical}", name, level, charging, True,
                                    self.name,
                                    approx="voltage estimate",
                                    kind="headset", charging_known=True,
                                    connection_known=True, level_unavailable=charging,
                                    physical_id=physical,
                                    verification_level="C"))
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

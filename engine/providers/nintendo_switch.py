"""Grade-C Nintendo Switch Pro Controller & Joy-Con reader (057E:2009/2006/2007).

Protocol evidence (clean-room restatement, no third-party code copied):
- Linux `drivers/hid/hid-nintendo.c` (`joycon_parse_battery_status`),
  `dekuNukem/Nintendo_Switch_Reverse_Engineering`, and `battery-hub@aa5a0840` (MIT, `nintendo.js`).
- Collection: unique `0001:0005` (Gamepad) or `0001:0004` (Joystick) with descriptor-proven
  Output Report `0x01` (>= 11B) and Input Report `0x21` or `0x30` (>= 3B).
- Passive-first: if a queued full input report `0x30` already carries battery bits, returns
  immediately with ZERO writes. Otherwise sends one read-only no-rumble `DEVICE_INFO`
  subcommand (`01 <seq> 00 01 40 40 00 01 40 40 02`, zero-padded to proven Output 0x01 length).
- Byte 2 high nibble encodes 5-step battery (`0..4` -> `10/25/50/75/100%`, `approx="~"`)
  and bit 4 (`0x10`) indicates charging. Never changes input mode or LEDs/rumble.
"""
from __future__ import annotations

import math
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

VID = 0x057E
PIDS: Dict[int, str] = {
    0x2009: "Switch Pro Controller",
    0x2006: "Joy-Con (L)",
    0x2007: "Joy-Con (R)",
}
COLLECTIONS = ((0x0001, 0x0005), (0x0001, 0x0004))
LEVELS = (10, 25, 50, 75, 100)
SUBCMD_DEVICE_INFO = 0x02
MIN_OUTPUT_BYTES = 11
READ_TIMEOUT_MS = 800
MAX_READS = 2048
DRAIN_LIMIT = 16


def make_request(seq: int, output_length: int) -> List[int]:
    if type(seq) is not int:
        raise ValueError("invalid Nintendo Switch sequence")
    if type(output_length) is not int or not MIN_OUTPUT_BYTES <= output_length <= 512:
        raise ValueError("invalid Nintendo Switch output report length")
    frame = [0x01, seq & 0x0F, 0x00, 0x01, 0x40, 0x40, 0x00, 0x01, 0x40, 0x40, SUBCMD_DEVICE_INFO]
    return frame + [0x00] * (output_length - len(frame))


def parse_report(raw) -> Optional[Tuple[int, bool]]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 3:
        return None
    if any(type(b) is not int or not 0 <= b <= 255 for b in raw[:3]):
        return None
    if raw[0] not in (0x21, 0x30):
        return None
    step = raw[2] >> 5
    if step > 4:
        return None
    return LEVELS[step], bool(raw[2] & 0x10)


class NintendoSwitchProvider(Provider):
    name = "nintendo_switch"
    vid = VID
    pids = PIDS
    kind = "gamepad"

    def __init__(self):
        self._diag: List[str] = []
        self._seq = 0

    def diagnostics(self) -> List[str]:
        return list(self._diag)

    def _pick(self, infos: List[dict]) -> Optional[Tuple[dict, int, int]]:
        candidates = [
            d for d in infos
            if isinstance(d, dict)
            and type(d.get("vendor_id")) is int and d["vendor_id"] == self.vid
            and type(d.get("product_id")) is int and d["product_id"] in self.pids
            and type(d.get("usage_page")) is int and type(d.get("usage")) is int
            and (d["usage_page"], d["usage"]) in COLLECTIONS
        ]
        if len(candidates) != 1:
            self._diag.append("Nintendo Switch collection missing/ambiguous: nothing sent")
            return None
        info = candidates[0]
        path = info.get("path")
        if (not isinstance(path, (bytes, str)) or not path
                or (b"\0" if isinstance(path, bytes) else "\0") in path):
            self._diag.append("Nintendo Switch HID path missing: nothing sent")
            return None
        physical = info.get("physical_id")
        if (not isinstance(physical, str) or not physical.strip()
                or physical.casefold().startswith("collection:")):
            self._diag.append("Nintendo Switch physical parent unresolved: nothing sent")
            return None
        in_sizes = info.get("input_report_sizes")
        out_sizes = info.get("output_report_sizes")
        in_max = info.get("input_report_length")
        if not isinstance(in_sizes, dict) or not isinstance(out_sizes, dict) or type(in_max) is not int or in_max < 3:
            self._diag.append("Nintendo Switch report sizes unproven"
                              + report_proof_summary(info, "input", include_declared=True)
                              + report_proof_summary(info, "output", include_declared=True)
                              + ": nothing sent")
            return None
        out_len = out_sizes.get("1")
        has_in = (type(in_sizes.get("33")) is int and in_sizes["33"] >= 3) or (
            type(in_sizes.get("48")) is int and in_sizes["48"] >= 3
        )
        if type(out_len) is not int or not MIN_OUTPUT_BYTES <= out_len <= 512 or not has_in:
            self._diag.append("Nintendo Switch report 01/21/30 unproven"
                              + report_proof_summary(info, "input", include_declared=True)
                              + report_proof_summary(info, "output", include_declared=True)
                              + ": nothing sent")
            return None
        return info, out_len, in_max

    def _query(self, info: dict, out_len: int, in_max: int) -> Optional[Tuple[int, bool]]:
        dev = None
        try:
            dev = open_device(self.name, allowed_paths=(info["path"],))
            dev.open_path(info["path"])
            # Passive-first drain: take latest already-queued 0x30/0x21 report with zero writes.
            latest = None
            dev.set_nonblocking(1)
            try:
                for _ in range(DRAIN_LIMIT):
                    raw = dev.read(in_max)
                    if not raw:
                        break
                    parsed = parse_report(raw)
                    if parsed is not None:
                        latest = parsed
            finally:
                dev.set_nonblocking(0)
            if latest is not None:
                return latest
            self._seq = (self._seq + 1) & 0x0F
            req = make_request(self._seq, out_len)
            written = dev.write(req)
            if type(written) is not int or written <= 0 or written < len(req):
                self._diag.append("Nintendo Switch subcommand write short/failed")
                return None
            start = time.monotonic()
            if not math.isfinite(start):
                self._diag.append("Nintendo Switch no valid battery report within timeout")
                return None
            deadline = start + READ_TIMEOUT_MS / 1000.0
            for _ in range(MAX_READS):
                now = time.monotonic()
                if not math.isfinite(now):
                    break
                rem = deadline - now
                if rem <= 0:
                    break
                raw = dev.read(in_max, clamp_timeout_ms(rem, READ_TIMEOUT_MS))
                if not raw:
                    break
                parsed = parse_report(raw)
                if parsed is not None:
                    return parsed
            self._diag.append("Nintendo Switch no valid battery report within timeout")
            return None
        except (OSError, ValueError):
            self._diag.append("Nintendo Switch I/O failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("Nintendo Switch HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(self.vid)
        except (OSError, ValueError):
            self._diag.append("Nintendo Switch enumeration failed: nothing sent")
            return []
        groups: Dict[str, List[dict]] = {}
        group_physical: Dict[str, str] = {}
        for info in inventory:
            if (not isinstance(info, dict)
                    or type(info.get("vendor_id")) is not int or info["vendor_id"] != self.vid
                    or type(info.get("product_id")) is not int or info["product_id"] not in self.pids):
                continue
            physical = info.get("physical_id", "")
            if (not isinstance(physical, str) or not physical.strip()
                    or physical.casefold().startswith("collection:")):
                self._diag.append("Nintendo Switch physical parent unresolved: nothing sent")
                continue
            key = physical.casefold()
            group_physical.setdefault(key, physical)
            groups.setdefault(key, []).append(info)
        out: List[DeviceStatus] = []
        for key, infos in groups.items():
            physical = group_physical[key]
            picked = self._pick(infos)
            if picked is None:
                continue
            info, out_len, in_max = picked
            reading = self._query(info, out_len, in_max)
            if reading is None:
                continue
            level, charging = reading
            raw_product = info.get("product_string")
            product = raw_product.strip() if isinstance(raw_product, str) else ""
            name = product or self.pids[info["product_id"]]
            out.append(DeviceStatus(
                f"{self.name}:{physical}", name, level, charging, True, self.name,
                approx="~", kind=self.kind, physical_id=physical,
                connection_known=True, charging_known=True,
                verification_level="C",
            ))
        return out

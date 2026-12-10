"""BenQ ZOWIE DW / U2 wireless receiver battery reader (Grade C).

Protocol facts referenced cleanly from zowie-battery-tray (MIT, ZowieHid.cs &
Battery.cs) and ferloom/Wireless-Device-Battery-Monitor (GPL-3.0,
src/drivers/zowie.rs; no upstream code copied), corroborated by user
diagnostics (#1492, #1621):
- Target: 04A5:800A (ZOWIE DW receiver) and 04A5:8008 (ZOWIE U2 receiver).
- Two vendor collections on the same physical USB receiver:
  * Output collection FF03:0000: Report ID 0x08 (16B): `[0x08, 0xB4, 0x15, 0x00...]`.
  * Input collection FF04:0000: Report ID 0x09 (16B): `[0x09, hi, lo, _, 0xC8, ...]`,
    rejecting `hi == 0xE6`. Voltage in mV = `(hi * 256 + lo) * 10`; `0` means mouse
    not linked (asleep/off).
- Battery percentage is interpolated from ZOWIE's LED thresholds
  `(4200->100, 4000->75, 3890->50, 3760->25, 3680->10, 3500->0)` and marked
  `approx="estimated from voltage"`.
- ONLY the read-only `08 B4 15` query is ever sent (other ZOWIE commands can
  reboot or unpair the receiver and are strictly forbidden).
"""
from __future__ import annotations

import math
import time
from typing import Dict, List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from hid_guard import open_device as open_hid_device
from topology import physical_groups
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x04A5
PIDS = {
    0x800A: "BenQ ZOWIE DW",
    0x8008: "BenQ ZOWIE U2",
}
OUT_COLLECTION = (0xFF03, 0x0000)
IN_COLLECTION = (0xFF04, 0x0000)
REPORT_OUT = 0x08
REPORT_IN = 0x09
REPORT_LEN = 16
READ_TIMEOUT_MS = 1200
MAX_READS = 8

VOLTAGE_CURVE: Tuple[Tuple[int, int], ...] = (
    (4200, 100),
    (4000, 75),
    (3890, 50),
    (3760, 25),
    (3680, 10),
    (3500, 0),
)


def make_request() -> bytes:
    return bytes((REPORT_OUT, 0xB4, 0x15)) + bytes(REPORT_LEN - 3)


def parse_voltage_mv(raw: object) -> Optional[int]:
    """Decode one 16-byte Report 0x09 frame into millivolts (0 = mouse not linked)."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 5:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    buf = bytes(raw)
    if buf[0] != REPORT_IN or buf[1] == 0xE6 or buf[4] != 0xC8:
        return None
    return ((buf[1] << 8) | buf[2]) * 10


def voltage_to_percent(mv: int) -> int:
    if mv >= VOLTAGE_CURVE[0][0]:
        return 100
    for (hi_mv, hi_p), (lo_mv, lo_p) in zip(VOLTAGE_CURVE, VOLTAGE_CURVE[1:]):
        if mv >= lo_mv:
            return round(lo_p + (mv - lo_mv) * (hi_p - lo_p) / (hi_mv - lo_mv))
    return 0


class _VoltageTrend:
    def __init__(self):
        self.initialized = False
        self.charging = False
        self.peak = 0
        self.trough = 0

    def update(self, mv: int) -> bool:
        if not self.initialized:
            self.initialized = True
            self.charging = mv >= 4250
            self.peak = mv
            self.trough = mv
        elif self.charging:
            self.peak = max(self.peak, mv)
            if mv <= self.peak - 20:
                self.charging = False
                self.trough = mv
        else:
            self.trough = min(self.trough, mv)
            if mv >= self.trough + 50:
                self.charging = True
                self.peak = mv
        return self.charging


def _proven_out(info: dict) -> bool:
    sizes = info.get("output_report_sizes")
    return (
        (info.get("usage_page"), info.get("usage")) == OUT_COLLECTION
        and info.get("output_report_length") == REPORT_LEN
        and isinstance(sizes, dict) and sizes.get(str(REPORT_OUT)) == REPORT_LEN
    )


def _proven_in(info: dict) -> bool:
    sizes = info.get("input_report_sizes")
    return (
        (info.get("usage_page"), info.get("usage")) == IN_COLLECTION
        and info.get("input_report_length") == REPORT_LEN
        and isinstance(sizes, dict) and sizes.get(str(REPORT_IN)) == REPORT_LEN
    )


class ZowieProvider(Provider):
    name = "zowie"

    def __init__(self):
        self._diag: List[str] = []
        self._trends: Dict[str, _VoltageTrend] = {}

    def _query_mv(self, out_path, in_path) -> Optional[int]:
        out_dev = open_hid_device(self.name, allowed_paths=(out_path,))
        in_dev = open_hid_device(self.name, allowed_paths=(in_path,))
        try:
            in_dev.open_path(in_path)
            out_dev.open_path(out_path)
            for _ in range(4):
                if not in_dev.read(REPORT_LEN, 1):
                    break
            req = make_request()
            written = out_dev.write(req)
            if type(written) is int and written != REPORT_LEN:
                self._diag.append(f"short write ({written}/{REPORT_LEN})")
                return None
            deadline = time.monotonic() + READ_TIMEOUT_MS / 1000
            for _ in range(MAX_READS):
                rem = deadline - time.monotonic()
                if rem <= 0:
                    break
                raw = in_dev.read(REPORT_LEN, max(1, min(READ_TIMEOUT_MS, math.ceil(rem * 1000))))
                if not raw:
                    break
                mv = parse_voltage_mv(raw)
                if mv is not None:
                    return mv
        except (OSError, ValueError) as error:
            self._diag.append(f"hid error: {error}")
        finally:
            for dev in (out_dev, in_dev):
                try:
                    dev.close()
                except OSError:
                    self._diag.append("close failed")
        return None

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            infos = [d for d in hidlist.enumerate(VID) if d.get("product_id") in PIDS]
        except OSError as error:  # pragma: no cover
            self._diag.append(f"enumerate failed: {error}")
            return []
        out: List[DeviceStatus] = []
        for physical, group in physical_groups(infos).items():
            pid = group[0].get("product_id")
            outs = [d for d in group if _proven_out(d) and d.get("path")]
            ins = [d for d in group if _proven_in(d) and d.get("path")]
            if len(outs) != 1 or len(ins) != 1:
                self._diag.append(f"04A5:{pid:04X} FF03/FF04 16B collections not uniquely proven; nothing sent")
                continue
            mv = self._query_mv(outs[0]["path"], ins[0]["path"])
            if mv is None:
                continue
            if mv == 0:
                out.append(DeviceStatus(
                    f"zowie:{physical}", PIDS[pid], None, False, False, self.name,
                    kind="mouse", wake_on_input=True, connection_known=True,
                    charging_known=False, physical_id=physical,
                    verification_level="C", level_unavailable=True,
                ))
                continue
            trend = self._trends.setdefault(physical, _VoltageTrend())
            charging = trend.update(mv)
            out.append(DeviceStatus(
                f"zowie:{physical}", PIDS[pid], voltage_to_percent(mv), charging, True,
                self.name, approx="estimated from voltage", kind="mouse",
                wake_on_input=True, connection_known=True, charging_known=False,
                physical_id=physical, verification_level="C",
            ))
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

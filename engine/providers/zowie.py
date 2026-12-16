"""BenQ ZOWIE DW / U2 / EC-CW wireless and wired mouse battery reader (Grade C).

Protocol facts referenced cleanly from upstream open-source documentation (no
upstream code copied) and corroborated by user diagnostics:
1. DW / U2 receivers (04A5:800A DW, 04A5:8008 U2; #1492, #1621), referenced
   from zowie-battery-tray (MIT, ZowieHid.cs & Battery.cs) and
   ferloom/Wireless-Device-Battery-Monitor (GPL-3.0, src/drivers/zowie.rs):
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
2. EC-CW series (04A5:8006 2.4G charging dock receiver, 04A5:8005 wired USB;
   #752, #2854), referenced from yleshchuk/zowie-battery (GPL-3.0,
   zowie_daemon.py@611828d66bb082c973d809ee514a48094b69992e) and
   ferloom/Wireless-Device-Battery-Monitor (GPL-3.0, src/drivers/zowie.rs@63125a93b0ac75d86aec8aa9a1a9c984d0817744 & #568):
   - Single vendor collection on Interface 1 (`00FF:0001`) with unnumbered
     65-byte Output/Input reports on Windows (Report ID 0x00 + 64B payload).
   - Read-only query (65B): `[0x00, 0xA5, 0x03, 0x00 * 62]`. Other EC-CW
     commands (e.g. `A5 09`) reboot/unpair the receiver or enter bootloader mode
     and are strictly forbidden.
   - Reply (64B payload, or 65B with leading 0x00 stripped):
     * `mv = int.from_bytes(r[0:2], "little")` (mV; `0` = not linked, valid
       active range `3000..=4500`).
     * `r[2]`: device-reported percentage when `1 <= r[2] <= 100`; falls back
       to `voltage_to_percent(mv)` with `approx="estimated from voltage"` when 0.
     * Wired `04A5:8005` reports `charging=True, charging_known=True` when
       linked (`mv != 0`) and ignores `mv == 0`; receiver `04A5:8006` has no
       independent charging bit (`charging_known=False`).
"""
from __future__ import annotations

import math
import time
from typing import Callable, Dict, List, Optional, Tuple, TypeVar

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import clamp_timeout_ms
from hid_guard import HidWriteBlockedError, open_device as open_hid_device
from topology import physical_groups
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x04A5
CW_WIRED_PID = 0x8005
CW_RECEIVER_PID = 0x8006
CW_PIDS = frozenset({CW_WIRED_PID, CW_RECEIVER_PID})
PIDS = {
    0x800A: "BenQ ZOWIE DW",
    0x8008: "BenQ ZOWIE U2",
    0x8006: "BenQ ZOWIE EC-CW",
    0x8005: "BenQ ZOWIE EC-CW (有线)",
}
OUT_COLLECTION = (0xFF03, 0x0000)
IN_COLLECTION = (0xFF04, 0x0000)
REPORT_OUT = 0x08
REPORT_IN = 0x09
REPORT_LEN = 16

CW_COLLECTION = (0x00FF, 0x0001)
CW_INTERFACE_NUMBER = 1
CW_REPORT_OUT = 0x00
CW_CMD_BATTERY = (0xA5, 0x03)
CW_REPORT_LEN = 65
CW_PAYLOAD_LEN = 64
CW_MV_MIN = 3000
CW_MV_MAX = 4500

READ_TIMEOUT_MS = 1200
MAX_READS = 8
MAX_DRAIN_READS = 4

_T = TypeVar("_T")

VOLTAGE_CURVE: Tuple[Tuple[int, int], ...] = (
    (4200, 100),
    (4000, 75),
    (3890, 50),
    (3760, 25),
    (3680, 10),
    (3500, 0),
)


def _as_bytes(raw: object, min_len: int) -> Optional[bytes]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < min_len:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    return bytes(raw)


def make_request() -> bytes:
    return bytes((REPORT_OUT, 0xB4, 0x15)) + bytes(REPORT_LEN - 3)


def make_cw_request() -> bytes:
    """Build the 65-byte read-only EC-CW battery query (Report ID 0x00 + A5 03)."""
    return bytes((CW_REPORT_OUT, *CW_CMD_BATTERY)) + bytes(CW_REPORT_LEN - 3)


def parse_voltage_mv(raw: object) -> Optional[int]:
    """Decode one 16-byte Report 0x09 frame into millivolts (0 = mouse not linked)."""
    buf = _as_bytes(raw, 5)
    if buf is None or buf[0] != REPORT_IN or buf[1] == 0xE6 or buf[4] != 0xC8:
        return None
    return ((buf[1] << 8) | buf[2]) * 10


def parse_cw_reply(raw: object) -> Optional[Tuple[int, Optional[int], bool]]:
    """Decode a 64B (or 65B with leading 0x00 Report ID) EC-CW reply.

    Returns `(millivolts, percent_or_None, estimated_from_voltage)` or `None` for
    malformed/out-of-range frames. `millivolts == 0` means mouse not linked.
    """
    buf = _as_bytes(raw, CW_PAYLOAD_LEN)
    if buf is None:
        return None
    if len(buf) == CW_REPORT_LEN:
        if buf[0] != CW_REPORT_OUT:
            return None
        payload = buf[1:]
    elif len(buf) == CW_PAYLOAD_LEN:
        payload = buf
    else:
        return None
    mv = int.from_bytes(payload[0:2], "little")
    raw_pct = payload[2]
    if mv == 0:
        if raw_pct != 0:
            return None
        return 0, None, False
    if not (CW_MV_MIN <= mv <= CW_MV_MAX):
        return None
    if 1 <= raw_pct <= 100:
        return mv, raw_pct, False
    if raw_pct == 0:
        return mv, voltage_to_percent(mv), True
    return None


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


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path
    if isinstance(path, str):
        return bool(path.strip()) and "\x00" not in path
    return False


def _valid_physical_parent(physical: object) -> bool:
    if not isinstance(physical, str):
        return False
    cleaned = physical.strip()
    return bool(cleaned) and not cleaned.casefold().startswith("collection:")


def _proven_out(info: dict) -> bool:
    if not isinstance(info, dict) or not _valid_path(info.get("path")):
        return False
    up = info.get("usage_page")
    usage = info.get("usage")
    out_len = info.get("output_report_length")
    sizes = info.get("output_report_sizes")
    rep = sizes.get(str(REPORT_OUT)) if isinstance(sizes, dict) else None
    return (
        type(up) is int and type(usage) is int
        and (up, usage) == OUT_COLLECTION
        and type(out_len) is int and out_len == REPORT_LEN
        and type(rep) is int and rep == REPORT_LEN
    )


def _proven_in(info: dict) -> bool:
    if not isinstance(info, dict) or not _valid_path(info.get("path")):
        return False
    up = info.get("usage_page")
    usage = info.get("usage")
    in_len = info.get("input_report_length")
    sizes = info.get("input_report_sizes")
    rep = sizes.get(str(REPORT_IN)) if isinstance(sizes, dict) else None
    return (
        type(up) is int and type(usage) is int
        and (up, usage) == IN_COLLECTION
        and type(in_len) is int and in_len == REPORT_LEN
        and type(rep) is int and rep == REPORT_LEN
    )


def _proven_cw(info: dict) -> bool:
    """Require unique if1 00FF:0001 with proven single Report ID 0 (65B IN / 65B OUT)."""
    if not isinstance(info, dict):
        return False
    iface = info.get("interface_number")
    up = info.get("usage_page")
    usage = info.get("usage")
    if type(iface) is not int or iface != CW_INTERFACE_NUMBER:
        return False
    if type(up) is not int or type(usage) is not int or (up, usage) != CW_COLLECTION:
        return False
    if not _valid_path(info.get("path")):
        return False
    in_len = info.get("input_report_length")
    out_len = info.get("output_report_length")
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    return (
        type(in_len) is int and in_len == CW_REPORT_LEN
        and type(out_len) is int and out_len == CW_REPORT_LEN
        and isinstance(in_sizes, dict) and len(in_sizes) == 1
        and type(in_sizes.get("0")) is int and in_sizes["0"] == CW_REPORT_LEN
        and isinstance(out_sizes, dict) and len(out_sizes) == 1
        and type(out_sizes.get("0")) is int and out_sizes["0"] == CW_REPORT_LEN
    )


class ZowieProvider(Provider):
    name = "zowie"

    def __init__(self):
        self._diag: List[str] = []
        self._trends: Dict[str, _VoltageTrend] = {}

    def _exchange(
        self,
        out_dev,
        in_dev,
        req: bytes,
        read_len: int,
        parser: Callable[[object], Optional[_T]],
    ) -> Optional[_T]:
        for _ in range(MAX_DRAIN_READS):
            if not in_dev.read(read_len, 1):
                break
        written = out_dev.write(req)
        if type(written) is not int or written <= 0 or written < len(req):
            self._diag.append(f"short write ({written}/{len(req)})")
            return None
        start = time.monotonic()
        if not math.isfinite(start):
            self._diag.append("non-finite monotonic clock")
            return None
        deadline = start + READ_TIMEOUT_MS / 1000
        for _ in range(MAX_READS):
            now = time.monotonic()
            if not math.isfinite(now):
                break
            rem = deadline - now
            if rem <= 0:
                break
            raw = in_dev.read(read_len, clamp_timeout_ms(rem, READ_TIMEOUT_MS))
            if not raw:
                break
            parsed = parser(raw)
            if parsed is not None:
                return parsed
        return None

    def _query_mv(self, out_path, in_path) -> Optional[int]:
        out_dev = None
        in_dev = None
        try:
            out_dev = open_hid_device(self.name, allowed_paths=(out_path,))
            in_dev = open_hid_device(self.name, allowed_paths=(in_path,))
            in_dev.open_path(in_path)
            out_dev.open_path(out_path)
            return self._exchange(out_dev, in_dev, make_request(), REPORT_LEN, parse_voltage_mv)
        except (OSError, ValueError, HidWriteBlockedError) as error:
            self._diag.append(f"hid error: {error}")
        finally:
            for dev in (out_dev, in_dev):
                if dev is not None:
                    try:
                        dev.close()
                    except (OSError, ValueError):
                        self._diag.append("close failed")
        return None

    def _query_cw(self, pid: int, path) -> Optional[Tuple[int, Optional[int], bool]]:
        dev = None
        try:
            dev = open_hid_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            res = self._exchange(dev, dev, make_cw_request(), CW_REPORT_LEN, parse_cw_reply)
            if res is None:
                self._diag.append(f"04A5:{pid:04X} no valid EC-CW reply")
            return res
        except (OSError, ValueError, HidWriteBlockedError):
            self._diag.append(f"04A5:{pid:04X} battery I/O failed")
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("close failed")
        return None

    def _poll_cw_group(self, physical: str, pid: int, group: List[dict]) -> Optional[DeviceStatus]:
        if not _valid_physical_parent(physical):
            self._diag.append(f"04A5:{pid:04X} physical parent unresolved; nothing sent")
            return None
        if any(type(d.get("product_id")) is not int for d in group) or len({d["product_id"] for d in group}) != 1:
            self._diag.append(f"04A5:{pid:04X} mixed product IDs on parent; nothing sent")
            return None
        cols = [
            d for d in group
            if type(d.get("vendor_id")) is int and d["vendor_id"] == VID
            and type(d.get("product_id")) is int and d["product_id"] == pid
            and _proven_cw(d)
        ]
        if len(cols) != 1:
            self._diag.append(f"04A5:{pid:04X} 00FF:0001 65B collection not uniquely proven; nothing sent")
            return None
        parsed = self._query_cw(pid, cols[0]["path"])
        if parsed is None:
            return None
        mv, level, estimated = parsed
        if mv == 0:
            if pid == CW_WIRED_PID:
                self._diag.append(f"04A5:{pid:04X} wired mouse not linked (0 mV)")
                return None
            return DeviceStatus(
                f"zowie:{physical}", PIDS[pid], None, False, False, self.name,
                kind="mouse", wake_on_input=True, connection_known=True,
                charging_known=False, physical_id=physical,
                verification_level="C", level_unavailable=True,
            )
        is_wired = pid == CW_WIRED_PID
        return DeviceStatus(
            f"zowie:{physical}", PIDS[pid], level, False, True, self.name,
            approx="estimated from voltage" if estimated else "",
            kind="mouse", wake_on_input=not is_wired,
            connection_known=True, charging_known=False,
            physical_id=physical, verification_level="C",
        )

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            raw_inv = hidlist.enumerate(VID)
        except OSError as error:  # pragma: no cover
            self._diag.append(f"enumerate failed: {error}")
            return []
        if not raw_inv:
            return []
        infos = [
            d for d in raw_inv
            if isinstance(d, dict)
            and (d.get("vendor_id") is None or (type(d.get("vendor_id")) is int and d["vendor_id"] == VID))
            and type(d.get("product_id")) is int
            and d["product_id"] in PIDS
        ]
        out: List[DeviceStatus] = []
        for physical, group in physical_groups(infos).items():
            pid = group[0]["product_id"]
            if pid in CW_PIDS:
                status = self._poll_cw_group(physical, pid, group)
                if status is not None:
                    out.append(status)
                continue
            outs = [d for d in group if _proven_out(d)]
            ins = [d for d in group if _proven_in(d)]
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
            trend = self._trends.setdefault(physical.casefold(), _VoltageTrend())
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

"""BETOP Zeus 2 (BTP-T9) 2.4G passive gamepad battery reader, read-only, grade C (#2882).

Protocol facts restated cleanly from BETOP Gaming Hall 1.5.0 bundled JS
(convProfile / extkeyevent_o, `devid == 1 && rid == 0x04`) and verified #2882
real hardware captures on `20BC:5073`:
- Collection `(0xFF00, 0x0002)` / `(0x00FF, 0x0002)` emits unsolicited Input
  Report `0x04` (24B on Windows, Output=16B, Feature=0B; SetOutputReport
  returns ERROR_INVALID_FUNCTION).
- Byte 1 low 3 bits (`raw[1] & 0x07`) encode the 5-entry discrete battery tier
  table `[0, 50, 80, 100, 100]`; tier `0` (`0%`) is treated as offline/asleep
  (`None`) rather than emitting a bogus online `0%` card (#4509). Bit 3 toggles
  on USB cable plug-in (`0x02` -> `0x0C`), but charging telemetry is not yet
  established across units so charging stays unknown (`None`).
- Strictly read-only passive listening (`PASSIVE_READ_ONLY_PROVIDERS`): never
  sends Output or Feature reports.
"""
from __future__ import annotations

import math
import time
from typing import Dict, List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import clamp_timeout_ms
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x20BC
PIDS: Dict[int, str] = {
    0x5073: "BETOP Zeus 2 (BTP-T9)",
    0x5075: "BETOP Zeus 2 (BTP-T9)",
}
COLLECTIONS = ((0xFF00, 0x0002), (0x00FF, 0x0002))
REPORT_ID = 0x04
LEVEL_TABLE: Tuple[int, ...] = (0, 50, 80, 100, 100)
READ_WINDOW_S = 1.5
MAX_READS = 80
READ_SLICE_MS = 100
DEFAULT_READ_LEN = 24
MAX_READ_LEN = 512


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path and bool(path.strip())
    if isinstance(path, str):
        return bool(path) and "\x00" not in path and bool(path.strip())
    return False


def _read_length_for(info: object) -> Optional[int]:
    if not isinstance(info, dict):
        return None
    in_sizes = info.get("input_report_sizes")
    if isinstance(in_sizes, dict) and str(REPORT_ID) in in_sizes:
        size = in_sizes.get(str(REPORT_ID))
        if type(size) is not int or not 2 <= size <= MAX_READ_LEN:
            return None
        return size
    length = info.get("input_report_length")
    if type(length) is int:
        if not 2 <= length <= MAX_READ_LEN:
            return None
        return length
    return DEFAULT_READ_LEN


def parse_report(raw: object) -> Optional[Tuple[int, int]]:
    """Parse one unsolicited Report 0x04 frame -> (percent, tier_code).

    Tier 0 (0%) means offline/unreported and is rejected so idle receivers never
    emit a false online 0% card or bypass idle backoff (#4509).
    """
    if (not isinstance(raw, (bytes, bytearray, list, tuple))
            or len(raw) < 2
            or any(type(b) is not int or not 0 <= b <= 255 for b in raw)):
        return None
    if raw[0] != REPORT_ID:
        return None
    code = raw[1] & 0x07
    if code == 0 or code >= len(LEVEL_TABLE):
        return None
    return LEVEL_TABLE[code], code


class BetopT9Provider(Provider):
    name = "betop_t9"

    def __init__(self):
        self._diag: List[str] = []

    def _pick(self, mine: List[dict]) -> Optional[Tuple[dict, int]]:
        matched = []
        for info in mine:
            if not isinstance(info, dict):
                continue
            up = info.get("usage_page")
            usage = info.get("usage")
            if type(up) is not int or type(usage) is not int or (up, usage) not in COLLECTIONS:
                continue
            if not _valid_path(info.get("path")):
                continue
            read_len = _read_length_for(info)
            if read_len is None:
                continue
            matched.append((info, read_len))
        if len(matched) != 1:
            self._diag.append("BETOP T9 FF00:0002 collection missing/ambiguous")
            return None
        return matched[0]

    def _listen(self, info: dict, read_len: int) -> Optional[Tuple[int, int]]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
            dev.open_path(info["path"])
            start = time.monotonic()
            deadline = start + READ_WINDOW_S if math.isfinite(start) else None
            for _ in range(MAX_READS):
                if deadline is not None:
                    now = time.monotonic()
                    if not math.isfinite(now):
                        break
                    remaining = deadline - now
                    if remaining <= 0:
                        break
                    timeout_ms = clamp_timeout_ms(remaining, READ_SLICE_MS)
                else:
                    timeout_ms = READ_SLICE_MS
                raw = dev.read(read_len, timeout_ms)
                if not raw:
                    if deadline is None:
                        break
                    continue
                parsed = parse_report(raw)
                if parsed is not None:
                    return parsed
                if deadline is None:
                    break
            self._diag.append("BETOP T9 no 0x04 battery report within passive window")
            return None
        except (OSError, ValueError, hid_guard.HidWriteBlockedError):
            self._diag.append("BETOP T9 HID read failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("BETOP T9 HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            infos = hidlist.enumerate(VID) or ()
        except OSError:
            self._diag.append("BETOP T9 enumeration failed")
            return []
        matching = [
            info for info in infos
            if isinstance(info, dict)
            and type(info.get("vendor_id")) is int and info["vendor_id"] == VID
            and type(info.get("product_id")) is int and info["product_id"] in PIDS
        ]
        if not matching:
            return []
        if any(
            not isinstance(info.get("physical_id"), str)
            or not info["physical_id"].strip()
            or "\x00" in info["physical_id"]
            or info["physical_id"].casefold().startswith("collection:")
            for info in matching
        ):
            self._diag.append("BETOP T9 physical parent unresolved")
            return []

        groups: Dict[str, List[dict]] = {}
        for info in matching:
            groups.setdefault(info["physical_id"].casefold(), []).append(info)

        out: List[DeviceStatus] = []
        for physical, mine in sorted(groups.items()):
            pid = mine[0]["product_id"]
            picked = self._pick(mine)
            if picked is None:
                continue
            info, read_len = picked
            reading = self._listen(info, read_len)
            if reading is None:
                continue
            pct, code = reading
            out.append(DeviceStatus(
                f"{self.name}:{physical}",
                PIDS[pid],
                level=pct,
                charging=False,
                online=True,
                source=self.name,
                approx=f"约 {pct}%（{code}/4 档）",
                kind="gamepad",
                physical_id=physical,
                connection_known=True,
                charging_known=None,
                verification_level="C",
                unconfirmed=True,
            ))
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

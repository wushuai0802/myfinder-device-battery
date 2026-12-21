"""ATK NearLink EVISION wireless/wired mouse battery reader (373B, FFB2:0001), Grade C.

Clean-Room implementation from official ATK HUB v3.2.35 WebHID protocol facts
(`hub.atk.pro` `useDevice` class `jr extends Mee`, `fc.power_info = 26 = 0x1A`,
`vo.BUFFER_LEN = 63`, `vo.DATA_OFFSET = 7`, `dv.createBattery`; no vendor code copied):
  - Targets exact EVISION NearLink PIDs under VID `0x373B` on collection `FFB2:0001`:
      - Wireless 8K NearLink dongles (`reportId = 0x05`):
          - `373B:108C` ATK X1 NearLink (#1972)
          - `373B:1179` ATK F1 NearLink
      - Wired 8K NearLink mice (`reportId = 0x04`):
          - `373B:108B` ATK X1 NearLink (wired)
          - `373B:1156` ATK F1 NearLink (wired)
          - `373B:11B5` ATK A9 Ultimate NearLink (wired)
  - Requires resolved native `pnp:usb\\vid_373b&pid_<pid>\\...` parent, unique `FFB2:0001`
    collection, and descriptor-proven 64-byte Input & Output report for the selected Report ID.
  - Read-only Output report (`64B` via `hid_guard.open_device()`):
      `[report_id, req_lo, 0x00, 0x1A] + [0x00] * 60`  (1 <= req_lo <= 0xFE)
    Reply (`64B` Input report on same Report ID):
      - `raw[0] == report_id`
      - `raw[1] == req_lo and raw[2] == 0x00` (exact 16-bit LE sequence match)
      - `not all(b == 0 for b in raw[1:])` (all-zero payload means mouse offline)
      - `raw[3] != 0xFF` (EVISION error code) and `raw != request` (reject echo)
      - `raw[8]` (`1 + DATA_OFFSET(7)`): battery percentage `1..100` (`0` rejected as asleep/offline)
      - `raw[9]` (`1 + DATA_OFFSET(7) + 1`): charging flag `0` (discharging) or `1` (charging)
  - Feature reports are permanently forbidden in `hid_guard.py`; never sends pairing (report 9),
    config writes, or reset commands.
"""
from __future__ import annotations

import math
import re
import time
from typing import Dict, List, Optional, Tuple

import hid_guard
from battery_hid import clamp_timeout_ms
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x373B
COLLECTION = (0xFFB2, 0x0001)
COLLECTIONS_BY_PID: Dict[int, Tuple[Tuple[int, int], ...]] = {
    0x108C: ((0xFFB3, 0x0001), (0xFFB2, 0x0001)),
    0x1179: ((0xFFB3, 0x0001), (0xFFB2, 0x0001)),
    0x108B: ((0xFFB0, 0x0001), (0xFFB2, 0x0001)),
    0x1156: ((0xFFB0, 0x0001), (0xFFB2, 0x0001)),
    0x11B5: ((0xFFB0, 0x0001), (0xFFB2, 0x0001)),
}
REPORT_LEN = 64
CMD_POWER_INFO = 0x1A
DATA_OFFSET = 7  # payload offset; with leading Report ID byte -> raw[8]=level, raw[9]=charging
READ_TIMEOUT_MS = 350
MAX_READS = 12

PIDS: Dict[int, str] = {
    0x108C: "ATK X1 NearLink",
    0x1179: "ATK F1 NearLink",
    0x108B: "ATK X1 NearLink (wired)",
    0x1156: "ATK F1 NearLink (wired)",
    0x11B5: "ATK A9 Ultimate NearLink (wired)",
}

PREFERRED_REPORT_IDS: Dict[int, Tuple[int, ...]] = {
    0x108C: (0x05,),
    0x1179: (0x05,),
    0x108B: (0x04,),
    0x1156: (0x04,),
    0x11B5: (0x04,),
}


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path
    if isinstance(path, str):
        return bool(path.strip()) and "\x00" not in path
    return False


def _valid_parent(physical: object, pid: int) -> bool:
    if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    return re.fullmatch(
        rf"pnp:usb\\vid_{VID:04x}&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?(?:&mi_[0-9a-f]{{2}})?\\[^\\\s\x00-\x1f]{{1,256}}",
        physical,
        re.I | re.ASCII,
    ) is not None


def _select_proven_report_id(info: dict, pid: int) -> Optional[int]:
    """Return a descriptor-proven 64-byte Report ID (0x05 or 0x04) for both In and Out."""
    in_max = info.get("input_report_length")
    out_max = info.get("output_report_length")
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    if (
        type(in_max) is not int
        or type(out_max) is not int
        or in_max < REPORT_LEN
        or out_max < REPORT_LEN
        or not isinstance(in_sizes, dict)
        or not isinstance(out_sizes, dict)
    ):
        return None
    for rid in PREFERRED_REPORT_IDS.get(pid, ()):
        key = str(rid)
        in_len = in_sizes.get(key)
        out_len = out_sizes.get(key)
        if type(in_len) is int and type(out_len) is int and in_len == REPORT_LEN and out_len == REPORT_LEN:
            return rid
    return None


def make_request(report_id: int, req_lo: int = 1) -> bytes:
    """Build exact 64-byte EVISION NearLink power_info Output report."""
    if type(report_id) is not int or report_id not in (0x04, 0x05):
        raise ValueError("invalid ATK NearLink report_id")
    if type(req_lo) is not int or not 1 <= req_lo <= 0xFE:
        raise ValueError("invalid ATK NearLink request sequence")
    return bytes((report_id, req_lo, 0x00, CMD_POWER_INFO)) + bytes(REPORT_LEN - 4)


def parse_reply(raw: object, *, report_id: int, req_lo: int) -> Optional[Tuple[int, bool]]:
    """Parse 64-byte Input reply -> `(level, charging)` or `None` if unmatched/offline/invalid."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != REPORT_LEN:
        return None
    if isinstance(raw, (list, tuple)) and any(type(b) is not int or not 0 <= b <= 255 for b in raw):
        return None
    try:
        buf = bytes(raw)
    except (TypeError, ValueError):
        return None
    if buf[0] != report_id:
        return None
    if buf[1] != req_lo or buf[2] != 0x00:
        return None
    # Official ATK HUB gq(raw): all-zero payload after sequence indicates mouse disconnected.
    if not any(buf[3:]):
        return None
    # EVISION command/status byte: reject 0xFF error, unrelated commands, and exact request echo.
    if buf[3] not in (0x00, CMD_POWER_INFO) or buf == make_request(report_id, req_lo):
        return None
    level = buf[1 + DATA_OFFSET]
    chg = buf[1 + DATA_OFFSET + 1]
    if not 1 <= level <= 100 or chg not in (0, 1):
        return None
    return level, bool(chg)


class AtkNearlinkProvider(Provider):
    """ATK NearLink EVISION (373B FFB2:0001) guarded read-only battery provider."""

    name = "atk_nearlink"

    def __init__(self):
        self._diag: List[str] = []
        self._seq: int = 0

    def diagnostics(self) -> List[str]:
        return list(self._diag[-6:])

    def _next_seq(self) -> int:
        self._seq = (self._seq % 0xFE) + 1
        return self._seq

    def _query_one(self, info: dict, report_id: int) -> Optional[Tuple[int, bool]]:
        req_lo = self._next_seq()
        frame = make_request(report_id, req_lo)
        path = info["path"]
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            # Drain any stale buffered input frames before issuing our single query.
            for _ in range(4):
                if not dev.read(REPORT_LEN, 1):
                    break
            written = dev.write(frame)
            if type(written) is not int or written <= 0 or written < len(frame):
                self._diag.append(f"373B:{info['product_id']:04X} short write; no retry")
                return None
            start = time.monotonic()
            if not math.isfinite(start):
                self._diag.append(f"373B:{info['product_id']:04X} non-finite monotonic clock")
                return None
            deadline = start + READ_TIMEOUT_MS / 1000.0
            for _ in range(MAX_READS):
                now = time.monotonic()
                if not math.isfinite(now):
                    break
                remaining = deadline - now
                if remaining <= 0:
                    break
                raw = dev.read(REPORT_LEN, clamp_timeout_ms(remaining, READ_TIMEOUT_MS))
                if not raw:
                    break
                parsed = parse_reply(raw, report_id=report_id, req_lo=req_lo)
                if parsed is not None:
                    return parsed
            self._diag.append(f"373B:{info['product_id']:04X} no valid battery reply (offline/asleep?)")
            return None
        except (OSError, ValueError, hid_guard.HidWriteBlockedError):
            self._diag.append(f"373B:{info['product_id']:04X} HID I/O failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        try:
            inventory = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("enumeration failed: nothing sent")
            return []
        if not inventory:
            return []

        groups: Dict[Tuple[int, str], List[dict]] = {}
        for info in inventory:
            if not isinstance(info, dict):
                continue
            vid = info.get("vendor_id")
            pid = info.get("product_id")
            up = info.get("usage_page")
            usage = info.get("usage")
            if (
                type(vid) is not int
                or type(pid) is not int
                or type(up) is not int
                or type(usage) is not int
            ):
                continue
            if vid != VID or pid not in PIDS or (up, usage) not in COLLECTIONS_BY_PID.get(pid, (COLLECTION,)):
                continue
            physical = info.get("physical_id")
            if not _valid_parent(physical, pid):
                self._diag.append(f"373B:{pid:04X} USB parent unresolved: nothing sent")
                continue
            groups.setdefault((pid, physical.casefold()), []).append(info)

        results: List[DeviceStatus] = []
        for (pid, _physical_key), candidates in sorted(groups.items()):
            proven: List[Tuple[dict, int]] = []
            for cand in candidates:
                rid = _select_proven_report_id(cand, pid)
                if rid is not None:
                    proven.append((cand, rid))
            if not proven:
                self._diag.append(f"373B:{pid:04X} 64B report 04/05 unproven: nothing sent")
                continue
            if len(proven) > 1:
                self._diag.append(f"373B:{pid:04X} ambiguous NearLink collection: nothing sent")
                continue
            info, report_id = proven[0]
            physical = info["physical_id"]
            path = info.get("path")
            if not _valid_path(path):
                self._diag.append(f"373B:{pid:04X} path unresolved: nothing sent")
                continue
            reading = self._query_one(info, report_id)
            if reading is None:
                continue
            level, charging = reading
            transport = "2.4g" if pid in (0x108C, 0x1179) else "usb"
            results.append(
                DeviceStatus(
                    key=f"{self.name}:{physical}",
                    name=PIDS[pid],
                    level=level,
                    charging=charging,
                    online=True,
                    source=self.name,
                    kind="mouse",
                    physical_id=physical,
                    connection_known=True,
                    charging_known=True,
                    verification_level="C",
                    via=transport,
                )
            )
        return results

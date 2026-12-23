"""LANGTU M8LED PRO 2.4G wireless mouse read-only battery reader (Grade C).

Protocol facts restated cleanly from official web driver reverse-engineering
(device.yxt-tech.com) and 2026-12-03 real-hardware verification on B6A4:40C1
(75% verified; no third-party code copied):
- Target collection: exact B6A4:40C1, FF01:0001, Feature report ID 0x06,
  exact runtime descriptor-proven length 41 bytes (report ID + 40B payload).
- Required 3-step sequence:
  1. One read-only GetFeature(0x06, 41) seed read so the firmware synchronizes
     status reporting (hardware-verified prerequisite).
  2. One read-only SetFeature(0x06, 41B): byte[3] = 0x81 (CONNSTA_BATLEV|0x80),
     byte[4] = sequence (1..255), byte[5] = 0x00 (DistinguishID), rest 0.
     Never retried on write failure; no config/DPI/lighting/reset commands.
  3. Settle wait (>=300 ms) followed by GetFeature(0x06, 41):
     byte[0] == 0x06, byte[3] == 0x81, level = byte[10] & 0x7F (1..100;
     0 indicates idle/sleeping mouse and produces no card).
- Charging semantics are not yet hardware-verified -> charging_known=False.
"""
from __future__ import annotations

import threading
import time
from typing import Dict, List, Optional

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0xB6A4
LINGBAO_M8_WIRELESS_PID = 0x4001
LINGBAO_M8_WIRED_PID = 0x4000
LINGBAO_M8_PIDS = frozenset((LINGBAO_M8_WIRELESS_PID, LINGBAO_M8_WIRED_PID))
PIDS: Dict[int, str] = {
    0x4000: "凌豹 M8",
    0x4001: "凌豹 M8",
    0x40C1: "狼途 M8LED PRO",
    0x4101: "SXS W910",
}
SXS_W910_PID = 0x4101
COLLECTION = (0xFF01, 0x0001)
REPORT_ID = 0x06
REPORT_LEN = 41
CMD_CONNSTA_BATLEV = 0x81
SETTLE_S = 0.30
LINGBAO_M8_SETTLE_S = 0.08
RETRY_WAIT_S = 0.05
MAX_READS = 2

_seq_lock = threading.Lock()
_seq_val = 0


def _next_seq() -> int:
    global _seq_val
    with _seq_lock:
        _seq_val = (_seq_val % 255) + 1
        return _seq_val


def make_request(seq: int, pid: int = 0x40C1) -> List[int]:
    if type(seq) is not int or not 1 <= seq <= 255:
        raise ValueError("invalid sequence byte")
    buf = [0] * REPORT_LEN
    buf[0] = REPORT_ID
    if pid == SXS_W910_PID:
        buf[2] = 0x01
        buf[3] = CMD_CONNSTA_BATLEV
        buf[4] = seq
        buf[8] = 0x03
    elif pid in LINGBAO_M8_PIDS:
        buf[3] = CMD_CONNSTA_BATLEV
        buf[4] = seq
        buf[8] = 0x03
    else:
        buf[3] = CMD_CONNSTA_BATLEV
        buf[4] = seq
        buf[5] = 0x00
    return buf


def parse_reply(raw: object, *, pid: int = 0x40C1, seq: Optional[int] = None) -> Optional[int]:
    """Return battery percentage (1..100) from a 41-byte Feature 0x06 reply, else None."""
    if (not isinstance(raw, (bytes, bytearray, list, tuple))
            or len(raw) != REPORT_LEN
            or any(type(b) is not int or not 0 <= b <= 255 for b in raw)):
        return None
    if raw[0] != REPORT_ID or raw[3] != CMD_CONNSTA_BATLEV:
        return None
    if pid == SXS_W910_PID:
        if raw[2] != 0x01 or raw[8] != 0x03 or raw[9] != 0x01:
            return None
        if seq is not None and raw[4] != seq:
            return None
    elif pid == LINGBAO_M8_WIRELESS_PID:
        if raw[9] == 0:
            return None
    level = raw[10] & 0x7F
    if not 1 <= level <= 100:
        return None
    return level


def _feature_proven(info: dict) -> bool:
    feat_len = info.get("feature_report_length")
    sizes = info.get("feature_report_sizes")
    if type(feat_len) is not int or feat_len != REPORT_LEN:
        return False
    if sizes is None:
        return True
    return (
        isinstance(sizes, dict)
        and type(sizes.get(str(REPORT_ID))) is int
        and sizes.get(str(REPORT_ID)) == REPORT_LEN
    )


class LangtuM8LedProvider(Provider):
    name = "langtu_m8led"

    def __init__(self):
        self._diag: List[str] = []

    def _pick(self, mine: List[dict]) -> Optional[dict]:
        candidates = [
            info for info in mine
            if (info.get("usage_page"), info.get("usage")) == COLLECTION
            and isinstance(info.get("path"), (bytes, str))
            and info.get("path")
            and _feature_proven(info)
        ]
        if len(candidates) != 1:
            self._diag.append("M8LED FF01:0001 Feature 0x06 (41B) collection missing or ambiguous")
            return None
        return candidates[0]

    def _query(self, info: dict) -> Optional[tuple[int, bool]]:
        pid = info.get("product_id", 0x40C1)
        dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
        try:
            dev.open_path(info["path"])
            # Hardware-verified prerequisite for M8LED: seed GetFeature read synchronizes state.
            if pid != SXS_W910_PID and pid not in LINGBAO_M8_PIDS:
                try:
                    dev.get_feature_report(REPORT_ID, REPORT_LEN)
                except OSError:
                    self._diag.append("M8LED seed GetFeature failed; proceeding cautiously")
            seq = _next_seq()
            req = make_request(seq, pid=pid)
            written = dev.send_feature_report(req)
            if type(written) is not int or written <= 0 or written < len(req):
                self._diag.append("M8LED SetFeature query short/failed; no retry")
                return None
            if pid in LINGBAO_M8_PIDS:
                settle = LINGBAO_M8_SETTLE_S
                reads = 4
            elif pid == SXS_W910_PID:
                settle = RETRY_WAIT_S
                reads = 4
            else:
                settle = SETTLE_S
                reads = MAX_READS
            time.sleep(settle)
            for attempt in range(reads):
                if attempt > 0:
                    time.sleep(RETRY_WAIT_S)
                raw = dev.get_feature_report(REPORT_ID, REPORT_LEN)
                if not raw or list(raw) == req:
                    continue
                level = parse_reply(raw, pid=pid, seq=seq)
                if level is not None:
                    if pid == LINGBAO_M8_WIRED_PID:
                        return level, True
                    if pid in (SXS_W910_PID, LINGBAO_M8_WIRELESS_PID):
                        return level, bool(raw[10] & 0x80)
                    return level, False
            self._diag.append("M8LED no valid battery reply (mouse may be asleep)")
            return None
        except (OSError, ValueError):
            self._diag.append("M8LED HID I/O failed")
            return None
        finally:
            try:
                dev.close()
            except OSError:
                self._diag.append("M8LED HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            infos = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("M8LED enumeration failed")
            return []
        matching = [
            info for info in infos
            if info.get("vendor_id") == VID and info.get("product_id") in PIDS
        ]
        if not matching:
            return []
        if any(
            not isinstance(info.get("physical_id"), str)
            or not info["physical_id"]
            or info["physical_id"].startswith("collection:")
            for info in matching
        ):
            self._diag.append("M8LED physical parent unresolved")
            return []

        groups: Dict[str, List[dict]] = {}
        for info in matching:
            groups.setdefault(info["physical_id"], []).append(info)

        out: List[DeviceStatus] = []
        for physical, mine in sorted(groups.items()):
            info = self._pick(mine)
            if info is None:
                continue
            reading = self._query(info)
            if reading is None:
                continue
            level, charging = reading
            pid = info["product_id"]
            out.append(DeviceStatus(
                f"{self.name}:{physical}",
                PIDS[pid],
                level=level,
                charging=charging,
                online=True,
                source=self.name,
                kind="mouse",
                physical_id=physical,
                connection_known=True,
                charging_known=(pid == SXS_W910_PID or pid in LINGBAO_M8_PIDS),
                wake_on_input=(pid == LINGBAO_M8_WIRELESS_PID),
                verification_level="C",
            ))
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

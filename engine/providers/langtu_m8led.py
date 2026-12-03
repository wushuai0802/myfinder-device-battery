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

from . import hidlist
from .base import DeviceStatus, Provider

VID = 0xB6A4
PIDS: Dict[int, str] = {
    0x40C1: "狼途 M8LED PRO",
}
COLLECTION = (0xFF01, 0x0001)
REPORT_ID = 0x06
REPORT_LEN = 41
CMD_CONNSTA_BATLEV = 0x81
SETTLE_S = 0.30
RETRY_WAIT_S = 0.05
MAX_READS = 2

_seq_lock = threading.Lock()
_seq_val = 0


def _next_seq() -> int:
    global _seq_val
    with _seq_lock:
        _seq_val = (_seq_val % 255) + 1
        return _seq_val


def make_request(seq: int) -> List[int]:
    if type(seq) is not int or not 1 <= seq <= 255:
        raise ValueError("invalid sequence byte")
    buf = [0] * REPORT_LEN
    buf[0] = REPORT_ID
    buf[3] = CMD_CONNSTA_BATLEV
    buf[4] = seq
    buf[5] = 0x00
    return buf


def parse_reply(raw: object) -> Optional[int]:
    """Return battery percentage (1..100) from a 41-byte Feature 0x06 reply, else None."""
    if (not isinstance(raw, (bytes, bytearray, list, tuple))
            or len(raw) != REPORT_LEN
            or any(type(b) is not int or not 0 <= b <= 255 for b in raw)):
        return None
    if raw[0] != REPORT_ID or raw[3] != CMD_CONNSTA_BATLEV:
        return None
    level = raw[10] & 0x7F
    if not 1 <= level <= 100:
        return None
    return level


def _feature_proven(info: dict) -> bool:
    feat_len = info.get("feature_report_length")
    sizes = info.get("feature_report_sizes")
    return (
        type(feat_len) is int
        and feat_len == REPORT_LEN
        and isinstance(sizes, dict)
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

    def _query(self, info: dict) -> Optional[int]:
        dev = hid.device()
        try:
            dev.open_path(info["path"])
            # Hardware-verified prerequisite: seed GetFeature read synchronizes state.
            try:
                dev.get_feature_report(REPORT_ID, REPORT_LEN)
            except OSError:
                self._diag.append("M8LED seed GetFeature failed; proceeding cautiously")
            req = make_request(_next_seq())
            if dev.send_feature_report(req) != len(req):
                self._diag.append("M8LED SetFeature query short/failed; no retry")
                return None
            time.sleep(SETTLE_S)
            for attempt in range(MAX_READS):
                if attempt > 0:
                    time.sleep(RETRY_WAIT_S)
                raw = dev.get_feature_report(REPORT_ID, REPORT_LEN)
                if not raw or list(raw) == req:
                    continue
                level = parse_reply(raw)
                if level is not None:
                    return level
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
            level = self._query(info)
            if level is None:
                continue
            out.append(DeviceStatus(
                f"{self.name}:{physical}",
                PIDS[info["product_id"]],
                level=level,
                charging=False,
                online=True,
                source=self.name,
                kind="mouse",
                physical_id=physical,
                connection_known=True,
                charging_known=False,
                verification_level="C",
            ))
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

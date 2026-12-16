"""VGN F1 (25A7:FA7C Compx) split Feature 08 -> Input 09 battery reader (Grade C).

Protocol facts referenced cleanly from ferloom/Wireless-Device-Battery-Monitor
(GPL-3.0, src/drivers/dareu_em901x.rs; no upstream code copied) and corroborated
by MyFinder user diagnostic #2203 (25A7:FA7C, manufacturer "Compx", product
"VGN F1", MI_01 Col07 FF02:0002 Feature 0x08 = 17B + MI_01 Col05 FF01:0000
Input 0x09 = 17B):
- Strictly requires exact VID:PID 25A7:FA7C, manufacturer_string == "Compx",
  product_string == "VGN F1", and a resolved USB parent so unrelated mice
  sharing 25A7:FA7C (e.g. Pulsar Areson) are never opened.
- Sends only the 17-byte read-only CompX battery Feature Report `08 04 ... 49`
  (sum == 0x55) on proven FF02:0002 via `hid_guard.open_device(hid)`.
- Reads 17-byte Input Report `09 04 00 ...` on sibling proven FF01:0000,
  requiring `sum(raw) & 0xFF == 0x55`, `1 <= raw[6] <= 100` (0 rejected as
  asleep), and `charging = (raw[7] != 0)`.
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

import hid_guard
from battery_hid import MAX_READS, READ_TIMEOUT_MS, clamp_timeout_ms
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x25A7
PID = 0xFA7C
PIDS = {
    PID: "VGN F1",
}
IDENTITY = ("Compx", "VGN F1")
PARENT_RE = re.compile(r"pnp:usb\\vid_25a7&pid_fa7c(?:&rev_[0-9a-f]{4})?\\[^\\\x00-\x1f\s]{1,256}", re.I | re.ASCII)
TX_COLLECTION = (0xFF02, 0x0002)
RX_COLLECTION = (0xFF01, 0x0000)
REPORT_LEN = 17
REQUEST_FRAME = bytes((0x08, 0x04)) + bytes(14) + bytes((0x49,))


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path and bool(path.strip())
    if isinstance(path, str):
        return bool(path) and "\x00" not in path and bool(path.strip())
    return False


def is_candidate_info(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    return (
        type(vid) is int and vid == VID
        and type(pid) is int and pid == PID
        and type(info.get("manufacturer_string")) is str and info["manufacturer_string"] == IDENTITY[0]
        and type(info.get("product_string")) is str and info["product_string"] == IDENTITY[1]
    )


def _reported_sizes(info: object, direction: str) -> Optional[dict]:
    if not isinstance(info, dict):
        return None
    maximum = info.get(direction + "_report_length")
    sizes = info.get(direction + "_report_sizes")
    if (type(maximum) is int and 0 <= maximum <= 4096 and isinstance(sizes, dict)
            and all(type(n) is int and 2 <= n <= maximum for n in sizes.values())
            and max(sizes.values(), default=0) == maximum):
        return sizes
    return None


def make_request() -> bytes:
    return REQUEST_FRAME


def parse_reply(reply: object) -> Optional[Tuple[int, bool]]:
    if (not isinstance(reply, (bytes, bytearray, list, tuple))
            or len(reply) != REPORT_LEN
            or any(type(b) is not int or not 0 <= b <= 255 for b in reply)):
        return None
    raw = bytes(reply)
    if (raw[0] != 0x09 or raw[1] != 0x04 or raw[2] != 0x00
            or (sum(raw) & 0xFF) != 0x55
            or not 1 <= raw[6] <= 100):
        return None
    return raw[6], raw[7] != 0


class VgnF1CompxProvider(Provider):
    name = "vgn_f1_compx"
    kind = "mouse"

    def __init__(self):
        self._diag: List[str] = []

    def _pick_pair(self, infos: List[dict]) -> Optional[Tuple[dict, dict]]:
        def _is_col(info, target):
            if not isinstance(info, dict):
                return False
            up = info.get("usage_page")
            usage = info.get("usage")
            return type(up) is int and type(usage) is int and (up, usage) == target

        txs = [i for i in infos if _is_col(i, TX_COLLECTION)]
        rxs = [i for i in infos if _is_col(i, RX_COLLECTION)]
        if len(txs) != 1 or len(rxs) != 1:
            self._diag.append("VGN F1 split collections missing or ambiguous: nothing sent")
            return None
        tx, rx = txs[0], rxs[0]
        parent = tx.get("physical_id")
        rx_parent = rx.get("physical_id")
        tx_path = tx.get("path")
        rx_path = rx.get("path")
        if (not is_candidate_info(tx) or not is_candidate_info(rx)
                or not isinstance(parent, str) or PARENT_RE.fullmatch(parent) is None
                or not isinstance(rx_parent, str) or rx_parent.casefold() != parent.casefold()
                or not _valid_path(tx_path) or not _valid_path(rx_path) or tx_path == rx_path):
            self._diag.append("VGN F1 receiver identity unproven: nothing sent")
            return None
        feat = _reported_sizes(tx, "feature")
        inp = _reported_sizes(rx, "input")
        if (not feat or feat.get("8") != REPORT_LEN or tx.get("feature_report_length") != REPORT_LEN
                or not inp or inp.get("9") != REPORT_LEN or rx.get("input_report_length") != REPORT_LEN):
            self._diag.append("VGN F1 Feature 08 / Input 09 lengths unproven: nothing sent")
            return None
        return tx, rx

    def _query_pair(self, tx_info: dict, rx_info: dict) -> Optional[Tuple[int, bool]]:
        allowed = (tx_info["path"], rx_info["path"])
        tx = None
        rx = None
        try:
            tx = hid_guard.open_device(self.name, allowed_paths=allowed)
            rx = hid_guard.open_device(self.name, allowed_paths=allowed)
            tx.open_path(tx_info["path"])
            rx.open_path(rx_info["path"])
            for _ in range(MAX_READS):
                if not rx.read(REPORT_LEN, 1):
                    break
            else:
                self._diag.append("VGN F1 receive queue busy: nothing sent")
                return None
            request = make_request()
            written = tx.send_feature_report(request)
            if type(written) is not int or written <= 0 or written < len(request):
                self._diag.append("VGN F1 feature query failed; no retry")
                return None
            start = time.monotonic()
            deadline = start + READ_TIMEOUT_MS / 1000.0 if math.isfinite(start) else None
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
                raw = rx.read(REPORT_LEN, timeout_ms)
                if not raw:
                    break
                parsed = parse_reply(raw)
                if parsed is not None:
                    return parsed
                if deadline is None:
                    break
            self._diag.append("VGN F1 no valid battery reply; connection unknown")
            return None
        except (OSError, ValueError, hid_guard.HidWriteBlockedError):
            self._diag.append("VGN F1 HID I/O failed; connection unknown")
            return None
        finally:
            for handle in (rx, tx):
                if handle is None:
                    continue
                try:
                    handle.close()
                except (OSError, ValueError):
                    self._diag.append("HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID) or ()
        except OSError:
            self._diag.append("VGN F1 enumeration failed: nothing sent")
            return []
        groups: Dict[str, List[dict]] = {}
        for info in inventory:
            if not is_candidate_info(info):
                continue
            parent = info.get("physical_id")
            if not isinstance(parent, str) or PARENT_RE.fullmatch(parent) is None:
                self._diag.append("VGN F1 USB parent unresolved: nothing sent")
                continue
            groups.setdefault(parent.casefold(), []).append(info)
        result: List[DeviceStatus] = []
        for physical, infos in sorted(groups.items()):
            pair = self._pick_pair(infos)
            if pair is None:
                continue
            reading = self._query_pair(*pair)
            if reading is not None:
                level, charging = reading
                result.append(DeviceStatus(
                    f"{self.name}:{physical}", PIDS[PID], level, charging, True, self.name,
                    kind=self.kind, physical_id=physical,
                    connection_known=True, charging_known=True,
                    verification_level="C",
                ))
        return result

    def diagnostics(self) -> List[str]:
        return list(self._diag)

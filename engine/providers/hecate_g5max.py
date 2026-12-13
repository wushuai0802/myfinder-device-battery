"""Edifier HECATE G5 Max wireless / dock / v2 / wired headset battery reader (Grade C).

Protocol facts restated cleanly from official HECATE 1.2.0 app
(Connecter_G5Max::TryHandleDeviceParam, corroborated via battery-hub@577c5991 MIT;
no third-party code copied) and MyFinder user diagnostics #201/#211/#221/#892/#896/
#1077/#1108/#1181/#1188/#1359/#1400:
- Wireless receivers/docks expose 3-5 FF02:0002 collections; only the exact device
  control collection declares Report ID 0xD0 (208) on both input (>=8B) and output
  (>=5B). Wired cables declare Report ID 0xE0 (224).
- Sends one read-only battery query `[report, 0x35, 0xBB, 0x01, 0x00]` zero-padded
  to the runtime descriptor-proven output report length.
- As a silent-batch fallback (#2886), only when wireless `0xD0` returns no reply
  (neither linked=0 off nor HID error) and a cooldown (300s) has elapsed, sends
  a single zero-padded LED-wake frame `[0xED, 0x01, 0x00...]` on the unique
  0xED collection, waits 250 ms, and retries the 0xD0 battery query once.
- Reply layout: `[report, 0x35, 0xBB, payload_len (>=3), 0x00, linked, level_raw, charge_raw]`.
  For wireless `0xD0`, `linked != 1` indicates headset off/disconnected.
  `level` accepts raw `1..100` only (no modulo wrap); when `payload_len >= 4`,
  `charging = (charge_raw in (0, 1, 2) and charge_raw == 1)`.
"""
from __future__ import annotations

import time
from typing import Dict, List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x35BB
WIRELESS_PIDS = frozenset({0xA00B, 0xA226, 0xA228, 0xA22B, 0xA22D, 0xA23F})
WIRED_PIDS = frozenset({0xA211, 0xA229, 0xA22C, 0xA23E})
PIDS: Dict[int, str] = {
    0xA00B: "HECATE G5 Max",
    0xA226: "HECATE G3 Max",
    0xA228: "HECATE G5 Max 底座版",
    0xA22B: "HECATE G3 Max 底座版",
    0xA22C: "HECATE G4 Max 底座版",
    0xA22D: "HECATE G4 Max 底座版",
    0xA23F: "HECATE G5 Max V2",
    0xA211: "HECATE G5 Max",
    0xA229: "HECATE G5 Max 底座版",
    0xA23E: "HECATE G5 Max V2",
}

COLLECTION = (0xFF02, 0x0002)
REPORT_WIRELESS = 0xD0
REPORT_WIRED = 0xE0
WAKE_REPORT_ID = 0xED
MIN_OUTPUT_BYTES = 5
MIN_WAKE_OUTPUT_BYTES = 2
MIN_INPUT_BYTES = 8
MAX_REPORT_BYTES = 512
READ_TIMEOUT_MS = 400
MAX_READS = 8
WAKE_DELAY_S = 0.25
WAKE_COOLDOWN_S = 300.0


def report_id_for_pid(pid: int) -> Optional[int]:
    if pid in WIRELESS_PIDS:
        return REPORT_WIRELESS
    if pid in WIRED_PIDS:
        return REPORT_WIRED
    return None


def make_request(report_id: int, out_length: int) -> List[int]:
    if report_id not in (REPORT_WIRELESS, REPORT_WIRED):
        raise ValueError("unexpected HECATE report ID")
    if type(out_length) is not int or not MIN_OUTPUT_BYTES <= out_length <= MAX_REPORT_BYTES:
        raise ValueError("unproven HECATE output report length")
    return [report_id, 0x35, 0xBB, 0x01, 0x00] + [0] * (out_length - MIN_OUTPUT_BYTES)


def make_wake_request(out_length: int) -> List[int]:
    if type(out_length) is not int or not MIN_WAKE_OUTPUT_BYTES <= out_length <= MAX_REPORT_BYTES:
        raise ValueError("unproven HECATE wake output report length")
    return [WAKE_REPORT_ID, 0x01] + [0] * (out_length - MIN_WAKE_OUTPUT_BYTES)


def parse_reply(raw: object, report_id: int, expected_length: int) -> Optional[Tuple[Optional[int], bool, bool]]:
    """Parse one HECATE reply.

    Returns:
      - (level, charging, charging_known) for a valid battery reading
      - (None, False, False) when wireless receiver explicitly reports headset off
      - None for unrelated / echoed / malformed frames
    """
    if (not isinstance(raw, (bytes, bytearray, list, tuple))
            or len(raw) < MIN_INPUT_BYTES
            or len(raw) != expected_length
            or any(type(b) is not int or not 0 <= b <= 255 for b in raw)):
        return None
    if raw[0] != report_id or raw[1] != 0x35 or raw[2] != 0xBB:
        return None
    payload_len = raw[3]
    if payload_len < 3 or raw[4] != 0x00:
        return None
    if report_id == REPORT_WIRELESS and raw[5] != 1:
        return None, False, False
    level = raw[6]
    if not 1 <= level <= 100:
        return None
    if payload_len >= 4 and raw[7] in (0, 1, 2):
        return level, (raw[7] == 1), True
    return level, False, False


def _proven_lengths(info: dict, report_id: int) -> Optional[Tuple[int, int]]:
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    key = str(report_id)
    if not isinstance(in_sizes, dict) or not isinstance(out_sizes, dict):
        return None
    in_len = in_sizes.get(key)
    out_len = out_sizes.get(key)
    if (type(in_len) is not int or not MIN_INPUT_BYTES <= in_len <= MAX_REPORT_BYTES
            or type(out_len) is not int or not MIN_OUTPUT_BYTES <= out_len <= MAX_REPORT_BYTES):
        return None
    return in_len, out_len


class HecateG5MaxProvider(Provider):
    name = "hecate_g5max"

    def __init__(self):
        self._diag: List[str] = []
        self._last_wake: Dict[str, float] = {}

    def _pick(self, mine: List[dict], report_id: int) -> Optional[Tuple[dict, int, int]]:
        matched = []
        for info in mine:
            if (info.get("usage_page"), info.get("usage")) != COLLECTION:
                continue
            path = info.get("path")
            if not isinstance(path, (bytes, str)) or not path:
                continue
            lengths = _proven_lengths(info, report_id)
            if lengths is not None:
                matched.append((info, lengths[0], lengths[1]))
        if len(matched) != 1:
            self._diag.append("HECATE G5Max 0x%02X collection missing/ambiguous" % report_id)
            return None
        return matched[0]

    def _pick_wake(self, mine: List[dict]) -> Optional[Tuple[dict, int]]:
        matched = []
        key = str(WAKE_REPORT_ID)
        for info in mine:
            if (info.get("usage_page"), info.get("usage")) != COLLECTION:
                continue
            path = info.get("path")
            if not isinstance(path, (bytes, str)) or not path:
                continue
            out_sizes = info.get("output_report_sizes")
            if not isinstance(out_sizes, dict):
                continue
            out_len = out_sizes.get(key)
            if type(out_len) is int and MIN_WAKE_OUTPUT_BYTES <= out_len <= MAX_REPORT_BYTES:
                matched.append((info, out_len))
        if len(matched) != 1:
            return None
        return matched[0]

    def _exchange(self, info: dict, report_id: int, in_len: int, out_len: int) -> Tuple[str, Optional[Tuple[int, bool, bool]]]:
        dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
        try:
            dev.open_path(info["path"])
            req = make_request(report_id, out_len)
            if dev.write(req) != len(req):
                self._diag.append("HECATE G5Max battery query write short/failed")
                return "error", None
            deadline = time.monotonic() + READ_TIMEOUT_MS / 1000.0
            for _ in range(MAX_READS):
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                raw = dev.read(in_len, max(1, int(remaining * 1000)))
                if not raw:
                    break
                parsed = parse_reply(raw, report_id, in_len)
                if parsed is not None:
                    if parsed[0] is None:
                        return "off", None
                    return "ok", parsed
            return "silent", None
        except (OSError, ValueError):
            self._diag.append("HECATE G5 Max HID I/O failed")
            return "error", None
        finally:
            try:
                dev.close()
            except OSError:
                self._diag.append("HECATE G5 Max HID handle close failed")

    def _send_wake(self, wake_info: dict, wake_out_len: int) -> bool:
        dev = hid_guard.open_device(self.name, allowed_paths=(wake_info["path"],))
        try:
            dev.open_path(wake_info["path"])
            req = make_wake_request(wake_out_len)
            return dev.write(req) == len(req)
        except (OSError, ValueError):
            return False
        finally:
            try:
                dev.close()
            except OSError:
                self._diag.append("HECATE G5 Max HID handle close failed")

    def _query(
        self,
        info: dict,
        report_id: int,
        in_len: int,
        out_len: int,
        *,
        mine: Optional[List[dict]] = None,
        physical: Optional[str] = None,
    ) -> Optional[Tuple[int, bool, bool]]:
        state, parsed = self._exchange(info, report_id, in_len, out_len)
        if state == "ok":
            return parsed
        if state != "silent":
            return None
        if report_id == REPORT_WIRELESS and mine is not None and physical is not None:
            wake = self._pick_wake(mine)
            if wake is not None:
                now = time.monotonic()
                last = self._last_wake.get(physical)
                if last is None or (now - last) >= WAKE_COOLDOWN_S:
                    wake_info, wake_out_len = wake
                    if self._send_wake(wake_info, wake_out_len):
                        self._last_wake[physical] = now
                        sleep_fn = getattr(time, "sleep", None)
                        if callable(sleep_fn):
                            sleep_fn(WAKE_DELAY_S)
                        retry_state, retry_parsed = self._exchange(info, report_id, in_len, out_len)
                        if retry_state == "ok":
                            return retry_parsed
                        if retry_state != "silent":
                            return None
        self._diag.append("HECATE G5Max no battery reply within timeout")
        return None

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            infos = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("HECATE G5 Max enumeration failed")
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
            self._diag.append("HECATE G5 Max physical parent unresolved")
            return []

        groups: Dict[str, List[dict]] = {}
        for info in matching:
            groups.setdefault(info["physical_id"], []).append(info)

        out: List[DeviceStatus] = []
        for physical, mine in sorted(groups.items()):
            pid = mine[0]["product_id"]
            report_id = report_id_for_pid(pid)
            if report_id is None:
                continue
            picked = self._pick(mine, report_id)
            if picked is None:
                continue
            info, in_len, out_len = picked
            reading = self._query(info, report_id, in_len, out_len, mine=mine, physical=physical)
            if reading is None:
                continue
            level, charging, charging_known = reading
            out.append(DeviceStatus(
                f"{self.name}:{physical}",
                PIDS[pid],
                level=level,
                charging=charging,
                online=True,
                source=self.name,
                kind="headset",
                physical_id=physical,
                connection_known=True,
                charging_known=charging_known,
                verification_level="C",
            ))
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

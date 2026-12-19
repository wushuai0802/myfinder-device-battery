"""PMO / WOB RDR keyboard battery queries from official PMOHub (pmohub.cn).

Protocol derived from official PMOHub web bundle (app/page-a4a04d6657717ec2.js,
module 79318 RDR protocol, usagePage 0xFF60, usage 0x0061, unnumbered Report ID 0)
and corroborated by Issue #1288 / #1289 real-hardware 33-byte 2.4G capture (PMO Wave75
36B0:3002 reading 89%):
- 36B0:3002: shared 2.4G receiver (Aurora 80 / PMO P75 / Wave75 / PMO 80, #1197 / #1288)
- 36B0:3004 (Aurora 80 USB), 36B0:302B (PMO P75 USB), 36B0:3009 (Wave75 USB), 36B0:3012 (PMO 80 USB)

Disjoint from rainyrt.py (which uses 257-byte passive reports on 36B0:3071/3075).
Requires resolved USB parent, unique FF60:0061, and exact bidirectional unnumbered
33-byte or 65-byte report proof (`{"0": 33}` or `{"0": 65}`). On shared receiver
36B0:3002, strictly verifies device identity via read-only `CMD_GET_DEVICEINFO` (0x12)
matching `keyboardType` in `{101, 102, 103, 151}` — or falling back to matching the
echoed `AA BB <VID LE> <PID LE>` USB ID in `frame[8:14]` against known PMO `USB_PIDS`
(e.g. `#1288` Wave75 `kb_type=0` and `#1330` P75 `kb_type=2`) — before querying
`CMD_GET_BATTERY_STATUS` (0x30), and always closes the RDR communication session with
`CMD_STOP_COMM` (0x11). `charging_known` stays `False` because `#1330` real wireless
P75 hardware returned `frame[9]=0x01` while unplugged at 100%.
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

from battery_hid import clamp_timeout_ms, report_proof_summary
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x36B0
RECEIVER_PID = 0x3002
MOON75_RECEIVER_PID = 0x2003
MOON75_PIDS = frozenset({0x2003, 0x2018})
EXCLUDED_RECEIVER_PRODUCTS = frozenset({"evo75 2.4g"})
USB_PIDS = {
    0x2018: "Moon75",
    0x3004: "PMO Aurora 80",
    0x302B: "PMO P75",
    0x3009: "PMO Wave75",
    0x3012: "PMO 80",
}
PIDS = {
    0x2003: "Moon75 2.4G",
    0x2018: "Moon75",
    0x3002: "PMO 2.4G Keyboard",
    0x3004: "PMO Aurora 80",
    0x302B: "PMO P75",
    0x3009: "PMO Wave75",
    0x3012: "PMO 80",
}
KEYBOARD_TYPES = {
    101: "PMO Aurora 80",
    102: "PMO P75",
    103: "PMO Wave75",
    151: "PMO 80",
}
COLLECTION = (0xFF60, 0x0061)
REPORT_ID = 0
REPORT_BYTES = 65
SUPPORTED_REPORT_BYTES = (33, 65)
INPUT_PAYLOAD_BYTES = 64
RDR_MAGIC = 0xAA
SUCCESS_FLAG = 0x55
CMD_START_COMM = 0x10
CMD_STOP_COMM = 0x11
CMD_GET_DEVICEINFO = 0x12
CMD_GET_BATTERY_STATUS = 0x30
BUFFER_SIZE = 56
BUFFER_SIZE_33 = 26
BATTERY_LEN = 24
READ_TIMEOUT_MS = 1000
DRAIN_TIMEOUT_MS = 1
MAX_READS = 16
MAX_DRAIN_READS = 32


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path and bool(path.strip())
    if isinstance(path, str):
        return bool(path) and "\x00" not in path and bool(path.strip())
    return False


def _valid_parent(physical: object, pid: int) -> bool:
    if type(pid) is not int or not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    return re.fullmatch(
        rf"pnp:usb\\vid_36b0&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?(?:&mi_[0-9a-f]{{2}})?\\[^\\\x00-\x1f\s]{{1,256}}",
        physical,
        re.I | re.ASCII,
    ) is not None


def is_moon75_product(product: object) -> bool:
    return isinstance(product, str) and "moon75" in product.casefold()


def matches_collection(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    up = info.get("usage_page")
    usage = info.get("usage")
    if not (
        type(vid) is int and vid == VID
        and type(pid) is int and pid in PIDS
        and type(up) is int and type(usage) is int and (up, usage) == COLLECTION
    ):
        return False
    if pid == MOON75_RECEIVER_PID and not is_moon75_product(info.get("product_string")):
        return False
    product = info.get("product_string")
    if (pid == RECEIVER_PID
            and isinstance(product, str)
            and product.strip().casefold() in EXCLUDED_RECEIVER_PRODUCTS):
        return False
    return True


def proven_report_bytes(info: object) -> Optional[int]:
    if not isinstance(info, dict):
        return None
    in_len = info.get("input_report_length")
    out_len = info.get("output_report_length")
    if (type(in_len) is not int or type(out_len) is not int
            or in_len != out_len or in_len not in SUPPORTED_REPORT_BYTES):
        return None
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    if (not isinstance(in_sizes, dict) or not isinstance(out_sizes, dict)
            or in_sizes != {"0": in_len} or out_sizes != {"0": in_len}
            or type(in_sizes.get("0")) is not int or type(out_sizes.get("0")) is not int):
        return None
    return in_len


def reports_proven(info: dict) -> bool:
    return proven_report_bytes(info) is not None


def build_request(
    cmd: int,
    offset: int = 0,
    length: int = BUFFER_SIZE,
    report_bytes: int = REPORT_BYTES,
) -> bytes:
    if cmd not in (CMD_START_COMM, CMD_STOP_COMM, CMD_GET_DEVICEINFO, CMD_GET_BATTERY_STATUS):
        raise ValueError("undocumented PMO RDR command forbidden")
    if report_bytes not in SUPPORTED_REPORT_BYTES:
        raise ValueError("unsupported PMO RDR report length")
    if report_bytes == 33 and length > BUFFER_SIZE_33:
        length = BUFFER_SIZE_33
    frame = bytearray(report_bytes)
    frame[0] = REPORT_ID
    frame[1] = RDR_MAGIC
    frame[2] = cmd
    frame[3] = offset & 0xFF
    frame[4] = (offset >> 8) & 0xFF
    frame[5] = length & 0xFF
    return bytes(frame)


def _valid_rdr_reply(
    raw: object,
    cmd: int,
    offset: int = 0,
    payload_bytes: Optional[int] = None,
) -> Optional[bytes]:
    expected_lengths = (payload_bytes,) if payload_bytes is not None else (32, 64)
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) not in expected_lengths:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    frame = bytes(raw)
    if (frame[0] != RDR_MAGIC or frame[1] != cmd
            or frame[2] != (offset & 0xFF) or frame[3] != ((offset >> 8) & 0xFF)
            or frame[7] != SUCCESS_FLAG):
        return None
    return frame


def parse_device_info_model(raw: object, payload_bytes: Optional[int] = None) -> Optional[str]:
    frame = _valid_rdr_reply(raw, CMD_GET_DEVICEINFO, offset=0, payload_bytes=payload_bytes)
    if frame is None:
        return None
    # e = frame[8:]; keyboardType = e[11] -> frame[19].
    kb_type = frame[19]
    named = KEYBOARD_TYPES.get(kb_type)
    if named is not None:
        return named
    # Some 2.4G firmwares (e.g. #1288 Wave75 with keyboardType=0 and #1330 P75
    # with keyboardType=2) do not populate the PMOHub 101..151 table, and instead
    # echo AA BB <VID LE> <PID LE> at frame[8:14] identifying the paired keyboard.
    if frame[8:10] == b"\xAA\xBB":
        echo_vid = int.from_bytes(frame[10:12], "little")
        echo_pid = int.from_bytes(frame[12:14], "little")
        if echo_vid == VID:
            return USB_PIDS.get(echo_pid)
    return None


def parse_battery_reply(raw: object, payload_bytes: Optional[int] = None) -> Optional[Tuple[int, bool]]:
    frame = _valid_rdr_reply(raw, CMD_GET_BATTERY_STATUS, offset=0, payload_bytes=payload_bytes)
    if frame is None:
        return None
    level = frame[8]
    charge = frame[9]
    if not 1 <= level <= 100:
        return None
    if charge not in (0, 1):
        return None
    return level, charge == 1


class PmoKeyboardProvider(Provider):
    name = "pmo_keyboard"

    def __init__(self):
        self._diag: List[str] = []
        # Cache verified model name (or False for rejected non-PMO 36B0:3002) until unplug.
        self._models: Dict[Tuple[str, object], Optional[object]] = {}
        self._start_failures = {}

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID) or ()
        except OSError:
            self._diag.append("PMO keyboard enumeration failed: nothing sent")
            return []

        groups = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            pid = info["product_id"]
            physical = info.get("physical_id")
            if not _valid_parent(physical, pid):
                self._diag.append("PMO USB parent unresolved: nothing sent")
                continue
            groups.setdefault((physical.casefold(), pid), []).append(info)

        seen_keys = set()
        for physical in list(self._start_failures):
            if (physical, RECEIVER_PID) not in groups:
                del self._start_failures[physical]
        result = []
        for (physical, pid), candidates in sorted(groups.items()):
            if len(candidates) != 1 or not _valid_path(candidates[0].get("path")):
                self._diag.append("PMO FF60:0061 collection missing or ambiguous: nothing sent")
                continue
            info = candidates[0]
            report_bytes = proven_report_bytes(info)
            if report_bytes is None:
                self._diag.append(
                    "PMO RDR report 0/(33|65) unproven"
                    + report_proof_summary(info, "input", include_declared=True)
                    + report_proof_summary(info, "output", include_declared=True)
                    + ": nothing sent"
                )
                continue
            key = (physical, info["path"])
            seen_keys.add(key)
            cooldown = self._start_failures.get(physical)
            now = time.monotonic()
            if cooldown and cooldown[1] == info["path"] and math.isfinite(now) and now < cooldown[2]:
                self._diag.append("未知 PMO 接收器启动查询处于冷却期")
                continue
            if cooldown and cooldown[1] != info["path"]:
                del self._start_failures[physical]
            if self._models.get(key) is False:
                self._diag.append("PMO non-matching 36B0:3002 remembered: nothing sent")
                continue
            reading = self._query_device(info["path"], pid, key, report_bytes)
            if reading is None:
                continue
            name, level, charging = reading
            result.append(DeviceStatus(
                f"{self.name}:{physical}",
                name,
                level=level,
                charging=charging,
                online=True,
                source=self.name,
                kind="keyboard",
                physical_id=physical,
                connection_known=True,
                charging_known=(pid in MOON75_PIDS),
                verification_level="C",
            ))

        for cached_key in list(self._models):
            if cached_key not in seen_keys:
                del self._models[cached_key]
        return result

    def _exchange(
        self,
        dev,
        cmd: int,
        offset: int = 0,
        length: int = BUFFER_SIZE,
        report_bytes: int = REPORT_BYTES,
    ) -> Optional[bytes]:
        payload_bytes = report_bytes - 1
        req = build_request(cmd, offset, length, report_bytes=report_bytes)
        written = dev.write(req)
        if type(written) is not int or written <= 0 or written < report_bytes:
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
            raw = dev.read(payload_bytes, timeout_ms)
            if not raw:
                break
            frame = _valid_rdr_reply(raw, cmd, offset, payload_bytes=payload_bytes)
            if frame is not None:
                return frame
            if deadline is None:
                break
        return None

    def _moon75_start_comm(self, dev, report_bytes: int) -> None:
        """Send MR HUB RDM91683 0x10 start-comm (len=0) and drain up to 3 ack/notify frames."""
        payload_bytes = report_bytes - 1
        req = build_request(CMD_START_COMM, offset=0, length=0, report_bytes=report_bytes)
        written = dev.write(req)
        if type(written) is not int or written <= 0 or written < report_bytes:
            self._diag.append("Moon75 RDR start-comm write short/failed; continuing battery query")
            return
        for _ in range(3):
            raw = dev.read(payload_bytes, 280)
            if not raw:
                break
            if len(raw) >= 2 and raw[0] == RDR_MAGIC and raw[1] in (CMD_START_COMM, 0xD0):
                break

    def _moon75_query_battery(self, dev, report_bytes: int) -> Optional[bytes]:
        """Query 0x30 battery with MR HUB 91683 0x0F -> re-send 0x10 -> retry handling."""
        payload_bytes = report_bytes - 1
        req = build_request(CMD_GET_BATTERY_STATUS, offset=0, length=BATTERY_LEN, report_bytes=report_bytes)
        for attempt in range(2):
            self._moon75_start_comm(dev, report_bytes)
            written = dev.write(req)
            if type(written) is not int or written <= 0 or written < report_bytes:
                self._diag.append("Moon75 RDR battery write short/failed")
                if attempt == 0:
                    sleeper = getattr(time, "sleep", None)
                    if callable(sleeper):
                        sleeper(0.1)
                    continue
                return None
            need_restart = False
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
                raw = dev.read(payload_bytes, timeout_ms)
                if not raw:
                    break
                frame = _valid_rdr_reply(raw, CMD_GET_BATTERY_STATUS, 0, payload_bytes=payload_bytes)
                if frame is not None:
                    return frame
                if (isinstance(raw, (bytes, bytearray, list, tuple))
                        and len(raw) >= 8 and raw[0] == RDR_MAGIC
                        and raw[1] == CMD_GET_BATTERY_STATUS and raw[7] == 0x0F):
                    need_restart = True
                    break
                if deadline is None:
                    break
            if attempt == 0:
                if not need_restart:
                    sleeper = getattr(time, "sleep", None)
                    if callable(sleeper):
                        sleeper(0.1)
                continue
        return None

    def _query_device(
        self,
        path,
        pid: int,
        key: Tuple[str, object],
        report_bytes: int = REPORT_BYTES,
    ) -> Optional[Tuple[str, int, bool]]:
        dev = None
        started = False
        payload_bytes = report_bytes - 1
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            for _ in range(MAX_DRAIN_READS):
                if not dev.read(payload_bytes, DRAIN_TIMEOUT_MS):
                    break
            if pid in MOON75_PIDS:
                bat_frame = self._moon75_query_battery(dev, report_bytes)
                if bat_frame is None:
                    self._diag.append("Moon75 RDR battery query no valid reply")
                    return None
                parsed = parse_battery_reply(bat_frame, payload_bytes=payload_bytes)
                if parsed is None:
                    self._diag.append("Moon75 RDR rejected battery reply")
                    return None
                started = True
                model_name = PIDS[pid]
                self._models[key] = model_name
                level, charging = parsed
                return model_name, level, charging
            try:
                start_reply = self._exchange(dev, CMD_START_COMM, report_bytes=report_bytes)
            except (OSError, ValueError, hid_guard.HidWriteBlockedError):
                start_reply = None
            if start_reply is None:
                self._diag.append("PMO RDR start-comm no valid reply")
                if pid == RECEIVER_PID and key not in self._models:
                    stage = self._start_failures.get(key[0], (0,))[0]
                    delay = (60, 300, 1800)[stage]
                    now_fail = time.monotonic()
                    if math.isfinite(now_fail):
                        self._start_failures[key[0]] = (min(stage + 1, 2), path, now_fail + delay)
                    self._diag.append(f"未知 PMO 接收器启动查询无回复，冷却 {delay} 秒")
                return None
            self._start_failures.pop(key[0], None)
            started = True

            model_name = self._models.get(key)
            if not isinstance(model_name, str):
                if pid == RECEIVER_PID:
                    info_frame = self._exchange(
                        dev, CMD_GET_DEVICEINFO, offset=0, length=BUFFER_SIZE, report_bytes=report_bytes
                    )
                    if info_frame is None:
                        self._diag.append("PMO RDR device-info no reply")
                        return None
                    identified = parse_device_info_model(info_frame, payload_bytes=payload_bytes)
                    if identified is None:
                        self._models[key] = False
                        self._diag.append("PMO 36B0:3002 keyboardType/USB ID not in PMO table")
                        return None
                    model_name = identified
                    self._models[key] = model_name
                else:
                    model_name = PIDS[pid]
                    self._models[key] = model_name

            bat_frame = self._exchange(
                dev, CMD_GET_BATTERY_STATUS, offset=0, length=BATTERY_LEN, report_bytes=report_bytes
            )
            if bat_frame is None:
                self._diag.append("PMO RDR battery query no valid reply")
                return None
            parsed = parse_battery_reply(bat_frame, payload_bytes=payload_bytes)
            if parsed is None:
                self._diag.append("PMO RDR rejected battery reply")
                return None
            level, charging = parsed
            return model_name, level, charging
        except (OSError, ValueError, hid_guard.HidWriteBlockedError):
            self._diag.append("PMO keyboard battery I/O failed")
            return None
        finally:
            if dev is not None:
                if started and pid != MOON75_RECEIVER_PID:
                    try:
                        stop_len = 0 if pid in MOON75_PIDS else BUFFER_SIZE
                        dev.write(build_request(CMD_STOP_COMM, length=stop_len, report_bytes=report_bytes))
                    except (OSError, ValueError, hid_guard.HidWriteBlockedError):
                        self._diag.append("PMO RDR stop-comm write failed")
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("HID handle close failed")

    def diagnostics(self) -> List[str]:
        return list(self._diag)

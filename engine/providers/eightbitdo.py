"""8BitDo Ultimate 2 / Ultimate 3 gamepad battery reader (Grade C).

Protocol sources (read-only only; never switches controller mode or writes config):
  * D-Input passive (2DC8:6012 Ultimate 2 Wireless, 2DC8:6011 Ultimate 2 BT,
    2DC8:202F Ultimate 3): SDL_hidapi_8bitdo.c (powerstate block contributed by
    8BitDo) via battery-hub@aa5a0840 controllers.js. Reads queued gamepad Input
    reports (0x01/0x03/0x04, len >= 15); byte 14 bits 0..6 = 1..100%, bit 7 =
    charging (when < 100%). Zero writes.
  * X-Input 2.4G dongle (2DC8:310B, shared PID): 8bitdo-ultimate2-linux &
    8BitDo Ultimate Software V2 via battery-hub@aa5a0840 controllers.js.
    On 0xFF7A:0x0001 (descriptor-proven Output 0x81 and Input 0x02), first sends
    read-only device-type query `81 04 00 01`, verifies reply `02 04 .. .. !=21 01`
    identifies `0x6013` (Ultimate 2 on 2.4G dongle) at bytes 22..23 LE. Only on
    exact `0x6013` proof sends read-only `81 04 21 01 00 00 06`; reply `02 04 ..
    .. 21 01` carries byte 18 (bits 0..6 = 1..100%, bit 7 = charging when < 100%).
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
from battery_hid import report_proof_summary
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x2DC8
DINPUT_PIDS = {
    0x6012: "8BitDo Ultimate 2 Wireless",
    0x6011: "8BitDo Ultimate 2 Bluetooth",
    0x202F: "8BitDo Ultimate 3",
}
XINPUT_CONFIG_PIDS = {
    0x310B: "8BitDo Ultimate 2 (2.4G)",
}
PIDS = {
    0x6012: "8BitDo Ultimate 2 Wireless",
    0x6011: "8BitDo Ultimate 2 Bluetooth",
    0x202F: "8BitDo Ultimate 3",
    0x310B: "8BitDo Ultimate 2 (2.4G)",
}

GAMEPAD_COLLECTIONS = frozenset({(0x0001, 0x0005), (0x0001, 0x0004)})
CONFIG_COLLECTION = (0xFF7A, 0x0001)

DINPUT_REPORT_IDS = frozenset({0x01, 0x03, 0x04})
CONFIG_OUT_ID = 0x81
CONFIG_IN_ID = 0x02
ULTIMATE2_DONGLE_TYPE = 0x6013

DEVICE_TYPE_PREFIX = bytes((0x81, 0x04, 0x00, 0x01))
BATTERY_QUERY_PREFIX = bytes((0x81, 0x04, 0x21, 0x01, 0x00, 0x00, 0x06))

DINPUT_READ_TIMEOUT_MS = 180
CONFIG_READ_TIMEOUT_MS = 500
MAX_READS = 16


def _valid_parent(physical: object, pid: int) -> bool:
    if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    return re.fullmatch(
        rf"pnp:(?:usb|bthenum|bthledevice|hid)\\.*vid[_&]2dc8&pid[_&]{pid:04x}.*",
        physical,
        re.I | re.ASCII,
    ) is not None


def matches_dinput(info: dict) -> bool:
    return (
        info.get("vendor_id") == VID
        and info.get("product_id") in DINPUT_PIDS
        and (info.get("usage_page"), info.get("usage")) in GAMEPAD_COLLECTIONS
    )


def matches_config(info: dict) -> bool:
    return (
        info.get("vendor_id") == VID
        and info.get("product_id") in XINPUT_CONFIG_PIDS
        and (info.get("usage_page"), info.get("usage")) == CONFIG_COLLECTION
    )


def matches_collection(info: dict) -> bool:
    return matches_dinput(info) or matches_config(info)


def config_reports_proven(info: dict) -> Optional[Tuple[int, int]]:
    """Return proven (output_len, input_len) for Report 0x81 Out / 0x02 In, else None."""
    out_sizes = info.get("output_report_sizes")
    in_sizes = info.get("input_report_sizes")
    out_max = info.get("output_report_length")
    in_max = info.get("input_report_length")
    if (not isinstance(out_sizes, dict) or not isinstance(in_sizes, dict)
            or type(out_max) is not int or type(in_max) is not int):
        return None
    out_len = out_sizes.get(str(CONFIG_OUT_ID))
    in_len = in_sizes.get(str(CONFIG_IN_ID))
    if (type(out_len) is not int or not 8 <= out_len <= 64 or out_len > out_max
            or type(in_len) is not int or not 24 <= in_len <= 64 or in_len > in_max):
        return None
    return out_len, in_len


def make_device_type_request(out_len: int) -> bytes:
    if type(out_len) is not int or not 8 <= out_len <= 64:
        raise ValueError("invalid 8BitDo config output report length")
    return DEVICE_TYPE_PREFIX + bytes(out_len - len(DEVICE_TYPE_PREFIX))


def make_battery_request(out_len: int) -> bytes:
    if type(out_len) is not int or not 8 <= out_len <= 64:
        raise ValueError("invalid 8BitDo config output report length")
    return BATTERY_QUERY_PREFIX + bytes(out_len - len(BATTERY_QUERY_PREFIX))


def parse_dinput_battery(raw: object) -> Optional[Tuple[int, bool]]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 15:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw[:15]):
            return None
    if raw[0] not in DINPUT_REPORT_IDS:
        return None
    level = raw[14] & 0x7F
    if not 1 <= level <= 100:
        return None
    return level, (level < 100 and bool(raw[14] & 0x80))


def parse_device_type(raw: object) -> Optional[int]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 24:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw[:24]):
            return None
    if raw[0] != CONFIG_IN_ID or raw[1] != 0x04 or raw[4] == 0x21 or raw[5] != 0x01:
        return None
    return raw[22] | (raw[23] << 8)


def parse_ultimate2_battery(raw: object) -> Optional[Tuple[int, bool]]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 19:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw[:19]):
            return None
    if raw[0] != CONFIG_IN_ID or raw[1] != 0x04 or raw[4] != 0x21 or raw[5] != 0x01:
        return None
    level = raw[18] & 0x7F
    if not 1 <= level <= 100:
        return None
    return level, (level < 100 and bool(raw[18] & 0x80))


class EightBitDoProvider(Provider):
    name = "eightbitdo"
    kind = "gamepad"

    def __init__(self):
        self._diag: List[str] = []

    def _read_dinput(self, path, read_len: int) -> Optional[Tuple[int, bool]]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            deadline = time.monotonic() + DINPUT_READ_TIMEOUT_MS / 1000
            for _ in range(MAX_READS):
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                raw = dev.read(read_len, max(1, min(DINPUT_READ_TIMEOUT_MS, math.ceil(remaining * 1000))))
                if not raw:
                    break
                parsed = parse_dinput_battery(raw)
                if parsed is not None:
                    return parsed
            self._diag.append("8BitDo D-Input no battery frame")
            return None
        except (OSError, ValueError):
            self._diag.append("8BitDo D-Input read failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except OSError:
                    self._diag.append("HID handle close failed")

    def _read_ultimate2_dongle(self, path, out_len: int, in_len: int) -> Optional[Tuple[int, bool]]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            req_type = make_device_type_request(out_len)
            written = dev.write(req_type)
            if type(written) is not int or written <= 0 or written < len(req_type):
                self._diag.append("8BitDo identity query write failed")
                return None
            dev_type = None
            deadline = time.monotonic() + CONFIG_READ_TIMEOUT_MS / 1000
            for _ in range(MAX_READS):
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                raw = dev.read(in_len, max(1, min(CONFIG_READ_TIMEOUT_MS, math.ceil(remaining * 1000))))
                if not raw:
                    break
                dev_type = parse_device_type(raw)
                if dev_type is not None:
                    break
            if dev_type != ULTIMATE2_DONGLE_TYPE:
                self._diag.append("8BitDo 310B is not Ultimate 2 dongle (0x6013): battery query skipped")
                return None
            req_bat = make_battery_request(out_len)
            written = dev.write(req_bat)
            if type(written) is not int or written <= 0 or written < len(req_bat):
                self._diag.append("8BitDo battery query write failed")
                return None
            deadline = time.monotonic() + CONFIG_READ_TIMEOUT_MS / 1000
            for _ in range(MAX_READS):
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                raw = dev.read(in_len, max(1, min(CONFIG_READ_TIMEOUT_MS, math.ceil(remaining * 1000))))
                if not raw:
                    break
                parsed = parse_ultimate2_battery(raw)
                if parsed is not None:
                    return parsed
            self._diag.append("8BitDo Ultimate 2 no battery reply")
            return None
        except (OSError, ValueError):
            self._diag.append("8BitDo config I/O failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except OSError:
                    self._diag.append("HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("8BitDo enumeration failed: nothing sent")
            return []
        groups: Dict[Tuple[str, int], List[dict]] = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            pid = info["product_id"]
            physical = info.get("physical_id")
            if not _valid_parent(physical, pid):
                self._diag.append("8BitDo physical parent unresolved: nothing sent")
                continue
            groups.setdefault((physical, pid), []).append(info)

        result: List[DeviceStatus] = []
        for (physical, pid), candidates in sorted(groups.items()):
            reading = None
            if pid in DINPUT_PIDS:
                d_cols = [d for d in candidates if matches_dinput(d) and d.get("path")]
                if len(d_cols) != 1:
                    self._diag.append("8BitDo D-Input collection missing or ambiguous: nothing sent")
                    continue
                in_len = d_cols[0].get("input_report_length")
                if type(in_len) is not int or not 15 <= in_len <= 128:
                    self._diag.append("8BitDo D-Input report length unproven: nothing sent")
                    continue
                reading = self._read_dinput(d_cols[0]["path"], in_len)
            elif pid in XINPUT_CONFIG_PIDS:
                c_cols = [d for d in candidates if matches_config(d) and d.get("path")]
                if len(c_cols) != 1:
                    self._diag.append("8BitDo FF7A:0001 collection missing or ambiguous: nothing sent")
                    continue
                proven = config_reports_proven(c_cols[0])
                if proven is None:
                    self._diag.append(
                        "8BitDo report 81/02 unproven"
                        + report_proof_summary(c_cols[0], "output", include_declared=True)
                        + report_proof_summary(c_cols[0], "input", include_declared=True)
                        + ": nothing sent"
                    )
                    continue
                reading = self._read_ultimate2_dongle(c_cols[0]["path"], proven[0], proven[1])
            if reading is not None:
                level, charging = reading
                result.append(DeviceStatus(
                    f"{self.name}:{physical}",
                    PIDS[pid],
                    level,
                    charging,
                    True,
                    self.name,
                    kind="gamepad",
                    physical_id=physical,
                    connection_known=True,
                    charging_known=True,
                    verification_level="C",
                ))
        return result

    def diagnostics(self) -> List[str]:
        return list(self._diag)

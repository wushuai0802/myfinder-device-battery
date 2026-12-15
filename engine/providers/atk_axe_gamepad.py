"""Read-only battery reader for the ATK 战斧 / AXE gamepad.

Supports both the 2.4G receiver (413D:2131) and the USB wired controller
(373B:10FC).  Both expose the same FF10:0001 vendor collection and reply to
the same read-only query frames.

Protocol captured from ATK HUB 3.2.34 with USBPcap on the receiver's MI_01
vendor collection (FF10:0001):

  output report 0x80, 64 bytes: 80 F9 <seq> 00 0B <11-byte query> 00 ...
  input  report 0x81, 64 bytes: 81 F9 <seq> 00 0F <15-byte reply> 00 ...

The 15-byte reply is decoded in pure Python.  Byte 8's high nibble is the
protocol's 4-bit battery bucket code; the low nibble is not battery data.
The fixed code-to-bucket table below is the same table ATK HUB's
receiveDeviceBattery entry point applies (verified against ATK HUB 3.2.34
over the captured reply `c5 03 af 98 37 9a 30 d4 17 18 a2 5f f7 10 39`,
which is code 0x1 -> bucket 7 -> 67%).  Unknown codes are rejected rather
than guessed.  No vendor DLL is loaded, scanned or shipped.

The bucket is not a percentage: 1..4 are charging buckets, 5..8 are
discharging buckets.  ATK HUB maps the bucket with round((bucket - base) / 3
* 100), so bucket 7 becomes 67%; this reader uses the same mapping and
reproduces the HUB's displayed value.

Only the read-only query above is sent.  No configuration, lighting, remap or
state-changing command is ever written.  If the device does not answer, it is
still reported online, but the level stays unknown instead of inventing a
percentage.
"""
from __future__ import annotations

import math
import time
from typing import List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import clamp_timeout_ms
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x413D
WIRED_VID = 0x373B
WIRED_PID = 0x10FC
PIDS = frozenset((0x2131, WIRED_PID))
DEVICES = frozenset(((VID, 0x2131), (WIRED_VID, WIRED_PID)))
IDENTITIES = {
    (VID, 0x2131): "2.4G 无线手柄（413D）",
    (WIRED_VID, WIRED_PID): "ATK 战斧手柄 USB 有线",
}
_GENERIC_PRODUCT_STRINGS = frozenset({
    "controller",
    "controller (xbox 360 for windows)",
    "gamepad",
    "usb gamepad",
    "wireless controller",
    "wireless gamepad",
    "2.4g wireless receiver",
    "wireless receiver",
})
COLLECTION = (0xFF10, 0x0001)

QUERIES = (
    bytes.fromhex("66be40709c3598732ed859"),
    bytes.fromhex("643af2b7a0986b63bd97fa"),
)
REPORT_BYTES = 64
REPORT_ID_OUT = 0x80
REPORT_ID_IN = 0x81
REPLY_HEADER = 5
REPLY_PAYLOAD = 15
BATTERY_CODE_INDEX = 8

# ATK HUB 3.2.34's battery bucket table.  Values are 1..8; anything else is
# deliberately absent so a corrupt or unrelated 0x0F reply cannot be shown.
BATTERY_CODE_TO_LEVEL = {
    0x0: 3,
    0x1: 7,
    0x2: 1,
    0x5: 5,
    0x6: 2,
    0x7: 6,
    0xC: 4,
    0xD: 8,
}

CONFIRM_READS = 3
READ_WINDOW_MS = 1200
MAX_READS = 24
_sequence = 0x40


def _level_to_percent(level: int):
    """ATK HUB's bucket mapping: 1..4 charging, 5..8 discharging."""
    if 1 <= level <= 4:
        return round((level - 1) / 3 * 100), True
    if 5 <= level <= 8:
        return round((level - 5) / 3 * 100), False
    return None, None


def decode_battery_level(payload: bytes) -> Optional[int]:
    """Decode one 15-byte ATK AXE reply without any vendor binary.

    The high nibble of byte 8 is a bucket code, not a percentage.  The table is
    intentionally explicit: only codes observed in the HUB's decoder are
    accepted, so other 0x0F-length replies (for example a device-info echo)
    fail closed.
    """
    if not isinstance(payload, (bytes, bytearray)) or len(payload) != REPLY_PAYLOAD:
        return None
    code = payload[BATTERY_CODE_INDEX] >> 4
    return BATTERY_CODE_TO_LEVEL.get(code)


def _valid_path(path) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path and bool(path.strip())
    if isinstance(path, str):
        return bool(path) and "\x00" not in path and bool(path.strip())
    return False


def reports_proven(info: object) -> bool:
    """Require the exact 64-byte Output 0x80 / Input 0x81 descriptor proof."""
    if not isinstance(info, dict):
        return False
    output = info.get("output_report_sizes")
    incoming = info.get("input_report_sizes")
    if not isinstance(output, dict) or not isinstance(incoming, dict):
        return False
    out_val = output.get(str(REPORT_ID_OUT))
    in_val = incoming.get(str(REPORT_ID_IN))
    out_len = info.get("output_report_length")
    in_len = info.get("input_report_length")
    return (
        output == {str(REPORT_ID_OUT): REPORT_BYTES}
        and incoming == {str(REPORT_ID_IN): REPORT_BYTES}
        and type(out_val) is int and type(in_val) is int
        and type(out_len) is int and out_len == REPORT_BYTES
        and type(in_len) is int and in_len == REPORT_BYTES
    )


def _path_text(path) -> str:
    if isinstance(path, bytes):
        return path.decode("utf-8", "replace")
    return path if isinstance(path, str) else ""


def matches_collection(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    up = info.get("usage_page")
    usage = info.get("usage")
    return (
        type(vid) is int and type(pid) is int and (vid, pid) in DEVICES
        and type(up) is int and type(usage) is int and (up, usage) == COLLECTION
    )


def display_name(info: object) -> str:
    """Use neutral naming on shared OEM 413D:2131; keep ATK name on ATK's 373B:10FC."""
    if not isinstance(info, dict):
        return "2.4G 无线手柄（413D）"
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    identity = (vid, pid) if type(vid) is int and type(pid) is int else None
    if identity == (WIRED_VID, WIRED_PID):
        return "ATK 战斧手柄"
    raw_product = info.get("product_string")
    if isinstance(raw_product, str):
        cleaned = " ".join(raw_product.split()).strip()
        if cleaned and cleaned.casefold() not in _GENERIC_PRODUCT_STRINGS:
            return cleaned[:64]
    return IDENTITIES.get(identity, "2.4G 无线手柄（413D）")


def _next_sequence() -> int:
    global _sequence
    _sequence = _sequence % 255 + 1
    return _sequence


class AtkAxeGamepadProvider(Provider):
    name = "atk_axe_gamepad"

    def __init__(self):
        self._diag: List[str] = []

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            self._diag.append("ATK AXE gamepad: hidapi unavailable")
            return []

        try:
            inventory = []
            for vendor in (VID, WIRED_VID):
                inventory.extend(hidlist.enumerate(vendor) or ())
        except OSError:
            self._diag.append("ATK AXE gamepad enumeration failed")
            return []

        groups = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            raw_phys = info.get("physical_id")
            physical = raw_phys if isinstance(raw_phys, str) and raw_phys.strip() and "\x00" not in raw_phys else _path_text(info.get("path"))
            if not physical or not physical.strip() or "\x00" in physical:
                self._diag.append("ATK AXE gamepad collection without identity: skipped")
                continue
            groups.setdefault(physical.casefold(), []).append(info)

        result = []
        for physical, candidates in sorted(groups.items()):
            if len(candidates) != 1:
                self._diag.append("ATK AXE gamepad FF10:0001 collection ambiguous: not opened")
                continue
            info = candidates[0]
            if not reports_proven(info):
                self._diag.append(
                    "ATK AXE gamepad 64B Output 0x80 / Input 0x81 proof incomplete: not opened"
                )
                continue
            path = info.get("path")
            if not _valid_path(path):
                self._diag.append("ATK AXE gamepad collection without path: not opened")
                continue
            name = display_name(info)
            level = self._read_level(path)
            if level is None:
                self._diag.append("ATK AXE gamepad no valid battery reply within window")
                result.append(DeviceStatus(
                    f"{self.name}:{physical}", name, None,
                    online=True, source=self.name, kind="gamepad",
                    physical_id=physical, connection_known=False,
                    charging_known=False, level_unavailable=True,
                ))
                continue
            percent, charging = _level_to_percent(level)
            if percent is None:
                self._diag.append(f"ATK AXE gamepad unknown level {level}: ignored")
                continue
            result.append(DeviceStatus(
                f"{self.name}:{physical}", name, percent,
                charging=charging, online=True, source=self.name,
                kind="gamepad", physical_id=physical,
                connection_known=True, charging_known=True,
                verification_level="C", approx="coarse",
            ))
        return result

    def _query_once(self, dev, query: bytes) -> Tuple[str, Optional[int]]:
        sequence = _next_sequence()
        frame = bytes([REPORT_ID_OUT, 0xF9, sequence, 0x00, len(query)]) + query
        frame += bytes(REPORT_BYTES - len(frame))
        written = dev.write(list(frame))
        if type(written) is not int or written <= 0 or written < len(frame):
            return "write_failed", None
        start = time.monotonic()
        deadline = start + READ_WINDOW_MS / 1000 if math.isfinite(start) else None
        for _ in range(MAX_READS):
            if deadline is not None:
                now = time.monotonic()
                if not math.isfinite(now):
                    break
                remaining = deadline - now
                if remaining <= 0:
                    break
                timeout_ms = clamp_timeout_ms(remaining, READ_WINDOW_MS)
            else:
                timeout_ms = READ_WINDOW_MS
            raw = dev.read(REPORT_BYTES, timeout_ms)
            if not raw:
                if deadline is None:
                    break
                continue
            if isinstance(raw, (bytes, bytearray)):
                reply = bytes(raw)
            elif (isinstance(raw, (list, tuple))
                  and all(type(b) is int and 0 <= b <= 255 for b in raw)):
                reply = bytes(raw)
            else:
                if deadline is None:
                    break
                continue
            if len(reply) < REPLY_HEADER + REPLY_PAYLOAD:
                if deadline is None:
                    break
                continue
            if reply[0] != REPORT_ID_IN or reply[1] != 0xF9 or reply[2] != sequence:
                if deadline is None:
                    break
                continue
            if reply[4] != REPLY_PAYLOAD:
                if deadline is None:
                    break
                continue
            payload = reply[REPLY_HEADER:REPLY_HEADER + REPLY_PAYLOAD]
            # A device-info echo or clone noise frame can share 0x0F length;
            # the code table fails closed on unknown codes.
            level = decode_battery_level(payload)
            return ("ok", level) if level is not None else ("invalid_payload", None)
        return "timeout", None

    def _read_level(self, path) -> Optional[int]:
        seen_levels = set()
        for attempt in range(4):
            query = QUERIES[attempt % len(QUERIES)]
            dev = None
            try:
                dev = hid_guard.open_device(self.name, allowed_paths=(path,))
                dev.open_path(path)
                # Drop queued reports from an earlier query before sending.
                # The vendor collection is quiet, but bound the drain so a
                # chatty device can never spin here.
                for _ in range(8):
                    if not dev.read(REPORT_BYTES, 1):
                        break
                status, first = self._query_once(dev, query)
                if status == "write_failed":
                    self._diag.append("ATK AXE gamepad short/failed query write")
                    continue
                if status == "timeout":
                    continue
                if status == "invalid_payload":
                    # Reply echoed our exact sequence & 0x0F length but decoded outside
                    # the documented bucket table: fail closed immediately across the poll.
                    self._diag.append("ATK AXE gamepad inconsistent battery replies: ignored")
                    return None
                if first is None:
                    continue
                seen_levels.add(first)
                if len(seen_levels) > 1:
                    self._diag.append("ATK AXE gamepad inconsistent battery replies: ignored")
                    return None
                confirmed = True
                for _ in range(CONFIRM_READS - 1):
                    c_status, c_level = self._query_once(dev, query)
                    if c_status == "ok" and c_level == first:
                        continue
                    if c_status == "invalid_payload" or (c_status == "ok" and c_level != first):
                        self._diag.append("ATK AXE gamepad inconsistent battery replies: ignored")
                        return None
                    if c_status == "write_failed":
                        self._diag.append("ATK AXE gamepad short/failed query write")
                    confirmed = False
                    break
                if confirmed:
                    return first
            except hid_guard.HidWriteBlockedError:
                self._diag.append("ATK AXE gamepad HID guard blocked query")
                return None
            except (OSError, RuntimeError, ValueError):
                self._diag.append("ATK AXE gamepad HID open/write/read failed")
            finally:
                if dev is not None:
                    try:
                        dev.close()
                    except (OSError, ValueError):
                        self._diag.append("ATK AXE gamepad HID close failed")
        return None

    def diagnostics(self) -> List[str]:
        return list(self._diag)

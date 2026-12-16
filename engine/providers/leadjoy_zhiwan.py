"""LeadJoy Xeno Pro / TianJian Pro (4131:830A) 2.4G gamepad battery reader, Grade C.

Clean-room protocol facts derived from:
- JMechan/wirebatt (MIT, commit 1e81a5c2ea3f18dc12eb3b316b550485b4e01224):
  src/protocols/leadjoy_zhiwan.rs & src/devices/leadjoy.rs (50d0ef07f662bbdd2274784a55b3dfffb97e4eec),
  including live 4131:830A FF80 capture (`A5 1A CC ... mb=74, sb=0, cs=0 -> 66`).
- s0ng1v/Octans (GPL-3.0, commit 498c9ba7b75b4e161818599ae7f31ebab4475171):
  engine/prototable.h lines 2801-2812 & engine/family_request.c (`VAR_INDEP_LEADJOY_XENO`).
- MyFinder Issue #2765 live Windows 10 HID diagnostic (`4131:830A`, `"Hid Gamepade"`,
  `mfr="LiteEMF"`, `MI_03`, `FF80:0001`, `i:00=65/65`, `o:00=65/65`).

Hardware & safety gates:
- Exact VID:PID `4131:830A`, interface `MI_03` (`interface_number == 3`), vendor
  collection `FF80:0001`, resolved native `pnp:usb` parent, valid `mi_03` HID path,
  and proven unnumbered 65-byte Report `0x00` Input/Output caps (`{"0": 65}`).
  Standard HID collections (`MI_00`, `MI_01`, `MI_02`) and R20 standby `4131:8008`
  are strictly excluded with zero HID opens or writes.
- Read-only `zhiwan_usb` query only: drains stale input frames, then sends one
  65-byte Output Report `0x00`: `00 A5 08 CC 81 A1 63 0E 0C` + 56 zero bytes
  (MessagePack `{"c": 14}`, 8-bit wrapping sum checksum `0x0C`).
- Never sends config, LED, rumble, pairing, calibration, or reset commands.
"""
from __future__ import annotations

from dataclasses import dataclass
from datetime import datetime, timezone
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

VID = 0x4131
PIDS: Dict[int, str] = {
    0x830A: "LeadJoy 天剑 Pro / Xeno Pro",
}
INTERFACE = 3
COLLECTION = (0xFF80, 0x0001)
REPORT_ID = 0x00
REPORT_BYTES = 65
PAYLOAD_BYTES = 64

HEADER_SHORT = 0xA5
MAGIC_CC = 0xCC
CMD_GET_BATTERY = 0x0E

BATTERY_REQUEST = (
    bytes((REPORT_ID, HEADER_SHORT, 0x08, MAGIC_CC, 0x81, 0xA1, ord("c"), CMD_GET_BATTERY, 0x0C))
    + bytes(REPORT_BYTES - 9)
)

MAX_DRAIN = 16
MAX_READS = 16
READ_TIMEOUT_MS = 800
MAX_MSGPACK_DEPTH = 8

_USB_PARENT_RE = re.compile(
    r"pnp:usb\\vid_4131&pid_830a(?:&rev_[0-9a-f]{4})?\\[^\\/\s\x00-\x1f]+",
    re.I | re.ASCII,
)
_VID_TOKEN_RE = re.compile(r"(?:^|&)vid_4131(?:&|$)", re.I | re.ASCII)
_PID_TOKEN_RE = re.compile(r"(?:^|&)pid_830a(?:&|$)", re.I | re.ASCII)
_MI03_TOKEN_RE = re.compile(r"(?:^|&)mi_03(?:&|$)", re.I | re.ASCII)


@dataclass(frozen=True)
class ZhiwanReading:
    master_battery: int
    slave_battery: int
    percentage: Optional[int]
    charging: bool
    charging_known: bool
    sleeping: bool


def _valid_parent(physical: object) -> bool:
    if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    return _USB_PARENT_RE.fullmatch(physical) is not None


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        try:
            text = path.decode("utf-8")
        except UnicodeDecodeError:
            return False
    elif isinstance(path, str):
        text = path
    else:
        return False
    if not text or "\0" in text or len(text) > 1024:
        return False
    parts = text.split("#")
    if len(parts) < 3 or parts[0].lower() != r"\\?\hid":
        return False
    hw = parts[1]
    return (
        _VID_TOKEN_RE.search(hw) is not None
        and _PID_TOKEN_RE.search(hw) is not None
        and _MI03_TOKEN_RE.search(hw) is not None
    )


def matches_collection(info: object) -> bool:
    """True only for LeadJoy 4131:830A MI_03 FF80:0001 vendor HID collection."""
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    iface = info.get("interface_number")
    upage = info.get("usage_page")
    usage = info.get("usage")
    return (
        type(vid) is int
        and vid == VID
        and type(pid) is int
        and pid in PIDS
        and type(iface) is int
        and iface == INTERFACE
        and type(upage) is int
        and type(usage) is int
        and (upage, usage) == COLLECTION
    )


def reports_proven(info: object) -> bool:
    """True only when unnumbered Report 0x00 (65B Input & Output) is proven."""
    if not isinstance(info, dict):
        return False
    inp = info.get("input_report_length")
    out = info.get("output_report_length")
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    expected = {str(REPORT_ID): REPORT_BYTES}
    return (
        type(inp) is int
        and type(out) is int
        and inp == REPORT_BYTES
        and out == REPORT_BYTES
        and in_sizes == expected
        and out_sizes == expected
    )


def make_battery_request() -> bytes:
    """Return the fixed 65-byte read-only zhiwan_usb GetBatteryLevel (0x0E) request."""
    return BATTERY_REQUEST


def _read_slice(data: bytes, pos: int, count: int) -> Tuple[bytes, int]:
    end = pos + count
    if end > len(data):
        raise ValueError("truncated msgpack payload")
    return data[pos:end], end


def _read_u8(data: bytes, pos: int) -> Tuple[int, int]:
    chunk, pos = _read_slice(data, pos, 1)
    return chunk[0], pos


def _read_u16_be(data: bytes, pos: int) -> Tuple[int, int]:
    chunk, pos = _read_slice(data, pos, 2)
    return int.from_bytes(chunk, "big"), pos


def _read_u32_be(data: bytes, pos: int) -> Tuple[int, int]:
    chunk, pos = _read_slice(data, pos, 4)
    return int.from_bytes(chunk, "big"), pos


def _read_i8(data: bytes, pos: int) -> Tuple[int, int]:
    chunk, pos = _read_slice(data, pos, 1)
    return int.from_bytes(chunk, "big", signed=True), pos


def _read_i16_be(data: bytes, pos: int) -> Tuple[int, int]:
    chunk, pos = _read_slice(data, pos, 2)
    return int.from_bytes(chunk, "big", signed=True), pos


def _read_i32_be(data: bytes, pos: int) -> Tuple[int, int]:
    chunk, pos = _read_slice(data, pos, 4)
    return int.from_bytes(chunk, "big", signed=True), pos


def _decode_str(data: bytes, pos: int, count: int) -> Tuple[str, int]:
    chunk, pos = _read_slice(data, pos, count)
    return chunk.decode("utf-8"), pos


def _decode_array(data: bytes, pos: int, count: int, depth: int) -> Tuple[list, int]:
    if count > len(data) - pos:
        raise ValueError("truncated msgpack array")
    items = []
    for _ in range(count):
        val, pos = _decode_msgpack(data, pos, depth + 1)
        items.append(val)
    return items, pos


def _decode_map(data: bytes, pos: int, count: int, depth: int) -> Tuple[dict, int]:
    if count * 2 > len(data) - pos:
        raise ValueError("truncated msgpack map")
    out: dict = {}
    for _ in range(count):
        key, pos = _decode_msgpack(data, pos, depth + 1)
        val, pos = _decode_msgpack(data, pos, depth + 1)
        if not isinstance(key, (str, int, bytes, bool, type(None))) or key in out:
            raise ValueError("invalid or duplicate msgpack key")
        out[key] = val
    return out, pos


def _decode_msgpack(data: bytes, pos: int, depth: int) -> Tuple[object, int]:
    if depth > MAX_MSGPACK_DEPTH:
        raise ValueError("msgpack nesting too deep")
    marker, pos = _read_u8(data, pos)
    if marker <= 0x7F:
        return marker, pos
    if 0x80 <= marker <= 0x8F:
        return _decode_map(data, pos, marker & 0x0F, depth)
    if 0x90 <= marker <= 0x9F:
        return _decode_array(data, pos, marker & 0x0F, depth)
    if 0xA0 <= marker <= 0xBF:
        return _decode_str(data, pos, marker & 0x1F)
    if marker >= 0xE0:
        return marker - 256, pos
    if marker == 0xC0:
        return None, pos
    if marker == 0xC2:
        return False, pos
    if marker == 0xC3:
        return True, pos
    if marker == 0xC4:
        count, pos = _read_u8(data, pos)
        return _read_slice(data, pos, count)
    if marker == 0xC5:
        count, pos = _read_u16_be(data, pos)
        return _read_slice(data, pos, count)
    if marker == 0xCC:
        return _read_u8(data, pos)
    if marker == 0xCD:
        return _read_u16_be(data, pos)
    if marker == 0xCE:
        return _read_u32_be(data, pos)
    if marker == 0xD0:
        return _read_i8(data, pos)
    if marker == 0xD1:
        return _read_i16_be(data, pos)
    if marker == 0xD2:
        return _read_i32_be(data, pos)
    if marker == 0xD9:
        count, pos = _read_u8(data, pos)
        return _decode_str(data, pos, count)
    if marker == 0xDA:
        count, pos = _read_u16_be(data, pos)
        return _decode_str(data, pos, count)
    if marker == 0xDC:
        count, pos = _read_u16_be(data, pos)
        return _decode_array(data, pos, count, depth)
    if marker == 0xDE:
        count, pos = _read_u16_be(data, pos)
        return _decode_map(data, pos, count, depth)
    raise ValueError(f"unsupported msgpack marker 0x{marker:02X}")


def _decode_msgpack_root(inner: bytes) -> Optional[dict]:
    if not inner:
        return None
    try:
        root, end = _decode_msgpack(inner, 0, 0)
    except (ValueError, UnicodeDecodeError):
        return None
    if end != len(inner) or not isinstance(root, dict):
        return None
    return root


def _read_battery_field(body: dict, short_key: str, long_key: str) -> Tuple[bool, int]:
    if short_key in body:
        raw_val = body[short_key]
    elif long_key in body:
        raw_val = body[long_key]
    else:
        return True, 0
    if type(raw_val) is not int or not 0 <= raw_val <= 100:
        return False, 0
    return True, raw_val


def parse_battery_reply(raw: object) -> Optional[ZhiwanReading]:
    """Parse one zhiwan_usb `0x0E` reply frame into a validated `ZhiwanReading` or None."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)):
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    buf = bytes(raw)
    if not 5 <= len(buf) <= REPORT_BYTES:
        return None
    if len(buf) == REPORT_BYTES:
        if buf[0] != REPORT_ID:
            return None
        frame = buf[1:]
    elif buf[0] == REPORT_ID and len(buf) >= 6 and buf[1] == HEADER_SHORT:
        frame = buf[1:]
    else:
        frame = buf
    if len(frame) < 5 or frame[0] != HEADER_SHORT:
        return None
    frame_len = frame[1]
    if not 5 <= frame_len <= len(frame) or frame[2] != MAGIC_CC:
        return None
    expected_chk = sum(frame[:frame_len - 1]) & 0xFF
    if frame[frame_len - 1] != expected_chk:
        return None

    root = _decode_msgpack_root(frame[3:frame_len - 1])
    if root is None:
        return None
    cmd = root.get("c")
    if type(cmd) is not int or cmd != CMD_GET_BATTERY:
        return None
    if "e" in root:
        err = root["e"]
        if type(err) is not int or err != 0:
            return None

    if "r" in root:
        body = root["r"]
        if not isinstance(body, dict):
            return None
    elif "d" in root:
        body = root["d"]
        if not isinstance(body, dict):
            return None
    else:
        body = root

    if not any(k in body for k in ("mb", "sb", "master_battery", "slave_battery")):
        return None
    mb_ok, mb = _read_battery_field(body, "mb", "master_battery")
    sb_ok, sb = _read_battery_field(body, "sb", "slave_battery")
    if not (mb_ok and sb_ok):
        return None

    if "cs" in body:
        raw_cs = body["cs"]
        cs_present = True
    elif "is_charging" in body:
        raw_cs = body["is_charging"]
        cs_present = True
    else:
        raw_cs = None
        cs_present = False

    if cs_present:
        if type(raw_cs) is bool:
            charging = raw_cs
        elif type(raw_cs) is int and raw_cs in (0, 1):
            charging = bool(raw_cs)
        else:
            return None
        charging_known = True
    else:
        charging = False
        charging_known = False

    raw_pct = sb if 1 <= sb <= 100 else (mb if 1 <= mb <= 100 else 0)
    sleeping = raw_pct == 0 and not charging
    percentage = raw_pct if raw_pct >= 1 else None
    return ZhiwanReading(
        master_battery=mb,
        slave_battery=sb,
        percentage=percentage,
        charging=charging,
        charging_known=charging_known,
        sleeping=sleeping,
    )


class LeadJoyZhiwanProvider(Provider):
    """LeadJoy Xeno Pro / TianJian Pro (4131:830A) guarded battery reader."""

    name = "leadjoy_zhiwan"
    vid = VID
    pids = PIDS
    kind = "gamepad"

    def __init__(self):
        self._diag: List[str] = []

    def diagnostics(self) -> List[str]:
        return list(self._diag[-6:])

    def _pick(self, candidates: List[dict]) -> Optional[dict]:
        if len(candidates) != 1:
            self._diag.append("LeadJoy 4131:830A MI_03 FF80:0001 ambiguous")
            return None
        info = candidates[0]
        if not _valid_path(info.get("path")):
            self._diag.append("LeadJoy 4131:830A HID path unproven")
            return None
        if not reports_proven(info):
            failed_dir = (
                "input"
                if info.get("input_report_sizes") != {str(REPORT_ID): REPORT_BYTES}
                or info.get("input_report_length") != REPORT_BYTES
                else "output"
            )
            self._diag.append(
                "report 00 length unproven"
                + report_proof_summary(info, failed_dir, include_declared=True)
            )
            return None
        return info

    def _query(self, info: dict) -> Optional[ZhiwanReading]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
            dev.open_path(info["path"])
            for _ in range(MAX_DRAIN):
                if not dev.read(REPORT_BYTES, 1):
                    break
            written = dev.write(BATTERY_REQUEST)
            if type(written) is not int or written <= 0 or written < REPORT_BYTES:
                self._diag.append("LeadJoy 4131:830A query write failed")
                return None
            start = time.monotonic()
            if not math.isfinite(start):
                return None
            deadline = start + READ_TIMEOUT_MS / 1000.0
            for _ in range(MAX_READS):
                now = time.monotonic()
                if not math.isfinite(now):
                    break
                remaining = deadline - now
                if remaining <= 0:
                    break
                raw = dev.read(REPORT_BYTES, clamp_timeout_ms(remaining, READ_TIMEOUT_MS))
                if not raw:
                    break
                reading = parse_battery_reply(raw)
                if reading is not None:
                    return reading
            self._diag.append("LeadJoy 4131:830A no valid battery reply")
            return None
        except (OSError, ValueError, hid_guard.HidWriteBlockedError):
            self._diag.append("LeadJoy 4131:830A HID I/O failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            self._diag.append("LeadJoy 4131:830A hidapi unavailable")
            return []
        try:
            inventory = hidlist.enumerate(self.vid)
        except OSError:
            self._diag.append("LeadJoy 4131:830A enumeration failed")
            return []
        if not inventory:
            return []

        groups: Dict[Tuple[str, int], List[dict]] = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            physical = info.get("physical_id")
            if not _valid_parent(physical):
                self._diag.append("LeadJoy 4131:830A USB parent unresolved")
                continue
            groups.setdefault((physical.casefold(), info["product_id"]), []).append(info)

        out: List[DeviceStatus] = []
        for (_phys_key, pid), candidates in sorted(groups.items()):
            info = self._pick(candidates)
            if info is None:
                continue
            reading = self._query(info)
            if reading is None:
                continue
            physical = info["physical_id"]
            stamp = datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")
            if reading.sleeping:
                self._diag.append("LeadJoy 4131:830A gamepad asleep/offline")
                out.append(DeviceStatus(
                    key=f"{self.name}:{physical}",
                    name=PIDS[pid],
                    level=None,
                    charging=False,
                    online=False,
                    source=self.name,
                    kind=self.kind,
                    wake_on_input=True,
                    physical_id=physical,
                    connection_known=True,
                    charging_known=False,
                    verification_level="C",
                    level_unavailable=True,
                    unconfirmed=True,
                    queried_at_utc=stamp,
                ))
                continue
            out.append(DeviceStatus(
                key=f"{self.name}:{physical}",
                name=PIDS[pid],
                level=reading.percentage,
                charging=reading.charging,
                online=True,
                source=self.name,
                kind=self.kind,
                wake_on_input=True,
                physical_id=physical,
                connection_known=True,
                charging_known=reading.charging_known,
                verification_level="C",
                level_unavailable=(reading.percentage is None),
                unconfirmed=True,
                measured_at_utc=stamp if reading.percentage is not None else None,
                queried_at_utc=stamp,
            ))
        return out

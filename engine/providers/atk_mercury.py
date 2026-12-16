"""ATK Mercury I / M1 2.4 GHz headset receiver (373B:107C), read-only, grade C.

Protocol facts corroborated across Joule (AGPL-3.0, PR #79, hardware-verified on
receiver firmware 0005 / headset firmware 0007), TaskbarVitals (GPL-3.0), and
Wireless-Device-Battery-Monitor:
  - Target collection: 373B:107C, interface 0, FF22:0001, 64-byte Feature report 0xAA.
  - Strict two-stage safety gate before reading battery capacity:
    1. SetFeature AA 01 (64B) -> 300ms -> GetFeature 0xAA (64B): must start with
       AA 01 00 00 00 07 (headset firmware 0007). Any other firmware stops at once.
    2. SetFeature AA 03 00 01 04 01 00 FE 94 (64B) -> 300ms -> GetFeature 0xAA (64B):
       must start with AA 03 04 and carry LE u32 0x0100FE5C (power struct pointer).
    3. SetFeature AA 03 00 01 04 01 00 FE 78 (64B) -> 300ms -> GetFeature 0xAA (64B):
       must start with AA 03 04 and carry LE u32 0..100 (battery percentage).
  - Read-only queries only; no EQ, LED, pairing, reset, or firmware writes.
  - No charging bit is established; charging_known stays False.
"""
from __future__ import annotations

from datetime import datetime, timezone
import re
import time
from typing import Dict, List, Optional, Sequence, Tuple

import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x373B
PIDS = {
    0x107C: "ATK Mercury I",
}
INTERFACE_NUMBER = 0
USAGE_PAGE, USAGE = 0xFF22, 0x0001
REPORT_ID = 0xAA
REPORT_LENGTH = 64
MAILBOX_DELAY_SECONDS = 0.3

KNOWN_FIRMWARE_PREFIX = (0xAA, 0x01, 0x00, 0x00, 0x00, 0x07)
POWER_POINTER_ADDRESS = 0x0100FE94
EXPECTED_POWER_POINTER = 0x0100FE5C
CAPACITY_ADDRESS = 0x0100FE78

_USB_PARENT_RE = re.compile(
    r"pnp:usb\\vid_373b&pid_107c(?:&rev_[0-9a-f]{4})?(?:&mi_[0-9a-f]{2})?\\[^\\\s\x00-\x1f]{1,256}",
    re.I | re.ASCII,
)


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path
    if isinstance(path, str):
        return bool(path.strip()) and "\x00" not in path
    return False


def make_version_request() -> bytes:
    return bytes((REPORT_ID, 0x01)) + bytes(REPORT_LENGTH - 2)


def make_memory_request(address: int) -> bytes:
    if type(address) is not int or not 0 <= address <= 0xFFFFFFFF:
        raise ValueError("invalid ATK Mercury memory address")
    return (
        bytes((REPORT_ID, 0x03, 0x00, 0x01, 0x04))
        + address.to_bytes(4, "big", signed=False)
        + bytes(REPORT_LENGTH - 9)
    )


VERSION_REQUEST = make_version_request()
POWER_POINTER_REQUEST = make_memory_request(POWER_POINTER_ADDRESS)
CAPACITY_REQUEST = make_memory_request(CAPACITY_ADDRESS)
ALLOWED_FEATURE_FRAMES = frozenset({
    VERSION_REQUEST,
    POWER_POINTER_REQUEST,
    CAPACITY_REQUEST,
})


def _valid_parent(physical: object) -> bool:
    if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    return _USB_PARENT_RE.fullmatch(physical) is not None


def matches_collection(info: dict) -> bool:
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    iface = info.get("interface_number")
    up = info.get("usage_page")
    usage = info.get("usage")
    return (
        type(vid) is int
        and type(pid) is int
        and type(iface) is int
        and type(up) is int
        and type(usage) is int
        and vid == VID
        and pid in PIDS
        and iface == INTERFACE_NUMBER
        and (up, usage) == (USAGE_PAGE, USAGE)
    )


def reports_proven(info: dict) -> bool:
    if not isinstance(info, dict):
        return False
    sizes = info.get("feature_report_sizes")
    key = str(REPORT_ID)
    return (
        type(info.get("feature_report_length")) is int
        and info["feature_report_length"] == REPORT_LENGTH
        and isinstance(sizes, dict)
        and type(sizes.get(key)) is int
        and sizes[key] == REPORT_LENGTH
    )


def _valid_frame(raw: object) -> Optional[Tuple[int, ...]]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != REPORT_LENGTH:
        return None
    if isinstance(raw, (bytes, bytearray)):
        return tuple(raw)
    if any(type(v) is not int or not 0 <= v <= 255 for v in raw):
        return None
    return tuple(raw)


def is_known_firmware(reply: object) -> bool:
    frame = _valid_frame(reply)
    return frame is not None and frame[:len(KNOWN_FIRMWARE_PREFIX)] == KNOWN_FIRMWARE_PREFIX


def parse_memory_value(reply: object) -> Optional[int]:
    frame = _valid_frame(reply)
    if frame is None or frame[:3] != (REPORT_ID, 0x03, 0x04):
        return None
    return int.from_bytes(bytes(frame[3:7]), "little", signed=False)


def _device_name(info: dict) -> str:
    product = info.get("product_string")
    if isinstance(product, str):
        cleaned = product.strip()
        if cleaned and len(cleaned) <= 64 and cleaned.isprintable():
            return cleaned
    return PIDS[info["product_id"]]


class AtkMercuryProvider(Provider):
    name = "atk_mercury"
    vid, pids = VID, PIDS
    kind = "headset"

    def __init__(self, *, sleeper=None):
        self._diag: List[str] = []
        self._sleep = sleeper or time.sleep
        # Cache firmware verdict per (physical, path) until receiver removal so
        # unsupported firmware versions do not receive repeated mailbox queries.
        self._firmware_ok: Dict[Tuple[str, object], bool] = {}

    def _mailbox(self, dev, request: bytes) -> Optional[Tuple[int, ...]]:
        sent = dev.send_feature_report(request)
        if type(sent) is not int or sent <= 0 or sent < REPORT_LENGTH:
            return None
        self._sleep(MAILBOX_DELAY_SECONDS)
        return _valid_frame(dev.get_feature_report(REPORT_ID, REPORT_LENGTH))

    def _query(self, path, physical: str) -> Optional[int]:
        cache_key = (physical, path)
        fw_ok = self._firmware_ok.get(cache_key)
        if fw_ok is False:
            self._diag.append("ATK Mercury firmware unsupported (requires 0007): nothing sent")
            return None
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            if fw_ok is None:
                ver_reply = self._mailbox(dev, VERSION_REQUEST)
                if ver_reply is None:
                    self._diag.append("ATK Mercury firmware reply missing or invalid")
                    return None
                fw_ok = is_known_firmware(ver_reply)
                self._firmware_ok[cache_key] = fw_ok
                if not fw_ok:
                    self._diag.append("ATK Mercury firmware unsupported (requires 0007): nothing sent")
                    return None
            ptr_reply = self._mailbox(dev, POWER_POINTER_REQUEST)
            ptr_value = parse_memory_value(ptr_reply)
            if ptr_value != EXPECTED_POWER_POINTER:
                self._diag.append("ATK Mercury power pointer mismatch; headset asleep or unsupported")
                return None
            cap_reply = self._mailbox(dev, CAPACITY_REQUEST)
            level = parse_memory_value(cap_reply)
            if level is None or not 0 <= level <= 100:
                self._diag.append("ATK Mercury battery value out of range or invalid")
                return None
            return level
        except (OSError, ValueError, RuntimeError, hid_guard.HidWriteBlockedError):
            self._diag.append("ATK Mercury battery I/O failed")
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
            self._diag.append("ATK Mercury enumeration failed")
            return []
        if not inventory:
            self._firmware_ok.clear()
            return []

        groups: Dict[str, List[dict]] = {}
        seen_keys = set()
        for info in inventory:
            if not isinstance(info, dict):
                continue
            if not matches_collection(info):
                continue
            physical = info.get("physical_id")
            if not _valid_parent(physical):
                self._diag.append("ATK Mercury USB parent unresolved: nothing sent")
                continue
            key = physical.casefold()
            groups.setdefault(key, []).append(info)
            path = info.get("path")
            if _valid_path(path):
                seen_keys.add((key, path))

        out: List[DeviceStatus] = []
        for physical, candidates in sorted(groups.items()):
            if len(candidates) != 1 or not _valid_path(candidates[0].get("path")):
                self._diag.append("ATK Mercury FF22:0001 collection missing or ambiguous: nothing sent")
                continue
            info = candidates[0]
            if not reports_proven(info):
                self._diag.append("ATK Mercury Feature AA/64 unproven: nothing sent")
                continue
            level = self._query(info["path"], physical)
            if level is None:
                continue
            now = datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")
            out.append(DeviceStatus(
                key=f"{self.name}:{physical}",
                name=_device_name(info),
                level=level,
                charging=False,
                online=True,
                source=self.name,
                kind=self.kind,
                physical_id=physical,
                connection_known=True,
                charging_known=False,
                verification_level="C",
                unconfirmed=True,
                measured_at_utc=now,
                queried_at_utc=now,
            ))

        for cache_key in [k for k in self._firmware_ok if k not in seen_keys]:
            del self._firmware_ok[cache_key]
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

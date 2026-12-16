"""VGN OMNISOUND (ZHOUTING / VGN ZHOU) 2.4 GHz headset receiver (372E:10BB), read-only, grade C.

Protocol facts from VGN V HUB 4.0.8 renderer bundle (HdServe.getBattery, pid 4283 branch)
corroborated across Wireless-Device-Battery-Monitor and TaskbarVitals (vgn.cpp):
  - Target collection: 372E:10BB, 000C:0001 with descriptor-proven Report ID 0x55
    (64-byte Output report, 3..64-byte Input report; distinguishes the control collection
    from sibling consumer-key 000C:0001 collections).
  - Read-only battery query: 64-byte Output report [0x55, 0x65, 0x01, 0x00 * 61].
    Because the collection lacks an interrupt OUT endpoint on Windows, the exact
    whitelisted 64-byte frame is dispatched via HidD_SetOutputReport while a guarded
    read handle drains and awaits the matching Input reply.
  - Reply: [0x55, 0x65, <0..100>, ...] (or unnumbered [0x65, <0..100>, ...]);
    exact request echoes ([0x55, 0x65, 0x01, 0x00...]) are rejected.
  - V HUB does not expose a charging bit for 372E:10BB; charging_known stays False.
"""
from __future__ import annotations

import ctypes
from datetime import datetime, timezone
import math
import os
import re
import time
from typing import Callable, Dict, List, Optional

import hid_guard
from battery_hid import report_proof_summary
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x372E
PIDS = {
    0x10BB: "VGN ZHOU",
}
USAGE_PAGE, USAGE = 0x000C, 0x0001
REPORT_ID = 0x55
CMD_BATTERY = 0x65
OUTPUT_LENGTH = 64
MIN_INPUT_LENGTH = 3
MAX_INPUT_LENGTH = 64
READ_TIMEOUT_MS = 800
MAX_READS = 24
MAX_DRAIN = 32

BATTERY_REQUEST = bytes((REPORT_ID, CMD_BATTERY, 0x01)) + bytes(OUTPUT_LENGTH - 3)

_USB_PARENT_RE = re.compile(
    r"pnp:usb\\vid_372e&pid_10bb(?:&rev_[0-9a-f]{4})?(?:&mi_[0-9a-f]{2})?\\[^\\\x00\s]+",
    re.I | re.ASCII,
)
_HID_PATH_RE = re.compile(
    r"\\\\\?\\hid#vid_372e&pid_10bb(?:&[a-z0-9_]+)*#[^\\\s\x00]+",
    re.I | re.ASCII,
)


def _valid_parent(physical: object) -> bool:
    if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    return _USB_PARENT_RE.fullmatch(physical) is not None


def _valid_path(path: object) -> Optional[bytes]:
    if isinstance(path, str):
        raw = path.encode("utf-8", "strict")
    elif isinstance(path, bytes):
        raw = path
    else:
        return None
    text = raw.decode("utf-8", "replace")
    if not text or "\x00" in text or _HID_PATH_RE.fullmatch(text) is None:
        return None
    return raw


def matches_collection(info: dict) -> bool:
    return (
        info.get("vendor_id") == VID
        and info.get("product_id") in PIDS
        and (info.get("usage_page"), info.get("usage")) == (USAGE_PAGE, USAGE)
    )


def reports_proven(info: dict) -> Optional[int]:
    """Return proven input report length for Report ID 0x55 if IN/OUT are both proven.

    Allows constant-only Output Report 0x55 (like C-Media/Bolutek headsets in #1127)
    when Input 0x55 is descriptor-proven within 3..64B, OutputReportByteLength == 64,
    and Windows HidP reports zero output button/value caps (output_constant_only=True).
    """
    key = str(REPORT_ID)
    in_max = info.get("input_report_length")
    out_max = info.get("output_report_length")
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    out_proven = (
        type(out_max) is int
        and out_max == OUTPUT_LENGTH
        and (
            (isinstance(out_sizes, dict)
             and type(out_sizes.get(key)) is int
             and out_sizes[key] == OUTPUT_LENGTH)
            or (out_sizes is None and info.get("output_constant_only") is True)
        )
    )
    if not out_proven:
        return None
    if (type(in_max) is not int or not MIN_INPUT_LENGTH <= in_max <= MAX_INPUT_LENGTH
            or not isinstance(in_sizes, dict)
            or type(in_sizes.get(key)) is not int
            or not MIN_INPUT_LENGTH <= in_sizes[key] <= in_max):
        return None
    return in_sizes[key]


def parse_reply(raw: object) -> Optional[int]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)):
        return None
    if isinstance(raw, (bytes, bytearray)):
        buf = bytes(raw)
    else:
        if any(type(v) is not int or not 0 <= v <= 255 for v in raw):
            return None
        buf = bytes(raw)
    if len(buf) >= 3 and buf[0] == REPORT_ID and buf[1] == CMD_BATTERY:
        # Reject an echo of our own 55 65 01 00... request.
        if buf[2] == 0x01 and not any(buf[3:]):
            return None
        level = buf[2]
    elif len(buf) >= 2 and buf[0] == CMD_BATTERY:
        if buf[1] == 0x01 and not any(buf[2:]):
            return None
        level = buf[1]
    else:
        return None
    return level if 0 <= level <= 100 else None


def _set_output_report(path: bytes, frame: bytes) -> bool:
    """Dispatch the exact read-only 0x55 battery query via Windows HidD_SetOutputReport."""
    if os.name != "nt" or frame != BATTERY_REQUEST or _valid_path(path) is None:
        return False
    policy = hid_guard.active_policy()
    if policy is not None:
        if policy.read_only:
            raise hid_guard.HidWriteBlockedError("[vgn_zhou] SetOutputReport blocked by read-only policy")
        if not policy.allow_any_path:
            norm = os.fsdecode(path).lower()
            if norm not in policy.allowed_paths:
                raise hid_guard.HidWriteBlockedError("[vgn_zhou] SetOutputReport path outside scoped inventory")
        if policy.write_validator is not None:
            reason = policy.write_validator(frame)
            if reason:
                raise hid_guard.HidWriteBlockedError(f"[vgn_zhou] {reason}")
    try:
        from ctypes import wintypes

        kernel32 = ctypes.WinDLL("kernel32", winmode=0x00000800, use_last_error=True)
        hid_dll = ctypes.WinDLL("hid", winmode=0x00000800, use_last_error=True)

        kernel32.CreateFileW.argtypes = (
            wintypes.LPCWSTR,
            wintypes.DWORD,
            wintypes.DWORD,
            wintypes.LPVOID,
            wintypes.DWORD,
            wintypes.DWORD,
            wintypes.HANDLE,
        )
        kernel32.CreateFileW.restype = wintypes.HANDLE
        kernel32.CloseHandle.argtypes = (wintypes.HANDLE,)
        kernel32.CloseHandle.restype = wintypes.BOOL

        handle = kernel32.CreateFileW(
            os.fsdecode(path),
            0x40000000,  # GENERIC_WRITE
            0x00000001 | 0x00000002,  # FILE_SHARE_READ | FILE_SHARE_WRITE
            None,
            3,  # OPEN_EXISTING
            0x00000080,  # FILE_ATTRIBUTE_NORMAL
            None,
        )
        handle_value = getattr(handle, "value", handle)
        invalid = ctypes.c_void_p(-1).value
        if not handle_value or handle_value == invalid:
            return False
        try:
            hid_dll.HidD_SetOutputReport.argtypes = (
                wintypes.HANDLE,
                ctypes.POINTER(ctypes.c_ubyte),
                wintypes.ULONG,
            )
            hid_dll.HidD_SetOutputReport.restype = ctypes.c_ubyte
            buffer_type = ctypes.c_ubyte * OUTPUT_LENGTH
            buffer = buffer_type.from_buffer_copy(frame)
            return bool(hid_dll.HidD_SetOutputReport(handle, buffer, OUTPUT_LENGTH))
        finally:
            kernel32.CloseHandle(handle)
    except (OSError, TypeError, ValueError, AttributeError):
        return False


def _device_name(info: dict) -> str:
    product = info.get("product_string")
    if isinstance(product, str):
        cleaned = product.strip()
        if cleaned and len(cleaned) <= 64 and cleaned.isprintable():
            return cleaned
    return PIDS[info["product_id"]]


class VgnZhouProvider(Provider):
    name = "vgn_zhou"
    vid, pids = VID, PIDS
    kind = "headset"

    def __init__(self, *, send_output: Optional[Callable[[bytes, bytes], bool]] = None):
        self._diag: List[str] = []
        self._send_output = send_output or _set_output_report

    def _query(self, raw_path, validated_path: bytes, read_len: int) -> Optional[int]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(raw_path,))
            dev.open_path(raw_path)
            for _ in range(MAX_DRAIN):
                if not dev.read(read_len, 1):
                    break
            if not self._send_output(validated_path, BATTERY_REQUEST):
                # Never retry via dev.write() on Windows after HidD_SetOutputReport fails
                # (e.g. device disconnected or policy/path rejection); only non-Windows
                # environments without HidD_SetOutputReport use guarded dev.write().
                if os.name == "nt":
                    self._diag.append("VGN ZHOU battery query write failed")
                    return None
                written = dev.write(BATTERY_REQUEST)
                if type(written) is not int or written <= 0 or written < OUTPUT_LENGTH:
                    self._diag.append("VGN ZHOU battery query write failed")
                    return None
            deadline = time.monotonic() + READ_TIMEOUT_MS / 1000.0
            for _ in range(MAX_READS):
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                reply = dev.read(read_len, max(1, min(READ_TIMEOUT_MS, math.ceil(remaining * 1000))))
                if not reply:
                    break
                level = parse_reply(reply)
                if level is not None:
                    return level
            self._diag.append("VGN ZHOU no valid battery reply within timeout")
            return None
        except (OSError, ValueError, RuntimeError, hid_guard.HidWriteBlockedError):
            self._diag.append("VGN ZHOU battery I/O failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except OSError:
                    self._diag.append("HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        try:
            inventory = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("VGN ZHOU enumeration failed")
            return []

        groups: Dict[str, List[dict]] = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            physical = info.get("physical_id")
            if not _valid_parent(physical):
                self._diag.append("VGN ZHOU USB parent unresolved: nothing sent")
                continue
            groups.setdefault(physical.casefold(), []).append(info)

        out: List[DeviceStatus] = []
        for physical, candidates in sorted(groups.items()):
            # 372E:10BB exposes two 000C:0001 collections (consumer keys + 0x55 control);
            # require exactly one collection proving Report 0x55 IN/OUT.
            proven = []
            for info in candidates:
                in_len = reports_proven(info)
                if in_len is not None:
                    proven.append((info, in_len))
            if len(proven) != 1:
                if not proven:
                    best = max(candidates, key=lambda c: int(c.get("output_report_length") or 0))
                    self._diag.append(
                        "report 55 length unproven"
                        + report_proof_summary(best, "output", include_declared=True)
                        + "; not opened"
                    )
                else:
                    self._diag.append("VGN ZHOU Report 0x55 collection ambiguous: nothing sent")
                continue
            info, in_len = proven[0]
            raw_path = info.get("path")
            validated = _valid_path(raw_path)
            if validated is None:
                self._diag.append("VGN ZHOU path unproven: nothing sent")
                continue
            read_len = max(in_len, int(info.get("input_report_length") or in_len))
            level = self._query(raw_path, validated, read_len)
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
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

"""Battery-only support for Misiom O HUB 2.4 GHz receivers on Windows.

Clean-Room protocol implementation based on Misiom O HUB 1.1.1 behaviour
documented in MIT battery-hub (380f3ff5) and GPL-3.0 Octans (498c9ba7),
corroborated by MyFinder #383, #1201, #1202 and battery-hub#421:
- 3206:7015 (Misiom Scorpio, #383; requires product string "Misiom-Scorpio")
- 39A5:3FF1 (Misiom Alpha Pro, #1201/#1202, battery-hub#421; HID reports
  "USB Composite Device" while MI_00 binds shengmang-misiom-service)
"""

from __future__ import annotations

import ctypes
from ctypes import wintypes
import struct
import sys
import uuid

import hid_guard
from topology import physical_groups, usb_parent
from . import hidlist
from .base import DeviceStatus, Provider

VIDS = (0x3206, 0x39A5)
PIDS = {
    (0x3206, 0x7015): "Misiom Scorpio",
    (0x39A5, 0x3FF1): "Misiom Alpha Pro",
}
_PRODUCT = "misiom-scorpio"
_REQUIRED_PRODUCTS = {
    (0x3206, 0x7015): _PRODUCT,
}
_USB_PREFIX = r"\\?\usb#vid_3206&pid_7015&mi_00#"


def _usb_prefix(vid: int, pid: int) -> str:
    return rf"\\?\usb#vid_{vid:04x}&pid_{pid:04x}&mi_00#"


_USB_PREFIXES = {identity: _usb_prefix(*identity) for identity in PIDS}
_ALL_USB_PREFIXES = tuple(_USB_PREFIXES.values())

# Windows transport observed in Misiom O HUB 1.1.1. It uses the existing
# Misiom audio driver, preferring xmosctl over its dedicated Control interface.
_AUDIO_CONTROL = uuid.UUID("6994ad04-93ef-11d0-a3cc-00a0c9223196")
_MISIOM_CONTROL = uuid.UUID("50894fa4-9206-4a91-8728-cf6f268f271d")
_USB_CONTROL_IOCTL = 0x2214D3
_BATTERY_COMMAND = 0x87
_BUFFER_SIZE = 128
_BATTERY_REQUEST = struct.pack("<7I", 0x17, 0x43, 0x17, _BATTERY_COMMAND, 0, 0, 1).ljust(
    _BUFFER_SIZE, b"\0")
_KERNEL32 = None


def _get_kernel32():
    global _KERNEL32
    if _KERNEL32 is not None:
        return _KERNEL32
    if sys.platform != "win32":
        return None
    try:
        kernel = ctypes.WinDLL("kernel32", winmode=0x00000800, use_last_error=True)
    except OSError:
        return None
    kernel.CreateFileW.argtypes = [
        wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
        ctypes.c_void_p, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE,
    ]
    kernel.CreateFileW.restype = wintypes.HANDLE
    kernel.CloseHandle.argtypes = [wintypes.HANDLE]
    kernel.CloseHandle.restype = wintypes.BOOL
    kernel.DeviceIoControl.argtypes = [
        wintypes.HANDLE, wintypes.DWORD, ctypes.c_void_p, wintypes.DWORD,
        ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(wintypes.DWORD),
        ctypes.c_void_p,
    ]
    kernel.DeviceIoControl.restype = wintypes.BOOL
    _KERNEL32 = kernel
    return kernel


def battery_level(reply):
    # O HUB treats 00 00 as offline and 87 00 as not initialized yet.
    if (isinstance(reply, (bytes, bytearray, list, tuple))
            and len(reply) >= 2
            and type(reply[0]) is int
            and type(reply[1]) is int
            and reply[0] == _BATTERY_COMMAND
            and 1 <= reply[1] <= 100):
        return reply[1]
    return None


def _read_battery(path):
    if not isinstance(path, str) or not path or "\0" in path:
        return None
    if hid_guard.fullscreen_io_frozen():
        return None   # fullscreen freeze: no handle, no IOCTL
    kernel = _get_kernel32()
    if kernel is None:
        return None
    handle = kernel.CreateFileW(path, 0xC0000000, 3, None, 3, 0, None)
    if handle in (None, -1, ctypes.c_void_p(-1).value):
        return None
    try:
        # METHOD_NEITHER IOCTL: copy into a fresh mutable buffer so the driver
        # can never mutate Python's module-level immutable request bytes.
        request = ctypes.create_string_buffer(_BATTERY_REQUEST, _BUFFER_SIZE)
        reply = ctypes.create_string_buffer(_BUFFER_SIZE)
        returned = wintypes.DWORD()
        if hid_guard.fullscreen_io_frozen():
            # Defence in depth: this raw USB control IOCTL is outside GuardedHidDevice.
            return None
        if kernel.DeviceIoControl(
                handle, _USB_CONTROL_IOCTL, request, _BUFFER_SIZE,
                reply, _BUFFER_SIZE, ctypes.byref(returned), None):
            # The driver fills the output buffer even when bytesReturned is zero.
            return battery_level(reply.raw)
        return None
    finally:
        kernel.CloseHandle(handle)


def _matches_identity(info):
    if not isinstance(info, dict):
        return None
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    if type(vid) is not int or type(pid) is not int:
        return None
    identity = (vid, pid)
    if identity not in PIDS:
        return None
    required_product = _REQUIRED_PRODUCTS.get(identity)
    if required_product is not None:
        product = info.get("product_string")
        if not isinstance(product, str) or product.strip().casefold() != required_product:
            return None
    return identity


def is_candidate_info(info) -> bool:
    """Return True if a discovered HID item matches a supported Misiom O HUB identity."""
    return _matches_identity(info) is not None


def _control_paths(targets):
    if isinstance(targets, dict):
        expected_prefixes = dict(targets)
    else:
        expected_prefixes = {physical_id: _ALL_USB_PREFIXES for physical_id in targets}
    remaining = set(expected_prefixes)
    selected = {}
    for guid, reference in ((_AUDIO_CONTROL, "xmosctl"), (_MISIOM_CONTROL, "control")):
        if not remaining:
            break
        suffix = "\\" + reference
        try:
            raw_paths = hidlist.windows_interface_paths(guid.bytes_le) or ()
        except (OSError, ValueError):
            continue
        for path in raw_paths:
            if not isinstance(path, str) or not path or "\0" in path:
                continue
            lower = path.lower()
            if not lower.endswith(suffix) or not any(lower.startswith(p) for p in _ALL_USB_PREFIXES):
                continue
            parent = usb_parent(path)
            if parent not in remaining:
                continue
            expected = expected_prefixes[parent]
            if isinstance(expected, tuple):
                if not any(lower.startswith(p) for p in expected):
                    continue
            elif not lower.startswith(expected):
                continue
            selected.setdefault(parent, set()).add(path)
        remaining -= selected.keys()
    return selected


class MisiomScorpioProvider(Provider):
    name = "misiom_scorpio"

    def poll(self):
        devices = []
        for vid in VIDS:
            try:
                rows = hidlist.enumerate(vid)
            except (OSError, ValueError):
                continue
            for info in rows:
                if (isinstance(info, dict) and type(info.get("vendor_id")) is int
                        and info["vendor_id"] == vid and _matches_identity(info) is not None):
                    devices.append(info)
        groups = {
            key: items for key, items in physical_groups(devices).items()
            if key.startswith("pnp:usb\\")
        }
        if not groups:
            return []
        group_identities = {}
        targets = {}
        for physical_id, items in groups.items():
            identities = {(item["vendor_id"], item["product_id"]) for item in items}
            if len(identities) != 1:
                continue
            identity = next(iter(identities))
            group_identities[physical_id] = identity
            targets[physical_id] = _USB_PREFIXES[identity]
        if not targets:
            return []
        results = []
        for physical_id, paths in _control_paths(targets).items():
            if len(paths) != 1:
                continue
            identity = group_identities[physical_id]
            level = _read_battery(next(iter(paths)))
            if level is not None:
                results.append(DeviceStatus(
                    f"misiom:{physical_id}", PIDS[identity], level, source=self.name,
                    kind="headset", charging_known=False, connection_known=True,
                    physical_id=physical_id, verification_level="C"))
        return results

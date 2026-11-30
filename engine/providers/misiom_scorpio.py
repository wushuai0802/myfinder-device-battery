"""Battery-only support for the Misiom Scorpio 2.4 GHz receiver on Windows."""

from __future__ import annotations

import ctypes
from ctypes import wintypes
import struct
import sys
import uuid

from topology import physical_groups, usb_parent
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x3206
PIDS = {0x7015: "Misiom Scorpio"}
_PRODUCT = "misiom-scorpio"
_USB_PREFIX = r"\\?\usb#vid_3206&pid_7015&mi_00#"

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
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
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
    # O HUB treats zero as a value that has not been initialized yet.
    if len(reply) >= 2 and reply[0] == _BATTERY_COMMAND and 1 <= reply[1] <= 100:
        return reply[1]
    return None


def _read_battery(path):
    kernel = _get_kernel32()
    if kernel is None:
        return None
    handle = kernel.CreateFileW(path, 0xC0000000, 3, None, 3, 0, None)
    if handle in (None, ctypes.c_void_p(-1).value):
        return None
    try:
        # METHOD_NEITHER IOCTL: copy into a fresh mutable buffer so the driver
        # can never mutate Python's module-level immutable request bytes.
        request = ctypes.create_string_buffer(_BATTERY_REQUEST, _BUFFER_SIZE)
        reply = ctypes.create_string_buffer(_BUFFER_SIZE)
        returned = wintypes.DWORD()
        if kernel.DeviceIoControl(
                handle, _USB_CONTROL_IOCTL, request, _BUFFER_SIZE,
                reply, _BUFFER_SIZE, ctypes.byref(returned), None):
            # The driver fills the output buffer even when bytesReturned is zero.
            return battery_level(reply.raw)
        return None
    finally:
        kernel.CloseHandle(handle)


def _control_paths(physical_ids):
    selected = {}
    for guid, reference in ((_AUDIO_CONTROL, "xmosctl"), (_MISIOM_CONTROL, "control")):
        if not physical_ids:
            break
        for path in hidlist.windows_interface_paths(guid.bytes_le) or ():
            lower = path.lower()
            if not lower.startswith(_USB_PREFIX) or not lower.endswith("\\" + reference):
                continue
            parent = usb_parent(path)
            if parent in physical_ids:
                selected.setdefault(parent, set()).add(path)
        physical_ids = physical_ids - selected.keys()
    return selected


class MisiomScorpioProvider(Provider):
    name = "misiom_scorpio"

    def poll(self):
        devices = [
            info for info in hidlist.enumerate(VID)
            if info.get("product_id") in PIDS
            and (info.get("product_string") or "").strip().casefold() == _PRODUCT
        ]
        groups = {
            key: items for key, items in physical_groups(devices).items()
            if key.startswith("pnp:usb\\")
        }
        if not groups:
            return []
        results = []
        for physical_id, paths in _control_paths(set(groups)).items():
            if len(paths) != 1:
                continue
            pid = groups[physical_id][0]["product_id"]
            level = _read_battery(next(iter(paths)))
            if level is not None:
                results.append(DeviceStatus(
                    f"misiom:{physical_id}", PIDS[pid], level, source=self.name,
                    kind="headset", charging_known=False,
                    physical_id=physical_id, verification_level="C"))
        return results

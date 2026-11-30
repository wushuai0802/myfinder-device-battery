"""Battery-only support for the Misiom Scorpio 2.4 GHz receiver on Windows."""

from __future__ import annotations

import ctypes
from ctypes import wintypes
import struct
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


def battery_level(reply):
    # O HUB treats zero as a value that has not been initialized yet.
    if len(reply) >= 2 and reply[0] == _BATTERY_COMMAND and 1 <= reply[1] <= 100:
        return reply[1]
    return None


def _read_battery(path):
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    open_file = kernel.CreateFileW
    open_file.argtypes = [wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,
                          ctypes.c_void_p, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]
    open_file.restype = wintypes.HANDLE
    close = kernel.CloseHandle
    close.argtypes = [wintypes.HANDLE]
    close.restype = wintypes.BOOL
    query = kernel.DeviceIoControl
    query.argtypes = [wintypes.HANDLE, wintypes.DWORD, ctypes.c_void_p, wintypes.DWORD,
                      ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(wintypes.DWORD),
                      ctypes.c_void_p]
    query.restype = wintypes.BOOL

    handle = open_file(path, 0xC0000000, 3, None, 3, 0, None)
    if handle in (None, ctypes.c_void_p(-1).value):
        return None
    try:
        reply = ctypes.create_string_buffer(_BUFFER_SIZE)
        returned = wintypes.DWORD()
        if query(handle, _USB_CONTROL_IOCTL, _BATTERY_REQUEST, len(_BATTERY_REQUEST),
                 reply, len(reply), ctypes.byref(returned), None):
            # The driver fills the output buffer even when bytesReturned is zero.
            return battery_level(reply.raw)
        return None
    finally:
        close(handle)


def _control_paths(physical_ids):
    selected = {}
    for guid, reference in ((_AUDIO_CONTROL, "xmosctl"), (_MISIOM_CONTROL, "control")):
        if not physical_ids:
            break
        for path in hidlist.windows_interface_paths(guid.bytes_le) or ():
            if not path.startswith(_USB_PREFIX) or not path.endswith("\\" + reference):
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
        physical_ids = {key for key in physical_groups(devices) if key.startswith("pnp:usb\\")}
        results = []
        for physical_id, paths in _control_paths(physical_ids).items():
            if len(paths) != 1:
                continue
            level = _read_battery(next(iter(paths)))
            if level is not None:
                results.append(DeviceStatus(
                    f"misiom:{physical_id}", PIDS[0x7015], level, source=self.name,
                    kind="headset", charging_known=False, physical_id=physical_id))
        return results

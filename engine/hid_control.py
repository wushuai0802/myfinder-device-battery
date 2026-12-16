"""HidD_SetOutputReport (USB control transfer) on a second, write-only handle.

Some receivers ignore an interrupt-OUT write and answer only when the same Output
report arrives as a control transfer (1EA7:0064 Inphic M1: mouse-battery-tray
c94144b README.md:54, MouseBatteryTray.cs:717-739; battery-hub 679d47d hs6209.js).
Callers must already have validated ``frame``; this module only performs the I/O,
following the pattern of ``providers/blackshark_hyperspeed._set_output_report``.
"""
from __future__ import annotations

import ctypes
import os

MAX_FRAME = 4096


def set_output_report(path, frame: bytes) -> bool:
    if os.name != "nt" or not isinstance(frame, bytes) or not 1 <= len(frame) <= MAX_FRAME:
        return False
    if isinstance(path, bytes):
        try:
            text = os.fsdecode(path)
        except (UnicodeDecodeError, ValueError):
            return False
    elif isinstance(path, str):
        text = path
    else:
        return False
    if not text or "\x00" in text:
        return False
    try:
        from ctypes import wintypes

        kernel32 = ctypes.WinDLL("kernel32", winmode=0x00000800, use_last_error=True)
        hid_dll = ctypes.WinDLL("hid", winmode=0x00000800, use_last_error=True)
        kernel32.CreateFileW.argtypes = (wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD, wintypes.LPVOID,
                                         wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE)
        kernel32.CreateFileW.restype = wintypes.HANDLE
        kernel32.CloseHandle.argtypes = (wintypes.HANDLE,)
        kernel32.CloseHandle.restype = wintypes.BOOL
        handle = kernel32.CreateFileW(text, 0x40000000, 0x00000001 | 0x00000002, None, 3, 0x00000080, None)
        handle_value = getattr(handle, "value", handle)
        if not handle_value or handle_value == ctypes.c_void_p(-1).value:
            return False
        try:
            hid_dll.HidD_SetOutputReport.argtypes = (wintypes.HANDLE, ctypes.POINTER(ctypes.c_ubyte), wintypes.ULONG)
            hid_dll.HidD_SetOutputReport.restype = ctypes.c_ubyte  # HID BOOLEAN
            buffer = (ctypes.c_ubyte * len(frame)).from_buffer_copy(frame)
            return bool(hid_dll.HidD_SetOutputReport(handle, buffer, len(frame)))
        finally:
            kernel32.CloseHandle(handle)
    except (OSError, TypeError, ValueError, AttributeError):
        return False

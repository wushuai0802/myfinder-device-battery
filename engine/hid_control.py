"""HidD_SetOutputReport (USB control transfer) on a second, write-only handle.

Some receivers ignore an interrupt-OUT write and answer only when the same Output
report arrives as a control transfer (1EA7:0064 Inphic M1: mouse-battery-tray
c94144b README.md:54, MouseBatteryTray.cs:717-739; battery-hub 679d47d hs6209.js).

``set_output_report`` is the only public entry point. It never touches the device
directly: the frame goes through ``hid_guard.GuardedHidDevice.set_output_report`` under
the active policy (``hid_guard.active_policy()``), so the path scope, the provider's
Output capability and frame validators, the Tier-0 blocks and the write budget all
apply exactly as they do for ``write()``. Without an active policy the call fails
closed. ``_raw_set_output_report`` performs the I/O and is reserved for the guard.
"""
from __future__ import annotations

import ctypes
import os

MAX_FRAME = 4096


class _ControlTransferHandle:
    """Inner 'device' for GuardedHidDevice: open_path() records the target, and
    set_output_report() is the raw control transfer on a fresh write-only handle."""

    __slots__ = ("_path",)

    def __init__(self) -> None:
        self._path = None

    def open_path(self, path):
        self._path = path

    def set_output_report(self, frame: bytes) -> int:
        return len(frame) if _raw_set_output_report(self._path, frame) else -1

    def close(self):
        self._path = None


def set_output_report(path, frame) -> bool:
    """Send one Output report as a control transfer, through the HID write firewall."""
    import hid_guard

    entry = hid_guard._active_entry()
    if entry is None:
        policy, budget = hid_guard._UNSCOPED_DENY_POLICY, hid_guard._WriteBudgetCounter()
    else:
        policy, budget = entry
    dev = hid_guard.GuardedHidDevice(_ControlTransferHandle(), policy, budget_counter=budget)
    try:
        dev.open_path(path)
        written = dev.set_output_report(frame)
    except hid_guard.HidWriteBlockedError:
        return False
    except (TypeError, ValueError):
        return False
    finally:
        try:
            dev.close()
        except (OSError, ValueError):
            pass
    return type(written) is int and written > 0


def _raw_set_output_report(path, frame: bytes) -> bool:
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

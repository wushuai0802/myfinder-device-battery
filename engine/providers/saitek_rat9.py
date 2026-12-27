"""Mad Catz R.A.T. 9 (0738:1709) battery reader via native Saitek SST IOCTL (Grade C).

Protocol facts from hardware verification reported in Issue #3347:
- No external Saitek.Devices.dll is loaded. Opens the already-installed Saitek SST
  Programmable Device Interface GUID `{3b0bc249-97f2-49c7-a5b4-8af34040e48d}` with a
  read-only handle (`GENERIC_READ`, `FILE_SHARE_READ | FILE_SHARE_WRITE`, `OPEN_EXISTING`).
- Verifies the interface's direct parent PnP ID starts with `hid\\vid_0738&pid_1709\\`
  and binds uniquely to one physical `usb\\vid_0738&pid_1709\\...` parent group.
- Sends one buffered read-only `DeviceIoControl` (`0x00222BC8` =
  `CTL_CODE(0x22, 0xAF2, METHOD_BUFFERED, FILE_ANY_ACCESS)`) with 5-byte request
  `[0x90, 0x00, 0x00, 0xBA, 0x00]` and expects a 2-byte little-endian uint16 response.
- Values `1..100` are battery percentages; `> 100` or malformed replies are discarded.
- Value `0` is ambiguous (sleep/off/empty); waits 300 ms and re-reads once. Two
  consecutive successful `0` replies report offline without emitting a fake 0% card.
- Charging state is unknown (`NO_CHARGING_EVIDENCE`).
"""
from __future__ import annotations

import ctypes
from ctypes import wintypes
import struct
import sys
import time
import uuid
from typing import Callable, Dict, List, Optional, Tuple

import hid_guard
from topology import _DevInfo, _Interface, physical_groups
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x0738
PIDS: Dict[int, str] = {
    0x1709: "Mad Catz R.A.T. 9",
}
SAITEK_INTERFACE_GUID = uuid.UUID("3b0bc249-97f2-49c7-a5b4-8af34040e48d")
IOCTL_VENDOR_COMMAND = 0x00222BC8
BATTERY_REQUEST = bytes([0x90, 0x00, 0x00, 0xBA, 0x00])
EXPECTED_REPLY_BYTES = 2
ZERO_RECHECK_DELAY_SECONDS = 0.3
PARENT_PREFIX = "hid\\vid_0738&pid_1709\\"
USB_PARENT_PREFIX = "usb\\vid_0738&pid_1709\\"
_GENERIC_READ = 0x80000000
_FILE_SHARE_RW = 0x00000003
_OPEN_EXISTING = 3
_INVALID_HANDLE_VALUE = ctypes.c_void_p(-1).value
_KERNEL32 = None


def parse_battery_reply(reply) -> Optional[int]:
    """Decode one 2-byte LE uint16 VendorCommand reply; accept 0..100 only."""
    if not isinstance(reply, (bytes, bytearray, memoryview)):
        return None
    raw = bytes(reply)
    if len(raw) != EXPECTED_REPLY_BYTES:
        return None
    value = struct.unpack("<H", raw)[0]
    if 0 <= value <= 100:
        return value
    return None


def _get_kernel32():
    global _KERNEL32
    if _KERNEL32 is not None:
        return _KERNEL32
    if sys.platform != "win32" or not hasattr(ctypes, "WinDLL"):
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


def _interface_parents(path: str) -> Tuple[Optional[str], Optional[str]]:
    """Return (direct_parent_id_lower, 'pnp:' + usb_parent_id_lower) for a Saitek interface."""
    if sys.platform != "win32" or not hasattr(ctypes, "WinDLL"):
        return None, None
    if not isinstance(path, str) or not path or "\0" in path:
        return None, None
    try:
        setup = ctypes.WinDLL("setupapi", winmode=0x00000800, use_last_error=True)
        cfg = ctypes.WinDLL("cfgmgr32", winmode=0x00000800, use_last_error=True)
    except OSError:
        return None, None
    setup.SetupDiCreateDeviceInfoList.argtypes = [ctypes.c_void_p, ctypes.c_void_p]
    setup.SetupDiCreateDeviceInfoList.restype = ctypes.c_void_p
    setup.SetupDiOpenDeviceInterfaceW.argtypes = [
        ctypes.c_void_p, ctypes.c_wchar_p, ctypes.c_uint32, ctypes.POINTER(_Interface)
    ]
    setup.SetupDiGetDeviceInterfaceDetailW.argtypes = [
        ctypes.c_void_p, ctypes.POINTER(_Interface), ctypes.c_void_p,
        ctypes.c_uint32, ctypes.POINTER(ctypes.c_uint32), ctypes.POINTER(_DevInfo)
    ]
    setup.SetupDiDestroyDeviceInfoList.argtypes = [ctypes.c_void_p]
    cfg.CM_Get_Parent.argtypes = [ctypes.POINTER(ctypes.c_uint32), ctypes.c_uint32, ctypes.c_uint32]
    cfg.CM_Get_Device_IDW.argtypes = [ctypes.c_uint32, ctypes.c_wchar_p, ctypes.c_uint32, ctypes.c_uint32]

    handle = setup.SetupDiCreateDeviceInfoList(None, None)
    if handle in (None, _INVALID_HANDLE_VALUE):
        return None, None
    try:
        interface = _Interface()
        interface.size = ctypes.sizeof(interface)
        if not setup.SetupDiOpenDeviceInterfaceW(handle, path, 0, ctypes.byref(interface)):
            return None, None
        size = ctypes.c_uint32()
        setup.SetupDiGetDeviceInterfaceDetailW(handle, ctypes.byref(interface), None, 0, ctypes.byref(size), None)
        if not 8 <= size.value <= 65536:
            return None, None
        detail = ctypes.create_string_buffer(size.value)
        ctypes.cast(detail, ctypes.POINTER(ctypes.c_uint32))[0] = 8 if ctypes.sizeof(ctypes.c_void_p) == 8 else 6
        dev = _DevInfo()
        dev.size = ctypes.sizeof(dev)
        if not setup.SetupDiGetDeviceInterfaceDetailW(handle, ctypes.byref(interface), detail, size, None, ctypes.byref(dev)):
            return None, None
        parent = ctypes.c_uint32()
        if cfg.CM_Get_Parent(ctypes.byref(parent), dev.devinst, 0) != 0:
            return None, None
        node = parent.value
        direct_parent: Optional[str] = None
        for step in range(12):
            text = ctypes.create_unicode_buffer(4096)
            if cfg.CM_Get_Device_IDW(node, text, len(text), 0) != 0:
                return direct_parent, None
            value = text.value.lower()
            if step == 0:
                direct_parent = value
            if value.startswith(USB_PARENT_PREFIX) and "&mi_" not in value.split("\\")[1]:
                return direct_parent, "pnp:" + value
            nxt = ctypes.c_uint32()
            if cfg.CM_Get_Parent(ctypes.byref(nxt), node, 0) != 0:
                break
            node = nxt.value
        return direct_parent, None
    finally:
        setup.SetupDiDestroyDeviceInfoList(handle)


def _read_raw_value(path: str) -> Optional[int]:
    if not isinstance(path, str) or not path or "\0" in path:
        return None
    if hid_guard.fullscreen_io_frozen():
        return None
    kernel = _get_kernel32()
    if kernel is None:
        return None
    handle = kernel.CreateFileW(path, _GENERIC_READ, _FILE_SHARE_RW, None, _OPEN_EXISTING, 0, None)
    if handle in (None, -1, _INVALID_HANDLE_VALUE):
        return None
    try:
        req = ctypes.create_string_buffer(BATTERY_REQUEST, len(BATTERY_REQUEST))
        out = ctypes.create_string_buffer(EXPECTED_REPLY_BYTES)
        returned = wintypes.DWORD(0)
        ok = kernel.DeviceIoControl(
            handle,
            IOCTL_VENDOR_COMMAND,
            req,
            len(BATTERY_REQUEST),
            out,
            EXPECTED_REPLY_BYTES,
            ctypes.byref(returned),
            None,
        )
        if not ok or returned.value != EXPECTED_REPLY_BYTES:
            return None
        return parse_battery_reply(out.raw)
    finally:
        kernel.CloseHandle(handle)


def _read_battery_with_debounce(
    path: str,
    reader: Callable[[str], Optional[int]],
    sleep_fn: Callable[[float], None],
) -> Tuple[str, Optional[int]]:
    first = reader(path)
    if first is None:
        return "error", None
    if 1 <= first <= 100:
        return "reading", first
    if first == 0:
        if hid_guard.fullscreen_io_frozen():
            return "error", None
        sleep_fn(ZERO_RECHECK_DELAY_SECONDS)
        if hid_guard.fullscreen_io_frozen():
            return "error", None
        second = reader(path)
        if second is None:
            return "error", None
        if 1 <= second <= 100:
            return "reading", second
        if second == 0:
            return "offline", None
    return "error", None


class SaitekRat9Provider(Provider):
    """Read-only Saitek SST IOCTL battery provider for Mad Catz R.A.T. 9 (0738:1709)."""

    name = "saitek_rat9"

    def __init__(
        self,
        *,
        hid_probe: Optional[Callable[[int], List[dict]]] = None,
        interface_paths_fn: Optional[Callable[[bytes], Optional[object]]] = None,
        parent_fn: Optional[Callable[[str], Tuple[Optional[str], Optional[str]]]] = None,
        raw_reader: Optional[Callable[[str], Optional[int]]] = None,
        sleep_fn: Callable[[float], None] = time.sleep,
    ):
        self._hid_probe = hid_probe or hidlist.enumerate
        self._interface_paths_fn = interface_paths_fn or hidlist.windows_interface_paths
        self._parent_fn = parent_fn or _interface_parents
        self._raw_reader = raw_reader or _read_raw_value
        self._sleep_fn = sleep_fn
        self._diag: List[str] = []

    def diagnostics(self) -> List[str]:
        return list(self._diag)

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        try:
            rows = self._hid_probe(VID) or []
        except (OSError, ValueError, RuntimeError):
            self._diag.append("saitek_rat9: HID enumeration failed")
            return []
        devices = [
            info for info in rows
            if isinstance(info, dict)
            and info.get("vendor_id") == VID
            and info.get("product_id") in PIDS
        ]
        if not devices:
            self._diag.append("saitek_rat9: no 0738:1709 device present")
            return []

        groups = {
            key: items for key, items in physical_groups(devices).items()
            if key.startswith("pnp:usb\\")
        }
        if not groups:
            self._diag.append("saitek_rat9: physical USB parent unproven")
            return []

        try:
            raw_paths = self._interface_paths_fn(SAITEK_INTERFACE_GUID.bytes_le) or ()
        except (OSError, ValueError, RuntimeError):
            self._diag.append("saitek_rat9: Saitek SST interface enumeration failed")
            return []

        matched_by_group: Dict[str, List[str]] = {}
        for path in raw_paths:
            if not isinstance(path, str) or not path or "\0" in path:
                continue
            direct_parent, usb_group = self._parent_fn(path)
            if not isinstance(direct_parent, str) or not direct_parent.lower().startswith(PARENT_PREFIX):
                continue
            if not isinstance(usb_group, str) or usb_group not in groups:
                continue
            matched_by_group.setdefault(usb_group, []).append(path)

        results: List[DeviceStatus] = []
        for physical_id in sorted(groups):
            paths = matched_by_group.get(physical_id, [])
            if len(paths) != 1:
                self._diag.append(f"saitek_rat9: interface missing or ambiguous (count={len(paths)})")
                continue
            state, level = _read_battery_with_debounce(paths[0], self._raw_reader, self._sleep_fn)
            if state == "reading" and level is not None:
                results.append(DeviceStatus(
                    key=f"{self.name}:{physical_id}",
                    name=PIDS[0x1709],
                    level=level,
                    online=True,
                    source=self.name,
                    kind="mouse",
                    charging_known=False,
                    connection_known=True,
                    physical_id=physical_id,
                    verification_level="C",
                    model_reference="issue-3347",
                ))
            elif state == "offline":
                self._diag.append("saitek_rat9: device returned consecutive 0 (asleep/off)")
            else:
                self._diag.append("saitek_rat9: IOCTL battery read failed or invalid")
        return results

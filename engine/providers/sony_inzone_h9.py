"""Sony INZONE H9 / H7 (054C:0E53) read-only USB COM serial HCI battery reader (Grade C).

Protocol facts referenced cleanly from janit88/InZoneH9Tray (inzone_tray.py),
s0ng1v/Octans (GPL-3.0, engine/sony_h9.c) and
ferloom/Wireless-Device-Battery-Monitor (GPL-3.0, src/drivers/inzone.rs;
no upstream code copied), corroborated by user diagnostics (#1439, #1594,
#1767, #1769, #1776, #2357, #2468):
- Enumerates present Windows COM ports strictly via SetupAPI
  (`GUID_DEVINTERFACE_COMPORT`), matching ONLY `USB\\VID_054C&PID_0E53` and
  resolving the composite USB parent via `CM_Get_Parent`. Never opens or writes
  any other COM port.
- Opens the verified COM port at 115200 baud, 8N1, with DTR and RTS asserted
  (fails gracefully if INZONE Hub owns the port). Several receivers only answer
  at 115200 while INZONE Hub 1.0.20+ opens the port at 460800, so an unresponsive
  115200 attempt (link query unanswered) is retried once at 460800.
- Sends read-only Sony vendor HCI GET commands with 8-bit payload checksum
  (sum of bytes 4..10):
  1. Link check (`cmd=0x21, id=0x01`): `01 00 FC 08 96 C3 21 01 01 01 00 <sum>`
     -> event `04 FF 0A 00 96 C3 12 01 10 01 00 <connected 0|1> <sum>`
  2. Status init (`cmd=0x41, id=0x02`, only when connected):
     `01 00 FC 08 96 C3 41 02 01 01 00 <sum>`
     -> event `04 FF 0F 00 96 C3 14 02 10 01 00 <payload> <sum>`
  3. Battery query (`cmd=0x41, id=0x04`, after status init):
     `01 00 FC 08 96 C3 41 04 01 01 00 <sum>` (retried with transaction 2)
     -> event `04 FF 0B 00 96 C3 14 04 10 01 00 <charging 0|1> <percent> <sum>`
     or an unsolicited `14 04 A0` battery notification.
No EQ, ANC, LED, pairing or firmware commands exist in this module.
"""
from __future__ import annotations

import ctypes
import math
import re
import sys
import time
from typing import Callable, List, Optional, Tuple

import hid_guard
from .base import DeviceStatus, Provider

VID = 0x054C
PID = 0x0E53
PIDS = {
    PID: "Sony INZONE H9 / H7",
}

DEV_ID_RE = re.compile(r"^USB\\VID_054C&PID_0E53(?:&MI_[0-9A-F]{2})?\\[^\\\s]+$", re.I)
PARENT_ID_RE = re.compile(r"^USB\\VID_054C&PID_0E53\\[^\\\s]+$", re.I)
COM_NAME_RE = re.compile(r"^COM([1-9][0-9]{0,2})$")

BAUD_RATE = 115200
FALLBACK_BAUD_RATE = 460800
EXCHANGE_TIMEOUT_S = 0.65
MAX_EXCHANGE_READS = 2048
_SETTLE_SECONDS = 0.25

_LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x00000800
_DIGCF_PRESENT = 0x00000002
_DIGCF_DEVICEINTERFACE = 0x00000010
_DICS_FLAG_GLOBAL = 0x00000001
_DIREG_DEV = 0x00000001
_KEY_READ = 0x00020019
_REG_SZ = 1
_INVALID_HANDLE_VALUE = ctypes.c_void_p(-1).value
_GENERIC_READ_WRITE = 0xC0000000
_OPEN_EXISTING = 3
_PURGE_RX_TX = 0x000F
# DCB fFlags: fBinary(bit0)=1, fDtrControl(bits4..5)=1(ENABLE), fRtsControl(bits12..13)=1(ENABLE)
_DCB_FLAGS = 0x0001 | (1 << 4) | (1 << 12)


class _GUID(ctypes.Structure):
    _fields_ = [
        ("Data1", ctypes.c_uint32),
        ("Data2", ctypes.c_uint16),
        ("Data3", ctypes.c_uint16),
        ("Data4", ctypes.c_ubyte * 8),
    ]


class _SP_DEVINFO_DATA(ctypes.Structure):
    _fields_ = [
        ("cbSize", ctypes.c_uint32),
        ("ClassGuid", _GUID),
        ("DevInst", ctypes.c_uint32),
        ("Reserved", ctypes.c_void_p),
    ]


class _DCB(ctypes.Structure):
    _fields_ = [
        ("DCBlength", ctypes.c_uint32),
        ("BaudRate", ctypes.c_uint32),
        ("fFlags", ctypes.c_uint32),
        ("wReserved", ctypes.c_uint16),
        ("XonLim", ctypes.c_uint16),
        ("XoffLim", ctypes.c_uint16),
        ("ByteSize", ctypes.c_ubyte),
        ("Parity", ctypes.c_ubyte),
        ("StopBits", ctypes.c_ubyte),
        ("XonChar", ctypes.c_char),
        ("XoffChar", ctypes.c_char),
        ("ErrorChar", ctypes.c_char),
        ("EofChar", ctypes.c_char),
        ("EvtChar", ctypes.c_char),
        ("wReserved1", ctypes.c_uint16),
    ]


class _COMMTIMEOUTS(ctypes.Structure):
    _fields_ = [
        ("ReadIntervalTimeout", ctypes.c_uint32),
        ("ReadTotalTimeoutMultiplier", ctypes.c_uint32),
        ("ReadTotalTimeoutConstant", ctypes.c_uint32),
        ("WriteTotalTimeoutMultiplier", ctypes.c_uint32),
        ("WriteTotalTimeoutConstant", ctypes.c_uint32),
    ]


_GUID_DEVINTERFACE_COMPORT = _GUID(
    0x86E0D1E0, 0x8089, 0x11D0,
    (ctypes.c_ubyte * 8)(0x9C, 0xE4, 0x08, 0x00, 0x3E, 0x30, 0x1F, 0x73),
)


def _hci_sum(buf: bytes, start: int, end_excl: int) -> int:
    return sum(buf[start:end_excl]) & 0xFF


_HCI_COMMANDS = ((0x21, 0x01), (0x41, 0x02), (0x41, 0x04))


def make_hci_request(command: int, event_id: int, transaction: int = 1) -> bytes:
    if (type(command) is not int or type(event_id) is not int
            or (command, event_id) not in _HCI_COMMANDS):
        raise ValueError("unexpected Sony INZONE H9 HCI command")
    if type(transaction) is not int or transaction not in (1, 2):
        raise ValueError("invalid Sony INZONE H9 HCI transaction")
    body = bytes((0x01, 0x00, 0xFC, 0x08, 0x96, 0xC3, command, event_id, 0x01, transaction, 0x00))
    return body + bytes((_hci_sum(body, 4, 11),))


def _find_event(data: bytes, ev_type: int, ev_id: int, length: int, transaction: int = 1) -> Optional[bytes]:
    if not isinstance(data, (bytes, bytearray)) or len(data) < length:
        return None
    limit = len(data) - length + 1
    for i in range(max(0, limit)):
        p = data[i:i + length]
        if (p[0] == 0x04 and p[1] == 0xFF and p[2] == length - 3 and p[3] == 0x00
                and p[4] == 0x96 and p[5] == 0xC3 and p[6] == ev_type and p[7] == ev_id
                and ((p[8] == 0x10 and p[9] in (1, transaction) and p[10] == 0x00)
                     or (ev_type == 0x14 and ev_id == 0x04 and p[8] == 0xA0))
                and (ev_id == 2 or p[11] <= 1)
                and (ev_id != 4 or p[12] <= 100)
                and _hci_sum(p, 4, length - 1) == p[length - 1]):
            return bytes(p)
    return None


def parse_connected_event(data: bytes, transaction: int = 1) -> Optional[bool]:
    ev = _find_event(data, 0x12, 0x01, 13, transaction)
    return (ev[11] == 1) if ev is not None else None


def parse_status_event(data: bytes, transaction: int = 1) -> Optional[bool]:
    return True if _find_event(data, 0x14, 0x02, 18, transaction) is not None else None


def parse_battery_event(data: bytes, transaction: int = 1) -> Optional[Tuple[int, bool]]:
    ev = _find_event(data, 0x14, 0x04, 14, transaction)
    if ev is None:
        return None
    return ev[12], (ev[11] == 1)


def run_hci_sequence_with_response(exchange: Callable[..., object]) -> Tuple[str, Optional[Tuple[int, bool]], bool]:
    """Link check -> status init -> battery query, returning (tag, reading, link_responded)."""
    connected = exchange(0x21, 0x01, parse_connected_event, 1)
    if connected is False:
        return "offline", None, True
    if connected is not True:
        return "no_reply", None, False
    # Status init is a prerequisite for battery replies; a missing answer is skipped.
    exchange(0x41, 0x02, parse_status_event, 1)
    bat = exchange(0x41, 0x04, parse_battery_event, 1)
    if bat is None:
        bat = exchange(0x41, 0x04, parse_battery_event, 2)
    if not isinstance(bat, (tuple, list)) or len(bat) != 2:
        return "no_reply", None, True
    level, charging = bat
    if type(level) is not int or not 0 <= level <= 100 or not isinstance(charging, bool):
        return "no_reply", None, True
    return "ok", (level, charging), True


def run_hci_sequence(exchange: Callable[..., object]) -> Tuple[str, Optional[Tuple[int, bool]]]:
    """Link check -> status init -> battery query, retrying with transaction 2."""
    tag, result, _ = run_hci_sequence_with_response(exchange)
    return tag, result


def query_with_baud_fallback(
    configure: Callable[[int], bool],
    exchange: Callable[..., object],
    *,
    sleep_fn: Callable[[float], object] = time.sleep,
) -> Tuple[str, Optional[Tuple[int, bool]]]:
    """Try 115200 first; only fall back to 460800 if the link check itself did not respond."""
    tag: str = "no_reply"
    result: Optional[Tuple[int, bool]] = None
    for baud in (BAUD_RATE, FALLBACK_BAUD_RATE):
        if not configure(baud):
            return "io_error", None
        sleep_fn(_SETTLE_SECONDS)
        tag, result, responded = run_hci_sequence_with_response(exchange)
        if responded:
            return tag, result
    return tag, result


def normalize_port_entry(device_id: object, parent_id: object, port_name: object) -> Optional[Tuple[str, str]]:
    if not isinstance(device_id, str) or not isinstance(port_name, str):
        return None
    dev_s = device_id.strip()
    par_s = (parent_id.strip() if isinstance(parent_id, str) else "")
    com_s = port_name.strip().upper()
    if DEV_ID_RE.fullmatch(dev_s) is None or COM_NAME_RE.fullmatch(com_s) is None:
        return None
    if PARENT_ID_RE.fullmatch(par_s):
        phys = f"pnp:{par_s.lower()}"
    else:
        phys = f"pnp:{dev_s.lower()}"
    return phys, com_s


def _win32_enumerate_ports() -> List[Tuple[str, str]]:
    if sys.platform != "win32":
        return []
    setupapi = ctypes.WinDLL("setupapi.dll", winmode=_LOAD_LIBRARY_SEARCH_SYSTEM32, use_last_error=True)
    cfgmgr32 = ctypes.WinDLL("cfgmgr32.dll", winmode=_LOAD_LIBRARY_SEARCH_SYSTEM32, use_last_error=True)
    advapi32 = ctypes.WinDLL("advapi32.dll", winmode=_LOAD_LIBRARY_SEARCH_SYSTEM32, use_last_error=True)

    setupapi.SetupDiGetClassDevsW.argtypes = [ctypes.POINTER(_GUID), ctypes.c_wchar_p, ctypes.c_void_p, ctypes.c_uint32]
    setupapi.SetupDiGetClassDevsW.restype = ctypes.c_void_p
    setupapi.SetupDiEnumDeviceInfo.argtypes = [ctypes.c_void_p, ctypes.c_uint32, ctypes.POINTER(_SP_DEVINFO_DATA)]
    setupapi.SetupDiEnumDeviceInfo.restype = ctypes.c_int
    setupapi.SetupDiDestroyDeviceInfoList.argtypes = [ctypes.c_void_p]
    setupapi.SetupDiDestroyDeviceInfoList.restype = ctypes.c_int
    setupapi.SetupDiOpenDevRegKey.argtypes = [
        ctypes.c_void_p, ctypes.POINTER(_SP_DEVINFO_DATA),
        ctypes.c_uint32, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_uint32,
    ]
    setupapi.SetupDiOpenDevRegKey.restype = ctypes.c_void_p

    cfgmgr32.CM_Get_Device_IDW.argtypes = [ctypes.c_uint32, ctypes.c_wchar_p, ctypes.c_uint32, ctypes.c_uint32]
    cfgmgr32.CM_Get_Device_IDW.restype = ctypes.c_uint32
    cfgmgr32.CM_Get_Parent.argtypes = [ctypes.POINTER(ctypes.c_uint32), ctypes.c_uint32, ctypes.c_uint32]
    cfgmgr32.CM_Get_Parent.restype = ctypes.c_uint32

    advapi32.RegQueryValueExW.argtypes = [
        ctypes.c_void_p, ctypes.c_wchar_p, ctypes.c_void_p,
        ctypes.POINTER(ctypes.c_uint32), ctypes.c_void_p, ctypes.POINTER(ctypes.c_uint32),
    ]
    advapi32.RegQueryValueExW.restype = ctypes.c_int32
    advapi32.RegCloseKey.argtypes = [ctypes.c_void_p]
    advapi32.RegCloseKey.restype = ctypes.c_int32

    hdev = setupapi.SetupDiGetClassDevsW(
        ctypes.byref(_GUID_DEVINTERFACE_COMPORT), None, None,
        _DIGCF_PRESENT | _DIGCF_DEVICEINTERFACE,
    )
    if not hdev or hdev == _INVALID_HANDLE_VALUE:
        return []
    ports: List[Tuple[str, str]] = []
    try:
        index = 0
        while True:
            info = _SP_DEVINFO_DATA()
            info.cbSize = ctypes.sizeof(_SP_DEVINFO_DATA)
            if not setupapi.SetupDiEnumDeviceInfo(hdev, index, ctypes.byref(info)):
                break
            index += 1
            buf = ctypes.create_unicode_buffer(512)
            if cfgmgr32.CM_Get_Device_IDW(info.DevInst, buf, 512, 0) != 0:
                continue
            dev_id = buf.value
            if not DEV_ID_RE.fullmatch(dev_id):
                continue
            parent_inst = ctypes.c_uint32(0)
            par_id = ""
            if cfgmgr32.CM_Get_Parent(ctypes.byref(parent_inst), info.DevInst, 0) == 0:
                pbuf = ctypes.create_unicode_buffer(512)
                if cfgmgr32.CM_Get_Device_IDW(parent_inst.value, pbuf, 512, 0) == 0:
                    par_id = pbuf.value
            hkey = setupapi.SetupDiOpenDevRegKey(
                hdev, ctypes.byref(info), _DICS_FLAG_GLOBAL, 0, _DIREG_DEV, _KEY_READ,
            )
            if not hkey or hkey == _INVALID_HANDLE_VALUE:
                continue
            try:
                vtype = ctypes.c_uint32(0)
                vbuf = ctypes.create_unicode_buffer(64)
                vsize = ctypes.c_uint32(ctypes.sizeof(vbuf) - ctypes.sizeof(ctypes.c_wchar))
                if advapi32.RegQueryValueExW(
                    hkey, "PortName", None, ctypes.byref(vtype), vbuf, ctypes.byref(vsize)
                ) == 0 and vtype.value == _REG_SZ:
                    norm = normalize_port_entry(dev_id, par_id, vbuf.value)
                    if norm is not None:
                        ports.append(norm)
            finally:
                advapi32.RegCloseKey(hkey)
    finally:
        setupapi.SetupDiDestroyDeviceInfoList(hdev)
    return ports


def _win32_query_port(com_port: str) -> Tuple[str, Optional[Tuple[int, bool]]]:
    """Query one verified 054C:0E53 COM port. Returns (status_tag, (pct, charging)|None)."""
    if sys.platform != "win32" or not isinstance(com_port, str) or COM_NAME_RE.fullmatch(com_port) is None:
        return "unsupported", None
    if hid_guard.fullscreen_io_frozen():
        return "frozen", None
    k32 = ctypes.WinDLL("kernel32.dll", winmode=_LOAD_LIBRARY_SEARCH_SYSTEM32, use_last_error=True)
    k32.CreateFileW.argtypes = [
        ctypes.c_wchar_p, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_void_p,
        ctypes.c_uint32, ctypes.c_uint32, ctypes.c_void_p,
    ]
    k32.CreateFileW.restype = ctypes.c_void_p
    k32.CloseHandle.argtypes = [ctypes.c_void_p]
    k32.CloseHandle.restype = ctypes.c_int
    k32.GetCommState.argtypes = [ctypes.c_void_p, ctypes.POINTER(_DCB)]
    k32.GetCommState.restype = ctypes.c_int
    k32.SetCommState.argtypes = [ctypes.c_void_p, ctypes.POINTER(_DCB)]
    k32.SetCommState.restype = ctypes.c_int
    k32.SetCommTimeouts.argtypes = [ctypes.c_void_p, ctypes.POINTER(_COMMTIMEOUTS)]
    k32.SetCommTimeouts.restype = ctypes.c_int
    k32.PurgeComm.argtypes = [ctypes.c_void_p, ctypes.c_uint32]
    k32.PurgeComm.restype = ctypes.c_int
    k32.WriteFile.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_uint32, ctypes.POINTER(ctypes.c_uint32), ctypes.c_void_p]
    k32.WriteFile.restype = ctypes.c_int
    k32.ReadFile.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_uint32, ctypes.POINTER(ctypes.c_uint32), ctypes.c_void_p]
    k32.ReadFile.restype = ctypes.c_int

    handle = k32.CreateFileW(f"\\\\.\\{com_port}", _GENERIC_READ_WRITE, 0, None, _OPEN_EXISTING, 0, None)
    if not handle or handle == _INVALID_HANDLE_VALUE:
        return "busy", None
    try:
        def configure(baud: int) -> bool:
            if hid_guard.fullscreen_io_frozen():
                return False
            dcb = _DCB()
            dcb.DCBlength = ctypes.sizeof(_DCB)
            if not k32.GetCommState(handle, ctypes.byref(dcb)):
                return False
            dcb.BaudRate = baud
            dcb.ByteSize = 8
            dcb.Parity = 0
            dcb.StopBits = 0
            dcb.fFlags = _DCB_FLAGS
            if not k32.SetCommState(handle, ctypes.byref(dcb)):
                return False
            timeouts = _COMMTIMEOUTS(20, 0, 80, 0, 150)
            k32.SetCommTimeouts(handle, ctypes.byref(timeouts))
            k32.PurgeComm(handle, _PURGE_RX_TX)
            return True

        def exchange(cmd: int, ev_id: int, parser: Callable[..., object], transaction: int = 1):
            if hid_guard.fullscreen_io_frozen():
                return None
            req = make_hci_request(cmd, ev_id, transaction)
            written = ctypes.c_uint32(0)
            if not k32.WriteFile(handle, req, len(req), ctypes.byref(written), None) or written.value < len(req):
                return None
            acc = bytearray()
            chunk = ctypes.create_string_buffer(128)
            now = time.monotonic()
            if not math.isfinite(now):
                return None
            deadline = now + EXCHANGE_TIMEOUT_S
            for _ in range(MAX_EXCHANGE_READS):
                cur = time.monotonic()
                if not math.isfinite(cur) or cur >= deadline:
                    break
                got = ctypes.c_uint32(0)
                if not k32.ReadFile(handle, chunk, 128, ctypes.byref(got), None):
                    break
                if got.value > 0:
                    acc.extend(chunk.raw[:min(got.value, 128)])
                    if len(acc) > 512:
                        del acc[:-64]
                    res = parser(bytes(acc), transaction)
                    if res is not None:
                        return res
            return None

        return query_with_baud_fallback(configure, exchange)
    finally:
        k32.CloseHandle(handle)


class SonyInzoneH9Provider(Provider):
    name = "sony_inzone_h9"

    def __init__(self, *, enumerate_ports=None, query_port=None):
        self._diag: List[str] = []
        self._enumerate_ports = enumerate_ports or _win32_enumerate_ports
        self._query_port = query_port or _win32_query_port

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        try:
            ports = self._enumerate_ports()
        except (OSError, ValueError):
            self._diag.append("INZONE H9/H7 port enumeration failed")
            return []
        if not ports:
            return []
        out: List[DeviceStatus] = []
        seen = set()
        for entry in ports:
            if not isinstance(entry, (tuple, list)) or len(entry) != 2:
                continue
            physical, com_port = entry
            if not isinstance(physical, str) or not physical or not isinstance(com_port, str):
                continue
            key_norm = physical.casefold()
            if key_norm in seen:
                continue
            seen.add(key_norm)
            try:
                tag, result = self._query_port(com_port)
            except (OSError, ValueError):
                self._diag.append("INZONE H9/H7 serial I/O failed")
                continue
            if tag == "busy":
                self._diag.append("INZONE H9/H7 COM port busy (INZONE Hub open?)")
                continue
            if tag == "offline":
                out.append(DeviceStatus(
                    f"sony_inzone_h9:{physical}", PIDS[PID], None, False, False, self.name,
                    kind="headset", connection_known=True, charging_known=False,
                    physical_id=physical, verification_level="C", level_unavailable=True,
                ))
                continue
            if tag == "ok" and isinstance(result, (tuple, list)) and len(result) == 2:
                level, charging = result
                if type(level) is not int or not 0 <= level <= 100 or not isinstance(charging, bool):
                    continue
                out.append(DeviceStatus(
                    f"sony_inzone_h9:{physical}", PIDS[PID], level, charging, True, self.name,
                    kind="headset", connection_known=True, charging_known=True,
                    physical_id=physical, verification_level="C",
                ))
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

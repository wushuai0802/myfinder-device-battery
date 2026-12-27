"""Razer Kraken V3 Pro (1532:052C) read-only USB CDC COM serial battery reader (Grade C).

Protocol facts referenced cleanly from ferloom/Wireless-Device-Battery-Monitor
(GPL-3.0, src/drivers/kraken_v3pro.rs), immortalbob/razer-peripherals-protocol,
and OmaKraken (MIT; no upstream code copied), corroborated by MyFinder user
diagnostics (#2165, #2166):
- Enumerates present Windows COM ports strictly via SetupAPI
  (`GUID_DEVINTERFACE_COMPORT`), matching ONLY `USB\\VID_1532&PID_052C` and
  resolving the composite USB parent via `CM_Get_Parent`. Never opens or writes
  any other COM port.
- Stands aside cleanly when Razer Synapse (`RazerAppEngine.exe`,
  `Razer Synapse 3.exe`, `Razer Synapse Service.exe`) is running, and yields
  gracefully if the COM port is busy.
- Opens the verified COM port at 9600 baud, 8N1 and sends one read-only 28-byte
  battery query (`01 F3 FF 18 02 20 24` + 21 zero bytes).
- Parses the 31-byte response (`04 0E 1C 01 F3 FF 00 02 20 24 V0 V1 V2 V3 ...`):
  charging = `bool(V0 & 0x04)`, battery percent = `V3` (1..100; 0 treated as
  offline/asleep). No LED, haptic, EQ, pairing or firmware commands exist here.
"""
from __future__ import annotations

import ctypes
import math
import re
import sys
import time
from typing import Callable, FrozenSet, List, Optional, Tuple

import hid_guard
from families import processes
from .base import DeviceStatus, Provider

VID = 0x1532
PID = 0x052C
PIDS = {
    PID: "Razer Kraken V3 Pro",
}

DEV_ID_RE = re.compile(r"^USB\\VID_1532&PID_052C(?:&MI_[0-9A-F]{2})?\\[^\\\s\x00-\x1f]{1,256}$", re.I | re.ASCII)
PARENT_ID_RE = re.compile(r"^USB\\VID_1532&PID_052C\\[^\\\s\x00-\x1f]{1,256}$", re.I | re.ASCII)
COM_NAME_RE = re.compile(r"^COM([1-9][0-9]{0,2})$", re.ASCII)

SYNAPSE_PROCESSES: FrozenSet[str] = frozenset({
    "razerappengine.exe",
    "razer synapse 3.exe",
    "razer synapse service.exe",
})

BAUD_RATE = 9600
EXCHANGE_TIMEOUT_S = 0.70
MAX_READS = 64

BATTERY_REQUEST = bytes((0x01, 0xF3, 0xFF, 0x18, 0x02, 0x20, 0x24)) + bytes(21)
REPLY_HEADER = bytes((0x04, 0x0E, 0x1C, 0x01, 0xF3, 0xFF, 0x00, 0x02, 0x20, 0x24))
REPLY_LEN = 31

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


def make_battery_request() -> bytes:
    return BATTERY_REQUEST


def parse_battery_reply(data: bytes) -> Optional[Tuple[Optional[int], bool]]:
    """Locate and parse a 31-byte Kraken V3 Pro reply.

    Returns:
      - ``(level, charging)`` when ``1 <= level <= 100``.
      - ``(None, False)`` when a valid header answers ``level == 0`` (headset off/asleep).
      - ``None`` when no valid packet is present yet.
    """
    if not isinstance(data, (bytes, bytearray)) or len(data) < REPLY_LEN:
        return None
    buf = bytes(data)
    start = 0
    while True:
        idx = buf.find(REPLY_HEADER, start)
        if idx < 0 or idx + REPLY_LEN > len(buf):
            return None
        pkt = buf[idx:idx + REPLY_LEN]
        flags = pkt[10]
        level = pkt[13]
        if level == 0:
            return None, False
        if 1 <= level <= 100:
            return level, bool(flags & 0x04)
        start = idx + 1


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
                max_bytes = (len(vbuf) - 1) * ctypes.sizeof(ctypes.c_wchar)
                vsize = ctypes.c_uint32(max_bytes)
                if advapi32.RegQueryValueExW(
                    hkey, "PortName", None, ctypes.byref(vtype), vbuf, ctypes.byref(vsize)
                ) == 0 and vtype.value == _REG_SZ and vsize.value <= max_bytes:
                    norm = normalize_port_entry(dev_id, par_id, vbuf.value)
                    if norm is not None:
                        ports.append(norm)
            finally:
                advapi32.RegCloseKey(hkey)
    finally:
        setupapi.SetupDiDestroyDeviceInfoList(hdev)
    return ports


def _win32_query_port(com_port: str) -> Tuple[str, Optional[Tuple[int, bool]]]:
    """Query one verified 1532:052C COM port. Returns (status_tag, (pct, charging)|None)."""
    if sys.platform != "win32" or not isinstance(com_port, str) or COM_NAME_RE.fullmatch(com_port) is None:
        return "unsupported", None
    if hid_guard.fullscreen_io_frozen():
        return "frozen", None   # fullscreen freeze: do not even open (SET_LINE_CODING) the port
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
        dcb = _DCB()
        dcb.DCBlength = ctypes.sizeof(_DCB)
        if not k32.GetCommState(handle, ctypes.byref(dcb)):
            return "io_error", None
        dcb.BaudRate = BAUD_RATE
        dcb.ByteSize = 8
        dcb.Parity = 0
        dcb.StopBits = 0
        dcb.fFlags = 0x0001  # fBinary
        if not k32.SetCommState(handle, ctypes.byref(dcb)):
            return "io_error", None
        timeouts = _COMMTIMEOUTS(25, 0, 100, 0, 150)
        if not k32.SetCommTimeouts(handle, ctypes.byref(timeouts)):
            return "io_error", None
        k32.PurgeComm(handle, _PURGE_RX_TX)

        req = make_battery_request()
        if hid_guard.fullscreen_io_frozen():
            # Defence in depth: raw serial is outside GuardedHidDevice; no write while frozen.
            return "frozen", None
        written = ctypes.c_uint32(0)
        if not k32.WriteFile(handle, req, len(req), ctypes.byref(written), None) or written.value != len(req):
            return "io_error", None

        start = time.monotonic()
        if not math.isfinite(start):
            return "io_error", None
        acc = bytearray()
        chunk = ctypes.create_string_buffer(128)
        deadline = start + EXCHANGE_TIMEOUT_S
        for _ in range(MAX_READS):
            now = time.monotonic()
            if not math.isfinite(now) or now >= deadline:
                break
            got = ctypes.c_uint32(0)
            if not k32.ReadFile(handle, chunk, 128, ctypes.byref(got), None):
                break
            if got.value > 0:
                acc.extend(chunk.raw[:min(got.value, 128)])
                if len(acc) > 512:
                    del acc[:-64]
                parsed = parse_battery_reply(bytes(acc))
                if parsed is not None:
                    level, charging = parsed
                    if level is None:
                        return "offline", None
                    return "ok", (level, charging)
        return "no_reply", None
    finally:
        k32.CloseHandle(handle)


class RazerKrakenV3ProProvider(Provider):
    name = "razer_kraken_v3pro"

    def __init__(
        self,
        *,
        enumerate_ports: Optional[Callable[[], List[Tuple[str, str]]]] = None,
        query_port: Optional[Callable[[str], Tuple[str, Optional[Tuple[int, bool]]]]] = None,
        running_processes: Optional[Callable[[], FrozenSet[str]]] = None,
    ):
        self._diag: List[str] = []
        self._enumerate_ports = enumerate_ports or _win32_enumerate_ports
        self._query_port = query_port or _win32_query_port
        self._running_processes = running_processes or processes.snapshot

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        try:
            ports = self._enumerate_ports()
        except Exception as error:
            self._diag.append(f"port enum error: {error}")
            return []
        if not ports:
            return []
        try:
            raw_procs = self._running_processes()
        except Exception as error:
            self._diag.append(f"Kraken V3 Pro skipped: process check failed ({error})")
            return []
        active = {str(p).strip().casefold() for p in (raw_procs or ())}
        if active & SYNAPSE_PROCESSES:
            self._diag.append("Kraken V3 Pro skipped: Razer Synapse running")
            return []
        out: List[DeviceStatus] = []
        seen = set()
        for entry in ports:
            if not isinstance(entry, (tuple, list)) or len(entry) != 2:
                continue
            physical, com_port = entry
            if not isinstance(physical, str) or not isinstance(com_port, str):
                continue
            phys_clean = physical.strip()
            com_clean = com_port.strip().upper()
            if not phys_clean or COM_NAME_RE.fullmatch(com_clean) is None:
                continue
            phys_key = phys_clean.casefold()
            if phys_key in seen:
                continue
            seen.add(phys_key)
            try:
                query_res = self._query_port(com_clean)
            except (OSError, ValueError) as error:
                self._diag.append(f"Kraken V3 Pro COM query error: {error}")
                continue
            if not isinstance(query_res, tuple) or len(query_res) != 2:
                continue
            tag, result = query_res
            if tag == "busy":
                self._diag.append("Kraken V3 Pro COM port busy (Razer Synapse open?)")
                continue
            if tag == "offline":
                out.append(DeviceStatus(
                    f"razer_kraken_v3pro:{phys_clean}", PIDS[PID], None, False, False, self.name,
                    kind="headset", connection_known=True, charging_known=False,
                    physical_id=phys_clean, verification_level="C", level_unavailable=True,
                ))
                continue
            if tag == "ok" and isinstance(result, tuple) and len(result) == 2:
                level, charging = result
                if type(level) is not int or not 1 <= level <= 100 or not isinstance(charging, bool):
                    continue
                out.append(DeviceStatus(
                    f"razer_kraken_v3pro:{phys_clean}", PIDS[PID], level, charging, True, self.name,
                    kind="headset", connection_known=True, charging_known=True,
                    physical_id=phys_clean, verification_level="C",
                ))
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

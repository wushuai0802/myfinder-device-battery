"""ATK N9 Ultra (373B:1204) read-only USB CDC serial battery reader (verification C).

Protocol derived from official ATK Hub 3.2.31 (`demoMode.store-BX86g6j2.js`
`uj` / `model:"n9-pro"` Web Serial 9600/8N1) and corroborated by real Windows 11
hardware capture on `USB\\VID_373B&PID_1204&MI_05` (COM4, matching ATK HUB 50%):
- Enumerates present Windows COM ports strictly via SetupAPI (`GUID_DEVINTERFACE_COMPORT`),
  matching only `USB\\VID_373B&PID_1204&MI_05` and resolving the composite USB parent
  `USB\\VID_373B&PID_1204\\<instance>` via `CM_Get_Parent` so `physical_id` aligns with
  `topology.discover()` and multi-receiver isolation holds. Never touches any other COM port.
- Opens the verified port at 9600 baud, 8N1, DTR/RTS enabled, no flow control, using
  system-directory Win32 DLLs (`winmode=LOAD_LIBRARY_SEARCH_SYSTEM32`).
- Read-only exchange (64-byte frames, strictly forbidding EQ/mic/effect/surround setters):
  1. Link status query `02 00 04` + 61 zeros -> skips unsolicited 64-byte event frames
     (e.g. observed `04 00 82 ...`) and validates `04 00 04 00 <0|1>`.
  2. Only when connected (`frame[4] == 1`), sends battery query `02 00 03` + 61 zeros ->
     validates `04 00 03 00 <val>`, extracting `level = val & 0x7F` (1..100, rejecting 0)
     and `charging = bool(val & 0x80)` (kept `charging_known = False` until plugged-in
     charging transition is hardware-verified).
"""
from __future__ import annotations

import ctypes
import math
import re
import sys
import time
from typing import Callable, List, Optional, Tuple

import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x373B
PID = 0x1204
PIDS = {
    0x1204: "ATK N9 Ultra",
    0x1203: "ATK N9 Ultra",
    0x11CB: "ATK N9 Pro",
    0x11CA: "ATK N9 Pro",
}

FRAME_BYTES = 64
CMD_AUTH = 0x00
SUBCMD_BATTERY = 0x03
SUBCMD_STATUS = 0x04
REPLY_LEN_FIELD = 0x04
REPLY_OK_FLAG = 0x00

BAUD_RATE = 9600
READ_TIMEOUT_S = 1.2
READ_CHUNK_TIMEOUT_MS = 300
WRITE_TIMEOUT_MS = 500
MAX_READ_CHUNKS = 16
MAX_BUFFER_BYTES = 1024

MI05_ID_RE = re.compile(
    r"USB\\VID_373B&PID_(1204|1203|11CB|11CA)(?:&REV_[0-9A-F]{4})?&MI_05\\[^\\\s]+",
    re.I | re.ASCII,
)
PARENT_ID_RE = re.compile(
    r"USB\\VID_373B&PID_(1204|1203|11CB|11CA)(?:&REV_[0-9A-F]{4})?\\[^\\\s]+",
    re.I | re.ASCII,
)
COM_NAME_RE = re.compile(r"COM[1-9]\d{0,2}", re.I | re.ASCII)

# Win32 constants
_LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x00000800
_DIGCF_PRESENT = 0x00000002
_DIGCF_DEVICEINTERFACE = 0x00000010
_DICS_FLAG_GLOBAL = 0x00000001
_DIREG_DEV = 0x00000001
_KEY_READ = 0x00020019
_REG_SZ = 1
_GENERIC_READ = 0x80000000
_GENERIC_WRITE = 0x40000000
_OPEN_EXISTING = 3
_PURGE_TXCLEAR = 0x0004
_PURGE_RXCLEAR = 0x0008
_ERROR_ACCESS_DENIED = 5
_INVALID_HANDLE_VALUE = ctypes.c_void_p(-1).value
# DCB fFlags: fBinary(bit0)=1, fDtrControl(bits4..5)=1(ENABLE), fRtsControl(bits12..13)=1(ENABLE)
_DCB_FLAGS_9600_8N1 = 0x0001 | (1 << 4) | (1 << 12)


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
        ("ByteSize", ctypes.c_uint8),
        ("Parity", ctypes.c_uint8),
        ("StopBits", ctypes.c_uint8),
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
    0x86E0D1E0,
    0x8089,
    0x11D0,
    (ctypes.c_ubyte * 8)(0x9C, 0xE4, 0x08, 0x00, 0x3E, 0x30, 0x1F, 0x73),
)


class SerialPortBusyError(OSError):
    """Raised when the COM port is held open exclusively (e.g. by ATK HUB)."""


class SerialPortConfigError(OSError):
    """Raised when DCB/COMMTIMEOUTS configuration fails on an opened port."""


def build_request(subcmd: int) -> bytes:
    """Build one 64-byte read-only AUTH serial query (status=0x04 or battery=0x03 only)."""
    if type(subcmd) is not int or subcmd not in (SUBCMD_STATUS, SUBCMD_BATTERY):
        raise ValueError("undocumented or write ATK N9 serial command forbidden")
    return bytes((0x02, CMD_AUTH, subcmd)) + bytes(FRAME_BYTES - 3)


STATUS_REQUEST = build_request(SUBCMD_STATUS)
BATTERY_REQUEST = build_request(SUBCMD_BATTERY)


def parse_status_frame(raw: object) -> Optional[bool]:
    """Parse one 64-byte status reply (`04 00 04 00 <0|1> ...`), ignoring other subcommands."""
    if not isinstance(raw, (bytes, bytearray)) or len(raw) != FRAME_BYTES:
        return None
    if (raw[0] != REPLY_LEN_FIELD or raw[1] != CMD_AUTH
            or raw[2] != SUBCMD_STATUS or raw[3] != REPLY_OK_FLAG):
        return None
    if raw[4] not in (0, 1):
        return None
    return raw[4] == 1


def parse_battery_frame(raw: object) -> Optional[Tuple[int, bool]]:
    """Parse one 64-byte battery reply (`04 00 03 00 <val> ...`) into (level 1..100, charging)."""
    if not isinstance(raw, (bytes, bytearray)) or len(raw) != FRAME_BYTES:
        return None
    if (raw[0] != REPLY_LEN_FIELD or raw[1] != CMD_AUTH
            or raw[2] != SUBCMD_BATTERY or raw[3] != REPLY_OK_FLAG):
        return None
    value = raw[4]
    level = value & 0x7F
    charging = bool(value & 0x80)
    if not 1 <= level <= 100:
        return None
    return level, charging


def extract_matching_frame(buf: bytearray, parser: Callable[[bytes], object]):
    """Consume aligned 64-byte frames from `buf` until `parser` returns a non-None match."""
    if not isinstance(buf, bytearray) or not callable(parser):
        return None
    while len(buf) >= FRAME_BYTES:
        frame = bytes(buf[:FRAME_BYTES])
        del buf[:FRAME_BYTES]
        parsed = parser(frame)
        if parsed is not None:
            return parsed
    return None


def normalize_port_entry(device_id: object, parent_id: object, port_name: object) -> Optional[Tuple[str, str]]:
    """Validate and normalize one SetupAPI COM port entry into (physical_id, COMx)."""
    if (not isinstance(device_id, str) or not isinstance(parent_id, str)
            or not isinstance(port_name, str)):
        return None
    dev_s = device_id.strip()
    par_s = parent_id.strip()
    com_s = port_name.strip().upper()
    m_dev = MI05_ID_RE.fullmatch(dev_s)
    m_par = PARENT_ID_RE.fullmatch(par_s)
    if (m_dev is None
            or m_par is None
            or m_dev.group(1).upper() != m_par.group(1).upper()
            or COM_NAME_RE.fullmatch(com_s) is None):
        return None
    return f"pnp:{par_s.lower()}", com_s


def _win32_enumerate_ports() -> List[Tuple[str, str]]:
    """Enumerate present Windows COM ports belonging strictly to USB\\VID_373B&PID_1204&MI_05."""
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
        ctypes.byref(_GUID_DEVINTERFACE_COMPORT),
        None,
        None,
        _DIGCF_PRESENT | _DIGCF_DEVICEINTERFACE,
    )
    if not hdev or hdev == _INVALID_HANDLE_VALUE:
        raise OSError("SetupDiGetClassDevsW failed")

    ports: List[Tuple[str, str]] = []
    try:
        index = 0
        while True:
            info = _SP_DEVINFO_DATA()
            info.cbSize = ctypes.sizeof(_SP_DEVINFO_DATA)
            if not setupapi.SetupDiEnumDeviceInfo(hdev, index, ctypes.byref(info)):
                break
            index += 1

            dev_buf = ctypes.create_unicode_buffer(512)
            if cfgmgr32.CM_Get_Device_IDW(info.DevInst, dev_buf, len(dev_buf), 0) != 0:
                continue
            dev_id = dev_buf.value
            if MI05_ID_RE.fullmatch(dev_id.strip()) is None:
                continue

            parent_inst = ctypes.c_uint32(0)
            if cfgmgr32.CM_Get_Parent(ctypes.byref(parent_inst), info.DevInst, 0) != 0:
                continue
            parent_buf = ctypes.create_unicode_buffer(512)
            if cfgmgr32.CM_Get_Device_IDW(parent_inst.value, parent_buf, len(parent_buf), 0) != 0:
                continue

            hkey = setupapi.SetupDiOpenDevRegKey(
                hdev, ctypes.byref(info), _DICS_FLAG_GLOBAL, 0, _DIREG_DEV, _KEY_READ
            )
            if not hkey or hkey == _INVALID_HANDLE_VALUE:
                continue
            try:
                val_type = ctypes.c_uint32(0)
                val_buf = ctypes.create_unicode_buffer(64)
                val_bytes = ctypes.c_uint32(ctypes.sizeof(val_buf) - ctypes.sizeof(ctypes.c_wchar))
                rc = advapi32.RegQueryValueExW(
                    hkey, "PortName", None, ctypes.byref(val_type), val_buf, ctypes.byref(val_bytes)
                )
                if rc != 0 or val_type.value != _REG_SZ:
                    continue
                port_name = val_buf.value
            finally:
                advapi32.RegCloseKey(hkey)

            normalized = normalize_port_entry(dev_id, parent_buf.value, port_name)
            if normalized is not None:
                ports.append(normalized)
    finally:
        setupapi.SetupDiDestroyDeviceInfoList(hdev)
    return ports


class _Win32SerialPort:
    """Minimal synchronous Win32 COM port wrapper using System32 kernel32.dll."""

    def __init__(self, port_name: str):
        if sys.platform != "win32":
            raise OSError("Win32 serial ports unavailable on this platform")
        if COM_NAME_RE.fullmatch(port_name) is None:
            raise ValueError("invalid COM port name")
        self._k32 = ctypes.WinDLL("kernel32.dll", winmode=_LOAD_LIBRARY_SEARCH_SYSTEM32, use_last_error=True)
        self._k32.CreateFileW.argtypes = [
            ctypes.c_wchar_p, ctypes.c_uint32, ctypes.c_uint32,
            ctypes.c_void_p, ctypes.c_uint32, ctypes.c_uint32, ctypes.c_void_p,
        ]
        self._k32.CreateFileW.restype = ctypes.c_void_p
        self._k32.GetCommState.argtypes = [ctypes.c_void_p, ctypes.POINTER(_DCB)]
        self._k32.GetCommState.restype = ctypes.c_int
        self._k32.SetCommState.argtypes = [ctypes.c_void_p, ctypes.POINTER(_DCB)]
        self._k32.SetCommState.restype = ctypes.c_int
        self._k32.SetCommTimeouts.argtypes = [ctypes.c_void_p, ctypes.POINTER(_COMMTIMEOUTS)]
        self._k32.SetCommTimeouts.restype = ctypes.c_int
        self._k32.PurgeComm.argtypes = [ctypes.c_void_p, ctypes.c_uint32]
        self._k32.PurgeComm.restype = ctypes.c_int
        self._k32.WriteFile.argtypes = [
            ctypes.c_void_p, ctypes.c_void_p, ctypes.c_uint32,
            ctypes.POINTER(ctypes.c_uint32), ctypes.c_void_p,
        ]
        self._k32.WriteFile.restype = ctypes.c_int
        self._k32.ReadFile.argtypes = [
            ctypes.c_void_p, ctypes.c_void_p, ctypes.c_uint32,
            ctypes.POINTER(ctypes.c_uint32), ctypes.c_void_p,
        ]
        self._k32.ReadFile.restype = ctypes.c_int
        self._k32.CloseHandle.argtypes = [ctypes.c_void_p]
        self._k32.CloseHandle.restype = ctypes.c_int

        handle = self._k32.CreateFileW(
            f"\\\\.\\{port_name.upper()}",
            _GENERIC_READ | _GENERIC_WRITE,
            0,
            None,
            _OPEN_EXISTING,
            0,
            None,
        )
        if not handle or handle == _INVALID_HANDLE_VALUE:
            err = ctypes.get_last_error()
            if err == _ERROR_ACCESS_DENIED:
                raise SerialPortBusyError("COM port access denied")
            raise OSError(f"CreateFileW failed ({err})")
        self._handle = handle
        try:
            dcb = _DCB()
            dcb.DCBlength = ctypes.sizeof(_DCB)
            if not self._k32.GetCommState(handle, ctypes.byref(dcb)):
                raise SerialPortConfigError("GetCommState failed")
            dcb.BaudRate = BAUD_RATE
            dcb.fFlags = _DCB_FLAGS_9600_8N1
            dcb.ByteSize = 8
            dcb.Parity = 0
            dcb.StopBits = 0
            if not self._k32.SetCommState(handle, ctypes.byref(dcb)):
                raise SerialPortConfigError("SetCommState failed")

            timeouts = _COMMTIMEOUTS(
                ReadIntervalTimeout=50,
                ReadTotalTimeoutMultiplier=0,
                ReadTotalTimeoutConstant=READ_CHUNK_TIMEOUT_MS,
                WriteTotalTimeoutMultiplier=0,
                WriteTotalTimeoutConstant=WRITE_TIMEOUT_MS,
            )
            if not self._k32.SetCommTimeouts(handle, ctypes.byref(timeouts)):
                raise SerialPortConfigError("SetCommTimeouts failed")
            self.purge(rx=True, tx=True)
        except Exception:
            self.close()
            raise

    def purge(self, *, rx: bool = True, tx: bool = False) -> None:
        flags = (_PURGE_RXCLEAR if rx else 0) | (_PURGE_TXCLEAR if tx else 0)
        if flags and self._handle:
            self._k32.PurgeComm(self._handle, flags)

    def write(self, data: bytes) -> int:
        if not self._handle:
            raise OSError("serial port closed")
        if hid_guard.fullscreen_io_frozen():
            # Defence in depth: raw serial is outside GuardedHidDevice; no WriteFile while frozen.
            return 0
        written = ctypes.c_uint32(0)
        buf = ctypes.create_string_buffer(data, len(data))
        if not self._k32.WriteFile(self._handle, buf, len(data), ctypes.byref(written), None):
            raise OSError("WriteFile failed")
        return int(written.value)

    def read(self, size: int) -> bytes:
        if not self._handle:
            raise OSError("serial port closed")
        read_bytes = ctypes.c_uint32(0)
        buf = ctypes.create_string_buffer(size)
        if not self._k32.ReadFile(self._handle, buf, size, ctypes.byref(read_bytes), None):
            raise OSError("ReadFile failed")
        return buf.raw[:read_bytes.value]

    def close(self) -> None:
        handle = self._handle
        self._handle = None
        if handle and handle != _INVALID_HANDLE_VALUE:
            if not self._k32.CloseHandle(handle):
                raise OSError("CloseHandle failed")


class AtkN9SerialProvider(Provider):
    name = "atk_n9_serial"

    def __init__(self, *, enumerate_ports=None, open_port=None):
        self._diag: List[str] = []
        self._enumerate_ports = enumerate_ports or _win32_enumerate_ports
        self._open_port = open_port or _Win32SerialPort

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        any_1204_hid = False
        matched_pids: set[int] = set()
        scoped_physicals: set[str] = set()
        try:
            hid_infos = list(hidlist.enumerate(VID))
        except OSError:
            hid_infos = []
        if hid_infos:
            for info in hid_infos:
                if not isinstance(info, dict):
                    continue
                vid_val = info.get("vendor_id")
                pid_val = info.get("product_id")
                if type(vid_val) is int and vid_val == VID and type(pid_val) is int and pid_val in PIDS:
                    any_1204_hid = True
                    matched_pids.add(pid_val)
                    phys = info.get("physical_id")
                    if isinstance(phys, str) and phys.strip():
                        scoped_physicals.add(phys.strip().lower())
            if not any_1204_hid:
                # Scoped to a sibling 0x373B peripheral (e.g. ATK keyboard/mouse);
                # never open the N9 COM port or attach a headset card to it.
                return []

        try:
            ports = self._enumerate_ports()
        except (OSError, ValueError):
            self._diag.append("N9 serial port enumeration failed")
            return []

        valid_ports: List[Tuple[str, str]] = [
            (entry[0], entry[1]) for entry in (ports or ())
            if isinstance(entry, (tuple, list)) and len(entry) == 2
            and isinstance(entry[0], str) and entry[0]
            and isinstance(entry[1], str) and entry[1]
        ]
        if scoped_physicals:
            valid_ports = [(physical, com) for physical, com in valid_ports if physical.lower() in scoped_physicals]

        if not valid_ports:
            if any_1204_hid:
                first_pid = sorted(matched_pids)[0] if matched_pids else PID
                self._diag.append(f"N9 serial port missing for 373B:{first_pid:04X}")
            return []

        grouped: dict[str, List[str]] = {}
        for physical, com_name in valid_ports:
            grouped.setdefault(physical, []).append(com_name)

        result: List[DeviceStatus] = []
        for physical, com_names in sorted(grouped.items()):
            unique_ports = sorted(set(com_names))
            if len(unique_ports) != 1:
                self._diag.append("N9 serial port ambiguous for parent")
                continue
            reading = self._query_port(unique_ports[0])
            if reading is None:
                continue
            level, charging = reading
            pid_match = re.search(r"pid_([0-9a-f]{4})", physical, re.I)
            dev_pid = int(pid_match.group(1), 16) if pid_match else PID
            result.append(DeviceStatus(
                f"{self.name}:{physical}",
                PIDS.get(dev_pid, PIDS[PID]),
                level=level,
                charging=charging,
                online=True,
                source=self.name,
                kind="headset",
                physical_id=physical,
                connection_known=True,
                charging_known=False,
                verification_level="C",
            ))
        return result

    def _exchange(self, port, request: bytes, parser: Callable[[bytes], object]):
        port.purge(rx=True, tx=False)
        written = port.write(request)
        if type(written) is not int or written <= 0 or written < FRAME_BYTES:
            self._diag.append("N9 serial write failed")
            return None
        buf = bytearray()
        now = time.monotonic()
        if not math.isfinite(now):
            return None
        deadline = now + READ_TIMEOUT_S
        for _ in range(MAX_READ_CHUNKS):
            cur = time.monotonic()
            if not math.isfinite(cur) or cur >= deadline:
                break
            chunk = port.read(FRAME_BYTES)
            if isinstance(chunk, (bytes, bytearray)) and chunk:
                buf.extend(chunk)
                if len(buf) > MAX_BUFFER_BYTES:
                    break
                matched = extract_matching_frame(buf, parser)
                if matched is not None:
                    return matched
        return None

    def _query_port(self, com_name: str) -> Optional[Tuple[int, bool]]:
        port = None
        if hid_guard.fullscreen_io_frozen():
            return None   # fullscreen freeze: do not open (SET_LINE_CODING) the COM port
        try:
            port = self._open_port(com_name)
        except SerialPortBusyError:
            self._diag.append("N9 serial port busy (ATK HUB open?)")
            return None
        except SerialPortConfigError:
            self._diag.append("N9 serial config failed")
            return None
        except (OSError, ValueError):
            self._diag.append("N9 serial port open failed")
            return None

        try:
            connected = self._exchange(port, STATUS_REQUEST, parse_status_frame)
            if connected is None:
                if not self._diag:
                    self._diag.append("N9 serial status reply timeout")
                return None
            if not connected:
                self._diag.append("N9 headset disconnected")
                return None

            reading = self._exchange(port, BATTERY_REQUEST, parse_battery_frame)
            if reading is None:
                if not self._diag:
                    self._diag.append("N9 serial battery reply timeout")
                return None
            return reading
        except (OSError, ValueError):
            self._diag.append("N9 serial I/O failed")
            return None
        finally:
            if port is not None:
                try:
                    port.close()
                except OSError:
                    self._diag.append("N9 serial close failed")

    def diagnostics(self) -> List[str]:
        return list(self._diag)

"""Passive zero-write Apple AirPods / Beats BLE Continuity battery reader.

Reads battery percentages solely from passive Apple Continuity Proximity Pairing
BLE advertisements (Company ID 0x004C, TLV type 0x07, length 0x19, subtype 0x01):
  [0] 0x07  [1] 0x19  [2] 0x01  [3..4] model ID (LE16, 0x20xx)
  [5] status byte: bit 5 (0x20) = left bud broadcasts; bit 1 (0x02) = primary in-ear;
      bit 3 (0x08) = secondary in-ear; bit 6 (0x40) = secondary in-case
  [6] dual-bud: low nibble = broadcasting bud, high nibble = other bud (0..10 -> *10%, 15 = unknown)
      single-battery models: low nibble = battery (or high nibble if low == 0)
  [7] high nibble: bit 0 = broadcasting/single charging, bit 1 = other bud charging, bit 2 = case charging;
      low nibble = charging case level (0..10 -> *10%, 15 = unknown)

Zero HID/BLE writes, zero pairing interference. Only displays AirPods/Beats whose
model matches an Apple Bluetooth audio device currently connected to this Windows PC.
Protocol facts cross-checked (Clean-Room) against AirPodsDesktop AppleCP.h and
ferloom/Wireless-Device-Battery-Monitor (BatteryHub v2.6, GPL-3.0).
"""
from __future__ import annotations

import base64
import ctypes
from dataclasses import dataclass
from datetime import datetime, timezone
import json
import os
import re
import subprocess
import sys
import threading
import time
from typing import Callable, Dict, Iterable, List, Optional, Tuple

from .base import DeviceStatus, Provider, log

APPLE_COMPANY_ID = 0x004C

# Single-battery Apple/Beats headphones (no separate left/right/case split).
SINGLE_BATTERY_MODELS = frozenset({
    0x200A,  # AirPods Max (Lightning)
    0x201F,  # AirPods Max (USB-C)
    0x202D,  # AirPods Max variant
    0x2003,  # Powerbeats3
    0x2005,  # BeatsX
    0x2006,  # Beats Solo3
    0x2009,  # Beats Studio3
    0x200C,  # Beats Solo Pro
    0x200D,  # Powerbeats4
    0x2010,  # Beats Flex
    0x2017,  # Beats Studio Pro
    0x2025,  # Beats Solo 4
})

MODEL_NAMES: Dict[int, str] = {
    0x2002: "AirPods",
    0x200F: "AirPods (2nd gen)",
    0x2013: "AirPods (3rd gen)",
    0x2019: "AirPods 4",
    0x201B: "AirPods 4 (ANC)",
    0x200E: "AirPods Pro",
    0x2014: "AirPods Pro (2nd gen)",
    0x2024: "AirPods Pro (2nd gen, USB-C)",
    0x2027: "AirPods Pro (3rd gen)",
    0x200A: "AirPods Max",
    0x201F: "AirPods Max (USB-C)",
    0x200B: "Powerbeats Pro",
    0x2011: "Beats Studio Buds",
    0x2012: "Beats Fit Pro",
    0x2016: "Beats Studio Buds +",
    0x2017: "Beats Studio Pro",
    0x2025: "Beats Solo 4",
    0x2026: "Beats Solo Buds",
}

SIDE_KEEP_SECONDS = 60.0
CONNECTED_MAX_AGE_SECONDS = 300.0
ADVERT_KEEP_SECONDS = 300.0
MIN_CONNECTED_RSSI = -90
MIN_NAME_ONLY_RSSI = -65
RSSI_SPREAD = 15  # dB spread to filter out weaker nearby pairs
MAX_ADDRESSES = 64
MAX_TLV_ITERATIONS = 32
MAX_PS_STDOUT_BYTES = 65536
SCAN_FAILURE_BACKOFF_SECONDS = 60.0

_SCAN_SINGLE_FLIGHT = threading.Lock()

_LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x00000800
_CM_GETIDLIST_FILTER_PRESENT = 0x00000100
_CM_LOCATE_DEVNODE_NORMAL = 0x00000000
_CR_SUCCESS = 0
_CR_BUFFER_SMALL = 0x0000001A
_DEVPROP_TYPE_BOOLEAN = 0x00000011
_DEVPROP_TYPE_STRING = 0x00000012
_DEVPROP_TYPE_GUID = 0x0000000D

_APPLE_VID_PID_RE = re.compile(r"_VID&0001004C.*?_PID&([0-9A-F]{4})", re.I)

_PS_BLE_SCAN_SCRIPT = r"""
$ErrorActionPreference = 'Stop'
[void][Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementWatcher, Windows.Devices.Bluetooth.Advertisement, ContentType=WindowsRuntime]
[void][Windows.Devices.Bluetooth.Advertisement.BluetoothLEScanningMode, Windows.Devices.Bluetooth.Advertisement, ContentType=WindowsRuntime]
[void][Windows.Devices.Bluetooth.Advertisement.BluetoothLEManufacturerData, Windows.Devices.Bluetooth.Advertisement, ContentType=WindowsRuntime]
[void][Windows.Storage.Streams.DataReader, Windows.Storage.Streams, ContentType=WindowsRuntime]

$records = New-Object 'System.Collections.Concurrent.ConcurrentQueue[object]'
$watcher = New-Object Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementWatcher
$watcher.ScanningMode = [Windows.Devices.Bluetooth.Advertisement.BluetoothLEScanningMode]::Passive
$mdFilter = New-Object Windows.Devices.Bluetooth.Advertisement.BluetoothLEManufacturerData
$mdFilter.CompanyId = [uint16]0x004C
$watcher.AdvertisementFilter.Advertisement.ManufacturerData.Add($mdFilter)

$job = Register-ObjectEvent -InputObject $watcher -EventName Received -MessageData $records -Action {
    try {
        $q = $Event.MessageData
        $ev = $EventArgs
        $addr = [uint64]$ev.BluetoothAddress
        $rssi = [int]$ev.RawSignalStrengthInDBm
        $mdata = $ev.Advertisement.GetManufacturerDataByCompanyId([uint16]0x004C)
        for ($i = 0; $i -lt $mdata.Count; $i++) {
            $buf = $mdata[$i].Data
            if ($null -eq $buf -or $buf.Length -lt 27) { continue }
            $reader = [Windows.Storage.Streams.DataReader]::FromBuffer($buf)
            $bytes = New-Object byte[] $buf.Length
            $reader.ReadBytes($bytes)
            $hex = [BitConverter]::ToString($bytes).Replace('-', '')
            $q.Enqueue(@{ addr = $addr; rssi = $rssi; data = $hex })
        }
    } catch {
        # Best-effort passive callback; ignore transient WinRT marshalling faults.
    }
}

try {
    $watcher.Start()
    $deadline = [DateTime]::UtcNow.AddMilliseconds(2200)
    while ([DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 150
        if ($records.Count -ge 12) { break }
    }
} finally {
    try { $watcher.Stop() } catch {}
    if ($job) {
        Unregister-Event -SubscriptionId $job.Id -ErrorAction SilentlyContinue
        Remove-Job -Id $job.Id -Force -ErrorAction SilentlyContinue
    }
}

$out = @()
$item = $null
while ($out.Count -lt 32 -and $records.TryDequeue([ref]$item)) {
    $out += $item
}
ConvertTo-Json -InputObject $out -Compress
"""


@dataclass(frozen=True)
class AppleAudioDevice:
    name: str
    pid: int
    connected: bool
    apple: bool


@dataclass(frozen=True)
class AirPodsAdvert:
    model: int
    single: bool
    left: Optional[int]
    right: Optional[int]
    case: Optional[int]
    left_charging: bool
    right_charging: bool
    case_charging: bool
    left_in_case: bool
    right_in_case: bool
    rssi: int = -127
    observed_at: float = 0.0
    observed_utc: Optional[str] = None


def _utc_iso(ts: Optional[float] = None) -> str:
    dt = datetime.now(timezone.utc) if ts is None else datetime.fromtimestamp(ts, tz=timezone.utc)
    return dt.isoformat().replace("+00:00", "Z")


def _nibble_level(n: int) -> Optional[int]:
    if 0 <= n <= 10:
        return n * 10
    return None


def parse_proximity(data: bytes, *, rssi: int = -127, observed_at: float = 0.0,
                    observed_utc: Optional[str] = None) -> Optional[AirPodsAdvert]:
    """Decode one 27+ byte Apple Continuity Proximity Pairing TLV (0x07 0x19 0x01)."""
    if len(data) < 27 or data[0] != 0x07 or data[1] != 0x19 or data[2] != 0x01:
        return None
    model = data[3] | (data[4] << 8)
    if (model & 0xFF00) != 0x2000:
        return None

    single = model in SINGLE_BATTERY_MODELS
    status = data[5]
    left_broadcasts = bool(status & 0x20)
    primary_in_ear = bool(status & 0x02)
    primary_in_case_flag = bool(status & 0x04)
    secondary_in_ear = bool(status & 0x08)
    secondary_in_case_flag = bool(status & 0x40)

    cur = data[6] & 0x0F
    other = (data[6] >> 4) & 0x0F
    chg = (data[7] >> 4) & 0x0F
    case_nib = data[7] & 0x0F

    if single:
        pct = _nibble_level(cur)
        charging = bool(chg & 0x01)
        if cur == 0 and 1 <= other <= 10:
            pct = _nibble_level(other)
            charging = bool(chg & 0x02)
        if pct is None:
            return None
        return AirPodsAdvert(
            model=model,
            single=True,
            left=pct,
            right=None,
            case=None,
            left_charging=charging,
            right_charging=False,
            case_charging=False,
            left_in_case=False,
            right_in_case=False,
            rssi=rssi,
            observed_at=observed_at,
            observed_utc=observed_utc,
        )

    left = _nibble_level(cur if left_broadcasts else other)
    right = _nibble_level(other if left_broadcasts else cur)
    left_chg = left is not None and bool(chg & (0x01 if left_broadcasts else 0x02))
    right_chg = right is not None and bool(chg & (0x02 if left_broadcasts else 0x01))
    case = _nibble_level(case_nib)
    case_chg = case is not None and bool(chg & 0x04)

    if left is None and right is None and case is None:
        return None

    left_in_ear = primary_in_ear if left_broadcasts else secondary_in_ear
    right_in_ear = secondary_in_ear if left_broadcasts else primary_in_ear
    left_case_flag = primary_in_case_flag if left_broadcasts else secondary_in_case_flag
    right_case_flag = secondary_in_case_flag if left_broadcasts else primary_in_case_flag
    left_in_case = bool(
        left is not None and (
            left_chg or (not left_in_ear and left_case_flag and case is not None)
        )
    )
    right_in_case = bool(
        right is not None and (
            right_chg or (not right_in_ear and right_case_flag and case is not None)
        )
    )

    return AirPodsAdvert(
        model=model,
        single=False,
        left=left,
        right=right,
        case=case,
        left_charging=left_chg,
        right_charging=right_chg,
        case_charging=case_chg,
        left_in_case=left_in_case,
        right_in_case=right_in_case,
        rssi=rssi,
        observed_at=observed_at,
        observed_utc=observed_utc,
    )


def parse_apple_manufacturer_data(buf: bytes, *, rssi: int = -127, observed_at: float = 0.0,
                                  observed_utc: Optional[str] = None) -> Optional[AirPodsAdvert]:
    """Walk Apple Continuity TLVs (company 0x004C) to locate a Proximity Pairing payload."""
    i = 0
    steps = 0
    total = len(buf)
    while i + 1 < total and steps < MAX_TLV_ITERATIONS:
        steps += 1
        tlv_type = buf[i]
        tlv_len = buf[i + 1]
        end = i + 2 + tlv_len
        if end > total:
            break
        if tlv_type == 0x07:
            parsed = parse_proximity(
                buf[i:end], rssi=rssi, observed_at=observed_at, observed_utc=observed_utc
            )
            if parsed is not None:
                return parsed
        i = end
    return None


def combine_adverts(adverts: Iterable[AirPodsAdvert], now: float) -> Optional[AirPodsAdvert]:
    """Merge recent advertisements for one AirPods pair without mixing nearby pairs."""
    items = list(adverts)
    if not items:
        return None
    recent = [a for a in items if max(0.0, now - a.observed_at) <= SIDE_KEEP_SECONDS]
    if not recent:
        return max(items, key=lambda a: a.observed_at)
    strongest = max(a.rssi for a in recent)
    near = [a for a in recent if a.rssi >= strongest - RSSI_SPREAD]
    best = max(near, key=lambda a: a.observed_at)
    if best.single:
        return best

    dual = [a for a in near if not a.single]
    left_src = max((a for a in dual if a.left is not None), key=lambda a: a.observed_at, default=None)
    right_src = max((a for a in dual if a.right is not None), key=lambda a: a.observed_at, default=None)
    case_src = max((a for a in dual if a.case is not None), key=lambda a: a.observed_at, default=None)

    left = left_src.left if left_src is not None else None
    left_chg = left_src.left_charging if left_src is not None else False
    left_in_case = left_src.left_in_case if left_src is not None else False
    right = right_src.right if right_src is not None else None
    right_chg = right_src.right_charging if right_src is not None else False
    right_in_case = right_src.right_in_case if right_src is not None else False
    case = case_src.case if case_src is not None else None
    case_chg = case_src.case_charging if case_src is not None else False

    if left is None and right is None and case is None:
        return None

    # Timestamp tracks the controlling reading (lowest active bud, else case, else newest).
    active_sources = [
        (src.left, src) for src, inc in ((left_src, left_in_case),) if src is not None and src.left is not None and not inc
    ] + [
        (src.right, src) for src, inc in ((right_src, right_in_case),) if src is not None and src.right is not None and not inc
    ]
    if active_sources:
        _, ref = min(active_sources, key=lambda pair: pair[0])
    elif case_src is not None:
        ref = case_src
    else:
        ref = best

    return AirPodsAdvert(
        model=best.model,
        single=False,
        left=left,
        right=right,
        case=case,
        left_charging=left_chg,
        right_charging=right_chg,
        case_charging=case_chg,
        left_in_case=left_in_case,
        right_in_case=right_in_case,
        rssi=best.rssi,
        observed_at=ref.observed_at,
        observed_utc=ref.observed_utc,
    )


def summarize_earbuds_top_level(advert: AirPodsAdvert) -> Tuple[Optional[int], bool, dict]:
    """Compute Contract B buds payload and backward-compatible top-level percent/charging.

    Contract B rule:
    - Top-level percent takes the lowest online bud that is NOT in the charging case.
    - If both buds are in the charging case (or neither bud reports), fall back to case level.
    - If case is also unavailable, fall back to the lowest reported bud level.
    """
    buds = {
        "left": advert.left,
        "right": advert.right,
        "case": advert.case,
        "leftCharging": bool(advert.left_charging and advert.left is not None),
        "rightCharging": bool(advert.right_charging and advert.right is not None),
        "caseCharging": bool(advert.case_charging and advert.case is not None),
        "leftInCase": bool(advert.left_in_case and advert.left is not None),
        "rightInCase": bool(advert.right_in_case and advert.right is not None),
    }

    active_buds: List[Tuple[int, bool]] = []
    if advert.left is not None and not buds["leftInCase"]:
        active_buds.append((advert.left, buds["leftCharging"]))
    if advert.right is not None and not buds["rightInCase"]:
        active_buds.append((advert.right, buds["rightCharging"]))

    if active_buds:
        level, charging = min(active_buds, key=lambda pair: pair[0])
        return level, charging, buds

    if advert.case is not None:
        return advert.case, buds["caseCharging"], buds

    any_buds: List[Tuple[int, bool]] = []
    if advert.left is not None:
        any_buds.append((advert.left, buds["leftCharging"]))
    if advert.right is not None:
        any_buds.append((advert.right, buds["rightCharging"]))
    if any_buds:
        level, charging = min(any_buds, key=lambda pair: pair[0])
        return level, charging, buds

    return None, False, buds


class _GUID(ctypes.Structure):
    _fields_ = [
        ("Data1", ctypes.c_uint32),
        ("Data2", ctypes.c_uint16),
        ("Data3", ctypes.c_uint16),
        ("Data4", ctypes.c_ubyte * 8),
    ]


class _DEVPROPKEY(ctypes.Structure):
    _fields_ = [
        ("fmtid", _GUID),
        ("pid", ctypes.c_uint32),
    ]


def _make_devpropkey(d1: int, d2: int, d3: int, d4: Tuple[int, ...], pid: int) -> _DEVPROPKEY:
    return _DEVPROPKEY(_GUID(d1, d2, d3, (ctypes.c_ubyte * 8)(*d4)), pid)


_KEY_CONNECTED = _make_devpropkey(0x83DA6326, 0x97A6, 0x4088, (0x94, 0x53, 0xA1, 0x92, 0x3F, 0x57, 0x3B, 0x29), 15)
_KEY_FRIENDLY_NAME = _make_devpropkey(0xA45C254E, 0xDF1C, 0x4EFD, (0x80, 0x20, 0x67, 0xD1, 0x46, 0xA8, 0x50, 0xE0), 14)
_KEY_CONTAINER_ID = _make_devpropkey(0x8C7ED206, 0x3F8A, 0x4827, (0xB3, 0xAB, 0xAE, 0x9E, 0x1F, 0xAE, 0xFC, 0x6C), 2)


def _read_devprop(cfgmgr, devinst: int, key: _DEVPROPKEY):
    prop_type = ctypes.c_uint32(0)
    size = ctypes.c_uint32(256)
    buf = ctypes.create_string_buffer(size.value)
    cr = cfgmgr.CM_Get_DevNode_PropertyW(
        devinst, ctypes.byref(key), ctypes.byref(prop_type), buf, ctypes.byref(size), 0
    )
    if cr == _CR_BUFFER_SMALL and 0 < size.value <= 4096:
        buf = ctypes.create_string_buffer(size.value)
        cr = cfgmgr.CM_Get_DevNode_PropertyW(
            devinst, ctypes.byref(key), ctypes.byref(prop_type), buf, ctypes.byref(size), 0
        )
    if cr != _CR_SUCCESS or size.value == 0:
        return None
    raw = buf.raw[:size.value]
    if prop_type.value == _DEVPROP_TYPE_BOOLEAN:
        return raw[0] != 0
    if prop_type.value == _DEVPROP_TYPE_STRING:
        return raw.decode("utf-16-le", errors="replace").rstrip("\x00")
    if prop_type.value == _DEVPROP_TYPE_GUID and len(raw) >= 16:
        return raw[:16].hex()
    return None


def paired_apple_audio_devices() -> List[AppleAudioDevice]:
    """Return Apple AirPods/Beats audio devices currently connected to this Windows PC."""
    if sys.platform != "win32":
        return []
    sysroot = os.environ.get("SystemRoot") or r"C:\Windows"
    dll_path = os.path.join(sysroot, "System32", "cfgmgr32.dll")
    try:
        cfgmgr = ctypes.WinDLL(dll_path, winmode=_LOAD_LIBRARY_SEARCH_SYSTEM32)
        cfgmgr.CM_Get_Device_ID_List_SizeW.argtypes = [ctypes.POINTER(ctypes.c_uint32), ctypes.c_wchar_p, ctypes.c_uint32]
        cfgmgr.CM_Get_Device_ID_List_SizeW.restype = ctypes.c_uint32
        cfgmgr.CM_Get_Device_ID_ListW.argtypes = [ctypes.c_wchar_p, ctypes.c_wchar_p, ctypes.c_uint32, ctypes.c_uint32]
        cfgmgr.CM_Get_Device_ID_ListW.restype = ctypes.c_uint32
        cfgmgr.CM_Locate_DevNodeW.argtypes = [ctypes.POINTER(ctypes.c_uint32), ctypes.c_wchar_p, ctypes.c_uint32]
        cfgmgr.CM_Locate_DevNodeW.restype = ctypes.c_uint32
        cfgmgr.CM_Get_DevNode_PropertyW.argtypes = [
            ctypes.c_uint32, ctypes.POINTER(_DEVPROPKEY), ctypes.POINTER(ctypes.c_uint32),
            ctypes.c_void_p, ctypes.POINTER(ctypes.c_uint32), ctypes.c_uint32,
        ]
        cfgmgr.CM_Get_DevNode_PropertyW.restype = ctypes.c_uint32

        length = ctypes.c_uint32(0)
        if cfgmgr.CM_Get_Device_ID_List_SizeW(ctypes.byref(length), "BTHENUM", _CM_GETIDLIST_FILTER_PRESENT) != _CR_SUCCESS:
            return []
        if length.value <= 1 or length.value > 2_000_000:
            return []
        buf = ctypes.create_unicode_buffer(length.value)
        if cfgmgr.CM_Get_Device_ID_ListW("BTHENUM", buf, length.value, _CM_GETIDLIST_FILTER_PRESENT) != _CR_SUCCESS:
            return []
    except (OSError, AttributeError, ValueError):
        return []

    by_container: Dict[str, Dict[str, object]] = {}
    for inst_id in (item for item in buf.value.split("\x00") if item):
        devinst = ctypes.c_uint32(0)
        if cfgmgr.CM_Locate_DevNodeW(ctypes.byref(devinst), inst_id, _CM_LOCATE_DEVNODE_NORMAL) != _CR_SUCCESS:
            continue
        cid = _read_devprop(cfgmgr, devinst.value, _KEY_CONTAINER_ID)
        if not cid:
            continue
        entry = by_container.setdefault(cid, {"name": "", "pid": 0, "connected": False, "apple": False})
        upper = inst_id.upper()
        m = _APPLE_VID_PID_RE.search(upper)
        if m:
            entry["apple"] = True
            try:
                entry["pid"] = int(m.group(1), 16)
            except ValueError:
                entry["pid"] = 0
        elif "_VID&0001004C" in upper:
            entry["apple"] = True
        if upper.startswith("BTHENUM\\DEV_"):
            friendly = _read_devprop(cfgmgr, devinst.value, _KEY_FRIENDLY_NAME)
            if isinstance(friendly, str) and friendly.strip():
                entry["name"] = friendly.strip()
            conn = _read_devprop(cfgmgr, devinst.value, _KEY_CONNECTED)
            if isinstance(conn, bool):
                entry["connected"] = conn

    out: List[AppleAudioDevice] = []
    for entry in by_container.values():
        name = str(entry["name"])
        pid = int(entry["pid"])
        connected = bool(entry["connected"])
        apple = bool(entry["apple"])
        if not connected:
            continue
        upper_name = name.upper()
        looks_apple = "AIRPODS" in upper_name or "BEATS" in upper_name
        apple_audio = apple and (pid & 0xFF00) == 0x2000
        if apple_audio or (looks_apple and pid == 0):
            out.append(AppleAudioDevice(name=name, pid=pid, connected=True, apple=apple))
    out.sort(key=lambda d: (d.pid == 0, d.pid, d.name))
    return out


def scan_apple_ble_adverts_windows(timeout_s: float = 5.0) -> List[Tuple[int, int, bytes]]:
    """Run a bounded single-flight passive WinRT BLE advertisement capture for Company ID 0x004C."""
    if sys.platform != "win32":
        return []
    sysroot = os.environ.get("SystemRoot") or r"C:\Windows"
    sys32 = os.path.join(sysroot, "System32")
    ps_exe = os.path.join(sys32, "WindowsPowerShell", "v1.0", "powershell.exe")
    if not os.path.isfile(ps_exe):
        return []
    if not _SCAN_SINGLE_FLIGHT.acquire(blocking=False):
        return []
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    encoded = base64.b64encode(_PS_BLE_SCAN_SCRIPT.encode("utf-16-le")).decode("ascii")
    try:
        proc = subprocess.run(
            [ps_exe, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            cwd=sys32 if os.path.isdir(sys32) else None,
            timeout=timeout_s,
            creationflags=flags,
            check=False,
        )
    except (OSError, subprocess.SubprocessError):
        return []
    finally:
        _SCAN_SINGLE_FLIGHT.release()
    raw_out = (proc.stdout or "").strip()
    if proc.returncode != 0 or not raw_out or len(raw_out) > MAX_PS_STDOUT_BYTES:
        return []
    try:
        parsed = json.loads(raw_out)
    except (ValueError, RecursionError):
        return []
    if isinstance(parsed, dict):
        parsed = [parsed]
    if not isinstance(parsed, list):
        return []
    out: List[Tuple[int, int, bytes]] = []
    for item in parsed[:32]:
        if not isinstance(item, dict):
            continue
        hex_str = item.get("data", "")
        if not isinstance(hex_str, str) or len(hex_str) < 54 or len(hex_str) > 512 or (len(hex_str) % 2) != 0:
            continue
        try:
            addr = int(item.get("addr", 0))
            rssi = int(item.get("rssi", -127))
            raw = bytes.fromhex(hex_str)
        except (TypeError, ValueError):
            continue
        if len(raw) >= 27:
            out.append((addr, rssi, raw))
    return out


class AirPodsBleProvider(Provider):
    """Pure passive Apple Continuity BLE advertisement reader for AirPods / Beats."""

    name = "airpods_ble"

    def __init__(
        self,
        *,
        paired_probe: Optional[Callable[[], List[AppleAudioDevice]]] = None,
        advert_scanner: Optional[Callable[[], List[Tuple[int, int, bytes]]]] = None,
        clock: Callable[[], float] = time.monotonic,
        wall_clock: Callable[[], float] = time.time,
    ):
        self._paired_probe = paired_probe or paired_apple_audio_devices
        self._advert_scanner = advert_scanner or scan_apple_ble_adverts_windows
        self._clock = clock
        self._wall_clock = wall_clock
        self._lock = threading.Lock()
        self._adverts: Dict[int, AirPodsAdvert] = {}
        self._diag: List[str] = []
        self._scan_backoff_until: float = 0.0

    def diagnostics(self) -> List[str]:
        return list(self._diag)

    def on_advert(self, addr: int, rssi: int, data: bytes) -> Optional[AirPodsAdvert]:
        """Ingest one passive 0x004C manufacturer-data frame into the bounded cache."""
        now_mono = self._clock()
        now_utc = _utc_iso(self._wall_clock())
        parsed = parse_apple_manufacturer_data(
            data, rssi=rssi, observed_at=now_mono, observed_utc=now_utc
        )
        if parsed is None:
            return None
        with self._lock:
            self._adverts[addr] = parsed
            cutoff = now_mono - ADVERT_KEEP_SECONDS
            stale = [k for k, v in self._adverts.items() if v.observed_at < cutoff]
            for k in stale:
                del self._adverts[k]
            while len(self._adverts) > MAX_ADDRESSES:
                oldest = min(self._adverts.items(), key=lambda item: item[1].observed_at)[0]
                del self._adverts[oldest]
        return parsed

    def _pick_for(self, dev: AppleAudioDevice, now_mono: float) -> Optional[AirPodsAdvert]:
        min_rssi = MIN_CONNECTED_RSSI if dev.pid != 0 else MIN_NAME_ONLY_RSSI
        with self._lock:
            candidates = [
                adv for adv in self._adverts.values()
                if (dev.pid == 0 or adv.model == dev.pid)
                and max(0.0, now_mono - adv.observed_at) <= CONNECTED_MAX_AGE_SECONDS
                and adv.rssi >= min_rssi
            ]
        return combine_adverts(candidates, now_mono)

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        try:
            devices = list(self._paired_probe())
        except (OSError, ValueError, RuntimeError):
            self._diag = ["Apple audio enumeration failed"]
            return []
        if not devices:
            self._diag = ["no connected Apple audio device"]
            return []

        now_mono = self._clock()
        packets: List[Tuple[int, int, bytes]] = []
        if now_mono >= self._scan_backoff_until:
            try:
                packets = list(self._advert_scanner())
            except (OSError, ValueError, RuntimeError):
                packets = []
                self._scan_backoff_until = now_mono + SCAN_FAILURE_BACKOFF_SECONDS
                self._diag.append("BLE passive scan unavailable; backing off")
        else:
            self._diag.append("BLE passive scan in backoff; using recent cache")

        for addr, rssi, raw in packets:
            self.on_advert(addr, rssi, raw)

        now_mono = self._clock()
        statuses: List[DeviceStatus] = []
        seen_pids = set()
        for dev in devices:
            if dev.pid != 0 and dev.pid in seen_pids:
                continue
            adv = self._pick_for(dev, now_mono)
            if adv is None:
                continue
            if dev.pid != 0:
                seen_pids.add(dev.pid)
            display_name = dev.name or MODEL_NAMES.get(adv.model, "AirPods")
            key = f"airpods_ble:{adv.model:04X}:{display_name}"
            approx_note = "BLE proximity" if dev.pid == 0 else ""
            if adv.single:
                statuses.append(DeviceStatus(
                    key=key,
                    name=display_name,
                    level=adv.left,
                    charging=adv.left_charging,
                    online=True,
                    source=self.name,
                    approx=approx_note,
                    kind="headset",
                    via="bluetooth",
                    source_quality="device_reply",
                    measured_at_utc=adv.observed_utc,
                    connection_known=True,
                    charging_known=True,
                ))
            else:
                top_level, top_charging, buds = summarize_earbuds_top_level(adv)
                if top_level is None:
                    continue
                statuses.append(DeviceStatus(
                    key=key,
                    name=display_name,
                    level=top_level,
                    charging=top_charging,
                    online=True,
                    source=self.name,
                    approx=approx_note,
                    kind="earbuds",
                    via="bluetooth",
                    source_quality="device_reply",
                    measured_at_utc=adv.observed_utc,
                    connection_known=True,
                    charging_known=True,
                    buds=buds,
                ))

        if not statuses:
            self._diag.append("connected Apple audio waiting for BLE advert")
        else:
            log.debug("airpods_ble: reported %d device(s)", len(statuses))
        return statuses

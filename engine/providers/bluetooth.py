"""Bluetooth devices whose battery level Windows itself knows
(the ones shown in Settings > Bluetooth & devices).

Battery:  DEVPKEY_Bluetooth_Battery {104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2 (PnP)
Link:     WinRT BluetoothDevice.ConnectionStatus (BluetoothLEDevice for LE),
          queried directly by MAC address: the same source Windows Settings uses.
          Fallback when WinRT is unavailable: the undocumented PnP key
          {83DA6326-97A6-4088-9453-A1923F573B29} 15 (in practice it flickers:
          some headsets report False while playing audio).

One physical device is several PnP nodes in Windows: the root node
(BTHENUM\\DEV_<MAC>, BTHLE\\DEV_<MAC>) and service nodes. Nodes of one device
are matched by the MAC address found in every node's instance id.
Prefer cfgmgr32 and the local WinRT bridge. Older packages use PowerShell.
Windows 10/11 only; on by default (toggle in the tray menu).
"""
from __future__ import annotations

import ctypes
import json
import queue
import os
import re
import subprocess
import sys
import threading
import time
from typing import Callable, Dict, List, Optional, Tuple

from .base import DeviceStatus, Provider, log

K_BAT = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2"
K_CONN = "{83DA6326-97A6-4088-9453-A1923F573B29} 15"
_BT_PREFIXES = ("BTHENUM\\", "BTHLE\\", "BTHLEDEVICE\\")
_ROOT_MAC_RE = re.compile(r"^(BTHENUM|BTHLE)\\DEV_([0-9A-F]{12})(?![0-9A-F])", re.I)

_LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x00000800
_CM_GETIDLIST_FILTER_PRESENT = 0x00000100
_CM_LOCATE_DEVNODE_NORMAL = 0x00000000
_CR_SUCCESS = 0
_CR_BUFFER_SMALL = 0x0000001A
_DEVPROP_TYPE_BYTE = 0x00000003
_DEVPROP_TYPE_BOOLEAN = 0x00000011
_DEVPROP_TYPE_STRING = 0x00000012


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


_KEY_BATTERY = _make_devpropkey(0x104EA319, 0x6EE2, 0x4701, (0xBD, 0x47, 0x8D, 0xDB, 0xF4, 0x25, 0xBB, 0xE5), 2)
_KEY_CONNECTED = _make_devpropkey(0x83DA6326, 0x97A6, 0x4088, (0x94, 0x53, 0xA1, 0x92, 0x3F, 0x57, 0x3B, 0x29), 15)
_KEY_NAME = _make_devpropkey(0xB725F130, 0x47EF, 0x101A, (0xA5, 0xF1, 0x02, 0x60, 0x8C, 0x9E, 0xEB, 0xAC), 10)
_KEY_CONTAINER_ID = _make_devpropkey(0x8C7ED206, 0x3F8A, 0x4827, (0xB3, 0xAB, 0xAE, 0x9E, 0x1F, 0xAE, 0xFC, 0x6C), 2)
_DEVPROP_TYPE_GUID = 0x0000000D
_GENERIC_PHONE_DUPLICATE_NAMES = frozenset({"iphone", "android"})
# Null GUID and Windows base system ContainerId ({00000000-0000-0000-FFFF-FFFFFFFFFFFF})
# must never be used to merge unrelated Bluetooth devices.
_IGNORED_CONTAINER_IDS = frozenset({
    "00000000000000000000000000000000",
    "0000000000000000ffffffffffffffff",
})


def _decode_devprop(prop_type: int, raw: bytes):
    if not raw:
        return None
    if prop_type == _DEVPROP_TYPE_BYTE:
        return int(raw[0])
    if prop_type == _DEVPROP_TYPE_BOOLEAN:
        return raw[0] != 0
    if prop_type == _DEVPROP_TYPE_STRING:
        return raw.decode("utf-16-le", errors="replace").rstrip("\x00")
    if prop_type == _DEVPROP_TYPE_GUID and len(raw) >= 16:
        return raw[:16].hex()
    return None


def _read_devprop(cfgmgr, devinst: int, key: _DEVPROPKEY):
    prop_type = ctypes.c_uint32(0)
    size = ctypes.c_uint32(256)
    buf = ctypes.create_string_buffer(size.value)
    cr = cfgmgr.CM_Get_DevNode_PropertyW(
        devinst, ctypes.byref(key), ctypes.byref(prop_type), buf, ctypes.byref(size), 0
    )
    if cr == _CR_BUFFER_SMALL and 0 < size.value <= 8192:
        buf = ctypes.create_string_buffer(size.value)
        cr = cfgmgr.CM_Get_DevNode_PropertyW(
            devinst, ctypes.byref(key), ctypes.byref(prop_type), buf, ctypes.byref(size), 0
        )
    if cr != _CR_SUCCESS or size.value == 0:
        return None
    return _decode_devprop(prop_type.value, buf.raw[:size.value])


_CFGMGR_CACHE: Dict[str, object] = {}


def _load_cfgmgr32(dll_path: str):
    cached = _CFGMGR_CACHE.get(dll_path)
    if cached is not None:
        return cached
    cfgmgr = ctypes.WinDLL(dll_path, winmode=_LOAD_LIBRARY_SEARCH_SYSTEM32)
    cfgmgr.CM_Get_Device_ID_List_SizeW.argtypes = [ctypes.POINTER(ctypes.c_uint32), ctypes.c_wchar_p, ctypes.c_uint32]
    cfgmgr.CM_Get_Device_ID_List_SizeW.restype = ctypes.c_uint32
    cfgmgr.CM_Get_Device_ID_ListW.argtypes = [ctypes.c_wchar_p, ctypes.c_wchar_p, ctypes.c_uint32, ctypes.c_uint32]
    cfgmgr.CM_Get_Device_ID_ListW.restype = ctypes.c_uint32
    cfgmgr.CM_Locate_DevNodeW.argtypes = [ctypes.POINTER(ctypes.c_uint32), ctypes.c_wchar_p, ctypes.c_uint32]
    cfgmgr.CM_Locate_DevNodeW.restype = ctypes.c_uint32
    cfgmgr.CM_Get_DevNode_Status.argtypes = [ctypes.POINTER(ctypes.c_uint32), ctypes.POINTER(ctypes.c_uint32), ctypes.c_uint32, ctypes.c_uint32]
    cfgmgr.CM_Get_DevNode_Status.restype = ctypes.c_uint32
    cfgmgr.CM_Get_DevNode_PropertyW.argtypes = [
        ctypes.c_uint32, ctypes.POINTER(_DEVPROPKEY), ctypes.POINTER(ctypes.c_uint32),
        ctypes.c_void_p, ctypes.POINTER(ctypes.c_uint32), ctypes.c_uint32,
    ]
    cfgmgr.CM_Get_DevNode_PropertyW.restype = ctypes.c_uint32
    _CFGMGR_CACHE[dll_path] = cfgmgr
    return cfgmgr


def _read_pnp_cfgmgr32(system_root: str) -> Optional[dict]:
    """Read present Bluetooth PnP nodes and properties directly via cfgmgr32.dll (~3 ms).

    Returns None when not on Windows or cfgmgr32.dll cannot be loaded/queried,
    so callers cleanly fall back to PowerShell.
    """
    if not system_root or os.name != "nt" or not hasattr(ctypes, "WinDLL"):
        return None
    dll_path = os.path.join(system_root, "System32", "cfgmgr32.dll")
    if not os.path.isfile(dll_path):
        return None
    try:
        cfgmgr = _load_cfgmgr32(dll_path)
        raw_text = None
        for _ in range(3):
            length = ctypes.c_uint32(0)
            if cfgmgr.CM_Get_Device_ID_List_SizeW(ctypes.byref(length), None, _CM_GETIDLIST_FILTER_PRESENT) != _CR_SUCCESS:
                return None
            if length.value <= 1:
                return {"devs": [], "props": [], "roots": []}
            buf = ctypes.create_unicode_buffer(length.value)
            cr = cfgmgr.CM_Get_Device_ID_ListW(None, buf, length.value, _CM_GETIDLIST_FILTER_PRESENT)
            if cr == _CR_SUCCESS:
                raw_text = ctypes.wstring_at(buf, length.value)
                break
            if cr != _CR_BUFFER_SMALL:
                return None
        if raw_text is None:
            return None
    except OSError:
        return None

    devs: List[dict] = []
    props: List[dict] = []
    bat_macs: set[str] = set()
    root_pairs: List[Tuple[bool, str]] = []
    seen_roots: set[Tuple[bool, str]] = set()

    for inst_id in raw_text.split("\x00"):
        if not inst_id:
            continue
        upper = inst_id.upper()
        if not upper.startswith(_BT_PREFIXES):
            continue
        devinst = ctypes.c_uint32(0)
        if cfgmgr.CM_Locate_DevNodeW(ctypes.byref(devinst), inst_id, _CM_LOCATE_DEVNODE_NORMAL) != _CR_SUCCESS:
            continue
        status_flags = ctypes.c_uint32(0)
        problem = ctypes.c_uint32(0)
        ok_status = "Error"
        if cfgmgr.CM_Get_DevNode_Status(ctypes.byref(status_flags), ctypes.byref(problem), devinst.value, 0) == _CR_SUCCESS:
            if problem.value == 0:
                ok_status = "OK"
        name = _read_devprop(cfgmgr, devinst.value, _KEY_NAME)
        container = _read_devprop(cfgmgr, devinst.value, _KEY_CONTAINER_ID)
        dev_row = {"id": inst_id, "name": name if isinstance(name, str) else "", "status": ok_status}
        if isinstance(container, str) and container:
            dev_row["container"] = container
        devs.append(dev_row)

        bat = _read_devprop(cfgmgr, devinst.value, _KEY_BATTERY)
        if isinstance(bat, int) and not isinstance(bat, bool):
            props.append({"id": inst_id, "key": K_BAT, "data": bat})
            mac = mac_of(inst_id)
            if mac:
                bat_macs.add(mac)
        conn = _read_devprop(cfgmgr, devinst.value, _KEY_CONNECTED)
        if isinstance(conn, bool):
            props.append({"id": inst_id, "key": K_CONN, "data": conn})

        m = _ROOT_MAC_RE.match(upper)
        if m:
            pair = (m.group(1) == "BTHLE", m.group(2))
            if pair not in seen_roots:
                seen_roots.add(pair)
                root_pairs.append(pair)

    roots = [{"le": le, "mac": mac, "hasBat": mac in bat_macs} for le, mac in root_pairs]
    return {"devs": devs, "props": props, "roots": roots}


def fast_pnp_connection_state(system_root: Optional[str] = None) -> Optional[dict]:
    """Lightweight cfgmgr32-only (~3 ms) Bluetooth presence and PnP link snapshot.

    Never spawns PowerShell or WinRT. Returns None when cfgmgr32.dll is
    unavailable (non-Windows or DLL error), so callers never false-evict.
    """
    root = system_root if system_root is not None else os.environ.get("SystemRoot", "")
    pnp = _read_pnp_cfgmgr32(root)
    if pnp is None:
        return None
    present_macs: set[str] = set()
    status_ok_macs: set[str] = set()
    conn_by_mac: Dict[str, bool] = {}
    for d in pnp.get("devs", ()):
        mac = mac_of(d.get("id"))
        if not mac:
            continue
        present_macs.add(mac)
        if str(d.get("status", "")).upper() == "OK":
            status_ok_macs.add(mac)
    for p in pnp.get("props", ()):
        mac = mac_of(p.get("id"))
        if not mac:
            continue
        if (p.get("key") or "").upper() == K_CONN.upper():
            b = _as_bool(p.get("data"))
            if b is not None:
                conn_by_mac[mac] = bool(conn_by_mac.get(mac, False)) or b
    return {
        "present_macs": present_macs,
        "status_ok_macs": status_ok_macs,
        "conn": conn_by_mac,
    }


PS_WINRT_COMMON = r"""
$ErrorActionPreference = 'SilentlyContinue'
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)

# --- WinRT setup: reliable "connected right now" + read-only BLE GATT 0x180F fallback ---
# A direct query by MAC (FromBluetoothAddressAsync) does not scan the air, so it
# is fast. Enumerating with FindAllAsync triggered a scan and exceeded 15 s.
$script:winrtErr = $null
$script:gattErr = $null
try {
  Add-Type -AssemblyName System.Runtime.WindowsRuntime
  $script:asTask = [System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
    $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
    $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' } | Select-Object -First 1
  $script:tClassic = [Windows.Devices.Bluetooth.BluetoothDevice, Windows.Devices.Bluetooth, ContentType = WindowsRuntime]
  $script:tLE = [Windows.Devices.Bluetooth.BluetoothLEDevice, Windows.Devices.Bluetooth, ContentType = WindowsRuntime]
} catch { $script:winrtErr = "$_" }

try {
  $script:tGattServices = [Windows.Devices.Bluetooth.GenericAttributeProfile.GattDeviceServicesResult, Windows.Devices.Bluetooth, ContentType = WindowsRuntime]
  $script:tGattChars = [Windows.Devices.Bluetooth.GenericAttributeProfile.GattCharacteristicsResult, Windows.Devices.Bluetooth, ContentType = WindowsRuntime]
  $script:tGattRead = [Windows.Devices.Bluetooth.GenericAttributeProfile.GattReadResult, Windows.Devices.Bluetooth, ContentType = WindowsRuntime]
  $null = [Windows.Devices.Bluetooth.GenericAttributeProfile.GattServiceUuids, Windows.Devices.Bluetooth, ContentType = WindowsRuntime]
  $null = [Windows.Devices.Bluetooth.GenericAttributeProfile.GattCharacteristicUuids, Windows.Devices.Bluetooth, ContentType = WindowsRuntime]
  $null = [Windows.Devices.Bluetooth.BluetoothCacheMode, Windows.Devices.Bluetooth, ContentType = WindowsRuntime]
  $null = [Windows.Storage.Streams.DataReader, Windows.Storage.Streams, ContentType = WindowsRuntime]
} catch { $script:gattErr = "$_" }

function Await-WinRt($op, $type, [int]$timeoutMs) {
  if ($timeoutMs -le 0 -or -not $op) { return $null }
  try {
    $task = $script:asTask.MakeGenericMethod($type).Invoke($null, @($op))
    if ($task.Wait($timeoutMs)) { return $task.Result }
  } catch { return $null }
  try { $op.Cancel() } catch { }
  return $null
}

function Read-BleGattBattery($leDev, $budgetSw, [int]$budgetMs) {
  if ($script:gattErr -or -not $leDev) { return $null }
  $rem = $budgetMs - [int]$budgetSw.ElapsedMilliseconds
  if ($rem -le 100) { return $null }
  $svcs = @()
  $found = $null
  $mUncached = [Windows.Devices.Bluetooth.BluetoothCacheMode]::Uncached
  $mCached = [Windows.Devices.Bluetooth.BluetoothCacheMode]::Cached
  try {
    $svcsRes = Await-WinRt ($leDev.GetGattServicesForUuidAsync([Windows.Devices.Bluetooth.GenericAttributeProfile.GattServiceUuids]::Battery, $mUncached)) $script:tGattServices ([Math]::Min(1800, $rem))
    if (-not $svcsRes -or "$($svcsRes.Status)" -ne 'Success' -or $svcsRes.Services.Count -eq 0) {
      $rem = $budgetMs - [int]$budgetSw.ElapsedMilliseconds
      if ($rem -gt 100) {
        $svcsRes = Await-WinRt ($leDev.GetGattServicesForUuidAsync([Windows.Devices.Bluetooth.GenericAttributeProfile.GattServiceUuids]::Battery, $mCached)) $script:tGattServices ([Math]::Min(1200, $rem))
      }
    }
    if (-not $svcsRes -or "$($svcsRes.Status)" -ne 'Success') { return $null }
    $svcs = @($svcsRes.Services)
    foreach ($svc in $svcs) {
      $rem = $budgetMs - [int]$budgetSw.ElapsedMilliseconds
      if ($rem -le 100) { break }
      $charsRes = Await-WinRt ($svc.GetCharacteristicsForUuidAsync([Windows.Devices.Bluetooth.GenericAttributeProfile.GattCharacteristicUuids]::BatteryLevel, $mUncached)) $script:tGattChars ([Math]::Min(1200, $rem))
      if (-not $charsRes -or "$($charsRes.Status)" -ne 'Success' -or $charsRes.Characteristics.Count -eq 0) {
        $rem = $budgetMs - [int]$budgetSw.ElapsedMilliseconds
        if ($rem -gt 100) {
          $charsRes = Await-WinRt ($svc.GetCharacteristicsForUuidAsync([Windows.Devices.Bluetooth.GenericAttributeProfile.GattCharacteristicUuids]::BatteryLevel, $mCached)) $script:tGattChars ([Math]::Min(1000, $rem))
        }
      }
      if (-not $charsRes -or "$($charsRes.Status)" -ne 'Success') { continue }
      foreach ($ch in $charsRes.Characteristics) {
        $rem = $budgetMs - [int]$budgetSw.ElapsedMilliseconds
        if ($rem -le 100) { break }
        $valRes = Await-WinRt ($ch.ReadValueAsync($mUncached)) $script:tGattRead ([Math]::Min(1200, $rem))
        if (-not $valRes -or "$($valRes.Status)" -ne 'Success' -or -not $valRes.Value -or $valRes.Value.Length -lt 1) {
          $rem = $budgetMs - [int]$budgetSw.ElapsedMilliseconds
          if ($rem -gt 100) {
            $valRes = Await-WinRt ($ch.ReadValueAsync($mCached)) $script:tGattRead ([Math]::Min(1000, $rem))
          }
        }
        if (-not $valRes -or "$($valRes.Status)" -ne 'Success' -or -not $valRes.Value -or $valRes.Value.Length -lt 1) { continue }
        $reader = $null
        try {
          $reader = [Windows.Storage.Streams.DataReader]::FromBuffer($valRes.Value)
          $lvl = [int]$reader.ReadByte()
          if ($lvl -ge 0 -and $lvl -le 100) { $found = $lvl; break }
        } finally {
          if ($reader) { try { $reader.Dispose() } catch { } }
        }
      }
      if ($null -ne $found) { break }
    }
  } catch { }
  finally {
    foreach ($svc in $svcs) {
      if ($svc) { try { $svc.Dispose() } catch { } }
    }
  }
  return $found
}

function Get-BtConn($roots, [bool]$allowGatt = $false) {
  $out = @()
  if ($script:winrtErr -or -not $roots -or $roots.Count -eq 0) { return $out }
  $pending = @()
  foreach ($r in $roots) {
    $task = $null; $err = $null
    try {
      $addr = [Convert]::ToUInt64($r.mac, 16)
      if ($r.le) { $t = $script:tLE; $op = [Windows.Devices.Bluetooth.BluetoothLEDevice]::FromBluetoothAddressAsync($addr) }
      else       { $t = $script:tClassic; $op = [Windows.Devices.Bluetooth.BluetoothDevice]::FromBluetoothAddressAsync($addr) }
      $task = $script:asTask.MakeGenericMethod($t).Invoke($null, @($op))
    } catch { $err = "$_" }
    $pending += [pscustomobject]@{ r = $r; task = $task; err = $err }
  }
  $sw = [System.Diagnostics.Stopwatch]::StartNew()
  $gattSw = [System.Diagnostics.Stopwatch]::StartNew()
  foreach ($p in $pending) {
    $r = $p.r; $conn = $null; $err = $p.err; $cls = $null; $gatt = $null
    if ($p.task -ne $null -and -not $err) {
      $d = $null
      try {
        $rem = [Math]::Max(0, 4000 - [int]$sw.ElapsedMilliseconds)
        if ($p.task.Wait($rem)) {
          $d = $p.task.Result
          if ($d) {
            $conn = ("$($d.ConnectionStatus)" -eq 'Connected')
            # device type: Class of Device (classic) or Appearance (LE)
            try { if ($r.le) { $cls = [int]$d.Appearance.RawValue } else { $cls = [int]$d.ClassOfDevice.RawValue } } catch { }
            # Only read BLE GATT Battery Service 0x180F when already Connected and Windows PnP lacks battery.
            if ($allowGatt -and $r.le -and $conn -and (-not $r.hasBat)) {
              $gatt = Read-BleGattBattery $d $gattSw 4500
            }
          }
        } else { $err = 'timeout' }
      } catch { $err = "$_" }
      finally {
        if ($d) { try { $d.Dispose() } catch { } }
      }
    }
    $out += [pscustomobject]@{ addr = $r.mac; conn = $conn; le = $r.le; err = $err; cls = $cls; gatt = $gatt }
  }
  return $out
}
"""

PS_WINRT_ONLY = PS_WINRT_COMMON + r"""
$rawRoots = $env:MYFINDER_BT_ROOTS
$roots = @()
if ($rawRoots) {
  $parsed = ConvertFrom-Json $rawRoots
  if ($null -ne $parsed) { $roots = @($parsed) }
}
$aep = @(Get-BtConn $roots $true)
ConvertTo-Json -InputObject ([pscustomobject]@{ aep = $aep; aep_error = $script:winrtErr }) -Compress -Depth 5
"""

PS_COMMON = PS_WINRT_COMMON + r"""
function Get-BtSnapshot {
  # --- PnP: battery level (and the fallback connection flag) ---
  $devs = @(Get-PnpDevice -PresentOnly | Where-Object { $_.InstanceId -match '^(BTHENUM|BTHLE|BTHLEDEVICE)\\' })
  $props = @()
  $batMacs = New-Object 'System.Collections.Generic.HashSet[string]'
  if ($devs.Count -gt 0) {
    $props = @(Get-PnpDeviceProperty -InstanceId $devs.InstanceId -KeyName '%BAT%', '%CONN%' |
               Where-Object { $_.Data -ne $null } |
               ForEach-Object {
                 if ($_.KeyName -eq '%BAT%') {
                   if ($_.InstanceId -match 'DEV_([0-9A-F]{12})') { [void]$batMacs.Add($Matches[1].ToUpperInvariant()) }
                   elseif ($_.InstanceId -match '([0-9A-F]{12})') { [void]$batMacs.Add($Matches[1].ToUpperInvariant()) }
                 }
                 [pscustomobject]@{ id = $_.InstanceId; key = $_.KeyName; data = $_.Data }
               })
  }
  $list = @($devs | ForEach-Object { [pscustomobject]@{ id = $_.InstanceId; name = $_.FriendlyName; status = "$($_.Status)" } })
  $roots = @($devs | Where-Object { $_.InstanceId -match '^(BTHENUM|BTHLE)\\DEV_([0-9A-F]{12})' } |
             ForEach-Object { $null = $_.InstanceId -match '^(BTHENUM|BTHLE)\\DEV_([0-9A-F]{12})'
                              $mac = $Matches[2].ToUpperInvariant()
                              [pscustomobject]@{ le = ($Matches[1] -eq 'BTHLE'); mac = $mac; hasBat = $batMacs.Contains($mac) } })
  $aep = @(Get-BtConn $roots $true)
  return [pscustomobject]@{ devs = $list; props = $props; aep = $aep; aep_error = $script:winrtErr; roots = $roots }
}

function Get-ConnKey($aep) { return (@($aep | ForEach-Object { "$($_.addr)=$($_.conn)" }) -join ',') }
""".replace("%BAT%", K_BAT).replace("%CONN%", K_CONN)

# one-shot query (fallback and diagnostics)
PS_SCRIPT = PS_COMMON + r"""
ConvertTo-Json -InputObject (Get-BtSnapshot) -Compress -Depth 4
"""

# Long-running watcher: checks only the WinRT connection state every 2 s (no
# PowerShell start-up, no device scan), and takes a full snapshot with battery
# levels right after a device connects or disconnects (then again at +3, +8 and
# +15 s, because Windows reports the battery a little after connecting) and
# once a minute. Each snapshot is printed as one JSON line. The script exits by
# itself when the app's process is gone.
WATCH_SCRIPT = PS_COMMON + r"""
$parent = %PPID%
function Emit($snap) { [Console]::Out.WriteLine((ConvertTo-Json -InputObject $snap -Compress -Depth 4)); [Console]::Out.Flush() }
$queue = New-Object 'System.Collections.Generic.List[datetime]'
$snap = Get-BtSnapshot; Emit $snap
$roots = $snap.roots; $prev = Get-ConnKey $snap.aep; $nextFull = (Get-Date).AddSeconds(60)
while ($true) {
  try { $null = [System.Diagnostics.Process]::GetProcessById($parent) } catch { break }
  Start-Sleep -Milliseconds 2000
  $now = Get-Date
  if ($roots.Count -gt 0 -and -not $script:winrtErr) {
    $key = Get-ConnKey (Get-BtConn $roots $false)
    if ($key -ne $prev) {
      $prev = $key; $queue.Clear()
      foreach ($s in 0, 3, 8, 15) { $queue.Add($now.AddSeconds($s)) }
    }
  }
  $due = $false
  while ($queue.Count -gt 0 -and $queue[0] -le $now) { $queue.RemoveAt(0); $due = $true }
  if ($due -or $now -ge $nextFull) {
    $snap = Get-BtSnapshot; Emit $snap
    $roots = $snap.roots; $prev = Get-ConnKey $snap.aep; $nextFull = (Get-Date).AddSeconds(60)
  }
}
"""

_HEX12 = re.compile(r"(?<![0-9A-F])([0-9A-F]{12})(?![0-9A-F])")


def mac_of(instance_id: str) -> Optional[str]:
    """Device MAC address from the instance id of any of its PnP nodes."""
    s = instance_id.upper() if isinstance(instance_id, str) else ""
    m = re.search(r"DEV_([0-9A-F]{12})(?![0-9A-F])", s)
    if m:
        return m.group(1)
    found = _HEX12.findall(s)
    return found[-1] if found else None


def norm_addr(addr: str) -> Optional[str]:
    """'a1:b2:c3:d4:e5:f6' -> 'A1B2C3D4E5F6'"""
    if not isinstance(addr, str):
        return None
    h = re.sub(r"[^0-9A-Fa-f]", "", addr).upper()
    return h if len(h) == 12 else None


# Bluetooth service UUIDs (16-bit) found in the instance ids of a device's
# service nodes: audio profiles mean headphones or a headset
AUDIO_SERVICES = ("0000110b-", "0000111e-", "00001108-", "00001131-")   # A2DP sink, HFP, HSP, HSP HS


_SPEAKER_NAME_WORDS = ("speaker", "soundbar", "音箱", "音响", "回音壁")
_HEADSET_NAME_WORDS = ("headset", "headphone", "earbud", "airpods", "耳机")


def _infer_audio_kind(name: str) -> str:
    low = (name or "").casefold()
    if any(w in low for w in _SPEAKER_NAME_WORDS) and not any(w in low for w in _HEADSET_NAME_WORDS):
        return "speaker"
    return "headset"


def kind_from_class(raw, le: bool) -> str:
    """headset / speaker / mouse / keyboard / gamepad from the Bluetooth Class of Device
    (classic) or the GAP Appearance value (LE); "" if unknown or other."""
    try:
        raw = int(raw)
    except (TypeError, ValueError):
        return ""
    if le:
        cat, sub = raw >> 6, raw & 0x3F
        if cat == 0x0F:                               # HID
            return {1: "keyboard", 2: "mouse", 3: "gamepad", 4: "gamepad"}.get(sub, "")
        if cat == 0x25:                               # wearable audio device
            return "headset"
        return ""
    major, minor = (raw >> 8) & 0x1F, (raw >> 2) & 0x3F
    if major == 4:                                    # audio / video
        if minor in (5, 7, 10):                       # loudspeaker, portable audio, HiFi audio
            return "speaker"
        return "headset" if minor in (1, 2, 6) else ""   # wearable headset, hands-free, headphones
    if major == 5:                                    # peripheral
        if (minor & 0x0F) in (1, 2):                  # joystick, gamepad
            return "gamepad"
        return {1: "keyboard", 2: "mouse", 3: "keyboard"}.get(minor >> 4, "")
    return ""


def _is_root(instance_id: str) -> bool:
    return bool(re.match(r"^(BTHENUM|BTHLE)\\DEV_[0-9A-F]{12}", (instance_id or "").upper()))


def _as_bool(v) -> Optional[bool]:
    if isinstance(v, bool):
        return v
    if isinstance(v, str):
        if v.lower() == "true":
            return True
        if v.lower() == "false":
            return False
    if isinstance(v, (int, float)):
        return bool(v)
    return None


def _as_list(v):
    if isinstance(v, dict):
        return [v]
    if isinstance(v, (list, tuple)):
        return [item for item in v if isinstance(item, dict)]
    return []


# Paired HID peripherals that drop their Bluetooth link to save power while idle (#3959).
SLEEPING_KINDS = frozenset({"mouse", "keyboard"})


def group_devices(data: dict, diag: List[str],
                  last_levels: Optional[Dict[str, int]] = None,
                  sleeping_macs: Optional[set] = None,
                  connected_out: Optional[set] = None) -> List[DeviceStatus]:
    """last_levels - last known battery level per MAC (updated in place).

    sleeping_macs - MACs that may be shown as a sleeping card when Windows still lists the
    paired device but reports it disconnected (a mouse/keyboard asleep, #3959). Only a
    device that was seen connected earlier qualifies; None keeps the old hide-on-disconnect.
    connected_out - filled with the MACs shown as connected in this snapshot."""
    if last_levels is None:
        last_levels = {}
    if not isinstance(data, dict):
        diag.append("[Bluetooth] FAILURE: unexpected snapshot shape")
        return []
    devs = _as_list(data.get("devs"))
    props = _as_list(data.get("props"))
    aep = _as_list(data.get("aep"))
    if data.get("aep_error"):
        diag.append(f"[Bluetooth] WinRT unavailable ({str(data['aep_error'])[:150]}), "
                    f"using the fallback PnP flag")

    info = {d["id"]: d for d in devs if isinstance(d.get("id"), str) and d.get("id")}
    by_mac: Dict[str, dict] = {}

    def slot(mac):
        return by_mac.setdefault(mac, {"level": None, "gatt_level": None, "pnp_conn": None, "aep_conn": None,
                                       "name": None, "root_name": None, "aep_name": None,
                                       "status_ok": False, "aep_err": False,
                                       "kind": "", "audio": False, "container": ""})

    for d in devs:
        inst_id = d.get("id")
        if not isinstance(inst_id, str):
            continue
        mac = mac_of(inst_id)
        if mac:
            g = slot(mac)
            if _is_root(inst_id) and isinstance(d.get("name"), str) and d["name"]:
                g["root_name"] = d["name"]
            if d.get("container") and not g["container"]:
                g["container"] = str(d["container"]).strip().lower()
            if any(u in inst_id.lower() for u in AUDIO_SERVICES):
                g["audio"] = True

    for p in props:
        inst_id = p.get("id")
        if not isinstance(inst_id, str):
            continue
        mac = mac_of(inst_id)
        if not mac:
            continue
        g = slot(mac)
        key = p.get("key")
        key = key.upper() if isinstance(key, str) else ""
        if key == K_BAT.upper():
            try:
                raw_level = p.get("data")
                if isinstance(raw_level, bool) or not isinstance(raw_level, (int, float)):
                    continue
                if not 0 <= raw_level <= 100 or int(raw_level) != raw_level:
                    continue
                g["level"] = int(raw_level)
            except (TypeError, ValueError):
                continue
            d = info.get(inst_id) or {}
            if isinstance(d.get("name"), str) and d["name"]:
                g["name"] = g["name"] or d["name"]
            g["status_ok"] = g["status_ok"] or str(d.get("status", "")).upper() == "OK"
        elif key == K_CONN.upper():
            b = _as_bool(p.get("data"))
            if b is not None:
                g["pnp_conn"] = bool(g["pnp_conn"]) or b

    for a in aep:
        mac = norm_addr(a.get("addr"))
        if not mac:
            continue
        g = slot(mac)
        if a.get("err"):
            g["aep_err"] = True
            diag.append(f"[Bluetooth] WinRT for {mac}: {str(a['err'])[:120]}")
        b = _as_bool(a.get("conn"))
        if b is not None:
            g["aep_conn"] = bool(g["aep_conn"]) or b
        if isinstance(a.get("name"), str) and a["name"]:
            g["aep_name"] = g["aep_name"] or a["name"]
        g["kind"] = g["kind"] or kind_from_class(a.get("cls"), bool(_as_bool(a.get("le"))))
        raw_gatt = a.get("gatt")
        if (not isinstance(raw_gatt, bool)
                and isinstance(raw_gatt, (int, float))
                and 0 <= raw_gatt <= 100
                and int(raw_gatt) == raw_gatt):
            g["gatt_level"] = int(raw_gatt)

    shown_entries: List[Tuple[str, DeviceStatus]] = []
    for mac, g in by_mac.items():
        # battery: fresh PnP value first, else read-only BLE GATT 0x180F fallback, else last known cached
        level, cached, via = g["level"], False, ""
        if level is not None:
            last_levels[mac] = level
        elif g["gatt_level"] is not None:
            level = g["gatt_level"]
            last_levels[mac] = level
            via = "BLE GATT 0x180F"
        elif mac in last_levels:
            level, cached = last_levels[mac], True
        if level is None:
            continue
        name = (g["root_name"] or g["aep_name"] or g["name"] or "Bluetooth device").strip()
        if g["aep_conn"] is not None:
            shown, src = g["aep_conn"], "WinRT"
        elif g["pnp_conn"] is not None:
            shown, src = g["pnp_conn"], "PnP"
        elif g["aep_err"]:
            # WinRT gave no answer for this device and there is no PnP flag: hide it
            # (falling back to "status OK" here used to show disconnected headsets)
            shown, src = False, "no data"
        else:
            shown, src = g["status_ok"], "status"
        kind = g["kind"] or (_infer_audio_kind(name) if g["audio"] else "")
        sleeping = (not shown and sleeping_macs is not None and mac in sleeping_macs
                    and kind in SLEEPING_KINDS
                    and (g["aep_conn"] is False or g["aep_conn"] is None and g["pnp_conn"] is False))
        if sleeping:
            src = src + ", paired, asleep"
        diag.append(f"[Bluetooth] {name} ({mac}): {level}%{' (cached)' if cached else ''}"
                    f"{' [BLE GATT 0x180F]' if via else ''} "
                    f"connected: WinRT={g['aep_conn']} PnP={g['pnp_conn']} "
                    f"-> {'shown' if shown else 'sleeping' if sleeping else 'hidden'} [{src}], kind: {kind or 'unknown'}")
        if sleeping:
            # Paired and asleep: keep the card, greyed, with the last level Windows holds.
            # It is history, never a fresh reading, and input wakes it (wake_on_input).
            shown_entries.append((
                g["container"],
                DeviceStatus(f"bt:{mac}", name, level, False, False, "bluetooth", kind=kind,
                             via=via, cached=True, source_quality="system_property",
                             connection_known=False, charging_known=False, wake_on_input=True),
            ))
        if shown:
            if connected_out is not None:
                connected_out.add(mac)
            shown_entries.append((
                g["container"],
                DeviceStatus(f"bt:{mac}", name, level, False, True, "bluetooth", kind=kind,
                             via=via, cached=cached, source_quality="system_property",
                             connection_known=g["aep_conn"] is not None or g["pnp_conn"] is not None,
                             charging_known=False),
            ))

    # Collapse dual Classic+BLE entries for one physical Bluetooth device (#2039):
    # 1) Same valid non-system PnP ContainerId AND same normalized device name:
    #    prefer fresh non-BLE-GATT HFP over cached/BLE-GATT/static-100% twin, without
    #    collapsing distinct components (e.g., separate Left/Right TWS cards) or null/base containers.
    def _rank(st: DeviceStatus) -> Tuple[int, int, int]:
        return (1 if st.cached else 0, 1 if st.via == "BLE GATT 0x180F" else 0, 1 if st.level == 100 else 0)

    by_container: Dict[Tuple[str, str], DeviceStatus] = {}
    deduped: List[DeviceStatus] = []
    for cid, st in shown_entries:
        norm_cid = cid.replace("-", "").replace("{", "").replace("}", "").strip().lower()
        if not norm_cid or norm_cid in _IGNORED_CONTAINER_IDS:
            deduped.append(st)
            continue
        ckey = (norm_cid, st.name.strip().casefold())
        prev = by_container.get(ckey)
        if prev is None or _rank(st) < _rank(prev):
            by_container[ckey] = st
    deduped.extend(by_container.values())

    # 2) Same generic phone name ("iPhone"/"Android") with both a real 1..99% card and a stuck 100% twin.
    real_phone_names = {
        st.name.strip().casefold() for st in deduped
        if st.kind in ("", "device", "phone")
        and st.name.strip().casefold() in _GENERIC_PHONE_DUPLICATE_NAMES
        and type(st.level) is int and 1 <= st.level < 100
    }
    out = [
        st for st in deduped
        if not (
            st.kind in ("", "device", "phone")
            and st.name.strip().casefold() in real_phone_names
            and st.level == 100
        )
    ]
    if not by_mac:
        diag.append("[Bluetooth] no Bluetooth devices found")
    return out


# How many polls in a row (one per minute) a device may be missing before its
# icon is removed. Smooths over brief PowerShell failures and polls where
# Windows reports a headset as disconnected for a moment.
MISS_LIMIT = 2


def bt_bridge_path() -> Optional[str]:
    """Resolve only an explicit override or a package-local executable, never PATH."""
    override = os.environ.get("MYFINDER_BT_BRIDGE")
    if override:
        return os.path.abspath(override) if os.path.isfile(override) else None
    engine = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    for folder in (os.path.join(os.path.dirname(engine), "outputs"), os.path.join(engine, "runtime")):
        path = os.path.join(folder, "MyFinderBtBridge.exe")
        if os.path.isfile(path):
            return path
    return None


def _bridge_response(line: bytes) -> dict:
    response = json.loads(line.decode("utf-8"))
    if (not isinstance(response, dict) or response.get("aep_error") is not None
            or not isinstance(response.get("aep"), list)
            or any(not isinstance(row, dict) or not isinstance(row.get("addr"), str)
                   or not isinstance(row.get("le"), bool)
                   or (row.get("conn") is not None and not isinstance(row["conn"], bool))
                   for row in response["aep"])):
        raise ValueError("invalid bridge response")
    return {"aep": response["aep"], "aep_error": None}


def powershell_path() -> str:
    system_root = os.environ.get("SystemRoot")
    if not system_root:
        raise OSError("SystemRoot is not set")
    return os.path.join(system_root, "System32", "WindowsPowerShell", "v1.0", "powershell.exe")


POWERSHELL_QUERY_TIMEOUT = 11
NATIVE_TIMEOUT_DIAGNOSTIC = (
    f"[Bluetooth] Native WinRT query timed out within {POWERSHELL_QUERY_TIMEOUT} s; keeping cached devices"
)
POWERSHELL_TIMEOUT_DIAGNOSTIC = (
    f"[Bluetooth] PowerShell query timed out within {POWERSHELL_QUERY_TIMEOUT} s; keeping cached devices"
)


class BluetoothProvider(Provider):
    name = "bluetooth"

    def __init__(self):
        self._query_timed_out = False
        self._diag: List[str] = []
        self._shown: Dict[str, DeviceStatus] = {}   # key -> last shown state
        self._misses: Dict[str, int] = {}
        self._levels: Dict[str, int] = {}           # MAC -> last known battery level
        self._observed_at: Dict[str, str] = {}      # property query time, NOT device measurement time
        self._seen_connected: set = set()           # MACs shown connected this session (#3959)

    def _query(self) -> Optional[str]:
        """Raw JSON snapshot via fast cfgmgr32 + slim WinRT, falling back to full PowerShell."""
        self._query_timed_out = False
        try:
            system_root = os.environ.get("SystemRoot", "")
            pnp = _read_pnp_cfgmgr32(system_root)
            if pnp is not None:
                roots = pnp["roots"]
                if not roots and not pnp["props"]:
                    self._diag.append("[Bluetooth] cfgmgr32: 0 Bluetooth devices (PowerShell skipped)")
                    return json.dumps({
                        "devs": pnp["devs"], "props": pnp["props"],
                        "aep": [], "aep_error": None, "roots": [],
                    })
                has_pnp_battery = any(
                    (p.get("key") or "").upper() == K_BAT.upper()
                    for p in pnp.get("props", ())
                )

                def _cfgmgr_fallback(reason: str) -> Optional[str]:
                    if not has_pnp_battery:
                        return None
                    self._diag.append(
                        f"[Bluetooth] WinRT query unavailable ({reason}); using cfgmgr32 PnP snapshot"
                    )
                    return json.dumps({
                        "devs": pnp["devs"],
                        "props": pnp["props"],
                        "aep": [],
                        "aep_error": reason,
                        "roots": roots,
                    })

                flags = 0x08000000  # CREATE_NO_WINDOW
                env = dict(os.environ)
                env["MYFINDER_BT_ROOTS"] = json.dumps(roots)
                timeout = POWERSHELL_QUERY_TIMEOUT
                bridge = bt_bridge_path()
                if bridge:
                    started = _monotonic_now()
                    try:
                        proc = subprocess.run(
                            [bridge, "--once"], stdin=subprocess.DEVNULL, capture_output=True,
                            timeout=timeout, creationflags=flags, env=env)
                        if proc.returncode:
                            raise ValueError("bridge exited")
                        winrt = _bridge_response(proc.stdout)
                        self._diag.append(f"[Bluetooth] cfgmgr32 ({len(pnp['devs'])} nodes) + native WinRT")
                        return json.dumps({**pnp, **winrt})
                    except subprocess.TimeoutExpired:
                        self._query_timed_out = True
                        self._diag.append(NATIVE_TIMEOUT_DIAGNOSTIC)
                        return _cfgmgr_fallback("winrt_timeout")
                    except (OSError, ValueError, subprocess.SubprocessError):
                        # Do not spend a second full query slot after a slow bridge failure.
                        timeout -= _monotonic_now() - started
                        if timeout <= 0:
                            self._query_timed_out = True
                            self._diag.append(NATIVE_TIMEOUT_DIAGNOSTIC)
                            return _cfgmgr_fallback("winrt_timeout")
                        self._diag.append("[Bluetooth] Native bridge unavailable, trying PowerShell")
                try:
                    proc = subprocess.run(
                        [powershell_path(), "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                         "-Command", PS_WINRT_ONLY],
                        stdin=subprocess.DEVNULL,
                        capture_output=True, timeout=timeout, creationflags=flags, env=env)
                except subprocess.TimeoutExpired:
                    self._query_timed_out = True
                    self._diag.append(POWERSHELL_TIMEOUT_DIAGNOSTIC)
                    return _cfgmgr_fallback("winrt_timeout")
                except Exception as e:
                    self._diag.append(f"[Bluetooth] FAILURE: {e}")
                    return _cfgmgr_fallback("winrt_exception")
                raw = proc.stdout.decode("utf-8", errors="replace").strip().lstrip("\ufeff")
                err = proc.stderr.decode("utf-8", errors="replace").strip()
                if err:
                    self._diag.append(f"[Bluetooth] stderr: {err[:300]}")
                if proc.returncode != 0:
                    self._diag.append(f"[Bluetooth] PowerShell exited with code {proc.returncode}")
                    return _cfgmgr_fallback(f"winrt_exit_{proc.returncode}")
                if not raw:
                    self._diag.append("[Bluetooth] FAILURE: empty PowerShell output")
                    return _cfgmgr_fallback("winrt_empty_output")
                try:
                    winrt = json.loads(raw)
                except ValueError:
                    self._diag.append(f"[Bluetooth] FAILURE: could not parse the output: {raw[:300]}")
                    return _cfgmgr_fallback("winrt_invalid_json")
                if not isinstance(winrt, dict):
                    self._diag.append("[Bluetooth] FAILURE: WinRT output is not a JSON object")
                    return _cfgmgr_fallback("winrt_invalid_json")
                self._diag.append(f"[Bluetooth] cfgmgr32 ({len(pnp['devs'])} nodes) + slim WinRT: {len(raw)} bytes")
                return json.dumps({
                    "devs": pnp["devs"],
                    "props": pnp["props"],
                    "aep": winrt.get("aep", []),
                    "aep_error": winrt.get("aep_error"),
                    "roots": roots,
                })

            flags = 0x08000000  # CREATE_NO_WINDOW
            proc = subprocess.run(
                [powershell_path(), "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                 "-Command", PS_SCRIPT],
                stdin=subprocess.DEVNULL,       # pythonw has no console: pass an explicit empty stdin
                capture_output=True, timeout=POWERSHELL_QUERY_TIMEOUT, creationflags=flags)
            raw = proc.stdout.decode("utf-8", errors="replace").strip().lstrip("\ufeff")
            err = proc.stderr.decode("utf-8", errors="replace").strip()
            if err:
                self._diag.append(f"[Bluetooth] stderr: {err[:300]}")
            if proc.returncode != 0:
                self._diag.append(f"[Bluetooth] PowerShell exited with code {proc.returncode}")
                return None
            self._diag.append(f"[Bluetooth] PowerShell: {len(raw)} bytes of output")
            return raw
        except subprocess.TimeoutExpired:
            self._query_timed_out = True
            self._diag.append(POWERSHELL_TIMEOUT_DIAGNOSTIC)
        except Exception as e:
            self._diag.append(f"[Bluetooth] FAILURE: {e}")
        return None

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if sys.platform != "win32":
            return []
        raw = self._query()
        fresh = self.parse(raw) if raw is not None else None
        result = self.merge(fresh)
        for line in self._diag:          # every poll goes to the log in detail, to investigate disappearing icons
            log.info(line)
        if fresh is None and not (self._query_timed_out and any(st.level is not None for st in result)):
            raise RuntimeError("Bluetooth query failed")
        return result

    def handle(self, raw: str) -> List[DeviceStatus]:
        """One snapshot line from the watcher -> the devices to show."""
        self._diag = []
        result = self.merge(self.parse(raw))
        for line in self._diag:
            log.info(line)
        return result

    def merge(self, fresh: Optional[List[DeviceStatus]]) -> List[DeviceStatus]:
        """Smoothing: a missing device is kept for MISS_LIMIT-1 more polls."""
        failed = fresh is None
        if failed:
            self._diag.append("[Bluetooth] poll failed, keeping the previous icons")
            fresh = []
        now = {st.key: st for st in fresh}
        for key, st in now.items():
            self._shown[key] = st
            self._misses[key] = 0
        out = list(now.values())
        for key in list(self._shown):
            if key in now:
                continue
            held = self._shown[key]
            if failed and held.kind in SLEEPING_KINDS:
                # A failed query is no evidence that a paired mouse/keyboard went away (#3959).
                from dataclasses import replace
                out.append(replace(held, cached=True, online=False, connection_known=False, wake_on_input=True))
                continue
            self._misses[key] = self._misses.get(key, 0) + 1
            if self._misses[key] < MISS_LIMIT:
                self._diag.append(f"[Bluetooth] {self._shown[key].name}: missing from the reply, "
                                  f"keeping the icon (miss {self._misses[key]}/{MISS_LIMIT})")
                # A missing reply is history, even if the previous connection
                # flag said connected. Never mutate the object held by callers.
                from dataclasses import replace
                out.append(replace(self._shown[key], cached=True, connection_known=False))
            else:
                self._diag.append(f"[Bluetooth] {self._shown[key].name}: removing the icon "
                                  f"({self._misses[key]} misses in a row)")
                self._shown.pop(key, None)
                self._misses.pop(key, None)
        return out

    def parse(self, raw: str) -> Optional[List[DeviceStatus]]:
        """None - unusable output (treated as a failure), [] - there really are no devices."""
        if not raw:
            self._diag.append("[Bluetooth] FAILURE: empty PowerShell output")
            return None
        try:
            data = json.loads(raw)
        except (TypeError, ValueError):
            self._diag.append(f"[Bluetooth] FAILURE: could not parse the output: {str(raw)[:300]}")
            return None
        if not isinstance(data, dict):
            self._diag.append("[Bluetooth] FAILURE: unexpected output shape")
            return None
        from datetime import datetime, timezone
        now = datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")
        connected: set = set()
        result = group_devices(data, self._diag, self._levels,
                               sleeping_macs=self._seen_connected, connected_out=connected)
        self._seen_connected.update(connected)
        for status in result:
            if not status.cached:
                self._observed_at[status.key] = now
            # Windows returns a system property without the device's sample
            # time. Keep queried_at separately and leave measured_at unknown.
            status.queried_at_utc = self._observed_at.get(status.key)
        return result

    def diagnostics(self) -> List[str]:
        return list(self._diag)


# Both modes emit a snapshot on start, on every change of the Bluetooth connection
# key and otherwise on a 60 s timer, so a healthy child is never silent for much longer than a
# minute. Guard both modes against a blocked WinRT call or pipe.
STALL_TIMEOUT = 180.0
STALL_LIMIT = 2
_BRIDGE_UNAVAILABLE = object()
# The native loop re-reads the PnP snapshot every heartbeat because the roots (paired
# devices, their LE/Classic kind and whether Windows holds a battery value) can change.
# A single failed cfgmgr32 read - typical while Windows is rearranging device nodes as
# an adapter, dock or headset arrives or leaves - must not discard the native bridge for
# the rest of the session: keep the last good snapshot and retry on the next heartbeat,
# and only yield to the PowerShell watcher when the read keeps failing.
PNP_RETRY_LIMIT = 5


def _monotonic_now() -> float:
    fn = getattr(time, "monotonic", None)
    return float(fn()) if callable(fn) else float(time.time())


class BluetoothWatcher:
    """Supervise one native bridge or the legacy WATCH_SCRIPT. Restart on exit. After
    three quick failures in a row it gives up (failed = True) and the app falls
    back to one-shot polls once a minute."""

    def __init__(self, provider: BluetoothProvider, on_update: Callable[[List[DeviceStatus]], None]):
        self.provider = provider
        self.on_update = on_update
        self.failed = False
        self.snapshots = 0
        self.stalls = 0
        self._stop = threading.Event()
        self._proc_lock = threading.Lock()
        self._proc: Optional[subprocess.Popen] = None
        self._thread = threading.Thread(target=self._run, daemon=True)

    def command(self) -> List[str]:
        script = WATCH_SCRIPT.replace("%PPID%", str(os.getpid()))
        return [powershell_path(), "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script]

    def start(self) -> "BluetoothWatcher":
        self._thread.start()
        return self

    def running(self) -> bool:
        return self._thread.is_alive() and not self.failed

    def stop(self) -> None:
        self._stop.set()
        with self._proc_lock:
            proc = self._proc
        if proc is not None and proc.poll() is None:
            try:
                proc.terminate()
            except OSError:
                pass

    @staticmethod
    def _close_proc(proc: subprocess.Popen, force_terminate: bool = False) -> None:
        if force_terminate and proc.poll() is None:
            try:
                proc.terminate()
            except OSError:
                pass
        try:
            proc.wait(timeout=3.0)
        except subprocess.TimeoutExpired:
            try:
                proc.kill()
            except OSError:
                pass
            try:
                proc.wait(timeout=2.0)
            except (OSError, subprocess.TimeoutExpired):
                pass
        except OSError:
            pass
        # Terminate before closing buffered pipes: the pump may hold a lock in read/write.
        for stream in (getattr(proc, "stdin", None), getattr(proc, "stdout", None)):
            close_fn = getattr(stream, "close", None)
            if callable(close_fn):
                try:
                    close_fn()
                except (OSError, ValueError):
                    pass

    @staticmethod
    def _pump(stream, q: "queue.Queue") -> None:
        """Read the child's stdout in its own thread so that a silent child cannot park the
        caller, and hand each line over with a timeout to wait on. A thread rather than
        `stream.readline()` in the main loop because a blocking read cannot be interrupted."""
        try:
            for line in stream:
                q.put(line)
        except (OSError, ValueError):          # the pipe was closed under us
            pass
        finally:
            q.put(None)

    @staticmethod
    def _request(proc, roots, allow_gatt):
        payload = json.dumps({"roots": roots, "allowGatt": allow_gatt})
        proc.stdin.writelines((payload.encode("utf-8"), b"\n"))
        proc.stdin.flush()
        line = proc.stdout.readline()
        if not line:
            raise EOFError
        return _bridge_response(line)

    @staticmethod
    def _connection_key(response):
        return {(row["addr"], row.get("le")): row.get("conn") for row in response["aep"]}

    def _pump_native(self, proc, q, pnp):
        """Run both sides of the blocking pipe exchange under the same watchdog as WATCH_SCRIPT."""
        previous = None
        followups = []
        next_check = next_full = _monotonic_now()
        last_pnp = pnp                # last snapshot cfgmgr32 returned; survives a failed re-read
        pnp_misses = 0
        try:
            while not self._stop.is_set():
                now = _monotonic_now()
                if pnp is None:
                    fresh = _read_pnp_cfgmgr32(os.environ.get("SystemRoot", ""))
                    if fresh is None:
                        pnp_misses += 1
                        if last_pnp is None or pnp_misses >= PNP_RETRY_LIMIT:
                            q.put(_BRIDGE_UNAVAILABLE)
                            return
                        pnp = last_pnp
                    else:
                        pnp = last_pnp = fresh
                        pnp_misses = 0
                else:
                    last_pnp = pnp
                full = now >= next_full or bool(followups and now >= followups[0])
                response = self._request(proc, pnp["roots"], full)
                # Schedule from the moment the blocking pipe exchange finished: a slow
                # response must still leave the full heartbeat/snapshot interval before
                # the next request instead of turning the loop into back-to-back polls.
                now = _monotonic_now()
                key = self._connection_key(response)
                if previous is not None and key != previous:
                    followups = [now + offset for offset in (3, 8, 15)]
                    if not full:
                        response = self._request(proc, pnp["roots"], True)
                        now = _monotonic_now()
                        key = self._connection_key(response)
                        full = True
                previous = key
                if full:
                    q.put(json.dumps({**pnp, **response}).encode("utf-8"))
                    next_full = now + 60
                    followups = [due for due in followups if due > now]
                if now >= next_check:
                    next_check = now + 2
                pnp = None
                wake = min([next_check, next_full] + followups)
                if self._stop.wait(max(0.0, wake - _monotonic_now())):
                    break
        except (EOFError, OSError):
            log.debug("bluetooth watcher: native pipe closed")
        except ValueError:
            q.put(_BRIDGE_UNAVAILABLE)
        finally:
            q.put(None)

    def _run(self) -> None:
        quick_failures = 0
        bridge = bt_bridge_path()
        while not self._stop.is_set():
            started = _monotonic_now()
            if bridge:
                pnp = _read_pnp_cfgmgr32(os.environ.get("SystemRoot", ""))
                if pnp is None:
                    bridge = None
            try:
                proc = subprocess.Popen(
                    [bridge, "--serve", "--ppid", str(os.getpid())] if bridge else self.command(),
                    stdin=subprocess.PIPE if bridge else subprocess.DEVNULL, stdout=subprocess.PIPE,
                    stderr=subprocess.DEVNULL, creationflags=0x08000000 if sys.platform == "win32" else 0)
            except Exception as e:
                if bridge:
                    log.warning("bluetooth watcher: cannot start bridge, trying PowerShell")
                    bridge = None
                    continue
                log.warning("bluetooth watcher: cannot start PowerShell: %s", e)
                self.failed = True
                return
            with self._proc_lock:
                if self._stop.is_set():
                    self._proc = None
                    stop_now = True
                else:
                    self._proc = proc
                    stop_now = False
            if stop_now:
                self._close_proc(proc, force_terminate=True)
                return
            got_output = False
            stalled = False
            fallback = False
            try:
                q: "queue.Queue" = queue.Queue()
                if bridge:
                    reader = threading.Thread(target=self._pump_native, args=(proc, q, pnp), daemon=True)
                else:
                    reader = threading.Thread(target=self._pump, args=(proc.stdout, q), daemon=True)
                reader.start()
                last = _monotonic_now()
                while True:
                    try:
                        line = q.get(timeout=1.0)
                    except queue.Empty:
                        if self._stop.is_set():
                            break
                        if proc.poll() is not None and q.empty():
                            break                 # the child is gone and its output is drained
                        if _monotonic_now() - last > STALL_TIMEOUT:
                            # Reading `for line in proc.stdout` parked this thread for ever
                            # on a wedged child: no output, `failed` still False, running() still
                            # True, and the app never fell back to its once-a-minute polling.
                            log.warning("bluetooth watcher: no output for %.0f s, killing child",
                                        STALL_TIMEOUT)
                            try:
                                proc.kill()
                            except OSError:
                                pass
                            stalled = True
                            break
                        continue
                    if line is _BRIDGE_UNAVAILABLE:
                        fallback = True
                        break
                    if line is None or self._stop.is_set():
                        break
                    last = _monotonic_now()
                    text = line.decode("utf-8", errors="replace").strip().lstrip("\ufeff")
                    if not text:
                        continue
                    got_output = True
                    try:
                        devices = self.provider.handle(text)
                    except Exception:
                        log.exception("bluetooth watcher")
                        continue
                    self.snapshots += 1
                    self.on_update(devices)
            finally:
                self._close_proc(proc, force_terminate=bool(bridge) or self._stop.is_set())
                with self._proc_lock:
                    if self._proc is proc:
                        self._proc = None
            if self._stop.is_set():
                return
            if fallback:
                log.warning("bluetooth watcher: native query unavailable, trying PowerShell")
                bridge = None
                continue
            if stalled:
                self.stalls += 1
                if self.stalls >= STALL_LIMIT:
                    log.warning("bluetooth watcher: child stalled %d times, giving up - "
                                "falling back to polling once a minute", self.stalls)
                    self.failed = True
                    return
                self._stop.wait(5)
                continue
            log.warning("bluetooth watcher: child exited with code %s", proc.returncode)
            quick = not got_output or _monotonic_now() - started < 30
            quick_failures = quick_failures + 1 if quick else 0
            if quick_failures >= 3:
                log.warning("bluetooth watcher: giving up, falling back to polling once a minute")
                self.failed = True
                return
            self._stop.wait(5)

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

import ctypes
from dataclasses import dataclass
from datetime import datetime, timezone
import math
import os
import re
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
SCAN_FAILURE_BACKOFF_SECONDS = 60.0
BLE_SCAN_DURATION_SECONDS = 2.2
BLE_SCAN_MAX_RECORDS = 32

_SCAN_SINGLE_FLIGHT = threading.Lock()

_LOAD_LIBRARY_SEARCH_SYSTEM32 = 0x00000800
_CM_GETIDLIST_FILTER_PRESENT = 0x00000100
_CM_LOCATE_DEVNODE_NORMAL = 0x00000000
_CR_SUCCESS = 0
_CR_BUFFER_SMALL = 0x0000001A
_DEVPROP_TYPE_BOOLEAN = 0x00000011
_DEVPROP_TYPE_STRING = 0x00000012
_DEVPROP_TYPE_GUID = 0x0000000D

# Match both Bluetooth SIG (0001) and USB-IF (0002) Apple Vendor ID PnP forms.
_APPLE_VID_PID_RE = re.compile(r"_VID&000[12]004C.*?_PID&([0-9A-F]{4})", re.I)
_APPLE_VID_MARKER_RE = re.compile(r"_VID&000[12]004C", re.I)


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


def _utc_iso(ts: Optional[float] = None) -> Optional[str]:
    if ts is None:
        return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")
    if not isinstance(ts, (int, float)) or isinstance(ts, bool) or not math.isfinite(ts):
        return None
    try:
        return datetime.fromtimestamp(ts, tz=timezone.utc).isoformat().replace("+00:00", "Z")
    except (OSError, OverflowError, ValueError):
        return None


def _nibble_level(n: int) -> Optional[int]:
    if 0 <= n <= 10:
        return n * 10
    return None


def parse_proximity(data: bytes, *, rssi: int = -127, observed_at: float = 0.0,
                    observed_utc: Optional[str] = None) -> Optional[AirPodsAdvert]:
    """Decode one 27+ byte Apple Continuity Proximity Pairing TLV (0x07 0x19 0x01)."""
    if not isinstance(data, (bytes, bytearray)) or len(data) < 27 or data[0] != 0x07 or data[1] != 0x19 or data[2] != 0x01:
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
    if not isinstance(buf, (bytes, bytearray)):
        return None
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
    if not isinstance(now, (int, float)) or isinstance(now, bool) or not math.isfinite(now):
        return None
    items = [a for a in adverts if isinstance(a.observed_at, (int, float)) and math.isfinite(a.observed_at)]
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
        elif _APPLE_VID_MARKER_RE.search(upper):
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


def _guid_from_str(text: str) -> _GUID:
    s = text.strip("{}").replace("-", "")
    return _GUID(
        int(s[0:8], 16),
        int(s[8:12], 16),
        int(s[12:16], 16),
        (ctypes.c_ubyte * 8)(*[int(s[i:i + 2], 16) for i in range(16, 32, 2)]),
    )


def _guid_eq(a: _GUID, b: _GUID) -> bool:
    return ctypes.string_at(ctypes.byref(a), 16) == ctypes.string_at(ctypes.byref(b), 16)


def _com_vcall(ptr: int, slot: int, restype, *argtypes_and_vals):
    vtbl = ctypes.cast(ptr, ctypes.POINTER(ctypes.POINTER(ctypes.c_void_p)))[0]
    argtypes = [ctypes.c_void_p] + [a for a, _ in argtypes_and_vals]
    vals = [ptr] + [v for _, v in argtypes_and_vals]
    fn = ctypes.WINFUNCTYPE(restype, *argtypes)(vtbl[slot])
    return fn(*vals)


_WINRT_IID_IUNKNOWN = "{00000000-0000-0000-C000-000000000046}"
_WINRT_IID_IAGILE = "{94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90}"
_WINRT_IID_IWATCHER = "{A6AC336F-F3D3-4297-8D6C-C81EA6623F40}"
_WINRT_IID_HANDLER = "{90EB4ECA-D465-5EA0-A61C-033C8C5ECEF2}"
_WINRT_IID_IBUF_ACCESS = "{905A0FEF-BC53-11DF-8C49-001E4FC686DA}"

# Process-lifetime singleton COM handler state so WinRT MTA callbacks can never
# hit a garbage-collected ctypes thunk/vtbl after watcher.Stop()/remove_Received().
_WINRT_HANDLER_LOCK = threading.Lock()
_WINRT_ACTIVE_SCAN_LOCK = threading.Lock()
_WINRT_ACTIVE_SESSION: Optional[Tuple[int, int, int, List[Tuple[int, int, bytes]], int, threading.Event]] = None
_WINRT_WORKER_RUNNING = False
_WINRT_SINGLETON_STATE: Dict[str, object] = {}


def _get_winrt_handler_singleton():
    """Create once and pin for process lifetime the COM TypedEventHandler object."""
    with _WINRT_HANDLER_LOCK:
        if "hobj" in _WINRT_SINGLETON_STATE:
            return _WINRT_SINGLETON_STATE["hobj"]

        iid_iunknown = _guid_from_str(_WINRT_IID_IUNKNOWN)
        iid_iagile = _guid_from_str(_WINRT_IID_IAGILE)
        iid_handler = _guid_from_str(_WINRT_IID_HANDLER)
        iid_ibuf_access = _guid_from_str(_WINRT_IID_IBUF_ACCESS)

        qi_type = ctypes.WINFUNCTYPE(ctypes.c_long, ctypes.c_void_p, ctypes.POINTER(_GUID), ctypes.POINTER(ctypes.c_void_p))
        ar_type = ctypes.WINFUNCTYPE(ctypes.c_uint32, ctypes.c_void_p)
        inv_type = ctypes.WINFUNCTYPE(ctypes.c_long, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p)
        ref_lock = threading.Lock()
        ref_count = [1]

        def _cb_qi(this, riid, ppv):
            if not riid or not ppv:
                return -2147467261  # E_POINTER
            g = riid.contents
            if _guid_eq(g, iid_iunknown) or _guid_eq(g, iid_handler) or _guid_eq(g, iid_iagile):
                with ref_lock:
                    ref_count[0] += 1
                ppv[0] = this
                return 0
            ppv[0] = None
            return -2147467262  # E_NOINTERFACE

        def _cb_addref(_this):
            with ref_lock:
                ref_count[0] += 1
                return ref_count[0]

        def _cb_release(_this):
            with ref_lock:
                if ref_count[0] <= 1:
                    # Keep singleton pinned at >=1 for process lifetime.
                    return 1
                ref_count[0] -= 1
                return ref_count[0]

        def _cb_invoke(_this, _sender, args):
            if not args:
                return 0
            with _WINRT_ACTIVE_SCAN_LOCK:
                session = _WINRT_ACTIVE_SESSION
            if session is None:
                return 0
            company_id, min_len, max_len, records, max_records, done_evt = session
            if done_evt.is_set():
                return 0
            adv = ctypes.c_void_p()
            try:
                # IBluetoothLEAdvertisementReceivedEventArgs: 6=RSSI, 7=BluetoothAddress, 10=Advertisement
                rssi = ctypes.c_int16(-127)
                addr = ctypes.c_uint64(0)
                if _com_vcall(args, 6, ctypes.c_long, (ctypes.POINTER(ctypes.c_int16), ctypes.byref(rssi))) != 0:
                    return 0
                if _com_vcall(args, 7, ctypes.c_long, (ctypes.POINTER(ctypes.c_uint64), ctypes.byref(addr))) != 0:
                    return 0
                if _com_vcall(args, 10, ctypes.c_long, (ctypes.POINTER(ctypes.c_void_p), ctypes.byref(adv))) != 0 or not adv.value:
                    return 0
                vec = ctypes.c_void_p()
                # IBluetoothLEAdvertisement slot 11: get_ManufacturerData(IVector**)
                if _com_vcall(adv.value, 11, ctypes.c_long, (ctypes.POINTER(ctypes.c_void_p), ctypes.byref(vec))) != 0 or not vec.value:
                    return 0
                try:
                    # IVectorView: 6=GetAt, 7=get_Size
                    sz = ctypes.c_uint32(0)
                    if _com_vcall(vec.value, 7, ctypes.c_long, (ctypes.POINTER(ctypes.c_uint32), ctypes.byref(sz))) != 0:
                        return 0
                    for i in range(min(sz.value, 16)):
                        md = ctypes.c_void_p()
                        if _com_vcall(vec.value, 6, ctypes.c_long, (ctypes.c_uint32, i), (ctypes.POINTER(ctypes.c_void_p), ctypes.byref(md))) != 0 or not md.value:
                            continue
                        try:
                            # IBluetoothLEManufacturerData: 6=get_CompanyId, 8=get_Data
                            cid = ctypes.c_uint16(0)
                            if _com_vcall(md.value, 6, ctypes.c_long, (ctypes.POINTER(ctypes.c_uint16), ctypes.byref(cid))) != 0:
                                continue
                            if cid.value != company_id:
                                continue
                            ibuf = ctypes.c_void_p()
                            if _com_vcall(md.value, 8, ctypes.c_long, (ctypes.POINTER(ctypes.c_void_p), ctypes.byref(ibuf))) != 0 or not ibuf.value:
                                continue
                            try:
                                # IBuffer slot 7: get_Length; IBufferByteAccess slot 3: Buffer
                                blen = ctypes.c_uint32(0)
                                if _com_vcall(ibuf.value, 7, ctypes.c_long, (ctypes.POINTER(ctypes.c_uint32), ctypes.byref(blen))) != 0:
                                    continue
                                if not min_len <= blen.value <= max_len:
                                    continue
                                bba = ctypes.c_void_p()
                                if _com_vcall(
                                    ibuf.value, 0, ctypes.c_long,
                                    (ctypes.POINTER(_GUID), ctypes.byref(iid_ibuf_access)),
                                    (ctypes.POINTER(ctypes.c_void_p), ctypes.byref(bba)),
                                ) != 0 or not bba.value:
                                    continue
                                try:
                                    bptr = ctypes.c_void_p()
                                    if _com_vcall(bba.value, 3, ctypes.c_long, (ctypes.POINTER(ctypes.c_void_p), ctypes.byref(bptr))) == 0 and bptr.value:
                                        raw = ctypes.string_at(bptr.value, blen.value)
                                        with _WINRT_ACTIVE_SCAN_LOCK:
                                            if _WINRT_ACTIVE_SESSION is session:
                                                if len(records) < max_records:
                                                    records.append((int(addr.value), int(rssi.value), raw))
                                                if len(records) >= max_records:
                                                    done_evt.set()
                                finally:
                                    _com_vcall(bba.value, 2, ctypes.c_uint32)
                            finally:
                                _com_vcall(ibuf.value, 2, ctypes.c_uint32)
                        finally:
                            _com_vcall(md.value, 2, ctypes.c_uint32)
                finally:
                    _com_vcall(vec.value, 2, ctypes.c_uint32)
            except (OSError, ValueError, RuntimeError):
                return 0
            finally:
                if adv.value:
                    _com_vcall(adv.value, 2, ctypes.c_uint32)
            return 0

        class _HandlerVtbl(ctypes.Structure):
            _fields_ = [("QueryInterface", qi_type), ("AddRef", ar_type), ("Release", ar_type), ("Invoke", inv_type)]

        class _HandlerObj(ctypes.Structure):
            _fields_ = [("lpVtbl", ctypes.POINTER(_HandlerVtbl))]

        cb_qi_fn = qi_type(_cb_qi)
        cb_ar_fn = ar_type(_cb_addref)
        cb_rel_fn = ar_type(_cb_release)
        cb_inv_fn = inv_type(_cb_invoke)
        vtbl = _HandlerVtbl(cb_qi_fn, cb_ar_fn, cb_rel_fn, cb_inv_fn)
        hobj = _HandlerObj(ctypes.pointer(vtbl))
        _WINRT_SINGLETON_STATE.update({
            "fns": (cb_qi_fn, cb_ar_fn, cb_rel_fn, cb_inv_fn),
            "vtbl": vtbl,
            "hobj": hobj,
            "guids": (iid_iunknown, iid_iagile, iid_handler, iid_ibuf_access),
        })
        return hobj


def _winrt_scan_manufacturer_inproc(
    company_id: int,
    min_len: int,
    max_len: int = 256,
    duration_s: float = BLE_SCAN_DURATION_SECONDS,
    max_records: int = BLE_SCAN_MAX_RECORDS,
) -> List[Tuple[int, int, bytes]]:
    """Run one bounded passive WinRT BLE advertisement scan in-process via combase.dll.

    Pure zero-subprocess WinRT COM activation of
    `Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementWatcher`
    on a dedicated MTA worker thread using a process-lifetime singleton handler
    so in-flight WinRT callbacks can never use-after-free ctypes thunks.
    """
    global _WINRT_ACTIVE_SESSION, _WINRT_WORKER_RUNNING
    if sys.platform != "win32" or not hasattr(ctypes, "WinDLL") or not hasattr(ctypes, "WINFUNCTYPE"):
        return []
    with _WINRT_ACTIVE_SCAN_LOCK:
        if _WINRT_WORKER_RUNNING:
            return []
        _WINRT_WORKER_RUNNING = True

    try:
        sysroot = os.environ.get("SystemRoot") or r"C:\Windows"
        combase_path = os.path.join(sysroot, "System32", "combase.dll")
        combase = ctypes.WinDLL(combase_path, winmode=_LOAD_LIBRARY_SEARCH_SYSTEM32)
        combase.RoInitialize.argtypes = [ctypes.c_int]
        combase.RoInitialize.restype = ctypes.c_long
        combase.RoUninitialize.argtypes = []
        combase.RoUninitialize.restype = None
        combase.WindowsCreateString.argtypes = [ctypes.c_wchar_p, ctypes.c_uint32, ctypes.POINTER(ctypes.c_void_p)]
        combase.WindowsCreateString.restype = ctypes.c_long
        combase.WindowsDeleteString.argtypes = [ctypes.c_void_p]
        combase.WindowsDeleteString.restype = ctypes.c_long
        combase.RoActivateInstance.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_void_p)]
        combase.RoActivateInstance.restype = ctypes.c_long

        iid_iwatcher = _guid_from_str(_WINRT_IID_IWATCHER)
        hobj = _get_winrt_handler_singleton()
    except Exception:
        with _WINRT_ACTIVE_SCAN_LOCK:
            _WINRT_WORKER_RUNNING = False
        raise

    records: List[Tuple[int, int, bytes]] = []
    done_evt = threading.Event()
    err_holder: List[str] = []
    session = (int(company_id) & 0xFFFF, int(min_len), int(max_len), records, max_records, done_evt)

    def _worker() -> None:
        global _WINRT_ACTIVE_SESSION, _WINRT_WORKER_RUNNING
        ro_init_ok = False
        watcher_ptr = 0
        token_val = 0
        token_registered = False
        started = False
        try:
            with _WINRT_ACTIVE_SCAN_LOCK:
                _WINRT_ACTIVE_SESSION = session
            # Fresh worker thread normally gets S_OK; RPC_E_CHANGED_MODE (0x80010106) is kept for safety.
            hr = combase.RoInitialize(1)  # RO_INIT_MULTITHREADED
            if hr in (0, 1):
                ro_init_ok = True
            elif (hr & 0xFFFFFFFF) != 0x80010106:
                err_holder.append(f"RoInitialize failed: 0x{hr & 0xFFFFFFFF:08X}")
                return

            class_name = "Windows.Devices.Bluetooth.Advertisement.BluetoothLEAdvertisementWatcher"
            hstr = ctypes.c_void_p()
            hr = combase.WindowsCreateString(class_name, len(class_name), ctypes.byref(hstr))
            if hr != 0 or not hstr.value:
                err_holder.append(f"WindowsCreateString failed: 0x{hr & 0xFFFFFFFF:08X}")
                return
            insp = ctypes.c_void_p()
            try:
                hr = combase.RoActivateInstance(hstr, ctypes.byref(insp))
            finally:
                combase.WindowsDeleteString(hstr)
            if hr != 0 or not insp.value:
                err_holder.append(f"RoActivateInstance failed: 0x{hr & 0xFFFFFFFF:08X}")
                return
            watcher = ctypes.c_void_p()
            try:
                hr = _com_vcall(
                    insp.value, 0, ctypes.c_long,
                    (ctypes.POINTER(_GUID), ctypes.byref(iid_iwatcher)),
                    (ctypes.POINTER(ctypes.c_void_p), ctypes.byref(watcher)),
                )
            finally:
                _com_vcall(insp.value, 2, ctypes.c_uint32)
            if hr != 0 or not watcher.value:
                err_holder.append(f"QI IBluetoothLEAdvertisementWatcher failed: 0x{hr & 0xFFFFFFFF:08X}")
                return
            watcher_ptr = watcher.value

            # Passive scanning mode (0) — pure receive-only, zero scan requests sent.
            _com_vcall(watcher_ptr, 12, ctypes.c_long, (ctypes.c_int32, 0))
            token = ctypes.c_int64(0)
            hr = _com_vcall(
                watcher_ptr, 19, ctypes.c_long,
                (ctypes.c_void_p, ctypes.byref(hobj)),
                (ctypes.POINTER(ctypes.c_int64), ctypes.byref(token)),
            )
            if hr != 0:
                err_holder.append(f"add_Received failed: 0x{hr & 0xFFFFFFFF:08X}")
                return
            token_val = token.value
            token_registered = True

            hr = _com_vcall(watcher_ptr, 17, ctypes.c_long)  # Start()
            if hr != 0:
                err_holder.append(f"BLE watcher Start failed: 0x{hr & 0xFFFFFFFF:08X}")
                return
            started = True
            done_evt.wait(timeout=max(0.2, min(duration_s, 4.0)))
        finally:
            done_evt.set()
            with _WINRT_ACTIVE_SCAN_LOCK:
                if _WINRT_ACTIVE_SESSION is session:
                    _WINRT_ACTIVE_SESSION = None
            if watcher_ptr:
                if started:
                    try:
                        stop_hr = _com_vcall(watcher_ptr, 18, ctypes.c_long)  # Stop()
                        if stop_hr != 0:
                            log.debug("airpods_ble: BLE watcher Stop returned 0x%08X", stop_hr & 0xFFFFFFFF)
                    except OSError:
                        log.debug("airpods_ble: BLE watcher Stop failed")
                if token_registered:
                    try:
                        rem_hr = _com_vcall(watcher_ptr, 20, ctypes.c_long, (ctypes.c_int64, token_val))  # remove_Received()
                        if rem_hr != 0:
                            log.debug("airpods_ble: BLE watcher remove_Received returned 0x%08X", rem_hr & 0xFFFFFFFF)
                    except OSError:
                        log.debug("airpods_ble: BLE watcher remove_Received failed")
                try:
                    _com_vcall(watcher_ptr, 2, ctypes.c_uint32)  # Release()
                except OSError:
                    log.debug("airpods_ble: BLE watcher Release failed")
            if ro_init_ok:
                combase.RoUninitialize()
            with _WINRT_ACTIVE_SCAN_LOCK:
                _WINRT_WORKER_RUNNING = False

    thread = threading.Thread(target=_worker, name="airpods-ble-scan", daemon=True)
    thread.start()
    thread.join(timeout=max(1.0, min(duration_s + 2.0, 6.0)))
    if thread.is_alive():
        done_evt.set()
        raise RuntimeError("BLE passive scan timed out")
    if err_holder:
        raise RuntimeError(err_holder[0])
    with _WINRT_ACTIVE_SCAN_LOCK:
        return list(records)


def _winrt_scan_apple_inproc(duration_s: float = BLE_SCAN_DURATION_SECONDS,
                             max_records: int = BLE_SCAN_MAX_RECORDS) -> List[Tuple[int, int, bytes]]:
    """Backward-compatible passive WinRT BLE capture helper for Apple (0x004C)."""
    return _winrt_scan_manufacturer_inproc(
        APPLE_COMPANY_ID,
        27,
        256,
        duration_s=duration_s,
        max_records=max_records,
    )


def scan_manufacturer_ble_adverts_windows(
    company_id: int,
    min_len: int,
    max_len: int = 256,
    timeout_s: float = 5.0,
    duration_s: Optional[float] = None,
) -> List[Tuple[int, int, bytes]]:
    """Run a bounded single-flight passive WinRT BLE capture for one company ID."""
    if sys.platform != "win32":
        return []
    if not _SCAN_SINGLE_FLIGHT.acquire(blocking=False):
        return []
    try:
        cap = min(BLE_SCAN_DURATION_SECONDS, max(0.5, float(timeout_s) - 1.0))
        effective_duration = cap if duration_s is None else max(0.2, min(float(duration_s), cap))
        return _winrt_scan_manufacturer_inproc(
            company_id,
            min_len,
            max_len,
            duration_s=effective_duration,
            max_records=BLE_SCAN_MAX_RECORDS,
        )
    finally:
        _SCAN_SINGLE_FLIGHT.release()


def scan_apple_ble_adverts_windows(timeout_s: float = 5.0) -> List[Tuple[int, int, bytes]]:
    """Run a bounded single-flight passive WinRT BLE advertisement capture for Company ID 0x004C."""
    if sys.platform != "win32":
        return []
    if not _SCAN_SINGLE_FLIGHT.acquire(blocking=False):
        return []
    try:
        duration_s = min(BLE_SCAN_DURATION_SECONDS, max(0.5, float(timeout_s) - 1.0))
        return _winrt_scan_apple_inproc(duration_s=duration_s, max_records=BLE_SCAN_MAX_RECORDS)
    finally:
        _SCAN_SINGLE_FLIGHT.release()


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
        if type(addr) is not int or type(rssi) is not int:
            return None
        now_mono = self._clock()
        if not isinstance(now_mono, (int, float)) or isinstance(now_mono, bool) or not math.isfinite(now_mono):
            return None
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
        if not isinstance(now_mono, (int, float)) or isinstance(now_mono, bool) or not math.isfinite(now_mono):
            return None
        min_rssi = MIN_CONNECTED_RSSI if dev.pid != 0 else MIN_NAME_ONLY_RSSI
        with self._lock:
            candidates = [
                adv for adv in self._adverts.values()
                if (dev.pid == 0 or adv.model == dev.pid)
                and math.isfinite(adv.observed_at)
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
        if not isinstance(now_mono, (int, float)) or isinstance(now_mono, bool) or not math.isfinite(now_mono):
            self._diag.append("monotonic clock invalid")
            return []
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

        for item in packets:
            if isinstance(item, (tuple, list)) and len(item) == 3:
                self.on_advert(item[0], item[1], item[2])

        now_mono = self._clock()
        if not isinstance(now_mono, (int, float)) or isinstance(now_mono, bool) or not math.isfinite(now_mono):
            self._diag.append("monotonic clock invalid")
            return []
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

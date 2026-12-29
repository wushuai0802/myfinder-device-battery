"""Gentle access to the list of HID devices.

hidapi's hid.enumerate() briefly opens EVERY HID device on the system (the
keyboard included) to read its attributes, even when filtering by vendor id.
Doing that every couple of seconds can upset sensitive devices such as
high-polling-rate keyboards. So:

  * interface_paths() lists the HID device paths through the Windows
    configuration manager (cfgmgr32) WITHOUT opening any device. It is cheap
    and is what the app uses to notice devices being plugged in or removed.
  * enumerate(vid) returns hid.enumerate(vid), but only calls hidapi when the
    device list has actually changed since the last call; otherwise it returns
    the cached result. If no device with that vendor id is present at all,
    hidapi is not called.
  * enumerate_many(vids) runs enumerate(vid) for a whole vendor list against one
    interface_paths() listing (and one path -> vid parse) rather than one
    configuration-manager call per vendor.

On other platforms (and in tests) it falls back to plain hid.enumerate().
"""
from __future__ import annotations

import ctypes
import re
import sys
import threading
import time
from typing import Callable, Dict, FrozenSet, List, Optional, Tuple

try:
    import hid
except ImportError:          # pragma: no cover
    hid = None

_lock = threading.Lock()
_cache: Dict[int, Tuple[FrozenSet[str], List[dict]]] = {}
_short_at: Dict[int, float] = {}      # vid -> when a short result was last re-read
_stats = {"hidapi": 0, "cached": 0, "skipped": 0, "short": 0}

# hidapi opens every device it lists to read its attributes, so it can return fewer entries
# than there are interfaces for that vendor: a collection it could not open right then is
# simply missing. The path set is unchanged by that, so the short list would be cached until
# the device is unplugged. Re-read when the cached result is short, but at most this often -
# a collection that is permanently unopenable must not turn every call into an enumeration.
SHORT_RETRY = 30.0

# USB paths carry the vendor id as "VID_054C"; Bluetooth HID paths use
# "VID&0002054C" (eight hex digits, the vendor id is the low four). Match both.
_VID_RE = re.compile(r"vid[_&]([0-9a-f]{4,8})")


def _monotonic_now() -> float:
    fn = getattr(time, "monotonic", None)
    return float(fn()) if callable(fn) else float(time.time())


# A path's vendor ids never change, and the same paths come back on every poll, so the
# parse is memoized. Bounded (oldest first) so churning paths cannot grow it forever.
PATH_VID_CACHE_MAX = 1024
_path_vid_cache: Dict[str, FrozenSet[int]] = {}
_path_vid_lock = threading.Lock()   # separate from _lock: _path_vids is called outside it


def _path_vids(path: str) -> FrozenSet[int]:
    with _path_vid_lock:
        parsed = _path_vid_cache.get(path)
    if parsed is not None:
        return parsed
    parsed = frozenset(int(m.group(1)[-4:], 16) for m in _VID_RE.finditer(path))
    with _path_vid_lock:
        existing = _path_vid_cache.get(path)
        if existing is not None:
            return existing
        if len(_path_vid_cache) >= PATH_VID_CACHE_MAX:
            oldest = next(iter(_path_vid_cache), None)
            if oldest is not None:
                _path_vid_cache.pop(oldest, None)
        _path_vid_cache[path] = parsed
    return parsed


class _GUID(ctypes.Structure):
    _fields_ = [("Data1", ctypes.c_ulong), ("Data2", ctypes.c_ushort),
                ("Data3", ctypes.c_ushort), ("Data4", ctypes.c_ubyte * 8)]


# GUID_DEVINTERFACE_HID {4D1E55B2-F16F-11CF-88CB-001111000030}
_HID_GUID = _GUID(0x4D1E55B2, 0xF16F, 0x11CF, (ctypes.c_ubyte * 8)(0x88, 0xCB, 0x00, 0x11, 0x11, 0x00, 0x00, 0x30))
_CR_SUCCESS = 0x00
_CR_BUFFER_SMALL = 0x1A
_PRESENT = 0x00              # CM_GET_DEVICE_INTERFACE_LIST_PRESENT

_cfgmgr = None
if sys.platform == "win32":
    try:
        _cfgmgr = ctypes.WinDLL("cfgmgr32", winmode=0x00000800)
        _cfgmgr.CM_Get_Device_Interface_List_SizeW.argtypes = [
            ctypes.POINTER(ctypes.c_ulong), ctypes.POINTER(_GUID), ctypes.c_wchar_p, ctypes.c_ulong]
        _cfgmgr.CM_Get_Device_Interface_List_SizeW.restype = ctypes.c_ulong
        _cfgmgr.CM_Get_Device_Interface_ListW.argtypes = [
            ctypes.POINTER(_GUID), ctypes.c_wchar_p, ctypes.c_wchar_p, ctypes.c_ulong, ctypes.c_ulong]
        _cfgmgr.CM_Get_Device_Interface_ListW.restype = ctypes.c_ulong
    except (OSError, AttributeError):
        _cfgmgr = None


def interface_paths() -> Optional[FrozenSet[str]]:
    """Paths of the present HID interfaces, lower-case, without opening any device.
    None if the configuration manager is not available (non-Windows)."""
    return windows_interface_paths(bytes(_HID_GUID))


def windows_interface_paths(guid_bytes: bytes) -> Optional[FrozenSet[str]]:
    """List present paths for a Windows interface class without opening them."""
    if _cfgmgr is None:
        return None
    if not isinstance(guid_bytes, (bytes, bytearray)) or len(guid_bytes) != ctypes.sizeof(_GUID):
        return None
    guid = _GUID.from_buffer_copy(guid_bytes)
    for _ in range(4):                       # the list can grow between the two calls
        size = ctypes.c_ulong(0)
        if _cfgmgr.CM_Get_Device_Interface_List_SizeW(ctypes.byref(size), ctypes.byref(guid),
                                                      None, _PRESENT) != _CR_SUCCESS:
            return None
        buf = ctypes.create_unicode_buffer(size.value + 1)
        rc = _cfgmgr.CM_Get_Device_Interface_ListW(ctypes.byref(guid), None, buf,
                                                   size.value + 1, _PRESENT)
        if rc == _CR_BUFFER_SMALL:
            continue
        if rc != _CR_SUCCESS:
            return None
        raw = ctypes.wstring_at(ctypes.addressof(buf), size.value)
        return frozenset(p.lower() for p in raw.split("\0") if p)
    return None


def vendor_present(paths: FrozenSet[str], vid: int) -> bool:
    return any(vid in _path_vids(p) for p in paths)


def paths_for(paths: FrozenSet[str], vid: int) -> List[str]:
    """The present interfaces of one vendor. hidapi lists one entry per collection, so this
    is the number of entries a complete result has."""
    return [p for p in paths if vid in _path_vids(p)]


def present_vids(paths: FrozenSet[str]) -> FrozenSet[int]:
    out = set()
    for p in paths:
        out |= _path_vids(p)
    return frozenset(out)


def _paths_by_vid(paths: FrozenSet[str]) -> Dict[int, List[str]]:
    """Each vendor id in ``paths`` mapped to its interfaces, parsed once per listing.

    Same answer as ``vendor_present(paths, vid)`` (vid in the map) and
    ``paths_for(paths, vid)`` (the list), without re-scanning every path per vendor.
    """
    out: Dict[int, List[str]] = {}
    for path in paths:
        for vid in _path_vids(path):
            out.setdefault(vid, []).append(path)
    return out


_snapshot_local = threading.local()


class _PathSnapshot:
    """One interface_paths() listing shared by the vendor ids of an enumerate_many() call."""

    __slots__ = ("paths", "by_vid")

    def __init__(self) -> None:
        self.paths: Optional[FrozenSet[str]] = None
        self.by_vid: Optional[Dict[int, List[str]]] = None

    def load(self) -> Tuple[Optional[FrozenSet[str]], Dict[int, List[str]]]:
        if self.by_vid is None:
            self.paths = interface_paths()
            self.by_vid = _paths_by_vid(self.paths) if self.paths is not None else {}
        return self.paths, self.by_vid


def enumerate(vid: int = 0) -> List[dict]:  # noqa: A001  (mirrors hid.enumerate)
    """hid.enumerate(vid), re-run only when the set of HID devices changes."""
    if hid is None:
        return []
    snapshot = getattr(_snapshot_local, "snapshot", None)
    if snapshot is None:
        paths = interface_paths()
        by_vid = _paths_by_vid(paths) if paths is not None else {}
    else:
        paths, by_vid = snapshot.load()
    if paths is None:                        # no cfgmgr32: nothing to compare against
        with _lock:
            _stats["hidapi"] += 1
        raw = hid.enumerate(vid)
        return list(raw) if raw else []
    with _lock:
        vid_paths = by_vid.get(vid) or ()
        if vid and not vid_paths:
            _cache[vid] = (paths, [])
            _short_at.pop(vid, None)
            _stats["skipped"] += 1
            return []
        expected_count = len(vid_paths)
        hit = _cache.get(vid)
        if hit is not None and hit[0] == paths:
            # A short result means hidapi could not open one of the vendor's collections and
            # left it out. Serving that from the cache would hide the collection for the life
            # of the process, so ask again - rate limited, because a permanently unopenable
            # collection would otherwise cost a full enumeration on every single call.
            short = len(hit[1]) < expected_count
            now = _monotonic_now()
            last_short = _short_at.get(vid)
            if not short or (last_short is not None and 0.0 <= now - last_short < SHORT_RETRY):
                _stats["cached"] += 1
                return list(hit[1])
            _short_at[vid] = now
            _stats["short"] += 1
        else:
            _short_at.pop(vid, None)
        raw = hid.enumerate(vid)
        result = list(raw) if raw else []
        _stats["hidapi"] += 1
        _cache[vid] = (paths, result)
        if len(result) >= expected_count:
            _short_at.pop(vid, None)
        return list(result)


def enumerate_many(vids, on_error: Optional[Callable[[int, OSError], None]] = None) -> List[dict]:
    """enumerate(vid) for several vendor ids over ONE interface_paths() listing.

    The configuration-manager listing and the path -> vendor id parse are read once for
    the whole batch; everything else (each vendor's cache, short-list retry, skipped
    accounting and _stats keys) is exactly enumerate(vid). An OSError for one vendor is
    passed to on_error(vid, error) and the remaining vendors still run; without a
    handler it propagates.
    """
    rows: List[dict] = []
    previous = getattr(_snapshot_local, "snapshot", None)
    _snapshot_local.snapshot = _PathSnapshot()
    try:
        for vid in vids:
            try:
                rows.extend(enumerate(vid))
            except OSError as error:
                if on_error is None:
                    raise
                on_error(vid, error)
    finally:
        _snapshot_local.snapshot = previous
    return rows


def stats() -> Dict[str, int]:
    with _lock:
        return dict(_stats)

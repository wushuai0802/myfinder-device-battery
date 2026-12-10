"""Running-process check for families that step aside for their vendor software.

Windows only (Toolhelp32 snapshot, no extra privileges, names only). Elsewhere,
and on any failure, reports "not running" so the caller's own gates still apply.
The result is cached briefly; a poll must not walk the process list per device.
"""
from __future__ import annotations

import ctypes as c
import sys
import threading
import time
from typing import FrozenSet, Optional

_CACHE_SECONDS = 10.0
_lock = threading.Lock()
_cache_at: Optional[float] = None
_cache_names: FrozenSet[str] = frozenset()


class _Entry(c.Structure):
    _fields_ = [("size", c.c_uint32), ("usage", c.c_uint32), ("pid", c.c_uint32),
                ("heap", c.c_void_p), ("module", c.c_uint32), ("threads", c.c_uint32),
                ("parent", c.c_uint32), ("priority", c.c_long), ("flags", c.c_uint32),
                ("exe", c.c_wchar * 260)]


def _names() -> FrozenSet[str]:
    if sys.platform != "win32":
        return frozenset()
    kernel = c.WinDLL("kernel32", use_last_error=True)
    kernel.CreateToolhelp32Snapshot.restype = c.c_void_p
    kernel.CreateToolhelp32Snapshot.argtypes = (c.c_uint32, c.c_uint32)
    kernel.Process32FirstW.argtypes = kernel.Process32NextW.argtypes = (c.c_void_p, c.POINTER(_Entry))
    kernel.CloseHandle.argtypes = (c.c_void_p,)
    snapshot_handle = kernel.CreateToolhelp32Snapshot(0x2, 0)  # TH32CS_SNAPPROCESS
    if not snapshot_handle or snapshot_handle == c.c_void_p(-1).value:
        return frozenset()
    names = set()
    try:
        entry = _Entry()
        entry.size = c.sizeof(_Entry)
        ok = kernel.Process32FirstW(snapshot_handle, c.byref(entry))
        while ok and len(names) < 4096:
            names.add(entry.exe.casefold())
            ok = kernel.Process32NextW(snapshot_handle, c.byref(entry))
    finally:
        kernel.CloseHandle(snapshot_handle)
    return frozenset(names)


def _reset_cache() -> None:
    global _cache_at, _cache_names
    with _lock:
        _cache_at = None
        _cache_names = frozenset()


def snapshot(clock=time.monotonic) -> FrozenSet[str]:
    global _cache_at, _cache_names
    with _lock:
        now = clock()
        if _cache_at is None or now < _cache_at or (now - _cache_at) >= _CACHE_SECONDS:
            try:
                raw = _names()
                _cache_names = frozenset(
                    str(item).strip().casefold() for item in (raw or ()) if isinstance(item, str)
                )
            except (OSError, AttributeError):
                _cache_names = frozenset()
            _cache_at = now
        return _cache_names


def running(names, clock=time.monotonic) -> bool:
    if not names:
        return False
    active = snapshot(clock=clock)
    return any(isinstance(name, str) and name.strip().casefold() in active for name in names)

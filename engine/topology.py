"""Local physical-instance evidence, without reading device input reports.

A USB parent's PnP instance is reliable grouping evidence for its HID
collections, not a statement that all receiver slots are the same device.
When Windows cannot prove that relationship we retain the exact collection
path. Names, model IDs and empty/reused serials are never grouping evidence.
"""
from __future__ import annotations

import copy
import ctypes as c
import os
import re
import threading
import time


class _Guid(c.Structure):
    _fields_ = [("a", c.c_uint32), ("b", c.c_uint16), ("c", c.c_uint16),
                ("d", c.c_ubyte * 8)]


class _Interface(c.Structure):
    _fields_ = [("size", c.c_uint32), ("guid", _Guid), ("flags", c.c_uint32),
                ("reserved", c.c_void_p)]


class _DevInfo(c.Structure):
    _fields_ = [("size", c.c_uint32), ("guid", _Guid), ("devinst", c.c_uint32),
                ("reserved", c.c_void_p)]


def _is_usb_parent_id(device_id: str) -> bool:
    value = str(device_id or "").lower()
    parts = value.split("\\")
    if len(parts) < 2 or not value.startswith("usb\\vid_"):
        return False
    hw = parts[1]
    return "&mi_" not in hw and "&ig_" not in hw


def usb_parent(path):
    """Exact Windows USB-parent PnP instance, or None; no handles to the HID."""
    if os.name != "nt":
        return None
    setup = c.WinDLL("setupapi", winmode=0x00000800, use_last_error=True)
    cfg = c.WinDLL("cfgmgr32", winmode=0x00000800, use_last_error=True)
    setup.SetupDiCreateDeviceInfoList.argtypes = [c.c_void_p, c.c_void_p]
    setup.SetupDiCreateDeviceInfoList.restype = c.c_void_p
    setup.SetupDiOpenDeviceInterfaceW.argtypes = [c.c_void_p, c.c_wchar_p, c.c_uint32, c.POINTER(_Interface)]
    setup.SetupDiGetDeviceInterfaceDetailW.argtypes = [c.c_void_p, c.POINTER(_Interface), c.c_void_p,
                                                     c.c_uint32, c.POINTER(c.c_uint32), c.POINTER(_DevInfo)]
    setup.SetupDiDestroyDeviceInfoList.argtypes = [c.c_void_p]
    cfg.CM_Get_Parent.argtypes = [c.POINTER(c.c_uint32), c.c_uint32, c.c_uint32]
    cfg.CM_Get_Device_IDW.argtypes = [c.c_uint32, c.c_wchar_p, c.c_uint32, c.c_uint32]
    handle = setup.SetupDiCreateDeviceInfoList(None, None)
    if handle in (None, c.c_void_p(-1).value):
        return None
    try:
        interface = _Interface()
        interface.size = c.sizeof(interface)
        if not setup.SetupDiOpenDeviceInterfaceW(handle, path, 0, c.byref(interface)):
            return None
        size = c.c_uint32()
        setup.SetupDiGetDeviceInterfaceDetailW(handle, c.byref(interface), None, 0, c.byref(size), None)
        if not 8 <= size.value <= 65536:
            return None
        detail = c.create_string_buffer(size.value)
        c.cast(detail, c.POINTER(c.c_uint32))[0] = 8 if c.sizeof(c.c_void_p) == 8 else 6
        dev = _DevInfo()
        dev.size = c.sizeof(dev)
        if not setup.SetupDiGetDeviceInterfaceDetailW(handle, c.byref(interface), detail,
                                                       size, None, c.byref(dev)):
            return None
        node = dev.devinst
        for _ in range(12):
            text = c.create_unicode_buffer(4096)
            if cfg.CM_Get_Device_IDW(node, text, len(text), 0) != 0:
                return None
            value = text.value.lower()
            if _is_usb_parent_id(value):
                return "pnp:" + value
            parent = c.c_uint32()
            if cfg.CM_Get_Parent(c.byref(parent), node, 0) != 0:
                break
            node = parent.value
    finally:
        setup.SetupDiDestroyDeviceInfoList(handle)
    return None


def physical_instance(info):
    # Explicit metadata is supplied only by our topology builder/tests, never
    # inferred from a product string or VID/PID pair.
    if info.get("physical_id"):
        return str(info["physical_id"])
    path = info.get("path")
    if isinstance(path, bytes):
        path = path.decode("utf-8", "replace")
    elif not isinstance(path, str):
        path = ""
    return usb_parent(path) or "collection:" + path.lower()


def enrich(inventory, excluded=()):
    out = []
    for info in inventory:
        if (info.get("vendor_id"), info.get("product_id")) in excluded:
            continue
        value = dict(info)
        value["physical_id"] = physical_instance(info)
        out.append(value)
    return out


def collection_fingerprint(infos):
    """Order-independent, including report IDs as well as maximum lengths."""
    fields = ("path", "vendor_id", "product_id", "interface_number", "usage_page", "usage")
    return frozenset(tuple(info.get(k) for k in fields) + tuple(
        (info.get(kind + "_report_length"), tuple(sorted((info.get(kind + "_report_sizes") or {}).items())))
        for kind in ("feature", "output", "input")) for info in infos)


def physical_groups(inventory):
    groups = {}
    for info in inventory:
        groups.setdefault(physical_instance(info), []).append(info)
    return groups


class _Attributes(c.Structure):
    _fields_ = [("size", c.c_uint32), ("vendor", c.c_uint16),
                ("product", c.c_uint16), ("release", c.c_uint16)]


_state_lock = threading.RLock()
_descriptor_cache = {}

# Per-path Win32 HID probe circuit breaker: a single stalled USB device (e.g.
# 36B0:3002 taking 3 x 5 s = 15 s per interface on HidD_Get*String) must never
# exhaust the 6 s topology budget and starve all other HID devices on the PC.
PATH_PROBE_TIMEOUT_S = 0.8
STRING_SHORTCIRCUIT_S = 0.4
STALL_COOLDOWN_S = 300.0
_MAX_INFLIGHT_STALL_THREADS = 4
_stalled_devices: dict[tuple[int, int], float] = {}
_stalled_paths: dict[str, float] = {}
_stalled_threads: list[threading.Thread] = []
_VID_PID_RE = re.compile(r"vid[_&]([0-9a-f]{4,8}).*?pid[_&]([0-9a-f]{4})", re.I)


def _path_vid_pid(path: str):
    match = _VID_PID_RE.search(path)
    if not match:
        return None
    return int(match[1][-4:], 16), int(match[2], 16)


def _active_stalled_pairs(now=None) -> set[tuple[int, int]]:
    current = time.monotonic() if now is None else now
    with _state_lock:
        expired = [pair for pair, until in _stalled_devices.items() if current >= until]
        for pair in expired:
            _stalled_devices.pop(pair, None)
        return set(_stalled_devices)


def _active_stalled_paths(now=None) -> set[str]:
    current = time.monotonic() if now is None else now
    with _state_lock:
        expired = [p for p, until in _stalled_paths.items() if current >= until]
        for p in expired:
            _stalled_paths.pop(p, None)
        return set(_stalled_paths)


def stalled_device_ids(now=None) -> list[str]:
    """Return active quarantined string-stall VID:PID tags and open_caps path tags, sorted."""
    vid_tags = [f"{vid:04X}:{pid:04X}" for vid, pid in sorted(_active_stalled_pairs(now))]
    path_tags = [f"path:{p}" for p in sorted(_active_stalled_paths(now))]
    return vid_tags + path_tags


def mark_stalled_paths(paths, *, now=None, cooldown: float = STALL_COOLDOWN_S) -> None:
    """Quarantine exact collection paths whose open/caps call stalled (>0.8s)."""
    current = time.monotonic() if now is None else now
    until = current + cooldown
    with _state_lock:
        for p in paths or ():
            if isinstance(p, str):
                norm = p.strip().lower()
                if norm:
                    _stalled_paths[norm] = max(_stalled_paths.get(norm, 0.0), until)


def mark_stalled_devices(ids, *, now=None, cooldown: float = STALL_COOLDOWN_S) -> None:
    """Seed string-stall VID:PID cooldowns and/or 'path:<norm>' open_caps cooldowns."""
    current = time.monotonic() if now is None else now
    until = current + cooldown
    with _state_lock:
        for item in ids or ():
            if isinstance(item, tuple) and len(item) == 2 and all(type(x) is int for x in item):
                pair = (item[0] & 0xFFFF, item[1] & 0xFFFF)
                _stalled_devices[pair] = max(_stalled_devices.get(pair, 0.0), until)
            elif isinstance(item, str):
                text = item.strip()
                if text.lower().startswith("path:"):
                    norm = text[5:].strip().lower()
                    if norm:
                        _stalled_paths[norm] = max(_stalled_paths.get(norm, 0.0), until)
                    continue
                m = re.fullmatch(r"([0-9a-f]{4}):([0-9a-f]{4})", text, re.I)
                if m:
                    pair = (int(m[1], 16), int(m[2], 16))
                    _stalled_devices[pair] = max(_stalled_devices.get(pair, 0.0), until)


def clear_stalled_devices() -> None:
    with _state_lock:
        _stalled_devices.clear()
        _stalled_paths.clear()


def prune_absent_stalled(paths) -> None:
    """Drop stalled VID:PID and path entries whose interfaces are no longer present."""
    if paths is None:
        return
    with _state_lock:
        if _stalled_devices:
            present_pairs = {
                vp for p in paths if isinstance(p, str) and (vp := _path_vid_pid(p)) is not None
            }
            for pair in list(_stalled_devices):
                if pair not in present_pairs:
                    _stalled_devices.pop(pair, None)
        if _stalled_paths:
            present_norm = {p.strip().lower() for p in paths if isinstance(p, str)}
            for norm in list(_stalled_paths):
                if norm not in present_norm:
                    _stalled_paths.pop(norm, None)


def _run_bounded_probe(probe_fn, timeout_s: float = PATH_PROBE_TIMEOUT_S, on_abandon=None):
    """Run one Win32 path probe in a bounded daemon thread; return (completed, value, error).

    If the probe outlives timeout_s, `abandoned` is set under a lock so that when
    the blocked OS call eventually returns, `on_abandon(value)` frees any handles.
    """
    with _state_lock:
        _stalled_threads[:] = [t for t in _stalled_threads if t.is_alive()]
        if len(_stalled_threads) >= _MAX_INFLIGHT_STALL_THREADS:
            raise OSError("topology_probe_pool_saturated")
    lock = threading.Lock()
    state = {"done": False, "abandoned": False, "value": None, "error": None}

    def worker():
        val = None
        err = None
        try:
            val = probe_fn()
        except BaseException as exc:  # pragma: no cover - surfaced to caller
            err = exc
        release_later = False
        with lock:
            state["done"] = True
            if state["abandoned"]:
                release_later = True
            else:
                state["value"] = val
                state["error"] = err
        if release_later and on_abandon is not None and val is not None:
            on_abandon(val)

    thread = threading.Thread(target=worker, daemon=True, name="hid-topology-probe")
    thread.start()
    thread.join(timeout=timeout_s)
    with lock:
        if not state["done"]:
            state["abandoned"] = True
            with _state_lock:
                _stalled_threads.append(thread)
            return False, None, None
        return True, state["value"], state["error"]
_descriptor_paths = None


_A5V2_3837_PRODUCT_NAMES = frozenset({
    "mchose a5 v2 ultra",
    "a5 ultra",
})


def _a5v2_path_identity(path):
    match = re.search(r"vid[_&]([0-9a-f]{4,8}).*?pid[_&]([0-9a-f]{4})", path, re.I)
    return (int(match[1][-4:], 16), int(match[2], 16)) if match else None


def _a5v2_snapshot(inventory, present_paths):
    """Attest only this call's supplied target paths, never a global USB census.

    physical_topology may supply a full inventory or a selected physical
    device's paths. Neither mode can prove an omitted path exists. Within
    that input boundary, every target path must have fresh attrs/caps and a
    consistent USB parent; a returned list alone cannot prove completeness.
    The attestation is attached after caching and is never itself cached.
    """
    expected = [p.lower() for p in present_paths if _a5v2_path_identity(p) == (0x3837, 0x100C)]
    targets = [d for d in inventory if (d["vendor_id"], d["product_id"]) == (0x3837, 0x100C)]
    actual = [d["path"].decode("utf-8").lower() for d in targets]
    valid = (bool(expected) and len(present_paths) <= 512
             and len(expected) == len(set(expected)) and sorted(actual) == sorted(expected)
             and all(d.get("a5v2_descriptor_complete") is True
                     and d["product_string"].strip().casefold() in _A5V2_3837_PRODUCT_NAMES
                     and re.fullmatch(
                         r"\\\\\?\\hid#vid_3837&pid_100c(?:&[a-z0-9_]+)*#[^\\\s\x00]+(?:\\[a-z0-9_]+)?",
                         d["path"].decode("utf-8"), re.I | re.ASCII)
                     for d in targets)
             and len({d["product_string"].strip().casefold() for d in targets}) == 1)
    parents = {d["physical_id"] for d in targets}
    primary = [d for d in targets if (d["usage_page"], d["usage"]) == (0xFF01, 1)]
    valid = (valid and len(parents) == 1 and len(primary) == 1
             and re.fullmatch(r"pnp:usb\\vid_3837&pid_100c(?:&rev_[0-9a-f]{4})?\\[^\\\s]+",
                              next(iter(parents)), re.I) is not None
             and all((d["vendor_id"], d["product_id"]) == (0x3837, 0x100C)
                     for d in inventory if d["physical_id"] in parents))
    if valid:
        proof = {"paths": sorted(expected), "parent": next(iter(parents)),
                 "collection": primary[0]["path"].decode("utf-8").lower()}
        for info in targets:
            info["a5v2_topology"] = dict(proof, paths=list(proof["paths"]))
    else:
        # Failure must be retried. Do not evict another brand's descriptor.
        with _state_lock:
            for path in present_paths:
                if path.lower() in expected:
                    _descriptor_cache.pop(path, None)
            for info in targets:
                _descriptor_cache.pop(info["path"].decode("utf-8"), None)
    return inventory


def _read_report_descriptor(path):
    """Optional hidapi metadata access; no input, output or feature reports."""
    from battery_hid import hid
    dev = None
    raw, reason = None, "get_report_descriptor unavailable"
    try:
        if hid is not None and callable(getattr(hid, "device", None)):
            dev = hid.device()
            getter = getattr(dev, "get_report_descriptor", None)
            if callable(getter):
                dev.open_path(path)
                raw = getter()
                reason = None
    except Exception:
        raw, reason = None, "descriptor read failed"
    finally:
        if dev is not None:
            try:
                dev.close()
            except Exception:
                raw, reason = None, "descriptor close failed"
    # cython-hidapi versions may return a list instead of bytes. Reject other
    # objects rather than letting bytes(int) manufacture a zero descriptor.
    if reason is None:
        if isinstance(raw, (bytes, bytearray)):
            if len(raw) > 4096:
                return None, "invalid descriptor bytes"
            raw = bytes(raw)
        elif isinstance(raw, (list, tuple)):
            if len(raw) > 4096 or any(type(n) is not int or not 0 <= n <= 255 for n in raw):
                return None, "invalid descriptor bytes"
            raw = bytes(raw)
        else:
            return None, "invalid descriptor bytes"
    return raw, reason


def _descriptor_fallback(info, caps, directions, *, ignore_zero_caps_feature=False, retry_empty=False):
    """Called only inside explicit provider identity/usage gates."""
    # Diagnostic metadata only: do not turn declarations into I/O permission.
    info["declared_report_sizes"] = {
        direction: info.get(direction + "_report_sizes", {} if not any(fields) else None)
        for direction, fields in (("input", (caps.input, caps.ib, caps.iv)),
                                  ("output", (caps.output, caps.ob, caps.ov)),
                                  ("feature", (caps.feature, caps.fb, caps.fv)))
    }
    missing = [d for d in directions if info.get(d + "_report_sizes") is None
               or (retry_empty and getattr(caps, d) and info.get(d + "_report_sizes") == {})]
    for direction in directions:
        info[direction + "_report_proof"] = "failed" if direction in missing else "caps"
    if not missing:
        return
    from battery_hid import report_descriptor_proof
    raw, reason = _read_report_descriptor(info["path"])
    if reason is None:
        parsed, reason = report_descriptor_proof(raw, target=(caps.page, caps.usage))
        if parsed is not None:
            collection = parsed.get((caps.page, caps.usage))
            if collection is not None:
                # Retain exactly this collection even if caps disagree below.
                info["declared_report_sizes"] = collection
            max_checks = [("input", caps.input), ("output", caps.output)]
            if not (ignore_zero_caps_feature and caps.feature == 0 and "feature" not in directions):
                max_checks.append(("feature", caps.feature))
            if collection is None:
                reason = "collection not found"
            elif any(max(collection[d].values(), default=0) != maximum for d, maximum in max_checks):
                reason = "collection maximum mismatch"
            elif any(info[d + "_report_sizes"] != collection[d]
                     for d in directions if d not in missing):
                reason = "caps/descriptor disagreement"
            else:
                for direction in missing:
                    info[direction + "_report_sizes"] = collection[direction]
                    info[direction + "_report_proof"] = "descriptor"
                return
    info["report_descriptor_error"] = reason


def _windows_report_id_supported(hid, data, report_id, length):
    """Check both directions in memory using the collection's preparsed data."""
    try:
        initialize = hid.HidP_InitializeReportForID
    except AttributeError:
        return False
    initialize.argtypes = [c.c_int, c.c_ubyte, c.c_void_p, c.c_void_p, c.c_uint32]
    initialize.restype = c.c_int32
    return all(initialize(direction, report_id, data, c.create_string_buffer(length),
                          length) == 0x00110000 for direction in (0, 1))


def _exact_caps_maximum(hid, data, caps, direction, *, initialized_id=None):
    """按照设备摘要的 caps_maximum 规则核实唯一报告的完整长度。"""
    from hid_inventory import ButtonCaps, ValueCaps, WindowsInventory, report_lengths
    kind, buttons, values, maximum = (
        ("input", caps.ib, caps.iv, caps.input), ("output", caps.ob, caps.ov, caps.output),
        ("feature", caps.fb, caps.fv, caps.feature))[direction]
    if not 1 <= buttons + values <= 512:
        return None
    fields = []
    for fn, struct, count in ((hid.HidP_GetValueCaps, ValueCaps, values),
                              (hid.HidP_GetButtonCaps, ButtonCaps, buttons)):
        fn.argtypes = [c.c_int, c.POINTER(struct), c.POINTER(c.c_ushort), c.c_void_p]
        fn.restype = c.c_int32
        items = WindowsInventory._read_caps(fn, struct, direction, count, data)
        if items is None:
            return None
        fields.append(items)
    rows = report_lengths(kind, maximum, *fields)
    if len(rows) == 1 and rows[0]["lengthBasis"] == "caps_maximum":
        return {str(int(rows[0]["reportId"], 16)): maximum}
    if (initialized_id is not None and len(rows) == 1 and rows[0]["lengthBasis"] == "single_id_caps_maximum"
            and rows[0]["reportId"] == f"{initialized_id:02X}" and rows[0]["reportByteLength"] == maximum):
        return {str(initialized_id): maximum}
    return None


def _single_id_windows_feature_proof(hid, data, caps, report_id, length):
    """在内存 HidP caps 中核实唯一 Feature 报告 ID 与长度（零设备指令写入）。"""
    if caps.feature != length or not 2 <= length <= 4096 or not 1 <= caps.fb + caps.fv <= 512:
        return None
    from hid_inventory import ButtonCaps, ValueCaps, WindowsInventory, report_lengths
    fields = []
    for fn, struct, count in ((hid.HidP_GetValueCaps, ValueCaps, caps.fv),
                              (hid.HidP_GetButtonCaps, ButtonCaps, caps.fb)):
        fn.argtypes = [c.c_int, c.POINTER(struct), c.POINTER(c.c_ushort), c.c_void_p]
        fn.restype = c.c_int32
        items = WindowsInventory._read_caps(fn, struct, 2, count, data)
        if items is None:
            return None
        fields.append(items)
    rows = report_lengths("feature", caps.feature, *fields, complete=True)
    if (len(rows) != 1
            or rows[0]["lengthBasis"] not in ("caps_maximum", "single_id_caps_maximum")
            or rows[0]["reportByteLength"] != length
            or int(rows[0]["reportId"], 16) != report_id):
        return None
    try:
        initialize = hid.HidP_InitializeReportForID
    except AttributeError:
        return None
    initialize.argtypes = [c.c_int, c.c_ubyte, c.c_void_p, c.c_void_p, c.c_uint32]
    initialize.restype = c.c_int32
    if initialize(2, report_id, data, c.create_string_buffer(length), length) != 0x00110000:
        return None
    return {str(report_id): length}


def discover(paths, excluded=(), *, full=False, paused_physical_ids=()):
    """Serialized descriptor discovery with native paths excluded BEFORE open.

    hidapi's global enumeration opens every HID collection, even when its
    results are subsequently filtered. Here cfgmgr32 already supplied present
    paths; read only attributes/caps/strings for remaining paths, with access 0.
    No keyboard input reports, feature queries or feature writes are read here.
    Rapoo/MOONDROP/MCHOSE V3/BY/S9 PRO/exact FA6x caps failures may open their allow-listed
    collection via hidapi solely to fetch the raw report descriptor, then close.
    Cache complete descriptors while the full path set is unchanged: product
    strings can encode connection state. Partial discoveries always refresh
    their selected paths. enrich recomputes physical identity on every call.
    The exact 100C candidate always refreshes attrs/caps and independently
    attests coverage of the supplied snapshot, even on a full cache hit.
    """
    global _descriptor_paths
    if os.name != "nt":
        from providers import hidlist
        return enrich(hidlist.enumerate(), excluded)
    if paths is None:
        # Do not fall back to global hidapi enumeration on Windows: native
        # collections must remain excluded before any descriptor handle opens.
        raise RuntimeError("topology_unavailable")
    present_paths = tuple(paths)  # Preserve duplicates/truncation for the exact 100C proof.
    paths = frozenset(present_paths)
    selected_paths = sorted(paths)[:512]
    if full:
        with _state_lock:
            if paths != _descriptor_paths:
                _descriptor_cache.clear()
                _descriptor_paths = paths
            present = set(selected_paths)
            for path in list(_descriptor_cache):
                if path not in present:
                    _descriptor_cache.pop(path)
    from standardhid import Caps
    kernel = c.WinDLL("kernel32", winmode=0x00000800, use_last_error=True)
    hid = c.WinDLL("hid", winmode=0x00000800, use_last_error=True)
    kernel.CreateFileW.argtypes = [c.c_wchar_p, c.c_uint32, c.c_uint32, c.c_void_p, c.c_uint32, c.c_uint32, c.c_void_p]
    kernel.CreateFileW.restype = c.c_void_p
    kernel.CloseHandle.argtypes = [c.c_void_p]
    hid.HidD_GetAttributes.argtypes = [c.c_void_p, c.POINTER(_Attributes)]
    hid.HidD_GetAttributes.restype = c.c_ubyte
    hid.HidD_GetPreparsedData.argtypes = [c.c_void_p, c.POINTER(c.c_void_p)]
    hid.HidD_GetPreparsedData.restype = c.c_ubyte
    hid.HidD_FreePreparsedData.argtypes = [c.c_void_p]
    hid.HidP_GetCaps.argtypes = [c.c_void_p, c.POINTER(Caps)]
    for getter in ("HidD_GetProductString", "HidD_GetManufacturerString", "HidD_GetSerialNumberString"):
        getattr(hid, getter).argtypes = [c.c_void_p, c.c_void_p, c.c_uint32]
        getattr(hid, getter).restype = c.c_ubyte
    inventory = []
    for path in selected_paths:
        if paused_physical_ids:
            # PnP parent resolution uses SetupAPI only, before cache eviction or CreateFile.
            import hashlib
            physical = physical_instance({"path": path})
            if "device-" + hashlib.sha256(physical.encode("utf-8")).hexdigest()[:24] in paused_physical_ids:
                continue
        vp = _path_vid_pid(path)
        if vp is not None and vp in excluded:
            with _state_lock:
                _descriptor_cache.pop(path, None)
            continue
        norm_path = path.strip().lower()
        if norm_path in _active_stalled_paths():
            with _state_lock:
                _descriptor_cache.pop(path, None)
            continue
        with _state_lock:
            if (not full or _a5v2_path_identity(path) == (0x3837, 0x100C)
                    or (_descriptor_cache.get(path, {}).get("vendor_id"),
                        _descriptor_cache.get(path, {}).get("product_id")) == (0x3837, 0x100C)):
                # This candidate needs fresh attrs/caps even on an unchanged full
                # snapshot. Other providers retain their existing cache policy.
                _descriptor_cache.pop(path, None)
            cached = _descriptor_cache.get(path)
            if cached is not None:
                if (cached["vendor_id"], cached["product_id"]) in excluded:
                    _descriptor_cache.pop(path, None)
                    cached = None
                    excluded_cached = True
                else:
                    cached = copy.deepcopy(cached)
                    excluded_cached = False
            else:
                excluded_cached = False
        if excluded_cached:
            continue
        if cached is not None:
            inventory.append(cached)
            continue

        skip_strings_initial = vp is not None and vp in _active_stalled_pairs()
        probe_meta = {"stage": "open_caps", "vp": vp}

        def _probe_current_path(target_path=path, skip_strings=skip_strings_initial, meta=probe_meta):
            handle = kernel.CreateFileW(target_path, 0, 3, None, 3, 0, None)
            if handle in (None, c.c_void_p(-1).value):
                return None, False
            data = c.c_void_p()
            string_stalled = bool(skip_strings)
            try:
                attrs = _Attributes()
                attrs.size = c.sizeof(attrs)
                if not hid.HidD_GetAttributes(handle, c.byref(attrs)) or (attrs.vendor, attrs.product) in excluded:
                    kernel.CloseHandle(handle)
                    return None, False
                meta["vp"] = (attrs.vendor, attrs.product)
                if not string_stalled and (attrs.vendor, attrs.product) in _active_stalled_pairs():
                    string_stalled = True
                iface = re.search(r"&mi_([0-9a-f]{2})", target_path, re.I)
                info = {"path": target_path.encode("utf-8"), "vendor_id": attrs.vendor,
                        "product_id": attrs.product, "release_number": attrs.release,
                        "interface_number": int(iface[1], 16) if iface else -1,
                        "usage_page": 0, "usage": 0}
                caps_complete = False
                if hid.HidD_GetPreparsedData(handle, c.byref(data)):
                    caps = Caps()
                    if hid.HidP_GetCaps(data, c.byref(caps)) == 0x00110000:
                        info.update(usage_page=caps.page, usage=caps.usage,
                                    input_report_length=caps.input, output_report_length=caps.output)
                        caps_complete = True
                meta["stage"] = "strings"
                for field, getter in (("product_string", "HidD_GetProductString"),
                                      ("manufacturer_string", "HidD_GetManufacturerString"),
                                      ("serial_number", "HidD_GetSerialNumberString")):
                    if string_stalled:
                        info[field] = ""
                        continue
                    t0 = time.monotonic()
                    value = c.create_unicode_buffer(256)
                    ok = bool(getattr(hid, getter)(handle, value, c.sizeof(value)))
                    info[field] = value.value if ok else ""
                    if not ok and time.monotonic() - t0 >= STRING_SHORTCIRCUIT_S:
                        string_stalled = True
                return (info, caps_complete, attrs, caps if caps_complete else None, handle, data), string_stalled
            except (OSError, ValueError):
                if data.value:
                    hid.HidD_FreePreparsedData(data)
                kernel.CloseHandle(handle)
                if _a5v2_path_identity(target_path) != (0x3837, 0x100C):
                    raise
                return None, False
            except BaseException:
                if data.value:
                    hid.HidD_FreePreparsedData(data)
                kernel.CloseHandle(handle)
                raise

        def _release_abandoned(result_pair):
            abandoned_payload = result_pair[0] if isinstance(result_pair, tuple) and result_pair else None
            if abandoned_payload is not None:
                _info, _cc, _attrs, _caps, ab_handle, ab_data = abandoned_payload
                if ab_data.value:
                    hid.HidD_FreePreparsedData(ab_data)
                kernel.CloseHandle(ab_handle)

        try:
            completed, probe_result, probe_error = _run_bounded_probe(
                _probe_current_path, on_abandon=_release_abandoned
            )
        except OSError as exc:
            if str(exc) == "topology_probe_pool_saturated":
                # Keep already-cached and already-probed healthy devices online;
                # skip uncached probes until inflight stalled threads drain.
                continue
            raise
        if not completed:
            eff_vp = probe_meta.get("vp") or vp
            if probe_meta.get("stage") == "strings" and eff_vp is not None:
                mark_stalled_devices((eff_vp,))
            else:
                mark_stalled_paths((norm_path,))
            _descriptor_cache.pop(path, None)
            continue
        if probe_error is not None:
            raise probe_error
        payload, string_stalled = probe_result
        if string_stalled and not skip_strings_initial:
            eff_vp = (payload[0]["vendor_id"], payload[0]["product_id"]) if payload is not None else vp
            if eff_vp is not None:
                mark_stalled_devices((eff_vp,))
        if payload is None:
            continue
        info, caps_complete, attrs, caps, handle, data = payload
        try:
            if caps_complete and attrs.vendor == 0x1532 and attrs.product in (0x00AB, 0x00E2, 0x00E3):
                info["feature_report_length"] = caps.feature
            if (caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage)
                    == (0x3837, 0x100C, 0xFF01, 0x0001)
                    and info["product_string"].strip().casefold() in _A5V2_3837_PRODUCT_NAMES):
                # RealTek MCHOSE V2 FF01:0001 declares Report 0x11 (21B) alongside optional
                # Report 0x12 (65B) with fixed Usage; match K7 Ultra / A5 Ultra / 41E4:1102 (#1766/#1790).
                from battery_hid import byte_report_sizes
                sizes = byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True)
                info.update(feature_report_length=caps.feature, feature_report_sizes=sizes)
                _descriptor_fallback(info, caps, ("feature",))
                sizes = info.get("feature_report_sizes")
                caps_complete = bool(
                    isinstance(sizes, dict) and sizes
                    and sizes.get("17") in (21, 65)
                    and max(sizes.values()) == caps.feature)
            if (attrs.vendor, attrs.product) == (0x3837, 0x100C):
                info["a5v2_descriptor_complete"] = bool(caps_complete and info["usage_page"] and info["usage"])
            if (caps_complete and attrs.vendor == 0x3434 and attrs.product in (0xD028, 0xD048)
                    and info["interface_number"] == 4 and caps.page >= 0xFF00):
                # Recorded even when it does not fit, so the provider can tell "probed and wrong" from "not probed".
                from battery_hid import byte_report_sizes
                info.update(feature_report_length=caps.feature, feature_report_sizes=(
                    byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True) or {}) if caps.feature == 64 else {})
            if (caps_complete
                    and (attrs.vendor, attrs.product) in ((0x3434, 0xD028), (0x3434, 0xD029), (0x3434, 0xD048), (0x3434, 0xD060))
                    and (caps.page, caps.usage) == (0xFFC1, 0x0001)):
                # Keychron Ultra-Link 8K (3434:D028, #1767) & M5 (3434:D048): prove Report 0xB3/0xB4 (64B) on FFC1:0001.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info.get(k) is not None
                                    for k in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete
                    and (attrs.vendor, attrs.product) in ((0x413D, 0x2131), (0x373B, 0x10FC))
                    and (caps.page, caps.usage) == (0xFF10, 0x0001)):
                # ATK 战斧 / AXE gamepad: prove 64B Output 0x80 / Input 0x81 on FF10:0001.
                from providers.atk_axe_gamepad import matches_collection, reports_proven
                if matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(input_report_length=caps.input,
                                output_report_length=caps.output)
                    info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = reports_proven(info)
            if caps_complete and attrs.vendor == 0x054C and caps.page == 0xFF04:
                from providers.sony_inzone import matches_collection, reports_proven
                if matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = reports_proven(info)
            if (caps_complete and attrs.vendor == 0x054C
                    and attrs.product in (0x0FAE, 0x0FAF)
                    and caps.page in (0xFF00, 0xFF90)):
                from providers.sony_inzone_mouse import matches_collection, reports_proven
                if matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = reports_proven(info)
            if caps_complete and attrs.vendor == 0x054C and (caps.page, caps.usage) == (0x0001, 0x0005):
                from providers.sony_gamepad import (
                    BT_REPORT_BYTES,
                    DS4_BT_REPORT_ID,
                    DS_BT_REPORT_ID,
                    DUALSENSE_PIDS,
                    USB_REPORT_BYTES,
                    USB_REPORT_ID,
                    matches_collection,
                )
                if matches_collection(info):
                    from battery_hid import byte_report_sizes
                    info["input_report_sizes"] = byte_report_sizes(hid, data, caps, 0, allow_fixed_usage=True)
                    _descriptor_fallback(info, caps, ("input",))
                    sizes = info.get("input_report_sizes")
                    bt_rid = str(DS_BT_REPORT_ID if attrs.product in DUALSENSE_PIDS else DS4_BT_REPORT_ID)
                    caps_complete = isinstance(sizes, dict) and (
                        (sizes.get(str(USB_REPORT_ID)) == USB_REPORT_BYTES and caps.input >= USB_REPORT_BYTES)
                        or (sizes.get(bt_rid) == BT_REPORT_BYTES and caps.input >= BT_REPORT_BYTES)
                    )
            if caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage) == (
                    0x7768, 0x642E, 0xFFB2, 0x0001):
                from providers.ajazz_aj179_nlp import matches_collection
                if matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(input_report_length=caps.input,
                                output_report_length=caps.output)
                    info.update(battery_caps(hid, data, caps))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    # Retain collections whose report proof failed: the reader
                    # must count duplicates before deciding whether it may query.
            if caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage) == (
                    0x0E8D, 0x0703, 0xFF13, 0x0001):
                from providers.am_infinity_97 import matches_collection
                if matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(input_report_length=caps.input,
                                output_report_length=caps.output)
                    info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    # Retain collections whose report proof failed: the reader
                    # must count duplicates before deciding whether it may query.
            if (caps_complete and attrs.vendor in (0x20BC, 0x20DD)
                    and (caps.page, caps.usage) in ((0x00FF, 0x0003), (0xFF00, 0x0003))):
                from providers.betop import matches_collection
                if matches_collection({"vendor_id": attrs.vendor, "product_id": attrs.product,
                                       "usage_page": caps.page, "usage": caps.usage}):
                    from battery_hid import battery_caps
                    info.update(input_report_length=caps.input,
                                output_report_length=caps.output)
                    info.update(battery_caps(hid, data, caps))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    # Retained when the proof fails: the reader counts duplicates first.
            if caps_complete and attrs.vendor == 0x391D and (caps.page, caps.usage) == (0xFFFF, 0x0002):
                from providers.vgn_ry_ms import WIRED_PIDS, matches_collection
                if matches_collection(info):
                    from battery_hid import byte_report_sizes
                    sizes = byte_report_sizes(hid, data, caps, 2)
                    info.update(feature_report_length=caps.feature, feature_report_sizes=sizes)
                    if attrs.product in WIRED_PIDS:
                        _descriptor_fallback(info, caps, ("feature",))
                    caps_complete = caps.feature == 65 and info.get("feature_report_sizes") == {"0": 65}
            if (caps_complete
                    and (attrs.vendor, attrs.product) in (
                        (0x03F0, 0x0A8E), (0x03F0, 0x0A93), (0x03F0, 0x0B93),
                        (0x0951, 0x170B), (0x0951, 0x1713),
                        (0x0951, 0x173F), (0x0951, 0x1740))
                    and (caps.page, caps.usage) == (0xFF00, 0x0001)):
                from battery_hid import byte_report_sizes
                sizes = byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True)
                info.update(feature_report_length=caps.feature, feature_report_sizes=sizes)
                _descriptor_fallback(info, caps, ("feature",))
                sizes = info.get("feature_report_sizes")
                caps_complete = bool(
                    isinstance(sizes, dict)
                    and 32 <= caps.feature <= 128
                    and sizes.get("255") == caps.feature)
            if caps_complete and attrs.vendor == 0x391D and (caps.page, caps.usage) == (0xFFC1, 0x0001):
                from providers.vgn_kc2 import matches_collection
                if matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = all(info.get(k) is not None
                                        for k in ("input_report_sizes", "output_report_sizes"))
            if caps_complete and attrs.vendor in (0x391D, 0x373B, 0x372E) and (caps.page, caps.usage) == (0xFF60, 0x0061):
                from providers.vgn_v4_keyboard import matches_collection, reports_proven
                if matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = reports_proven(info)
            # The two keyboard protocols require proof of report IDs as well as
            # capacity. Inspect only their exact identity/collection; no I/O.
            if caps_complete and attrs.vendor == 0x3837 and (
                    (attrs.product, info["product_string"], caps.page, caps.usage) in (
                        (0x1015, "MCHOSE G98 V3 2.4G", 0xFF80, 1),
                        (0x1015, "MCHOSE K87 V3 2.4G", 0xFF80, 1),
                        (0x1015, "MCHOSE G87 V3 2.4G", 0xFF80, 1),
                        (0x3033, "MCHOSE G87 V2 2.4G", 1, 0),
                        (0x3033, "MCHOSE G75 V2 2.4G", 1, 0))):
                from mchose_keyboard_hid import keyboard_caps
                info.update(keyboard_caps(hid, data, caps))
                caps_complete = all(info.get(key) is not None
                                    for key in ("input_report_ids", "output_report_ids"))
            if caps_complete and attrs.vendor == 0x373B and (caps.page, caps.usage) == (0xFFA0, 0x0002):
                from providers.atk_hechi import matches_collection, reports_proven
                if matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = reports_proven(info)
            if caps_complete and attrs.vendor == 0x369B and (caps.page, caps.usage) == (0xFFA0, 0x0002):
                from providers.machenike_iton import matches_collection, reports_proven
                if matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = reports_proven(info)
            if caps_complete and attrs.vendor == 0x373B and (caps.page, caps.usage) == (0xFF60, 0x0061):
                from providers.atk_hfd_keyboard import matches_collection, reports_proven
                if matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = reports_proven(info)
            if caps_complete and attrs.vendor == 0x38B1 and (caps.page, caps.usage) == (0xFF00, 0x0001):
                from providers.ikf_headset import matches_collection, reports_proven
                if matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = reports_proven(info)
            if (caps_complete and attrs.vendor == 0x36B0 and (caps.page, caps.usage) == (0xFF60, 0x0061)
                    and caps.input == caps.output and caps.input in (33, 65)):
                from providers.pmo_keyboard import matches_collection, reports_proven
                if matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = reports_proven(info)
            if (caps_complete and attrs.vendor == 0x046D and attrs.product in (0x0B18, 0x0B45)
                    and (caps.page, caps.usage) == (0xFFA0, 0x0001)
                    and caps.input == caps.output == 64):
                from providers.logitech_centurion import centurion50_matches_collection, centurion50_reports_proven
                if centurion50_matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = centurion50_reports_proven(info)
            if (caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage)
                    == (0x9886, 0x002C, 0xFF32, 0x0074)
                    and caps.input == caps.output == 64):
                from providers.astro import gen4_matches_collection, gen4_reports_proven
                if gen4_matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = gen4_reports_proven(info)
            if (caps_complete and attrs.vendor == 0x3654 and attrs.product == 0x6901
                    and (caps.page, caps.usage) == (0xFF02, 0x0002)
                    and caps.input == caps.output == 65):
                from providers.darkrim_headset import matches_collection, reports_proven
                if matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = reports_proven(info)
            if (caps_complete and attrs.vendor == 0x1532 and attrs.product == 0x0550
                    and (caps.page, caps.usage) == (0xFF00, 0x0001)
                    and caps.input == caps.output == 64):
                from providers.barracuda_x import matches_collection, reports_proven
                if matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = reports_proven(info)
            if caps_complete and attrs.vendor == 0x046A and attrs.product in (0x01E0, 0x01DE) and (
                    caps.page, caps.usage) == (0xFF1C, 0x0092):
                from mchose_keyboard_hid import keyboard_caps
                ids = keyboard_caps(hid, data, caps)
                # Only a unique ID gives the collection maximum an exact owner.
                # Include every button/value cap in each direction; no raw fallback.
                for direction, maximum in (("input", caps.input), ("output", caps.output)):
                    info[direction + "_report_sizes"] = (
                        {"4": 64} if ids[direction + "_report_ids"] == (4,) and maximum == 64 else None)
                caps_complete = all(info[key] is not None
                                    for key in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage) == (
                    0x088D, 0x052F, 0xFF00, 0x0001)
                    and info["interface_number"] == 1 and info["product_string"] == "Wireless-Receiver"):
                # #171: metadata only, access 0. The collection maximum alone
                # cannot authorize a Feature fetch; use the full existing proof.
                from battery_hid import byte_report_sizes
                info.update(feature_report_length=caps.feature,
                            feature_report_sizes=byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True))
                caps_complete = (caps.feature == 33 and info["feature_report_sizes"] == {"15": 33})
            if (caps_complete and attrs.vendor == 0x0B05 and
                    (attrs.product, caps.input, caps.output) in ((0x1A85, 65, 65), (0x1ACE, 64, 64), (0x1AD0, 64, 64))):
                from providers.asus_azoth import collection_role
                if collection_role(info) is not None:
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = all(info[key] is not None for key in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and attrs.vendor == 0x0B05
                    and (attrs.product, info["interface_number"]) in ((0x1ACE, 2), (0x1AD0, 2), (0x1DBF, 3))
                    and (caps.page, caps.usage) == (0xFF01, 0x0001)
                    and len(path.split("#")) >= 3
                    and re.search(rf"&mi_{info['interface_number']:02x}&col03(?:&|$)", path.split("#")[1], re.I)):
                # OMNI mouse candidate: access-0 metadata only, existing strict
                # byte-array proof for each ID. No raw-descriptor handle fallback.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps))
                for direction in ("input", "output"):
                    info[direction + "_report_proof"] = (
                        "caps" if info[direction + "_report_sizes"] is not None else "failed")
                caps_complete = all(info[key] is not None and info[key].get("3") == 64
                                    for key in ("input_report_sizes", "output_report_sizes"))
            if caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage) == (
                    0x3654, 0x5055, 0xFF05, 0x0001):
                # #459/#1498: fixed-Usage Data,Array, CE input / CD output.
                # Fall back to strict raw Report Descriptor proof when HidP caps
                # cannot prove CE/CD on Windows (#1498).
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                for direction in ("input", "output"):
                    info[direction + "_report_proof"] = (
                        "caps" if info[direction + "_report_sizes"] is not None else "failed")
                if caps.input == caps.output == 64:
                    _descriptor_fallback(info, caps, ("input", "output"))
                # Failed APIs/partial counts and incompatible IDs stay uncached.
                caps_complete = (caps.input == caps.output == 64
                                 and info["input_report_sizes"] == {"206": 64}
                                 and info["output_report_sizes"] == {"205": 64})
            if (caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage)
                    == (0x1532, 0x0565, 0xFF14, 0x0001)
                    and info["product_string"] == "Razer BlackShark V2 HS 2.4"
                    and info["interface_number"] == 3 and caps.input == caps.output == 64):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info[d + "_report_sizes"] is not None for d in ("input", "output"))

            if caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage) in (
                    (0x373B, 0x1261, 0xFF90, 0x0001),
                    (0x373B, 0x1262, 0xFF90, 0x0001),
                    (0x373B, 0x12D3, 0xFF90, 0x0001),
                    (0x373B, 0x12D4, 0xFF90, 0x0001),
                    (0x373B, 0x12D5, 0xFF90, 0x0001),
                    (0x373B, 0x12D6, 0xFF90, 0x0001)):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                if (caps.output == 64 and caps.ob == 0 and caps.ov == 0
                        and info.get("output_report_sizes") is None):
                    info["output_constant_only"] = True
                if (22 <= caps.input <= 64 and caps.output == 64
                        and (info.get("input_report_sizes") is None
                             or (info.get("output_report_sizes") is None
                                 and info.get("output_constant_only") is not True))):
                    _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = (
                    all(info.get(key) is not None for key in ("input_report_sizes", "output_report_sizes"))
                    or (info.get("input_report_sizes") is not None
                        and info.get("output_constant_only") is True))
            if caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage) in (
                    (0x3837, 0x1018, 0xFF01, 0x0001),
                    (0x3837, 0x101D, 0xFF01, 0x0001),
                    (0x3837, 0x1018, 0xFF0B, 0x00C4),
                    (0x3837, 0x1014, 0xFF01, 0x0001),
                    (0x3837, 0x1016, 0xFF01, 0x0001),
                    *((0x3837, pid, page, usage)
                      for pid in (0x101C, 0x4026, 0x4027, 0x4028, 0x4029, 0x402A, 0x4030, 0x4031,
                                  0x4032, 0x4033, 0x4034, 0x4035, 0x4037, 0x4038, 0x403A, 0x403B,
                                  0x403D, 0x403E, 0x4041)
                      for page, usage in ((0xFF01, 0x0001), (0xFF0B, 0x00C4))),
                    (0x373B, 0x1155, 0xFF05, 0x0001),
                    (0x373B, 0x11DC, 0xFF05, 0x0001),
                    (0x373B, 0x1216, 0xFF05, 0x0001),
                    (0x373B, 0x124F, 0xFF05, 0x0001),
                    (0x373B, 0x1290, 0xFF05, 0x0001),
                    (0x373B, 0x1291, 0xFF05, 0x0001),
                    (0x373B, 0x12CD, 0xFF05, 0x0001),
                    (0x373B, 0x12D1, 0xFF05, 0x0001),
                    (0x373B, 0x12EA, 0xFF05, 0x0001),
                    (0x373B, 0x12F5, 0xFF05, 0x0001),
                    (0x373B, 0x1300, 0xFF05, 0x0001),
                    (0x373B, 0x1302, 0xFF05, 0x0001),
                    (0x373B, 0x1315, 0xFF05, 0x0001),
                    (0x373B, 0x1332, 0xFF05, 0x0001),
                    (0x373B, 0x133E, 0xFF05, 0x0001),
                    (0x373B, 0x133F, 0xFF05, 0x0001),
                    (0x373B, 0x1346, 0xFF05, 0x0001),
                    (0x373B, 0x1347, 0xFF05, 0x0001),
                    (0x373B, 0x1348, 0xFF05, 0x0001),
                    (0x373B, 0x134B, 0xFF05, 0x0001),
                    (0x373B, 0x1375, 0xFF05, 0x0001),
                    (0x35D8, 0x0133, 0xFF02, 0x0002),
                    (0x35D8, 0x0133, 0x000C, 0x0001),
                    (0x3710, 0x5501, 0xFF02, 0x0002),
                    (0x3554, 0xFB26, 0xFF02, 0x0002),
                    (0x3554, 0xFB3E, 0xFF02, 0x0002),
                    (0x3554, 0xFB49, 0xFF02, 0x0002),
                    (0x3554, 0xFB4A, 0xFF02, 0x0002),
                    (0x3554, 0xFB4B, 0xFF02, 0x0002),
                    (0x3554, 0xFB50, 0xFF02, 0x0002),
                    (0x3554, 0xFB52, 0xFF02, 0x0002),
                    (0x3554, 0xFB54, 0xFF02, 0x0002),
                    (0x3554, 0xFB58, 0xFF02, 0x0002),
                    (0x3554, 0xFB5F, 0xFF02, 0x0002),
                    (0x3554, 0xFB63, 0xFF02, 0x0002),
                    (0x3554, 0xF54F, 0xFF02, 0x0002),
                    (0x3554, 0xF5A2, 0xFF02, 0x0002),
                    (0x3554, 0xF5A9, 0xFF02, 0x0002),
                    (0x3554, 0xF5AC, 0xFF02, 0x0002),
                    (0x3554, 0xF5D5, 0xFF02, 0x0002),
                    (0x3554, 0xF5E1, 0xFF02, 0x0002),
                    (0x3554, 0xFB2A, 0xFF02, 0x0002),
                    (0x3554, 0xF502, 0xFF02, 0x0002),
                    (0x3554, 0xF54B, 0xFF02, 0x0002),
                    (0x3554, 0xFB29, 0xFF02, 0x0002),
                    (0x35BB, 0xD3FB, 0xFF02, 0x0002),
                    (0x35BB, 0xD017, 0xFF02, 0x0002),
                    (0x391D, 0x1005, 0xFF02, 0x0002),
                    (0x391D, 0x102D, 0xFF02, 0x0002),
                    (0x391D, 0x1039, 0xFF02, 0x0002),
                    (0x391D, 0x1A05, 0xFF02, 0x0002),
                    (0x391D, 0x1A1A, 0xFF02, 0x0002),
                    (0x391D, 0x1A2F, 0xFF02, 0x0002),
                    (0x391D, 0x1A30, 0xFF02, 0x0002),
                    (0x391D, 0x1A31, 0xFF02, 0x0002),
                    (0x391D, 0x1A32, 0xFF02, 0x0002),
                    (0x41E4, 0x2001, 0xFF04, 0x0002),
                    (0x41E4, 0x2001, 0xFF02, 0x0002),
                    (0x41E4, 0x2004, 0xFF02, 0x0002),
                    (0x3837, 0x201B, 0xFF02, 0x0002),
                    (0x3554, 0xFA09, 0xFF02, 0x0002),
                    (0x320F, 0x706E, 0xFF1C, 0x0092),
                    (0x320F, 0x5088, 0xFF1C, 0x0092),
                    (0x391D, 0x1A01, 0xFF01, 0x0010),
                    (0x391D, 0x1A03, 0xFF01, 0x0010),
                    (0x391D, 0x1A09, 0xFF01, 0x0010),
                    (0x33E4, 0x3619, 0xFF02, 0x0002),
                    (0x33E4, 0x3854, 0xFF02, 0x0002),
                    (0x089D, 0x062F, 0xFF01, 0x0010),
                    (0x37D7, 0x2501, 0xFFA0, 0x0001)):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps))
                if (attrs.vendor, attrs.product) in (
                        (0x089D, 0x062F),
                        (0x35D8, 0x0133), (0x3837, 0x1018), (0x3837, 0x101D),
                        (0x3837, 0x1014),
                        (0x3837, 0x1016),
                        *((0x3837, pid) for pid in (
                            0x101C, 0x4026, 0x4027, 0x4028, 0x4029, 0x402A, 0x4030, 0x4031,
                            0x4032, 0x4033, 0x4034, 0x4035, 0x4037, 0x4038, 0x403A, 0x403B,
                            0x403D, 0x403E, 0x4041)),
                        (0x373B, 0x1155), (0x373B, 0x11DC), (0x373B, 0x1216),
                        (0x373B, 0x124F), (0x373B, 0x1290), (0x373B, 0x1291),
                        (0x373B, 0x12CD), (0x373B, 0x12D1), (0x373B, 0x12EA),
                        (0x373B, 0x12F5), (0x373B, 0x1300), (0x373B, 0x1302), (0x373B, 0x1315),
                        (0x373B, 0x1332), (0x373B, 0x133E), (0x373B, 0x133F),
                        (0x373B, 0x1346), (0x373B, 0x1347), (0x373B, 0x1348),
                        (0x373B, 0x134B), (0x373B, 0x1375),
                        (0x41E4, 0x2001), (0x41E4, 0x2004), (0x3837, 0x201B), (0x3554, 0xFA09), (0x3554, 0xFB26),
                        (0x3554, 0xFB3E), (0x3554, 0xFB49),
                        (0x3554, 0xFB4A), (0x3554, 0xFB4B), (0x3554, 0xFB50), (0x3554, 0xFB52), (0x3554, 0xFB54), (0x3554, 0xFB58), (0x3554, 0xFB5F), (0x3554, 0xFB63),
                        (0x3554, 0xF54F),
                        (0x3554, 0xF5A2),
                        (0x3554, 0xF5A9),
                        (0x3554, 0xF5AC),
                        (0x3554, 0xF5D5),
                        (0x3554, 0xF5E1),
                        (0x3554, 0xFB2A),
                        (0x3554, 0xF502),
                        (0x3554, 0xF54B),
                        (0x3554, 0xFB29),
                        (0x35BB, 0xD3FB),
                        (0x35BB, 0xD017),
                        (0x391D, 0x1005), (0x391D, 0x102D), (0x391D, 0x1039), (0x391D, 0x1A03), (0x391D, 0x1A05), (0x391D, 0x1A09), (0x391D, 0x1A1A),
                        (0x391D, 0x1A2F), (0x391D, 0x1A30), (0x391D, 0x1A31), (0x391D, 0x1A32),
                        (0x33E4, 0x3619), (0x33E4, 0x3854)):
                    # The alternate 1018 collection is useful only at 4D/64.
                    # Do not repeatedly open a known 41-byte/zero-capacity TLC
                    # for raw metadata. Keep all prior primary/provider gates.
                    if ((caps.page, caps.usage) != (0xFF0B, 0x00C4)
                            or caps.input == caps.output == 64):
                        _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info.get(key) is not None
                                    for key in ("input_report_sizes", "output_report_sizes"))
                if (not caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage)
                        in ((0x3837, 0x1018, 0xFF01, 0x0001),
                            (0x3837, 0x1014, 0xFF01, 0x0001))
                        and info.get("report_descriptor_error") == "collection maximum mismatch"):
                    from providers.mchose import (V3_REPORT_ID, V3_REPORT_LEN,
                                                  v3_ultra_windows_report_candidate)
                    if (v3_ultra_windows_report_candidate(info)
                            and _windows_report_id_supported(hid, data, V3_REPORT_ID, V3_REPORT_LEN)):
                        info["v3_windows_report_confirmed"] = True
                        caps_complete = True
                if (not caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage)
                        in ((0x373B, 0x11DC, 0xFF05, 0x0001),
                            (0x373B, 0x1216, 0xFF05, 0x0001),
                            (0x373B, 0x1300, 0xFF05, 0x0001))
                        and info.get("report_descriptor_error") == "collection maximum mismatch"):
                    from providers.pulsar import (NANO_REPORT_ID, NANO_REPORT_LEN,
                                                  atk_nano_windows_report_candidate)
                    if (atk_nano_windows_report_candidate(info)
                            and _windows_report_id_supported(hid, data, NANO_REPORT_ID, NANO_REPORT_LEN)):
                        info["nano_windows_report_confirmed"] = True
                        caps_complete = True
            if caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage) == (
                    0x3554, 0xFA09, 0xFF04, 0x0002):
                from battery_hid import battery_caps, byte_report_sizes
                info.update(battery_caps(hid, data, caps))
                info.update(feature_report_length=caps.feature,
                            feature_report_sizes=byte_report_sizes(hid, data, caps, 2))
                # Distinguish proven absence ({}) from failed/unknown proof
                # (None); contradictory nonzero field counts remain unproven.
                for direction, maximum, buttons, values in (
                        ("input", caps.input, caps.ib, caps.iv),
                        ("output", caps.output, caps.ob, caps.ov)):
                    if not any((maximum, buttons, values)):
                        info[direction + "_report_sizes"] = {}
                # Either proven BY input/output or a feature-only descriptor.
                # A failed proof stays uncached so later discovery can retry.
                caps_complete = (all(bool(info.get(key))
                                     for key in ("input_report_sizes", "output_report_sizes"))
                                 or (not any((caps.input, caps.output, caps.ib, caps.iv, caps.ob, caps.ov))
                                     and info["feature_report_sizes"] is not None))
            # #305's V9 PRO sibling: prove the read-only AA firmware report
            # before the provider may open it. Max length alone is not proof.
            if caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage) == (
                    0x291D, 0x385D, 0xFF22, 0x0001):
                from battery_hid import byte_report_sizes
                info.update(feature_report_length=caps.feature,
                            feature_report_sizes=byte_report_sizes(hid, data, caps, 2))
                caps_complete = info["feature_report_sizes"] is not None
            # Fixed-usage arrays are enabled only for VGN HUB's exact beiying
            # receiver pairs/collection, never for M HUB's FF04 BY endpoint.
            if caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage) in (
                    (0x258A, 0x0150, 0xFF02, 0x0002),
                    (0x258A, 0x0233, 0xFF02, 0x0002),
                    (0x258A, 0x024F, 0xFF02, 0x0002),
                    (0x258A, 0x027F, 0xFF02, 0x0002),
                    (0x258A, 0x027B, 0xFF02, 0x0002),
                    (0x258A, 0x01BB, 0xFF02, 0x0002),
                    (0x391D, 0x2A01, 0xFF02, 0x0002),
                    (0x391D, 0x2A02, 0xFF02, 0x0002)):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                caps_complete = all(info.get(key) is not None
                                    for key in ("input_report_sizes", "output_report_sizes"))
            if caps_complete and attrs.vendor == 0x24AE and attrs.product in (
                    0x1410, 0x1411, 0x1412, 0x1413, 0x1414, 0x1415, 0x1416, 0x1417,
                    0x1418, 0x1420, 0x1421, 0x1422, 0x1423, 0x1444, 0x144A, 0x144B,
                    0x1451, 0x1452, 0x1453, 0x1459, 0x145A, 0x145B, 0x145D, 0x1460, 0x1462,
                    0x1464, 0x1466, 0x1468, 0x146A, 0x146C, 0x146D, 0x146E, 0x1470,
                    0x1471, 0x1473, 0x1474, 0x1475, 0x1476, 0x1477, 0x1478, 0x14A1,
                    0x14A2, 0x14A4, 0x14A5, 0x14A6, 0x14A7, 0x14A8, 0x14A9, 0x14AA,
                    0x1B01, 0x1B02, 0x1B03, 0x1B04, 0x1B05, 0x1B06, 0x1B07, 0x1B08,
                    0x1B09, 0x1B0A, 0x1B0B, 0x1B0C, 0x1B0D, 0x1B0E, 0x1B0F, 0x1B10,
                    0x1B11, 0x1B12, 0x1B13, 0x1B14, 0x1B15,
                    ) and (caps.page, caps.usage) == (0xFF00, 0x0002):
                # Passive Rapoo input only: never query feature/output reports.
                from battery_hid import byte_report_sizes
                info["input_report_sizes"] = byte_report_sizes(hid, data, caps, 0, allow_fixed_usage=True)
                _descriptor_fallback(info, caps, ("input",))
                caps_complete = bool(info["input_report_sizes"] and "7" in info["input_report_sizes"])
            if caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage) in (
                    (0x24AE, 0x1870, 0xFF00, 0x0002),
                    (0x24AE, 0x1872, 0xFF00, 0x000E),
                    (0x24AE, 0x1872, 0xFF00, 0x0002)):
                # MT760 (1870 FF00:0002) and MT560 (1872 FF00:000E/0002) passive input only;
                # prove exact per-report input sizes so only the unique BB collection opens.
                from battery_hid import byte_report_sizes
                info["input_report_sizes"] = byte_report_sizes(hid, data, caps, 0, allow_fixed_usage=True)
                _descriptor_fallback(info, caps, ("input",))
                caps_complete = bool(info["input_report_sizes"])
            if caps_complete and attrs.vendor == 0x24AE and attrs.product in (0x1924, 0x4824) and (caps.page, caps.usage) in (
                    (0xFF00, 0x0002),
                    (0xFF00, 0x000E)):
                # Rapoo V700DIY-98 Long Battery Edition (1924 wireless / 4824 wired):
                # passive input only; prove exact per-report input sizes for 0xBD / 0x07.
                from battery_hid import byte_report_sizes
                info["input_report_sizes"] = byte_report_sizes(hid, data, caps, 0, allow_fixed_usage=True)
                _descriptor_fallback(info, caps, ("input",))
                caps_complete = bool(info["input_report_sizes"])
            if caps_complete and attrs.vendor == 0x24AE and attrs.product == 0x1221:
                # Rapoo VT9 PRO Dual 8K read-only status (Feature 0x2A on FF0B:0104)
                # and passive fallback (Input 0xBB on FF00:000E); zero writes.
                if (caps.page, caps.usage) == (0xFF0B, 0x0104):
                    from battery_hid import byte_report_sizes
                    info.update(feature_report_length=caps.feature,
                                feature_report_sizes=byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("feature",))
                    caps_complete = bool(info["feature_report_sizes"] and "42" in info["feature_report_sizes"])
                elif (caps.page, caps.usage) == (0xFF00, 0x000E):
                    from battery_hid import byte_report_sizes
                    info["input_report_sizes"] = byte_report_sizes(hid, data, caps, 0, allow_fixed_usage=True)
                    _descriptor_fallback(info, caps, ("input",))
                    caps_complete = bool(info["input_report_sizes"] and "187" in info["input_report_sizes"])
            if caps_complete and attrs.vendor == 0x24AE and attrs.product in (0x1200, 0x1205, 0x1211, 0x1214, 0x1244, 0x1601, 0x1851, 0x185A, 0x4405) and (caps.page, caps.usage) == (0xFF00, 0x0002):
                # VT9/VT9S/VT3 passive-only receivers & wired 4405 (#1172/#2113/#2117/#2477/#2809/#2853): prove FF00:0002 BB vs BC
                # collections so only the unique Input 0xBB collection opens (never Feature 0x2A).
                from battery_hid import byte_report_sizes
                info["input_report_sizes"] = byte_report_sizes(hid, data, caps, 0, allow_fixed_usage=True)
                _descriptor_fallback(info, caps, ("input",))
                caps_complete = bool(info["input_report_sizes"])
            if caps_complete and (attrs.vendor, attrs.product) in (
                    (0x373E, 0x0032), (0x373E, 0x0033), (0x373E, 0x0054),
                    (0x373E, 0x0084), (0x373E, 0x0086)) and (caps.page, caps.usage) in (
                    (0xFFA0, 0x0001), (0xFFFF, 0x0000), (0xFFFF, 0x0001)):
                # Lunafury LUNA33 (0032/0033, #1432), TYPE33EVO (0054/0084) & PONG ZERO 8K (0086, #1445): prove Feature report sizes across all three collections.
                from battery_hid import byte_report_sizes
                info["feature_report_length"] = caps.feature
                info["feature_report_sizes"] = byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True)
                if not any((caps.feature, caps.fb, caps.fv)):
                    info["feature_report_sizes"] = {}
                else:
                    _descriptor_fallback(info, caps, ("feature",))
                caps_complete = info["feature_report_sizes"] is not None
            if caps_complete and (attrs.vendor, attrs.product) in (
                    (0x0951, 0x16EA), (0x0951, 0x1718)) and (caps.page, caps.usage) == (0xFF13, 0x0001):
                # HyperX Cloud Flight S (16EA) & Cloud II Wireless Kingston (1718):
                # prove Output 06 and Input 0B/06 before querying.
                from battery_hid import byte_report_sizes
                info.update(input_report_sizes=byte_report_sizes(hid, data, caps, 0, allow_fixed_usage=True),
                            output_report_sizes=byte_report_sizes(hid, data, caps, 1, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = bool(
                    info["output_report_sizes"] and "6" in info["output_report_sizes"]
                    and info["input_report_sizes"]
                    and ("11" in info["input_report_sizes"] or "6" in info["input_report_sizes"]))
            if (caps_complete
                    and (attrs.vendor, attrs.product) in ((0x249A, 0x5C2F), (0x248A, 0x5D2E))
                    and info.get("interface_number") == 2
                    and (caps.page, caps.usage) in ((0xFF01, 0x0010), (0x0001, 0x0000))):
                # AULA SC360SE / shared 249A:5C2F MI_02: prove unnumbered 33B in/out reports.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"), retry_empty=caps.input == caps.output == 33)
                caps_complete = (caps.input == caps.output == 33
                                 and all(info.get(d + "_report_sizes") == {"0": 33} for d in ("input", "output")))
            if caps_complete and (attrs.vendor, attrs.product) in (
                    (0x0951, 0x16C4), (0x0951, 0x1723), (0x0951, 0x1749), (0x03F0, 0x0E90)) \
                    and caps.usage == 0x0303 and caps.page in (0xFF53, 0xFF90):
                from battery_hid import byte_report_sizes
                info.update(input_report_sizes=byte_report_sizes(hid, data, caps, 0, allow_fixed_usage=True),
                            output_report_sizes=byte_report_sizes(hid, data, caps, 1, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = bool(
                    info["output_report_sizes"] == {"33": 20}
                    and info["input_report_sizes"] == {"33": 20}
                    and caps.input == caps.output == 20)
            if caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage) == (
                    0x046A, 0x0133, 0xFF10, 0x0001):
                # CHERRY MW5500: prove Feature 00 (9B) and Input 00 before querying.
                from battery_hid import byte_report_sizes
                info.update(feature_report_length=caps.feature,
                            feature_report_sizes=byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True),
                            input_report_sizes=byte_report_sizes(hid, data, caps, 0, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("feature", "input"))
                caps_complete = bool(
                    info["feature_report_sizes"] and "0" in info["feature_report_sizes"]
                    and info["input_report_sizes"] and "0" in info["input_report_sizes"])
            if caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage) in (
                    (0x36B0, 0x3071, 0xFF60, 0x0061),
                    (0x36B0, 0x3075, 0xFF60, 0x0061)):
                # WOB Rainy75 V2 passive input only: prove unnumbered 257-byte
                # report from HidP caps first, then strict raw descriptor.
                from battery_hid import byte_report_sizes
                info["input_report_sizes"] = byte_report_sizes(hid, data, caps, 0, allow_fixed_usage=True)
                _descriptor_fallback(info, caps, ("input",))
                caps_complete = info["input_report_sizes"] == {"0": 257}
            fa6x_prod = "".join(ch for ch in str(info.get("product_string") or "") if ch.isprintable()).strip()
            if caps_complete and ((attrs.vendor, attrs.product, caps.page, caps.usage) in (
                    (0x1D57, 0xFA60, 0x000A, 0x0000),
                    (0x1D57, 0xFA2A, 0x000A, 0x0000),
                    (0x1D57, 0xFA65, 0xFF00, 0x0001))
                    or (attrs.vendor, attrs.product, caps.page, caps.usage) == (
                        0x1D57, 0xFA65, 0x000A, 0x0000)
                    and (attrs.release & 0xFF == 0x16
                         or fa6x_prod == "2.4G 8K HS Receiver")):
                # FA6x is receive-only: prove Input 03 (or unnumbered 0/5 for FA60/FA2A/SC680 8K).
                from battery_hid import byte_report_sizes
                is_fa65_8k_hs = (
                    (attrs.vendor, attrs.product, caps.page, caps.usage) == (0x1D57, 0xFA65, 0x000A, 0x0000)
                    and fa6x_prod == "2.4G 8K HS Receiver"
                    and caps.input == 5 and caps.output == 0 and caps.feature == 0
                )
                info["input_report_sizes"] = byte_report_sizes(hid, data, caps, 0)
                if (attrs.product == 0xFA65 and caps.page == 0xFF00 and attrs.release == 0x0018
                        and fa6x_prod == "2.4G 8K HS Receiver"):
                    info["feature_report_length"] = caps.feature
                    if not info["input_report_sizes"] and caps.input == 5 and caps.feature == caps.output == 0:
                        info["input_report_sizes"] = _exact_caps_maximum(hid, data, caps, 0)
                if info["input_report_sizes"] is None or (is_fa65_8k_hs and not info["input_report_sizes"]):
                    _descriptor_fallback(info, caps, ("input",), ignore_zero_caps_feature=is_fa65_8k_hs,
                                         retry_empty=is_fa65_8k_hs)
                else:
                    info["input_report_proof"] = "caps"
                is_fa2a = (attrs.vendor, attrs.product, caps.page, caps.usage) == (
                    0x1D57, 0xFA2A, 0x000A, 0x0000)
                is_fa65_8k_hs_named = (
                    (attrs.vendor, attrs.product, caps.page, caps.usage) == (0x1D57, 0xFA65, 0x000A, 0x0000)
                    and fa6x_prod == "2.4G 8K HS Receiver"
                )
                is_fa65_000a_unnumbered = (
                    (attrs.vendor, attrs.product, caps.page, caps.usage) == (0x1D57, 0xFA65, 0x000A, 0x0000)
                    and (is_fa65_8k_hs_named
                         or (attrs.release == 0x0016 and fa6x_prod == "Inphic IN10")
                         or (attrs.release == 0x0116 and fa6x_prod in (
                             "Inphic KP 8K", "Inphic 2.4G 8K Receiver")))
                )
                unnumbered_proof_ok = (
                    info.get("input_report_proof") in ("caps", "descriptor")
                    if is_fa65_8k_hs_named
                    else info.get("input_report_proof") == "descriptor"
                )
                caps_complete = bool(
                    info["input_report_sizes"]
                    and ((not is_fa2a and info["input_report_sizes"].get("3", 0) >= 5)
                         or (((attrs.vendor, attrs.product, caps.page, caps.usage) in (
                             (0x1D57, 0xFA60, 0x000A, 0x0000),
                             (0x1D57, 0xFA2A, 0x000A, 0x0000)) or is_fa65_000a_unnumbered)
                             and info["input_report_sizes"] == {"0": 5}
                             and unnumbered_proof_ok)))
            if caps_complete and (
                    (attrs.vendor == 0x260D and attrs.product in (0x1016, 0x1026, 0x1074, 0x1090, 0x1125))
                    or (attrs.vendor == 0x25A7 and attrs.product == 0xFA7C
                        and info.get("manufacturer_string") == "Compx"
                        and info.get("product_string") == "VGN F1")):
                from battery_hid import byte_report_sizes
                from providers.dareu import cm610_identity
                split_ok = (attrs.vendor == 0x25A7
                            or attrs.product in (0x1016, 0x1026, 0x1090, 0x1125)
                            or cm610_identity(info))
                if (caps.page, caps.usage) == (0xFF02, 2):
                    info.update(feature_report_length=caps.feature,
                                feature_report_sizes=byte_report_sizes(hid, data, caps, 2),
                                input_report_sizes=byte_report_sizes(hid, data, caps, 0))
                    if split_ok:
                        if not (caps.input or caps.ib or caps.iv):
                            info["input_report_sizes"] = {}
                        _descriptor_fallback(info, caps, ("feature", "input"))
                    caps_complete = all(info[key] is not None for key in ("feature_report_sizes", "input_report_sizes"))
                elif (caps.page, caps.usage) == (0xFF01, 0) and split_ok:
                    info["input_report_sizes"] = byte_report_sizes(hid, data, caps, 0)
                    _descriptor_fallback(info, caps, ("input",))
                    caps_complete = info["input_report_sizes"] is not None
                if (attrs.product == 0x1074
                        and (caps.page, caps.usage) in ((0xFF02, 2), (0xFF01, 0))
                        and info["product_string"] == "2.4G Wireless Receiver" and not info["manufacturer_string"]):
                    caps_complete = False
            if caps_complete and (
                    (attrs.vendor == 0x1915
                     and attrs.product in (0xAE1C, 0xAE8A, 0xAE8C, 0xAE11, 0xAE12, 0xAE13, 0xAE14, 0xAE15, 0xAE16)
                     and (caps.page, caps.usage) == (0xFFA0, 0x0001))
                    or (attrs.vendor == 0x372E
                        and (caps.page, caps.usage) in ((0xFF00, 0x0001), (0xFF06, 0x0001))
                        and attrs.product in (
                            0x1026, 0x1033, 0x1055,
                            0x1014, 0x1019, 0x102A, 0x101F, 0x1020, 0x104F,
                        ))):
                from battery_hid import byte_report_sizes
                info.update(feature_report_length=caps.feature,
                            feature_report_sizes=byte_report_sizes(
                                hid, data, caps, 2, allow_fixed_usage=(attrs.vendor == 0x372E)))
                _descriptor_fallback(info, caps, ("feature",))
                if (attrs.vendor == 0x372E and info["feature_report_sizes"] is None
                        and caps.feature == 64):
                    sizes = _single_id_windows_feature_proof(hid, data, caps, 0x03, 64)
                    if sizes is not None:
                        info["feature_report_sizes"] = sizes
                        info["feature_report_proof"] = "caps"
                        info.pop("report_descriptor_error", None)
                caps_complete = info["feature_report_sizes"] is not None
            if caps_complete and attrs.vendor == 0x374A:
                from providers.valkyrie import matches_collection
                if matches_collection({"vendor_id": attrs.vendor, "product_id": attrs.product,
                                       "usage_page": caps.page, "usage": caps.usage}):
                    # Valkyrie VK mice: Feature 03/64 proof on FF00/FF06:0001 only,
                    # caps first, then the strict raw-descriptor fallback.
                    from battery_hid import byte_report_sizes
                    info.update(feature_report_length=caps.feature,
                                feature_report_sizes=byte_report_sizes(hid, data, caps, 2))
                    _descriptor_fallback(info, caps, ("feature",))
                    caps_complete = info["feature_report_sizes"] is not None
            if (caps_complete and attrs.vendor == 0x1532 and attrs.product in (0x051E, 0x0528)
                    and (caps.page, caps.usage) == (0xFF00, 0x0001)):
                # Razer BlackShark V2 Pro (2020) / Nari Essential (#2767): prove Feature 0xFF/64B.
                info["feature_report_length"] = caps.feature
                if caps.feature == 64:
                    from battery_hid import byte_report_sizes
                    sizes = byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True)
                    if sizes is not None and sizes.get("255") != 64:
                        sizes = None
                    info["feature_report_sizes"] = sizes
                    _descriptor_fallback(info, caps, ("feature",))
                    caps_complete = bool(
                        isinstance(info.get("feature_report_sizes"), dict)
                        and info["feature_report_sizes"].get("255") == 64
                    )
                else:
                    info["feature_report_sizes"] = None
                    info["feature_report_proof"] = "failed"
                    caps_complete = False
            if (caps_complete and attrs.vendor == 0x1532 and attrs.product in (0x00E5, 0x00E6)
                    and (info["interface_number"], caps.page, caps.usage) == (3, 0x000C, 1)):
                from battery_hid import byte_report_sizes
                info.update(feature_report_length=caps.feature,
                            feature_report_sizes=byte_report_sizes(hid, data, caps, 2))
                caps_complete = info["feature_report_sizes"] is not None
            if (caps_complete and (attrs.vendor, attrs.product) == (0x3837, 0x3033)
                    and info["product_string"] in ("MCHOSE K99 V3 2.4G", "MCHOSE K87S 2.4G")
                    and (info["interface_number"], caps.page, caps.usage) == (1, 1, 0)):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps))
                if caps.input == caps.output == 65 and caps.feature == 0:
                    _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info[key] is not None for key in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and (attrs.vendor, attrs.product) == (0x3837, 0x6011)
                    and info["product_string"].casefold() == "mchose v9 pro 2"
                    and (info["interface_number"], caps.page, caps.usage) == (3, 0xFF07, 0x0222)):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info[key] is not None for key in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and (attrs.vendor, attrs.product) == (0x3837, 0x6013)
                    and info["product_string"].casefold() == "mchose r9"
                    and (caps.page, caps.usage) == (0xFF07, 0x0222)):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info[key] is not None for key in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and attrs.vendor == 0x0B05
                    and attrs.product in (0x1AFA, 0x1B82, 0x1B84, 0x1D41, 0x1AD3)
                    and (caps.page, caps.usage) == (0xFF00, 1)):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info[k] is not None for k in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and attrs.vendor == 0x35BB
                    and attrs.product in (0xA00B, 0xA217, 0xA226, 0xA228, 0xA22B, 0xA22C, 0xA22D, 0xA23F, 0xA211, 0xA229, 0xA23E)
                    and (caps.page, caps.usage) == (0xFF02, 0x0002)):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info[k] is not None for k in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and attrs.vendor == 0xB6A4
                    and attrs.product in (0x40C1, 0x4101, 0x4001, 0x4000)
                    and (caps.page, caps.usage) == (0xFF01, 0x0001)):
                from battery_hid import byte_report_sizes
                sizes = byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True)
                info.update(feature_report_length=caps.feature, feature_report_sizes=sizes)
                _descriptor_fallback(info, caps, ("feature",))
                caps_complete = bool(
                    caps.feature == 41
                    and (info.get("feature_report_sizes") is None
                         or (isinstance(info.get("feature_report_sizes"), dict)
                             and info["feature_report_sizes"].get("6") == 41))
                )
            if (caps_complete and (attrs.vendor, attrs.product) == (0x05AC, 0x024F)
                    and info["product_string"] in ("2.4G Wireless Receiver", "MCHOSE 2.4G Wireless")
                    and (caps.page, caps.usage) in ((0xFF04, 0x0002), (0xFF02, 0x0002))):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info.get(key) is not None
                                    for key in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage) ==
                    (0x3837, 0x4245, 0xFF01, 0x0010)
                    and info["product_string"] in ("MCHOSE G3 V2", "MCHOSE G3 V2 Pro", "MCHOSE G3 A")
                    and caps.input == caps.output == 65):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info[k] is not None for k in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and (attrs.vendor, attrs.product) == (0x0C45, 0xFEFE)
                    and caps.input == caps.output and caps.input in (33, 65)):
                from providers.eweadn_x87 import matches_collection
                if matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = all(info[k] is not None for k in ("input_report_sizes", "output_report_sizes"))
            if caps_complete and (attrs.vendor, attrs.product) == (0x04F3, 0x026F):
                from providers.eweadn_x23 import matches_collection, report_id
                if matches_collection(info):
                    from battery_hid import byte_report_sizes
                    info["input_report_sizes"] = byte_report_sizes(
                        hid, data, caps, 0, allow_fixed_usage=True
                    )
                    _descriptor_fallback(info, caps, ("input",))
                    caps_complete = report_id(info) is not None
            if (caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage) ==
                    (0x0C45, 0xFEFA, 0xFF60, 0x0061)
                    and info["product_string"] == "NUT21 2.4G Wireless"
                    and caps.input == caps.output == 65):
                # WEIKAV NUT21 (#3123): same unnumbered 65B pair as the verified FEF9 NUT75.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info[key] is not None for key in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage) ==
                    (0x0C45, 0xFEF9, 0xFF60, 0x0061)
                    and ((info["product_string"] in ("NUT75 2.4G", "NUT87 2.4G", "JZ990 Pro", "T87UItra-2.4G", "T87Ultra-2.4G", "VEGA108 2.4G")
                          and caps.input == caps.output == 65)
                         or (info["product_string"] == "2.4G Dongle"
                             and info.get("interface_number") == 3
                             and caps.input == caps.output and caps.input in (33, 65)))):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info[key] is not None for key in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage) ==
                    (0x3151, 0x5026, 0xFFFF, 2) and info["interface_number"] == 2
                    and isinstance(info["product_string"], str) and bool(info["product_string"].strip())
                    and caps.input == caps.output == 0 and caps.feature == 65):
                from battery_hid import byte_report_sizes
                sizes = byte_report_sizes(hid, data, caps, 2)
                info.update(feature_report_length=caps.feature, feature_report_sizes=sizes)
                _descriptor_fallback(info, caps, ("feature",))
                caps_complete = info["feature_report_sizes"] is not None
            if (caps_complete
                    and (info.get("input_report_sizes") is None or info.get("output_report_sizes") is None)
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) in (
                        (0x320F, 0x22BA, 0xFF1C, 0x0092),
                        (0x0C45, 0xFEFE, 0xFF60, 0x0061))):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps))
                if (attrs.vendor, attrs.product) == (0x0C45, 0xFEFE) and (
                        str(info.get("product_string") or "").casefold() == "mini 60 he pro dongle"
                        or (info.get("product_string") == "Langtu T87-2.4G"
                            and info.get("interface_number") == 3
                            and caps.input == caps.output == 33)
                        or (info.get("product_string") == "AJAZZ AK980 PRO 2.4G"
                            and info.get("interface_number") == 3
                            and caps.input == caps.output and caps.input in (33, 65))):
                    _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info.get(key) is not None
                                    for key in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) == (
                        0x0C45, 0x8039, 0xFF68, 0x0061)
                    and info.get("product_string") == "AK980 PRO"
                    and info.get("interface_number") == 2
                    and caps.input == caps.output == 65):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = (info.get("input_report_sizes") == {"0": 65}
                                 and info.get("output_report_sizes") == {"0": 65})
            if (caps_complete
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) == (
                        0x0C45, 0xFEFC, 0xFF80, 0x0001)
                    and caps.input == caps.output == 33
                    and ((info.get("interface_number") in (2, 3)
                          and (str(info.get("product_string") or "").strip().casefold().startswith("aula f87prov2")
                               or str(info.get("product_string") or "").strip().casefold() == "mini60he max dongle"))
                         or (info.get("interface_number") == 3
                             and str(info.get("product_string") or "").strip().casefold() in (
                                 "t87ultra-2.4g", "aula nova98 dongle")))):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps))
                _descriptor_fallback(info, caps, ("input", "output"))
                expected = caps.input
                caps_complete = (info.get("input_report_sizes") == {"0": expected}
                                 and info.get("output_report_sizes") == {"0": expected})
            if (caps_complete
                    and attrs.vendor == 0x373B
                    and attrs.product in (0x108B, 0x108C, 0x1156, 0x1179, 0x11B5)
                    and (caps.page, caps.usage) == (0xFFB2, 0x0001)):
                # ATK NearLink EVISION (373B:108C/1179 wireless report 05; 108B/1156/11B5 wired report 04):
                # prove 64-byte Input and Output report sizes for the declared Report ID.
                from battery_hid import byte_report_sizes
                info.update(
                    input_report_sizes=byte_report_sizes(hid, data, caps, 0, allow_fixed_usage=True),
                    output_report_sizes=byte_report_sizes(hid, data, caps, 1, allow_fixed_usage=True),
                )
                _descriptor_fallback(info, caps, ("input", "output"))
                in_sizes = info.get("input_report_sizes")
                out_sizes = info.get("output_report_sizes")
                allowed_rids = ("5",) if attrs.product in (0x108C, 0x1179) else ("4",)
                caps_complete = bool(
                    isinstance(in_sizes, dict) and isinstance(out_sizes, dict)
                    and any(in_sizes.get(rid) == 64 and out_sizes.get(rid) == 64 for rid in allowed_rids)
                )
            if (caps_complete
                    and attrs.vendor == 0x7768 and attrs.product in (0x6426, 0x642C, 0x6D2C)
                    and (caps.page, caps.usage) == (0xFFB2, 0x0001)
                    and info.get("interface_number") == 1):
                from battery_hid import byte_report_sizes
                info["input_report_sizes"] = byte_report_sizes(hid, data, caps, 0, allow_fixed_usage=True)
                _descriptor_fallback(info, caps, ("input",))
                caps_complete = bool(info["input_report_sizes"] and info["input_report_sizes"].get("6") == 64)
                if (not caps_complete and attrs.product == 0x6426
                        and info.get("report_descriptor_error") == "collection maximum mismatch"):
                    from providers.inphic import (INPUT_ID, REPORT_BYTES,
                                                  aj159_windows_report_candidate)
                    if (aj159_windows_report_candidate(info)
                            and _windows_report_id_supported(hid, data, INPUT_ID, REPORT_BYTES)):
                        info["aj159_windows_report_confirmed"] = True
                        caps_complete = True
            if (caps_complete
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) ==
                    (0x320F, 0x5055, 0xFF1C, 0x0092)):
                from providers.vgn_keyboard_wired import product_allowed
                if product_allowed(info.get("product_string")):
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps))
                    caps_complete = all(info.get(key) is not None
                                        for key in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete
                    and (caps.page, caps.usage) == (0xFF01, 0x0001)
                    and (attrs.vendor == 0x5253
                         or (attrs.vendor == 0x3837
                             and attrs.product in (0x100A, 0x100B, 0x1020, 0x4015, 0x4018, 0x4019, 0x4021, 0x4022, 0x4023)))
                    and caps.feature in (21, 65)):
                # MCHOSE V2 FF01:0001 may declare both 21B report 0x11 and 65B report 0x12;
                # expose FeatureReportByteLength so 0x11 reads match Windows buffer sizing (#1453).
                info["feature_report_length"] = caps.feature
            if (caps_complete
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) == (
                        0x258A, 0x0138, 0xFF02, 0x0002)
                    and info.get("interface_number") == 1
                    and (info.get("product_string") or "").strip() == "Gaming MS"):
                # LEOBOG GM3 / AULA SC380 Pro (258A:0138 "Gaming MS"): prove Feature 0x09 (520B).
                from battery_hid import byte_report_sizes
                sizes = byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True)
                info.update(feature_report_length=caps.feature, feature_report_sizes=sizes)
                _descriptor_fallback(info, caps, ("feature",))
                sizes = info.get("feature_report_sizes")
                caps_complete = bool(
                    isinstance(sizes, dict) and sizes
                    and sizes.get("9") == 520
                    and caps.feature == 520)
            if (caps_complete
                    and ((attrs.vendor, attrs.product, caps.page, caps.usage) == (
                             0x3837, 0x1001, 0xFF01, 0x0001)
                         and info["product_string"].strip() == "MCHOSE K7 Ultra"
                         or (attrs.vendor, attrs.product, caps.page, caps.usage) == (
                             0x41E4, 0x1102, 0xFF01, 0x0001)
                         and info["product_string"].strip() == "MCHOSE A5 V2 Ultra"
                         or (attrs.vendor, attrs.product, caps.page, caps.usage) == (
                             0x0BDA, 0x4762, 0xFF01, 0x0001)
                         and info["product_string"].strip().casefold() in (
                             "a5 ultra", "mchose a5 ultra",
                             "g3 mouse 8k", "g3 mouse 4k",
                             "mchose g3 ultra 8k", "mchose g3 ultra 4k"))):
                from battery_hid import byte_report_sizes
                sizes = byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True)
                info.update(feature_report_length=caps.feature, feature_report_sizes=sizes)
                _descriptor_fallback(info, caps, ("feature",))
                sizes = info.get("feature_report_sizes")
                caps_complete = bool(
                    isinstance(sizes, dict) and sizes
                    and sizes.get("17") in (21, 65)
                    and max(sizes.values()) == caps.feature)
            if (caps_complete
                    and (((attrs.vendor, attrs.product, caps.page, caps.usage) ==
                          (0x05AC, 0x024F, 0xFF60, 0x0061)
                          and (info["product_string"] == "F108Pro Dongle"
                               or (info["product_string"] in (
                                       "2.4G Dongle", "2.4G Wireless Keyboard", "GS3104T-PRO 2.4G", "GS3108T-PRO 2.4G", "GS3075T 2.4G",
                                       "VK99Pro Wireless Receiver", "VK 75 Wireless Receiver", "VK-87 Wireless Receiver",
                                       "LT95PRO-2.4G", "LT75PRO-2.4G", "PD100M 2.4G", "T88-2.4G", "KB98 Dongle",
                                       "F-NB98 Dongle", "F99 MAX Dongle")
                                   and info.get("interface_number") == 3)))
                         or ((attrs.vendor, attrs.product, caps.page, caps.usage) ==
                             (0x342D, 0xE487, 0xFF60, 0x0061)
                             and info["product_string"] == "RK2.4G Dongle"
                             and info.get("interface_number") in (1, 2)))
                    and caps.input == caps.output == 33):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info.get(key) is not None
                                    for key in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and attrs.vendor == 0x36A7 and attrs.product == 0xA888
                    and (caps.page, caps.usage) == (0xFF1C, 0x0092)):
                # WLmouse Beast X 4K wired (#2814): prove Report 04 bidirectional 64B on FF1C:0092.
                if caps.input == caps.output == 64:
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = all(
                        info.get(f"{k}_report_proof") in ("caps", "descriptor")
                        and isinstance(info.get(f"{k}_report_sizes"), dict)
                        and info[f"{k}_report_sizes"]
                        and max(info[f"{k}_report_sizes"].values()) == 64
                        and info[f"{k}_report_sizes"].get("4") == 64
                        for k in ("input", "output")
                    )
                else:
                    info["input_report_sizes"] = None
                    info["output_report_sizes"] = None
                    info["input_report_proof"] = "failed"
                    info["output_report_proof"] = "failed"
                    caps_complete = False
            if (caps_complete
                    and (((attrs.vendor, attrs.product) in ((0x046D, 0xC54F), (0x046D, 0xC0A9))
                          and (caps.page, caps.usage) in ((0xFF43, 0x0301), (0xFF43, 0x0302)))
                         or (attrs.vendor == 0x046D and 0xB000 <= attrs.product <= 0xBFFF
                             and (caps.page, caps.usage) == (0xFF43, 0x0202)))):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info.get(key) is not None
                                    for key in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) == (
                        0x2717, 0x50FC, 0xFF03, 0x0000)
                    and info.get("interface_number") == 2):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = (info.get("input_report_sizes") == {"0": 33}
                                 and info.get("output_report_sizes") == {"0": 33})
            if (caps_complete and info.get("input_report_sizes") is None
                    and attrs.vendor == 0x260D
                    and attrs.product in (0x1175, 0x1257, 0x1261)
                    and (caps.page, caps.usage) == (0xFF02, 0x0002)
                    and info.get("interface_number") == 1
                    and info.get("product_string") == "DAREU Receiver"
                    and info.get("manufacturer_string") == "Compx"
                    and caps.input == caps.output == 17):
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                missing_dirs = tuple(
                    d for d in ("input", "output") if info.get(d + "_report_sizes") is None
                )
                if missing_dirs:
                    _descriptor_fallback(info, caps, missing_dirs)
                if (not caps.feature
                        and (info.get("input_report_sizes") is None
                             or info.get("output_report_sizes") is None)
                        and _windows_report_id_supported(hid, data, 0x08, 17)):
                    for index, direction in ((0, "input"), (1, "output")):
                        dkey = direction + "_report_sizes"
                        if info.get(dkey) is None:
                            proved_sizes = _exact_caps_maximum(
                                hid, data, caps, index, initialized_id=0x08
                            )
                            if proved_sizes is not None:
                                info[dkey] = proved_sizes
                                info[direction + "_report_proof"] = "caps"
                caps_complete = (info.get("input_report_sizes") == {"8": 17}
                                 and info.get("output_report_sizes") == {"8": 17})
            if (caps_complete and info.get("input_report_sizes") is None
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) == (
                        0x248A, 0xFF30, 0x008C, 0x0001)
                    and info.get("interface_number") == 1):
                from providers.darmoshark_m3 import matches_collection, reports_proven
                if matches_collection(info):
                    from battery_hid import byte_report_sizes
                    info["input_report_sizes"] = byte_report_sizes(
                        hid, data, caps, 0, allow_fixed_usage=True)
                    info.update(
                        feature_report_length=caps.feature,
                        feature_report_sizes=byte_report_sizes(
                            hid, data, caps, 2, allow_fixed_usage=True),
                    )
                    _descriptor_fallback(info, caps, ("input", "feature"))
                    caps_complete = reports_proven(info)
            if (caps_complete and info.get("feature_report_sizes") is None
                    and attrs.vendor == 0x3057
                    and attrs.product in (0x1001, 0x1002, 0x2001, 0x2002)
                    and (caps.page, caps.usage) == (0xFF05, 0x0001)
                    and caps.feature == 64):
                # VAXEE wireless receivers (#1543): prove Feature Report 0x0E (64B).
                from battery_hid import byte_report_sizes
                info["feature_report_length"] = caps.feature
                info["feature_report_sizes"] = byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True)
                _descriptor_fallback(info, caps, ("feature",))
                caps_complete = bool(info.get("feature_report_sizes"))
            if (caps_complete and info.get("input_report_sizes") is None
                    and attrs.vendor == 0x19F5
                    and attrs.product in (0x1037, 0x2620, 0x8F01, 0x8F0B, 0x8F17, 0xA011)
                    and (caps.page, caps.usage) == (0x0001, 0x0000)
                    and caps.input == 65 and caps.output == 65):
                # NuPhy IO keyboards (#1489 Node 100 LP, #1512 WH80, #3131 EVO75s): prove unnumbered 65B in/out.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = (info.get("input_report_sizes") == {"0": 65}
                                 and info.get("output_report_sizes") == {"0": 65})
            if (caps_complete and info.get("feature_report_sizes") is None
                    and attrs.vendor == 0x373B
                    and attrs.product in (0x100F, 0x10D8, 0x10F0, 0x10F1, 0x1178)
                    and (caps.page, caps.usage) == (0xFF10, 0x0001)
                    and caps.feature == 9 and caps.input >= 10):
                # ATK Holtek receivers: prove unnumbered Feature 0 (9B) + Input 0 (>=10B).
                from battery_hid import byte_report_sizes
                info["feature_report_length"] = caps.feature
                info["feature_report_sizes"] = byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True)
                info["input_report_sizes"] = byte_report_sizes(hid, data, caps, 0, allow_fixed_usage=True)
                _descriptor_fallback(info, caps, ("feature", "input"))
                caps_complete = bool(info.get("feature_report_sizes") and info.get("input_report_sizes"))
            if (caps_complete and info.get("input_report_sizes") is None
                    and (attrs.vendor, attrs.product) in ((0x046D, 0x0AD8), (0x9886, 0x0062))
                    and (caps.page, caps.usage) == (0xFF03, 0x0001)
                    and caps.input >= 24 and caps.input == caps.output):
                # Logitech G735 & ASTRO A30: prove bidirectional Report 0xF2.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info.get(k) is not None for k in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and info.get("input_report_sizes") is None
                    and attrs.vendor == 0x057E
                    and attrs.product in (0x2009, 0x2006, 0x2007)
                    and (caps.page, caps.usage) in ((0x0001, 0x0005), (0x0001, 0x0004))
                    and caps.input >= 3 and caps.output >= 11):
                # Nintendo Switch Pro / Joy-Con: prove Output 01 and Input 21/30 report lengths.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info.get(k) is not None for k in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and info.get("feature_report_sizes") is None
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) in (
                        (0x260D, 0x1131, 0x000C, 0x0001),
                        (0x260D, 0x1148, 0x000C, 0x0001),
                        (0x260D, 0x0037, 0x000C, 0x0001),
                        (0x260D, 0x0042, 0x000C, 0x0001),
                        (0x260D, 0x0046, 0x000C, 0x0001),
                        (0x260D, 0x0211, 0x000C, 0x0001))
                    and caps.feature == 65):
                # Dareu HS/TG dongles (A980/A980Pro 260D:1131 & A98 260D:0037, #1420):
                # prove 65B Feature report 0x0A / 0x00 on 000C:0001.
                from battery_hid import byte_report_sizes
                sizes = byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True)
                info.update(feature_report_length=caps.feature, feature_report_sizes=sizes)
                if sizes:
                    info["feature_report_proof"] = "caps"
                else:
                    _descriptor_fallback(info, caps, ("feature",))
                caps_complete = info.get("feature_report_sizes") is not None
            if (caps_complete and info.get("input_report_sizes") is None
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) == (0x260D, 0x2033, 0x008C, 0x0001)
                    and caps.input == 64):
                # Dareu EH925 Ultra headset (260D:2033, #1420): prove passive Input 02/64B.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                if info.get("input_report_sizes") is None:
                    _descriptor_fallback(info, caps, ("input",))
                caps_complete = info.get("input_report_sizes") is not None
            if (caps_complete and info.get("input_report_sizes") is None
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) in (
                        (0x372E, 0x106C, 0xFF60, 0x0061),
                        (0x372E, 0x10B0, 0xFF60, 0x0061),
                        (0x372E, 0x10D5, 0xFF60, 0x0061))
                    and caps.input == caps.output == 20):
                # EWEADN X98 Pro / ES98 (#2473) 2.4G 8K receivers: prove 20B bidirectional Report 0x09.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info.get(k) is not None for k in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and info.get("input_report_sizes") is None
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) in (
                        (0x37D7, 0x2401, 0xFFA0, 0x0001),
                        (0x37D7, 0x2414, 0xFFA0, 0x0001),
                        (0x37D7, 0x2502, 0xFFA0, 0x0001),
                        (0x37D7, 0x2601, 0xFFA0, 0x0001))
                    and 32 <= caps.input <= 65 and 32 <= caps.output <= 65):
                # Flydigi Vader 4/5 Pro (2401, #1596) & APEX 6 (2502): prove unnumbered FFA0:0001.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info.get(k) is not None for k in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and info.get("input_report_sizes") is None
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) == (0x2DC8, 0x310B, 0xFF7A, 0x0001)
                    and caps.input >= 24 and caps.output >= 8):
                # 8BitDo Ultimate 2 2.4G dongle (310B): prove Output 0x81 and Input 0x02.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info.get(k) is not None for k in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and info.get("input_report_length") is None
                    and attrs.vendor == 0x2DC8
                    and attrs.product in (0x6012, 0x6011, 0x202F)
                    and (caps.page, caps.usage) in ((0x0001, 0x0005), (0x0001, 0x0004))
                    and caps.input >= 15):
                # 8BitDo Ultimate 2/3 D-Input passive gamepad: expose HidP InputReportByteLength.
                info["input_report_length"] = caps.input
            if (caps_complete and info.get("feature_report_sizes") is None
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) == (0x373B, 0x107C, 0xFF22, 0x0001)
                    and caps.feature == 64):
                # ATK Mercury I / M1 (373B:107C, #1628): prove 64B Feature Report 0xAA.
                from battery_hid import byte_report_sizes
                info["feature_report_length"] = caps.feature
                info["feature_report_sizes"] = byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True)
                _descriptor_fallback(info, caps, ("feature",))
                caps_complete = bool(info.get("feature_report_sizes") and info["feature_report_sizes"].get("170") == 64)
            if (caps_complete and attrs.vendor == 0x373B
                    and caps.input == 64 and caps.output == 64 and not caps.feature
                    and (info.get("input_report_sizes") is None or info.get("output_report_sizes") is None)):
                # ATK NearLink EVISION (#3683): Windows splits 0x05 (wireless) to FFB3:0001
                # and 0x04 (wired) to FFB0:0001 while FFB2:0001 may hold pairing report 0x09.
                # Only prove exact expected battery Report ID; 0x09 stays unproven & untouched.
                _nl_rid = None
                if attrs.product in (0x108C, 0x1179) and (caps.page, caps.usage) in ((0xFFB3, 0x0001), (0xFFB2, 0x0001)):
                    _nl_rid = 0x05
                elif attrs.product in (0x108B, 0x1156, 0x11B5) and (caps.page, caps.usage) in ((0xFFB0, 0x0001), (0xFFB2, 0x0001)):
                    _nl_rid = 0x04
                if _nl_rid is not None:
                    from battery_hid import battery_caps
                    info["input_report_length"] = caps.input
                    info["output_report_length"] = caps.output
                    info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    if ((info.get("input_report_sizes") is None or info.get("output_report_sizes") is None)
                            and _windows_report_id_supported(hid, data, _nl_rid, 64)):
                        for _nl_idx, _nl_dir in ((0, "input"), (1, "output")):
                            _nl_key = _nl_dir + "_report_sizes"
                            if info.get(_nl_key) is None:
                                _nl_proved = _exact_caps_maximum(hid, data, caps, _nl_idx, initialized_id=_nl_rid)
                                if _nl_proved is not None:
                                    info[_nl_key] = _nl_proved
                                    info[_nl_dir + "_report_proof"] = "caps"
            if (caps_complete and info.get("input_report_sizes") is None
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) == (0x372E, 0x10BB, 0x000C, 0x0001)
                    and caps.output == 64 and 3 <= caps.input <= 64):
                # VGN ZHOU / OMNISOUND (372E:10BB, #1617/#1622/#1736/#1737): prove Report 0x55 IN/OUT
                # (including constant-only Output 0x55 where HidP exposes ob=ov=0, matching atk_headset).
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                if (caps.output == 64 and caps.ob == 0 and caps.ov == 0
                        and info.get("output_report_sizes") is None):
                    info["output_constant_only"] = True
                if (info.get("input_report_sizes") is None
                        or (info.get("output_report_sizes") is None
                            and info.get("output_constant_only") is not True)):
                    _descriptor_fallback(info, caps, ("input", "output"))
                out_ok = (
                    (isinstance(info.get("output_report_sizes"), dict)
                     and info["output_report_sizes"].get("85") == 64)
                    or info.get("output_constant_only") is True
                )
                caps_complete = bool(
                    out_ok
                    and isinstance(info.get("input_report_sizes"), dict)
                    and 3 <= (info["input_report_sizes"].get("85") or 0) <= caps.input
                )
            if (caps_complete and attrs.vendor == 0x391D and attrs.product in (0x0010, 0x0003)
                    and (caps.page, caps.usage) == (0x008C, 0x0001)
                    and info["interface_number"] == 3
                    and caps.input == 13 and caps.output == 65):
                from providers.vgn_siren_v2 import matches_collection, reports_proven
                if matches_collection(info):
                    from battery_hid import battery_caps
                    info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                    _descriptor_fallback(info, caps, ("input", "output"))
                    caps_complete = reports_proven(info)
            if (caps_complete and (attrs.vendor, attrs.product, caps.page, caps.usage) == (0x093A, 0x522C, 0xFF05, 1)
                    and info.get("product_string") == "Wireless Gaming Mouse" and info.get("manufacturer_string") == "PIXART"
                    and info.get("interface_number") == 2 and caps.input == caps.output == 33 and caps.feature in (0, 9)):
                from battery_hid import battery_caps, byte_report_sizes
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                info.update(feature_report_length=caps.feature,
                            feature_report_sizes=byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True))
                for index, (direction, maximum) in enumerate((("input", caps.input), ("output", caps.output),
                                                             ("feature", caps.feature))):
                    key = direction + "_report_sizes"
                    if not maximum:
                        info[key] = {}
                    elif not info.get(key):
                        info[key] = _exact_caps_maximum(hid, data, caps, index)
                _descriptor_fallback(info, caps, ("input", "output", "feature"), retry_empty=True)
                caps_complete = all(info.get(d + "_report_sizes") for d in ("input", "output"))
                caps_complete = bool(caps_complete and (not caps.feature or info.get("feature_report_sizes")))
            if (caps_complete and info.get("input_report_sizes") is None
                    and (attrs.vendor, attrs.product) in ((0x093A, 0x522C), (0x093A, 0x622C))
                    and (caps.page, caps.usage) == (0xFF05, 0x0001)
                    and "incott" in str(info.get("product_string") or "").casefold()
                    and 33 <= caps.input <= 65):
                # Incott GHERO / G23 / G24 (093A:522C / 622C FF05:0001, #1517):
                # prove passive 33B Input Report 0x09.
                from battery_hid import byte_report_sizes
                info["input_report_sizes"] = byte_report_sizes(
                    hid, data, caps, 0, allow_fixed_usage=True)
                _descriptor_fallback(info, caps, ("input",))
                sizes = info.get("input_report_sizes")
                caps_complete = bool(
                    isinstance(sizes, dict)
                    and sizes.get("9") == 33
                    and 33 <= caps.input <= 65)
            if (caps_complete and info.get("input_report_sizes") is None
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) == (0xA8A5, 0x2255, 0xFF01, 0x0010)
                    and caps.input == caps.output and caps.input in (64, 65)):
                # EWEADN freq-c (0xF0/64, #1610/#1614) & freq-a (0x00/65, #3781): enrich report proof
                # without disturbing legacy unnumbered MCHOSE G7 handles.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
            if (caps_complete and info.get("feature_report_sizes") is None
                    and attrs.vendor == 0x248D and attrs.product in (0x5B5E, 0x5B5F)
                    and (caps.page, caps.usage) == (0xFF00, 0x0001)
                    and caps.feature == 33):
                # AULA SC580SE (248D:5B5F/5B5E FF00:0001, #1789/#1922): prove Feature 0x0C/33B.
                from battery_hid import byte_report_sizes
                info["feature_report_length"] = caps.feature
                info["feature_report_sizes"] = byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True)
                _descriptor_fallback(info, caps, ("feature",))
                caps_complete = info.get("feature_report_sizes") is not None
            if (caps_complete and info.get("input_report_sizes") is None
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) in (
                        (0x413D, 0x2104, 0xFF7A, 0x0001),
                        (0xE2B7, 0x122C, 0xFFAB, 0x0001))
                    and caps.input in (64, 65) and caps.output in (64, 65)):
                # BIGBIG WON (413D:2104 FF7A:0001, #1930) & MOJHON GALE2 (E2B7:122C FFAB:0001, #2461):
                # prove unnumbered 64/65B IN/OUT.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info.get(k) is not None for k in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and info.get("input_report_sizes") is None
                    and attrs.vendor == 0x3537
                    and ((attrs.product in (0x1098, 0x10BD) and (caps.page, caps.usage) == (0xFF7A, 0x0001) and caps.input == 65 and caps.output == 65)
                         or (attrs.product in (0x100E, 0x103E, 0x1050) and caps.page == 0xFFA0 and caps.input == 64 and caps.output == 32)
                         or (attrs.product in (0x0575, 0x100B, 0x1035, 0x10C5, 0x10C6, 0x10B7, 0x10B9, 0x10C7, 0x10C8, 0x10C9, 0x10CA, 0x10CB, 0x10CC, 0x10CD, 0x10CE, 0x10FD, 0x10FE)
                             and (caps.page, caps.usage) == (0xFFF0, 0x0040) and caps.input >= 64 and caps.output >= 64))):
                # GameSir gamepads (3537:*): prove FF7A/FFA0/FFF0 IN/OUT report lengths.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info.get(k) is not None for k in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and attrs.vendor == 0x04A5 and attrs.product in (0x8008, 0x800A)
                    and ((caps.page, caps.usage) == (0xFF03, 0x0000) and caps.output == 16
                         or (caps.page, caps.usage) == (0xFF04, 0x0000) and caps.input == 16)):
                # BenQ ZOWIE DW/U2 receivers (04A5:800A/8008, #1492/#1621): prove 16B OUT 0x08 / IN 0x09.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                dirs = ("output",) if caps.page == 0xFF03 else ("input",)
                _descriptor_fallback(info, caps, dirs)
                caps_complete = all(info.get(d + "_report_sizes") is not None for d in dirs)
            if (caps_complete and info.get("input_report_sizes") is None
                    and attrs.vendor == 0x04A5 and attrs.product in (0x8005, 0x8006)
                    and info.get("interface_number") == 1
                    and (caps.page, caps.usage) == (0x00FF, 0x0001)
                    and caps.input == 65 and caps.output == 65):
                # BenQ ZOWIE EC-CW wired/receiver (04A5:8005/8006, #752/#2854): prove 65B unnumbered 00FF:0001 pair.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = (info.get("input_report_sizes") == {"0": 65}
                                 and info.get("output_report_sizes") == {"0": 65})
            if (caps_complete and info.get("input_report_sizes") is None
                    and attrs.vendor == 0x2D99 and attrs.product in (0xE048, 0xE049)
                    and (caps.page, caps.usage) == (0xFF14, 0x0001)
                    and caps.input >= 64 and caps.output >= 64):
                # Edifier Halo Space / D1 (2D99:E048 #2565, 2D99:E049 #1004/#1894): prove 64B OUT 0x2E / IN 0x2F.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = all(info.get(k) is not None for k in ("input_report_sizes", "output_report_sizes"))
            if (caps_complete and info.get("input_report_length") is None
                    and attrs.vendor == 0xA8A6 and attrs.product in (0x3351, 0x3352, 0x3353)
                    and (caps.page, caps.usage) == (0xFF01, 0x0010)
                    and caps.input == 65 and caps.output == 65):
                # Acer OKR239 (A8A6:3353/3351/3352 MI_02 FF01:0010, PR #2004): expose 65/65B unnumbered pair.
                info["input_report_length"] = caps.input
                info["output_report_length"] = caps.output
            if (caps_complete and attrs.vendor == 0x1956 and attrs.product in (0x3064, 0x3031)
                    and (((caps.page, caps.usage) == (0xFF02, 0x0001) and caps.feature == 9)
                         or ((caps.page, caps.usage) == (0xFF01, 0x0001) and caps.input >= 8))):
                # Bloody R72 Pro Duo (1956:3064/3031, PR #1994): expose Feature 9B / Input 8B+ caps.
                if (caps.page, caps.usage) == (0xFF02, 0x0001):
                    info["feature_report_length"] = caps.feature
                else:
                    info["input_report_length"] = caps.input
            if (caps_complete and info.get("output_report_length") is None
                    and attrs.vendor == 0x03F0 and attrs.product in (0x0C8C, 0x0D93)
                    and (caps.page, caps.usage) == (0xFF90, 0x0303)
                    and 20 <= caps.output <= 64 and 20 <= caps.input <= 64):
                # HyperX Cloud Stinger 2 Wireless (03F0:0D93) / Cloud Flight PS (03F0:0C8C): expose 20B Report 0x06 caps.
                info["input_report_length"] = caps.input
                info["output_report_length"] = caps.output
            if (caps_complete and info.get("feature_report_sizes") is None
                    and attrs.vendor == 0x248A and attrs.product in (0xFF4C, 0xFF4E)
                    and (caps.page, caps.usage) == (0x008C, 0x0001)
                    and "l7 mix" in str(info.get("product_string") or "").casefold()
                    and 21 <= caps.feature <= 65):
                # Machenike L7 Mix (248A:FF4C/FF4E 008C:0001): prove Feature Report 0x51 (>=21B).
                from battery_hid import byte_report_sizes
                info["feature_report_sizes"] = byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True)
                _descriptor_fallback(info, caps, ("feature",))
                if info.get("feature_report_sizes") is not None:
                    info["feature_report_length"] = caps.feature
                else:
                    caps_complete = False
            if (caps_complete and info.get("feature_report_sizes") is None
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) == (
                        0x25A7, 0x2420, 0x0001, 0x0006)
                    and info.get("interface_number") == 0
                    and caps.feature == 65):
                # Akko / DeviceYZW 2.4G receiver (25A7:2420 MI_00 0001:0006): prove Feature 0x00 (65B).
                from battery_hid import byte_report_sizes
                info["feature_report_length"] = caps.feature
                info["feature_report_sizes"] = byte_report_sizes(
                    hid, data, caps, 2, allow_fixed_usage=True)
                _descriptor_fallback(info, caps, ("feature",))
                if info["feature_report_sizes"] is None:
                    sizes = _single_id_windows_feature_proof(hid, data, caps, 0x00, 65)
                    if sizes is not None:
                        info["feature_report_sizes"] = sizes
                        info["feature_report_proof"] = "caps"
                        info.pop("report_descriptor_error", None)
                caps_complete = info["feature_report_sizes"] == {"0": 65}
            if (caps_complete and info.get("feature_report_sizes") is None
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) == (0x1A81, 0x1202, 0xFF02, 0x0002)
                    and info.get("interface_number") == 1
                    and caps.input == 0 and caps.output == 0 and caps.feature == 8):
                # Holtek/MOSART 1A81:1202 (iKBC W200/W210) MI_01 FF02:0002: prove Feature 0x06 (8B) with in/out=0.
                from battery_hid import byte_report_sizes
                sizes = byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True)
                if sizes is None:
                    sizes = _exact_caps_maximum(hid, data, caps, 2)
                info.update(feature_report_length=caps.feature, feature_report_sizes=sizes)
                _descriptor_fallback(info, caps, ("feature",))
                caps_complete = bool(
                    isinstance(info.get("feature_report_sizes"), dict)
                    and info["feature_report_sizes"] == {"6": 8}
                )
            if (caps_complete and info.get("input_report_sizes") is None
                    and (attrs.vendor, attrs.product, caps.page, caps.usage) == (0x4131, 0x830A, 0xFF80, 0x0001)
                    and info.get("interface_number") == 3
                    and caps.input == 65 and caps.output == 65):
                # LeadJoy Xeno Pro / 天剑 Pro (4131:830A MI_03 FF80:0001, #2765): prove unnumbered 65B IN/OUT.
                from battery_hid import battery_caps
                info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                _descriptor_fallback(info, caps, ("input", "output"))
                caps_complete = (info.get("input_report_sizes") == {"0": 65}
                                 and info.get("output_report_sizes") == {"0": 65})
            if caps_complete:
                from providers import driver_queries
                if driver_queries.matches_collection(info):
                    from battery_hid import battery_caps, byte_report_sizes
                    dirs = driver_queries.directions(info)
                    if "feature" in dirs:
                        info.update(feature_report_length=caps.feature,
                                    feature_report_sizes=byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True))
                    else:
                        info.update(battery_caps(hid, data, caps, allow_fixed_usage=True))
                        info["feature_report_length"] = caps.feature
                        if ((attrs.vendor, attrs.product) == (0x36EB, 0x1074)
                                and caps.input == caps.output == 64 and not caps.feature):
                            # #2893: only accept all 63 data bytes accounted for by ID 02.
                            for index, direction in enumerate(dirs):
                                key = direction + "_report_sizes"
                                if info[key] is None:
                                    info[key] = _exact_caps_maximum(hid, data, caps, index)
                        # #2812 MI03 unnumbered, #2961 MI03 Col02 D0 (never Col03 ED).
                        # A maximum alone is insufficient. Require a single ID in each
                        # direction and both HidP initializations in memory.
                        initialized_id = None
                        if ((attrs.vendor, attrs.product) == (0x3654, 0x4255)
                                and attrs.release == 0x0100 and info["manufacturer_string"] == "Jieli Technology"
                                and caps.input == caps.output == 65):
                            initialized_id = 0
                        elif ((attrs.vendor, attrs.product) == (0x35BB, 0xA239)
                              and attrs.release == 0x0100 and caps.input == caps.output == 64):
                            initialized_id = 0xD0
                        if (initialized_id is not None and not caps.feature
                                and any(info[d + "_report_sizes"] is None for d in dirs)
                                and _windows_report_id_supported(hid, data, initialized_id, caps.input)):
                            for index, direction in enumerate(dirs):
                                key = direction + "_report_sizes"
                                if info[key] is None:
                                    info[key] = _exact_caps_maximum(
                                        hid, data, caps, index, initialized_id=initialized_id)
                    _descriptor_fallback(info, caps, dirs)
                    caps_complete = driver_queries.reports_proven(info)
            if caps_complete and info.get("input_report_sizes") is None:
                # Architecture v2: a declarative family asks for per-report
                # proof only on its own identities and vendor-page collections.
                from families import listed_fallback_directions, wants_caps
                if wants_caps(attrs.vendor, attrs.product, caps.page, caps.usage):
                    # Read-only HidP caps for every direction a family may declare;
                    # the family itself decides which ones must be proven.
                    from battery_hid import battery_caps, byte_report_sizes
                    info.update(battery_caps(hid, data, caps))
                    info.update(feature_report_length=caps.feature,
                                feature_report_sizes=byte_report_sizes(hid, data, caps, 2))
                    fallback_dirs = listed_fallback_directions(
                        attrs.vendor, attrs.product, caps.page, caps.usage)
                    if fallback_dirs:
                        # Retry read-only HidP fixed-usage caps first, then fall back
                        # strictly to raw Report Descriptor parsing for missing directions
                        # declared by this exact listed family (#1508/#1579).
                        if (("input" in fallback_dirs and caps.input > 0 and info.get("input_report_sizes") is None)
                                or ("output" in fallback_dirs and caps.output > 0 and info.get("output_report_sizes") is None)):
                            fixed = battery_caps(hid, data, caps, allow_fixed_usage=True)
                            for dkey in ("input_report_sizes", "output_report_sizes"):
                                if info.get(dkey) is None and fixed.get(dkey) is not None:
                                    info[dkey] = fixed[dkey]
                        if "feature" in fallback_dirs and caps.feature > 0 and info.get("feature_report_sizes") is None:
                            fixed_feat = byte_report_sizes(hid, data, caps, 2, allow_fixed_usage=True)
                            if fixed_feat is not None:
                                info["feature_report_sizes"] = fixed_feat
                        cap_lengths = {"input": caps.input, "output": caps.output, "feature": caps.feature}
                        missing_dirs = tuple(
                            d for d in fallback_dirs
                            if cap_lengths[d] > 0 and info.get(d + "_report_sizes") is None
                        )
                        if missing_dirs:
                            _descriptor_fallback(info, caps, missing_dirs)
                        if ((attrs.vendor, attrs.product, caps.page, caps.usage) == (0x12D1, 0x10DB, 0xFFB3, 0x0001)
                                and info.get("interface_number") == 1
                                and caps.input == 64 and caps.output == 64 and not caps.feature
                                and (info.get("input_report_sizes") is None or info.get("output_report_sizes") is None)
                                and _windows_report_id_supported(hid, data, 0x05, 64)):
                            for index, direction in ((0, "input"), (1, "output")):
                                dkey = direction + "_report_sizes"
                                if info.get(dkey) is None:
                                    proved_sizes = _exact_caps_maximum(hid, data, caps, index, initialized_id=0x05)
                                    if proved_sizes is not None:
                                        info[dkey] = proved_sizes
                                        info[direction + "_report_proof"] = "caps"
                    if (caps.output > 0 and caps.ob == 0 and caps.ov == 0
                            and info.get("output_report_sizes") is None):
                        info["output_constant_only"] = True
            if caps_complete and info["product_string"]:
                with _state_lock:
                    if len(_descriptor_cache) < 512:
                        _descriptor_cache[path] = copy.deepcopy(info)
            inventory.append(info)
        except (OSError, ValueError):
            if _a5v2_path_identity(path) != (0x3837, 0x100C):
                raise
        finally:
            if data.value:
                hid.HidD_FreePreparsedData(data)
            kernel.CloseHandle(handle)
    return _a5v2_snapshot(enrich(inventory, excluded), present_paths)

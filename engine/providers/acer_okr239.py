"""Acer OKR239 (A8A6:3353 / 3351 / 3352) 3-mode wireless combo battery reader, Grade C.

Protocol established on Windows 11 hardware (2026-12-05, mouse 81% / 63% charging,
keyboard 100% charging) contributed by @200737914-oss in PR #2004:
  - Target: A8A6:3353 (2.4G combo receiver), A8A6:3351 (keyboard wired), A8A6:3352 (mouse wired),
    MI_02 / FF01:0010, single unnumbered 65-byte Output/Input report pair (ID 0 + 64B payload).
  - Query:  00 55 30 A5 0B 2E 01 01 01 00... (65 bytes)
  - Reply:  AA 30 A5 <idH> <idL> 01 01 01 <lvl 1..100> <chg 0|1> 00... (64 bytes)

Hardened Clean-Room integration:
  - First-class registered provider (no standard_hid monkey-patching).
  - Uses hid_guard.open_device() with strict 1-frame Output allowlist in engine/hid_guard.py
    (Feature writes permanently forbidden).
  - Privacy-safe bounded diagnostics (never logs raw HID paths or exception strings).
  - Role memory (mouse/keyboard) persists under %LOCALAPPDATA%\\MyFinderDeviceBattery only when
    running on Windows with a valid LOCALAPPDATA directory; uses in-memory state otherwise so
    Linux/CI and unit tests never touch cwd.
"""
from __future__ import annotations

import json
import math
import os
import re
import threading
import time
from typing import Dict, List, Optional, Tuple

import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0xA8A6
WIRELESS_PID = 0x3353
PIDS = {
    0x3353: "Acer OKR239",
    0x3351: "Acer OKR239 有线",
    0x3352: "Acer OKR239 有线",
}
COLLECTION = (0xFF01, 0x0010)
INTERFACE_NUMBER = 2
PAYLOAD_BYTES = 64
REPORT_BYTES = 65

QUERY = bytes((0x00, 0x55, 0x30, 0xA5, 0x0B, 0x2E, 0x01, 0x01, 0x01)).ljust(REPORT_BYTES, b"\x00")
FRAME_HEADER = bytes((0xAA, 0x30, 0xA5))

ROLES = ("mouse", "keyboard")
ROLE_LABELS = {"mouse": "鼠标", "keyboard": "键盘"}
DEFAULT_TAILS = {"mouse": "38", "keyboard": "2E"}
MAX_REMEMBERED_UNITS = 8
READ_DEADLINE_S = 2.0
QUIET_STOP_S = 0.95
MAX_FRAMES = 8
MAX_READ_ATTEMPTS = 2048
CABLED_ROLE_TTL_S = 120.0

USB_PARENT_RE = re.compile(
    r"pnp:usb\\vid_a8a6&pid_335[123](?:&rev_[0-9a-f]{4})?\\[^\\\s\x00-\x1f\x7f]{1,256}",
    re.I | re.ASCII,
)
HID_PATH_RE = re.compile(
    r"\\\\\?\\hid#vid_a8a6&pid_335([123])(?:&rev_[0-9a-f]{4})?&mi_([0-9a-f]{2})(?:&col[0-9a-f]{2})?"
    r"(?:#[^#\\\s\x00-\x1f\x7f]{1,256}){1,6}",
    re.I | re.ASCII,
)


def _path_text(info: dict) -> str:
    if not isinstance(info, dict):
        return ""
    path = info.get("path")
    if isinstance(path, bytes):
        try:
            return path.decode("utf-8")
        except UnicodeDecodeError:
            return ""
    return path if isinstance(path, str) else ""


def _is_target_id(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    return type(vid) is int and vid == VID and type(pid) is int and pid in PIDS


def matches_identity(info: dict) -> bool:
    """Exact receiver/wired identity: VID:PID, MI_02, FF01:0010, native USB parent, path match."""
    if not _is_target_id(info):
        return False
    up = info.get("usage_page")
    usage = info.get("usage")
    iface = info.get("interface_number")
    if (type(up) is not int or type(usage) is not int
            or (up, usage) != COLLECTION
            or type(iface) is not int or iface != INTERFACE_NUMBER):
        return False
    physical = info.get("physical_id")
    if not isinstance(physical, str) or not USB_PARENT_RE.fullmatch(physical):
        return False
    path = _path_text(info)
    match = HID_PATH_RE.fullmatch(path) if path and len(path) <= 1024 else None
    if not match:
        return False
    if int("335" + match[1], 16) != info["product_id"]:
        return False
    return int(match[2], 16) == INTERFACE_NUMBER


def parse_frame(raw: object) -> Optional[Tuple[str, int, bool]]:
    """Return `(unit_id_hex, level 1..100, charging)` for one 64B battery frame, else None."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)):
        return None
    if isinstance(raw, (list, tuple)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    frame = bytes(raw)
    if len(frame) != PAYLOAD_BYTES or frame[:3] != FRAME_HEADER:
        return None
    level = frame[8]
    charge = frame[9]
    if not 1 <= level <= 100 or charge not in (0, 1):
        return None
    return frame[3:5].hex().upper(), level, bool(charge)


def _state_dir() -> Optional[str]:
    if os.name != "nt":
        return None
    base = os.environ.get("LOCALAPPDATA", "")
    if not base or not os.path.isabs(base) or not os.path.isdir(base):
        return None
    return os.path.join(base, "MyFinderDeviceBattery")


def _role_tails(known: Dict[str, str]) -> Dict[str, str]:
    counts: Dict[str, Dict[str, int]] = {}
    for unit, role in known.items():
        if not isinstance(unit, str) or len(unit) < 2:
            continue
        tail = unit[-2:].upper()
        bucket = counts.setdefault(role, {})
        bucket[tail] = bucket.get(tail, 0) + 1
    return {
        role: max(bucket.items(), key=lambda item: item[1])[0]
        for role, bucket in counts.items()
    }


class _RoleStore:
    """Thread-safe in-memory role/cabled-half state with atomic Windows-only LOCALAPPDATA persistence."""

    def __init__(self, state_dir: Optional[str] = None):
        self._state_dir = state_dir
        self._lock = threading.Lock()
        self._units: Dict[str, Dict[str, str]] = {}
        self._cabled: Optional[Tuple[str, str, float]] = None

    def _resolved_dir(self) -> Optional[str]:
        return self._state_dir if self._state_dir is not None else _state_dir()

    @staticmethod
    def _atomic_write_json(path: str, payload: object) -> None:
        parent = os.path.dirname(path)
        os.makedirs(parent, exist_ok=True)
        tmp = os.path.join(
            parent,
            f".{os.path.basename(path)}.{os.getpid()}.{threading.get_ident()}.tmp",
        )
        try:
            with open(tmp, "w", encoding="utf-8") as fh:
                json.dump(payload, fh, ensure_ascii=False, indent=2)
                fh.flush()
            os.replace(tmp, path)
        except OSError:
            try:
                if os.path.exists(tmp):
                    os.remove(tmp)
            except OSError:
                pass

    def load_units(self, physical: str) -> Dict[str, str]:
        with self._lock:
            sdir = self._resolved_dir()
            if sdir:
                path = os.path.join(sdir, "acer-okr239-units.json")
                try:
                    if os.path.getsize(path) <= 65536:
                        with open(path, encoding="utf-8") as fh:
                            data = json.load(fh)
                        units = data.get(physical) if isinstance(data, dict) else None
                        if isinstance(units, dict):
                            return {u: r for u, r in units.items() if isinstance(u, str) and r in ROLES}
                except (OSError, ValueError):
                    pass
            return dict(self._units.get(physical, {}))

    def save_units(self, physical: str, units: Dict[str, str]) -> None:
        trimmed = dict(list(units.items())[:MAX_REMEMBERED_UNITS])
        with self._lock:
            self._units[physical] = trimmed
            sdir = self._resolved_dir()
            if not sdir:
                return
            path = os.path.join(sdir, "acer-okr239-units.json")
            data: Dict[str, object] = {}
            try:
                if os.path.getsize(path) <= 65536:
                    with open(path, encoding="utf-8") as fh:
                        loaded = json.load(fh)
                    if isinstance(loaded, dict):
                        data = loaded
            except (OSError, ValueError):
                data = {}
            data[physical] = trimmed
            self._atomic_write_json(path, data)

    def save_cabled(self, role: Optional[str], receiver: str, now: Optional[float] = None) -> None:
        ts = time.time() if now is None else now
        with self._lock:
            self._cabled = (role, receiver, ts) if role in ROLES else None
            sdir = self._resolved_dir()
            if not sdir:
                return
            path = os.path.join(sdir, "acer-okr239-cabled.json")
            self._atomic_write_json(path, {"role": role, "receiver": receiver, "at": ts})

    def load_cabled(self, now: Optional[float] = None) -> Tuple[Optional[str], str]:
        ts = time.time() if now is None else now
        with self._lock:
            sdir = self._resolved_dir()
            if sdir:
                path = os.path.join(sdir, "acer-okr239-cabled.json")
                try:
                    if os.path.getsize(path) <= 4096:
                        with open(path, encoding="utf-8") as fh:
                            data = json.load(fh)
                        if isinstance(data, dict) and data.get("role") in ROLES:
                            raw_at = data.get("at")
                            if isinstance(raw_at, (int, float)) and not isinstance(raw_at, bool):
                                at = float(raw_at)
                                if math.isfinite(at) and 0.0 <= ts - at <= CABLED_ROLE_TTL_S:
                                    recv = data.get("receiver")
                                    return data["role"], recv if isinstance(recv, str) else ""
                except (OSError, ValueError, TypeError):
                    pass
            if self._cabled is not None:
                role, recv, at = self._cabled
                if 0.0 <= ts - at <= CABLED_ROLE_TTL_S:
                    return role, recv
            return None, ""


def assign_roles(physical: str, unit_ids: List[str], store: _RoleStore) -> Dict[str, str]:
    """Assign and persist mouse/keyboard roles for rotating 2-byte OKR239 unit IDs."""
    known = store.load_units(physical)
    taken = {known[u] for u in unit_ids if u in known}
    tails = _role_tails(known)
    changed = False
    for unit in unit_ids:
        if unit in known:
            continue
        free = [role for role in ROLES if role not in taken]
        if not free:
            continue
        tail = unit[-2:].upper() if isinstance(unit, str) else ""
        hinted = [
            role for role in free
            if tail and (tails.get(role) or DEFAULT_TAILS.get(role)) == tail
        ]
        known[unit] = hinted[0] if hinted else free[0]
        taken.add(known[unit])
        changed = True
    if len(known) > MAX_REMEMBERED_UNITS:
        evict = [u for u in known if u not in unit_ids][: len(known) - MAX_REMEMBERED_UNITS]
        for u in evict:
            known.pop(u, None)
            changed = True
    if changed:
        store.save_units(physical, known)
    return known


class AcerOkr239Provider(Provider):
    """Acer OKR239 2.4G combo receiver & wired halves guarded battery reader."""

    name = "acer_okr239"

    def __init__(self, *, store: Optional[_RoleStore] = None):
        self._diag: List[str] = []
        self._store = store or _RoleStore()

    def diagnostics(self) -> List[str]:
        return list(self._diag[-6:])

    def _pick(self, infos: List[dict]) -> Optional[dict]:
        candidates = [info for info in infos if matches_identity(info)]
        if len(candidates) != 1:
            self._diag.append("identity/path unproven or ambiguous: nothing sent")
            return None
        info = candidates[0]
        in_len = info.get("input_report_length")
        out_len = info.get("output_report_length")
        if (type(in_len) is not int or type(out_len) is not int
                or (in_len, out_len) != (REPORT_BYTES, REPORT_BYTES)):
            self._diag.append("caps are not a single 65/65 report pair: nothing sent")
            return None
        return info

    def _query_and_collect(self, dev) -> List[Tuple[str, int, bool]]:
        written = dev.write(QUERY)
        if type(written) is not int or written <= 0 or written < len(QUERY):
            self._diag.append("short/failed battery write; no retry")
            return []
        readings: Dict[str, Tuple[str, int, bool]] = {}
        rejected = 0
        deadline = time.monotonic() + READ_DEADLINE_S
        last_data: Optional[float] = None
        for _ in range(MAX_READ_ATTEMPTS):
            if time.monotonic() >= deadline or len(readings) + rejected >= MAX_FRAMES:
                break
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                break
            window = min(remaining, QUIET_STOP_S)
            raw = dev.read(PAYLOAD_BYTES, max(1, min(int(round(QUIET_STOP_S * 1000)), math.ceil(window * 1000))))
            if not raw:
                if readings and last_data is not None and time.monotonic() - last_data >= QUIET_STOP_S:
                    break
                continue
            if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != PAYLOAD_BYTES:
                rejected += 1
                continue
            parsed = parse_frame(raw)
            if parsed is None:
                rejected += 1
                continue
            last_data = time.monotonic()
            readings[parsed[0]] = parsed
        if not readings:
            self._diag.append("no valid battery frame; connection unknown")
        return [readings[key] for key in sorted(readings)]

    def _remember_absence(self, physical: str, known: Dict[str, str], merged: Dict[str, Tuple[str, int, bool]]) -> None:
        present = {known[unit] for unit in merged if known.get(unit) in ROLES}
        absent = [role for role in ROLES if role not in present]
        role = absent[0] if len(absent) == 1 and present else None
        self._store.save_cabled(role, physical if present else "")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        try:
            inventory = hidlist.enumerate(VID)
        except (OSError, ValueError):
            self._diag.append("enumeration failed: nothing sent")
            return []

        groups: Dict[str, List[dict]] = {}
        for info in (inventory or ()):
            if not _is_target_id(info):
                continue
            physical = info.get("physical_id", "")
            if not isinstance(physical, str) or not physical or physical.lower().startswith("collection:"):
                continue
            groups.setdefault(physical, []).append(info)

        result: List[DeviceStatus] = []
        # Poll wireless receiver first so absence tracking runs before wired halves.
        ordered_groups = sorted(
            groups.items(),
            key=lambda kv: (all(d.get("product_id") != WIRELESS_PID for d in kv[1]), kv[0]),
        )
        for physical, infos in ordered_groups:
            info = self._pick(infos)
            if info is None:
                continue
            wired = info.get("product_id") != WIRELESS_PID
            dev = None
            try:
                dev = hid_guard.open_device(self.name)
                dev.open_path(info["path"])
                merged: Dict[str, Tuple[str, int, bool]] = {}
                for _attempt in range(2):
                    for unit, level, charging in self._query_and_collect(dev):
                        merged.setdefault(unit, (unit, level, charging))
                    if len(merged) >= 2:
                        break
                if not merged:
                    continue
                if wired:
                    role, owner = self._store.load_cabled()
                    if role is None:
                        self._diag.append("cabled half: role not established yet")
                        continue
                    ordered = [item for _unit, item in sorted(merged.items())]
                    known: Dict[str, str] = {}
                else:
                    known = assign_roles(physical, sorted(merged), self._store)
                    self._remember_absence(physical, known, merged)
                    owner = physical
                    ordered = []
                    for role_name in ROLES:
                        ordered.extend(
                            item for unit, item in sorted(merged.items()) if known.get(unit) == role_name
                        )
                    ordered.extend(
                        item for unit, item in sorted(merged.items()) if known.get(item[0]) not in ROLES
                    )
                    role = None

                for unit, level, charging in ordered:
                    if wired and role in ROLES:
                        key = f"{self.name}:{role}"
                        label = f"{ROLE_LABELS[role]}（有线）"
                        kind = role
                    else:
                        mapped = known.get(unit)
                        if mapped in ROLES:
                            label = ROLE_LABELS[mapped]
                            key = f"{self.name}:{mapped}"
                            kind = mapped
                        else:
                            label = unit
                            key = f"{self.name}:{physical}:unit-{unit}"
                            kind = "device"
                    result.append(DeviceStatus(
                        key=key,
                        name=f"Acer OKR239 {label}",
                        level=level,
                        charging=charging,
                        online=True,
                        source=self.name,
                        kind=kind,
                        physical_id=(owner or physical) if wired else physical,
                        unit_id=unit,
                        connection_known=True,
                        charging_known=True,
                        verification_level="C",
                    ))
            except (OSError, IOError, ValueError, hid_guard.HidWriteBlockedError):
                self._diag.append("battery I/O failed; connection unknown")
            finally:
                if dev is not None:
                    try:
                        dev.close()
                    except (OSError, ValueError):
                        self._diag.append("HID handle close failed")
        return result

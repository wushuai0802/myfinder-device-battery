"""Receive-only Incott & AULA SC900 PixArt 8K wireless mouse battery (093A:522C / 622C).

Evidence:
- Legacy layout (#1517, static disassembly of official `incott-g23-g24.rar`
  `376f5a181aacc3d2479672998134905a6e2165364181a958762adf6dade9d529`):
  Passively reads 33-byte Input Report `0x09` on `FF05:0001`: `raw[1]` is charging
  (`0x00` = discharging, `0x01` = charging), `raw[2]` is battery percent (`1..100`, `0` ignored).
- Packed layout (#2508 / #1358 / #331 / #838, Clean-Room protocol facts from
  OpenMouse `93c4cc601d448ea481eb59d7b785eec75ae16ec2`, AulaToolkit
  `db2f41924b70333738757c98c1582716c7c66992`, BrimDeck `f1510d09677492a13a31d26bc37c3509da1b818f`,
  WDBM `63125a93b0ac75d86aec8aa9a1a9c984d0817744`, and Octans `498c9ba7b75b4e161818599ae7f31ebab4475171`):
  Passively reads unsolicited Input Report `0x09` on `FF05:0001`: `raw[1]` encodes
  `1..100` (discharging) or `129..228` (`128 + percent`, charging; `0` / `128` ignored),
  and `raw[2]` encodes `(dpi_stage << 4) | polling_index` (`dpi_stage` `0..5`,
  `polling_index` `0..6`).
- Targets `VID_093A&PID_522C` / `PID_622C` strictly when product string identifies Incott
  or exact AULA SC900/SC900PRO models (excluding unverified shared 522C models such as
  `LB-M9PRO` and `IYX AM35.68`); generic `522C` receivers require the exact paired PixArt
  MI_02 collections reported in #2883 and use a neutral name.
- Zero writes are ever performed (enforced by `hid_guard.PASSIVE_READ_ONLY_PROVIDERS`).
"""
from __future__ import annotations

from dataclasses import replace
from datetime import datetime, timezone
import math
import threading
import time
from typing import Dict, List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

import hid_guard
from battery_hid import report_proof_summary
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x093A
PIDS = {
    0x522C: "Incott 8K Wireless Mouse",
    0x622C: "Incott Wireless Mouse",
}
COLLECTION = (0xFF05, 0x0001)
INPUT_ID = 0x09
INPUT_LEN = 33
PACKED_MIN_LEN = 8
MAX_INPUT_LEN = 65
PACKED_MAX_DPI_STAGE = 5
PACKED_MAX_POLLING_INDEX = 6
FRESH_SECONDS = 180
READ_LOOP_MS = 200
FIRST_OPEN_WAIT_SECONDS = 0.05
THREAD_JOIN_SECONDS = 0.5
AULA_SC900_PRODUCTS = {
    "sc900": "AULA SC900",
    "sc900pro": "AULA SC900PRO",
    "sc900 pro": "AULA SC900 Pro",
    "aula sc900": "AULA SC900",
    "aula sc900pro": "AULA SC900PRO",
    "aula sc900 pro": "AULA SC900 Pro",
}


def product_allowed(product_string: object) -> bool:
    """Strictly require an Incott or exact AULA SC900/SC900PRO product string on shared PixArt 093A:522C/622C."""
    if not isinstance(product_string, str):
        return False
    folded = product_string.strip().casefold()
    return "incott" in folded or folded in AULA_SC900_PRODUCTS


def parse_battery(raw: object) -> Optional[Tuple[int, bool]]:
    """Decode `(percent, charging)` from 33-byte Input Report 0x09 (`0x434610`)."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or not INPUT_LEN <= len(raw) <= MAX_INPUT_LEN:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw[:5]):
            return None
    if raw[0] != INPUT_ID:
        return None
    charge_raw, level = raw[1], raw[2]
    if charge_raw not in (0, 1) or not 1 <= level <= 100:
        return None
    return int(level), charge_raw == 1


def parse_packed_battery(raw: object) -> Optional[Tuple[int, bool]]:
    """Decode `(percent, charging)` from OpenMouse/AulaToolkit Input Report 0x09."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or not PACKED_MIN_LEN <= len(raw) <= MAX_INPUT_LEN:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    if raw[0] != INPUT_ID:
        return None
    status_raw, dpi_poll = raw[1], raw[2]
    if (dpi_poll >> 4) > PACKED_MAX_DPI_STAGE or (dpi_poll & 0x0F) > PACKED_MAX_POLLING_INDEX:
        return None
    if 1 <= status_raw <= 100:
        return int(status_raw), False
    if 129 <= status_raw <= 228:
        return int(status_raw - 128), True
    return None


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path
    if isinstance(path, str):
        return bool(path.strip()) and "\x00" not in path
    return False


def reports_proven(info: dict) -> bool:
    if not isinstance(info, dict):
        return False
    in_len = info.get("input_report_length")
    sizes = info.get("input_report_sizes")
    rep = sizes.get(str(INPUT_ID)) if isinstance(sizes, dict) else None
    return (
        type(in_len) is int
        and INPUT_LEN <= in_len <= MAX_INPUT_LEN
        and type(rep) is int
        and rep == INPUT_LEN
    )


def collection_identity(info: dict) -> Tuple[object, ...]:
    return tuple(info.get(key) for key in (
        "path", "vendor_id", "product_id", "physical_id", "usage_page", "usage"))


def _display_name(info: dict) -> str:
    raw_product = info.get("product_string")
    if raw_product == "Wireless Gaming Mouse":
        return "2.4G 无线鼠标（093A:522C）"
    product = str(raw_product or "").strip()
    sc900_name = AULA_SC900_PRODUCTS.get(product.casefold())
    if sc900_name is not None:
        return sc900_name
    return product or PIDS.get(info.get("product_id"), "Incott Wireless Mouse")


def _protocol_mode(info: dict) -> str:
    product = str(info.get("product_string") or "").strip().casefold()
    if product in AULA_SC900_PRODUCTS:
        return "packed"
    return "auto"


class IncottProvider(Provider):
    name = "incott"
    kind = "mouse"

    def __init__(self):
        self._diag: List[str] = []
        self._last: Dict[str, DeviceStatus] = {}
        self._paths: Dict[str, set] = {}
        self._handles: Dict[str, Tuple[Tuple[object, ...], object, threading.Event, threading.Thread]] = {}
        self._value: Dict[str, Tuple[int, bool, float, str]] = {}
        self._layout: Dict[str, str] = {}
        self._gen: Dict[str, int] = {}
        self._next_gen = 0
        self._lock = threading.Lock()
        self._close_errors = 0

    def _pick(self, infos: List[dict]) -> Optional[dict]:
        candidates = [
            d for d in infos
            if isinstance(d, dict)
            and type(d.get("vendor_id")) is int and d["vendor_id"] == VID
            and type(d.get("product_id")) is int and d["product_id"] in PIDS
            and type(d.get("usage_page")) is int and type(d.get("usage")) is int
            and (d["usage_page"], d["usage"]) == COLLECTION
        ]
        proven = [d for d in candidates if product_allowed(d.get("product_string")) and reports_proven(d)]
        if not proven and len(candidates) == 2:
            parent = candidates[0].get("physical_id")
            parent_norm = parent.strip().casefold() if isinstance(parent, str) else ""
            if (parent_norm and not parent_norm.startswith("collection:")
                    and all(isinstance(d.get("physical_id"), str) and d["physical_id"].strip().casefold() == parent_norm
                            and _valid_path(d.get("path"))
                            and d["product_id"] == 0x522C
                            and type(d.get("interface_number")) is int and d["interface_number"] == 2
                            and d.get("manufacturer_string") == "PIXART"
                            and d.get("product_string") == "Wireless Gaming Mouse"
                            and type(d.get("input_report_length")) is int and d["input_report_length"] == 33
                            and type(d.get("output_report_length")) is int and d["output_report_length"] == 33
                            for d in candidates)
                    and candidates[0]["path"] != candidates[1]["path"]):
                for sibling, target in (candidates, candidates[::-1]):
                    if (sibling.get("input_report_sizes") == sibling.get("output_report_sizes") == {"8": 33}
                            and type(sibling.get("feature_report_length")) is int and sibling["feature_report_length"] == 0
                            and target.get("input_report_sizes") == target.get("output_report_sizes") == {"9": 33}
                            and type(target.get("feature_report_length")) is int and target["feature_report_length"] == 9
                            and target.get("feature_report_sizes") == {"9": 9}):
                        return target
        if len(proven) == 1 and _valid_path(proven[0].get("path")):
            return proven[0]
        if len(candidates) == 1 and product_allowed(candidates[0].get("product_string")) and not proven:
            self._diag.append("input report 09 length unproven"
                              + report_proof_summary(candidates[0], "input", include_declared=True)
                              + "; not opened")
        else:
            self._diag.append("Incott FF05:0001 passive collection missing or ambiguous; not opened")
        return None

    def _decode_packet(
        self,
        physical: str,
        gen: int,
        stop: threading.Event,
        mode_hint: str,
        raw: bytes,
    ) -> Optional[Tuple[int, bool]]:
        if mode_hint == "packed":
            return parse_packed_battery(raw)
        with self._lock:
            if stop.is_set() or self._gen.get(physical) != gen:
                return None
            locked = self._layout.get(physical)
        if locked == "legacy":
            return parse_battery(raw)
        if locked == "packed":
            return parse_packed_battery(raw)
        legacy = parse_battery(raw)
        packed = parse_packed_battery(raw)
        # A first 09 01 24 frame can be 1% packed or 36% charging legacy.
        # Wait for positive layout evidence before publishing either value.
        if (legacy is None) == (packed is None):
            return None
        with self._lock:
            if stop.is_set() or self._gen.get(physical) != gen:
                return None
            self._layout[physical] = "legacy" if legacy is not None else "packed"
        return legacy if legacy is not None else packed

    def _start_reader(
        self,
        physical: str,
        dev,
        read_len: int,
        mode_hint: str = "auto",
    ) -> Tuple[threading.Event, threading.Thread, threading.Event]:
        stop = threading.Event()
        got_first = threading.Event()
        with self._lock:
            self._next_gen += 1
            gen = self._next_gen
            self._gen[physical] = gen

        def loop():
            try:
                while not stop.is_set():
                    try:
                        raw = dev.read(read_len, READ_LOOP_MS)
                    except (OSError, ValueError):
                        return
                    if raw and not stop.is_set():
                        parsed = self._decode_packet(physical, gen, stop, mode_hint, raw)
                        if parsed is not None:
                            level, charging = parsed
                            ts = time.monotonic()
                            if math.isfinite(ts):
                                measured_utc = datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")
                                with self._lock:
                                    if not stop.is_set() and self._gen.get(physical) == gen:
                                        self._value[physical] = (level, charging, ts, measured_utc)
                                        got_first.set()
            finally:
                try:
                    dev.close()
                except (OSError, ValueError):
                    with self._lock:
                        self._close_errors += 1

        thread = threading.Thread(target=loop, daemon=True, name=self.name)
        thread.start()
        return stop, thread, got_first

    def _release(self, physical: str) -> None:
        entry = self._handles.pop(physical, None)
        with self._lock:
            self._gen.pop(physical, None)
            self._value.pop(physical, None)
            self._layout.pop(physical, None)
        if entry is not None:
            _, _dev, stop, thread = entry
            stop.set()
            if thread is not None and thread.is_alive():
                thread.join(timeout=THREAD_JOIN_SECONDS)
                if thread.is_alive():
                    self._diag.append("passive reader thread join timed out")
            with self._lock:
                if physical not in self._gen:
                    self._value.pop(physical, None)
                    self._layout.pop(physical, None)

    def close(self) -> None:
        for physical in list(self._handles):
            self._release(physical)

    def __del__(self):
        try:
            self.close()
        except OSError:
            self._diag.append("HID handle close failed")

    @staticmethod
    def _historical(status: DeviceStatus) -> DeviceStatus:
        return replace(status, online=False, cached=True, wake_on_input=True,
                       connection_known=False, charging_known=False)

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        self.candidate_count = 0
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID) or []
        except OSError:
            self._diag.append("enumeration failed; retaining history")
            return [self._historical(s) for s in self._last.values()]
        groups: Dict[str, List[dict]] = {}
        candidates = set()
        present_paths = set()
        for info in inventory:
            if not isinstance(info, dict):
                continue
            vid_val = info.get("vendor_id")
            pid_val = info.get("product_id")
            if type(vid_val) is not int or vid_val != VID or type(pid_val) is not int or pid_val not in PIDS:
                continue
            raw_path = info.get("path")
            if _valid_path(raw_path):
                present_paths.add(raw_path)
            if product_allowed(info.get("product_string")):
                candidates.add(pid_val)
            physical = info.get("physical_id", "")
            phys_clean = physical.strip() if isinstance(physical, str) else ""
            if not phys_clean or phys_clean.casefold().startswith("collection:"):
                self._diag.append("USB parent unproven; not opened")
                continue
            groups.setdefault(phys_clean.casefold(), []).append(info)
        result: List[DeviceStatus] = []
        found = set()
        for phys_key, infos in groups.items():
            physical = infos[0]["physical_id"].strip()
            found.add(phys_key)
            self._paths[phys_key] = {i.get("path") for i in infos if _valid_path(i.get("path"))}
            info = self._pick(infos)
            if info is None:
                self._release(phys_key)
                if phys_key in self._last and any(product_allowed(i.get("product_string")) for i in infos):
                    result.append(self._historical(self._last[phys_key]))
                else:
                    self._last.pop(phys_key, None)
                continue
            candidates.add(info["product_id"])
            identity = collection_identity(info)
            handle_entry = self._handles.get(phys_key)
            if handle_entry is None or handle_entry[0] != identity or not handle_entry[3].is_alive():
                self._release(phys_key)
                try:
                    dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
                    try:
                        dev.open_path(info["path"])
                    except (OSError, ValueError):
                        try:
                            dev.close()
                        except (OSError, ValueError):
                            self._close_errors += 1
                        raise
                except (OSError, ValueError, RuntimeError, hid_guard.HidWriteBlockedError):
                    self._diag.append("passive input open failed; no new measurement")
                    if phys_key in self._last:
                        result.append(self._historical(self._last[phys_key]))
                    continue
                stop, thread, got_first = self._start_reader(
                    phys_key, dev, info["input_report_length"], _protocol_mode(info)
                )
                self._handles[phys_key] = (identity, dev, stop, thread)
                got_first.wait(timeout=FIRST_OPEN_WAIT_SECONDS)
            with self._lock:
                sample = self._value.get(phys_key)
            now = time.monotonic()
            if (sample is not None and math.isfinite(now) and math.isfinite(sample[2])
                    and 0 <= now - sample[2] <= FRESH_SECONDS):
                level, charging, _, measured_utc = sample
                queried_utc = datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")
                status = DeviceStatus(
                    key=f"{self.name}:{physical}",
                    name=_display_name(info),
                    level=level,
                    charging=charging,
                    online=True,
                    source=self.name,
                    kind=self.kind,
                    wake_on_input=True,
                    measured_at_utc=measured_utc,
                    queried_at_utc=queried_utc,
                    physical_id=physical,
                    connection_known=True,
                    charging_known=True,
                    verification_level="C",
                    unconfirmed=True,
                )
                self._last[phys_key] = status
                result.append(status)
            elif phys_key in self._last:
                result.append(self._historical(self._last[phys_key]))
            else:
                self._diag.append("listening on FF05:0001 report 0x09; waiting for push")
        for phys_key in list(self._handles):
            if phys_key not in found:
                self._release(phys_key)
        for phys_key in list(self._last):
            if phys_key not in found:
                if not (self._paths.get(phys_key, set()) & present_paths):
                    self._last.pop(phys_key, None)
                    self._paths.pop(phys_key, None)
        self.candidate_count = len(candidates)
        return result

    def diagnostics(self) -> List[str]:
        return list(self._diag)

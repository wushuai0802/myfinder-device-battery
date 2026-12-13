"""Receive-only Incott GHERO / G23 / G24 wireless mouse battery (093A:522C / 622C, #1517).

Evidence: Static disassembly of the official Incott GHERO+G23+G24 driver
(`incott-g23-g24.rar`, SHA-256 `376f5a181aacc3d2479672998134905a6e2165364181a958762adf6dade9d529`,
`_E4773F9044EB47A8A6E26090479827EF`, Grade C pending hardware validation):
- Targets `VID_093A&PID_522C` (2.4G 8K receiver) and `VID_093A&PID_622C` strictly
  when the product string identifies Incott. Generic 522C receivers require the
  exact paired PixArt MI_02 collections reported in #2883 and use a neutral name.
- Opens only the unique `0xFF05:0x0001` collection (`0x4443ab: cmp UsagePage, 0xff05`)
  whose runtime descriptor proves Input Report ID `0x09` is 33 bytes (`0x21`).
- Passively reads 33-byte Input Report `0x09` (`0x44625e` / `0x446298` -> `0x434610`
  -> `0x401524`): `raw[2]` is battery percent (`1..100`, `0` ignored), and `raw[1]`
  is charging status (`0x00` = discharging, `0x01` = charging).
- Zero writes are ever performed (enforced by `hid_guard.PASSIVE_READ_ONLY_PROVIDERS`).
"""
from __future__ import annotations

from dataclasses import replace
from datetime import datetime, timezone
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
MAX_INPUT_LEN = 65
FRESH_SECONDS = 180
READ_LOOP_MS = 200
FIRST_OPEN_WAIT_SECONDS = 0.05
THREAD_JOIN_SECONDS = 0.5


def product_allowed(product_string: object) -> bool:
    """Strictly require an Incott product string on shared PixArt 093A:522C/622C."""
    return isinstance(product_string, str) and "incott" in product_string.strip().casefold()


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


def reports_proven(info: dict) -> bool:
    in_len = info.get("input_report_length")
    sizes = info.get("input_report_sizes")
    return (
        type(in_len) is int
        and INPUT_LEN <= in_len <= MAX_INPUT_LEN
        and isinstance(sizes, dict)
        and sizes.get(str(INPUT_ID)) == INPUT_LEN
    )


def collection_identity(info: dict) -> Tuple[object, ...]:
    return tuple(info.get(key) for key in (
        "path", "vendor_id", "product_id", "physical_id", "usage_page", "usage"))


def _display_name(info: dict) -> str:
    if info.get("product_string") == "Wireless Gaming Mouse":
        return "2.4G 无线鼠标（093A:522C）"
    product = str(info.get("product_string") or "").strip()
    return product or PIDS.get(info.get("product_id"), "Incott Wireless Mouse")


class IncottProvider(Provider):
    name = "incott"
    kind = "mouse"

    def __init__(self):
        self._diag: List[str] = []
        self._last: Dict[str, DeviceStatus] = {}
        self._paths: Dict[str, set] = {}
        self._handles: Dict[str, Tuple[Tuple[object, ...], object, threading.Event, threading.Thread]] = {}
        self._value: Dict[str, Tuple[int, bool, float, str]] = {}
        self._gen: Dict[str, int] = {}
        self._next_gen = 0
        self._lock = threading.Lock()
        self._close_errors = 0

    def _pick(self, infos: List[dict]) -> Optional[dict]:
        candidates = [
            d for d in infos
            if d.get("vendor_id") == VID
            and d.get("product_id") in PIDS
            and (d.get("usage_page"), d.get("usage")) == COLLECTION
        ]
        proven = [d for d in candidates if product_allowed(d.get("product_string")) and reports_proven(d)]
        if not proven and len(candidates) == 2:
            parent = candidates[0].get("physical_id")
            if (isinstance(parent, str) and parent and not parent.startswith("collection:")
                    and all(d.get("physical_id") == parent and d.get("path")
                            and d.get("product_id") == 0x522C and d.get("interface_number") == 2
                            and d.get("manufacturer_string") == "PIXART"
                            and d.get("product_string") == "Wireless Gaming Mouse"
                            and d.get("input_report_length") == d.get("output_report_length") == 33
                            for d in candidates)
                    and candidates[0]["path"] != candidates[1]["path"]):
                for sibling, target in (candidates, candidates[::-1]):
                    if (sibling.get("input_report_sizes") == sibling.get("output_report_sizes") == {"8": 33}
                            and sibling.get("feature_report_length") == 0
                            and target.get("input_report_sizes") == target.get("output_report_sizes") == {"9": 33}
                            and target.get("feature_report_length") == 9 and target.get("feature_report_sizes") == {"9": 9}):
                        return target
        if len(proven) == 1 and proven[0].get("path"):
            return proven[0]
        if len(candidates) == 1 and product_allowed(candidates[0].get("product_string")) and not proven:
            self._diag.append("input report 09 length unproven"
                              + report_proof_summary(candidates[0], "input", include_declared=True)
                              + "; not opened")
        else:
            self._diag.append("Incott FF05:0001 passive collection missing or ambiguous; not opened")
        return None

    def _start_reader(self, physical: str, dev, read_len: int) -> Tuple[threading.Event, threading.Thread, threading.Event]:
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
                    except OSError:
                        return
                    if raw and not stop.is_set():
                        parsed = parse_battery(bytes(raw))
                        if parsed is not None:
                            level, charging = parsed
                            measured_utc = datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")
                            with self._lock:
                                if not stop.is_set() and self._gen.get(physical) == gen:
                                    self._value[physical] = (level, charging, time.monotonic(), measured_utc)
                                    got_first.set()
            finally:
                try:
                    dev.close()
                except OSError:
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
            inventory = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("enumeration failed; retaining history")
            return [self._historical(s) for s in self._last.values()]
        groups: Dict[str, List[dict]] = {}
        candidates = set()
        present_paths = set()
        for info in inventory:
            if (info.get("vendor_id") != VID
                    or info.get("product_id") not in PIDS):
                continue
            present_paths.add(info.get("path"))
            if product_allowed(info.get("product_string")):
                candidates.add(info["product_id"])
            physical = info.get("physical_id", "")
            if not isinstance(physical, str) or not physical or physical.startswith("collection:"):
                self._diag.append("USB parent unproven; not opened")
                continue
            groups.setdefault(physical, []).append(info)
        result: List[DeviceStatus] = []
        found = set()
        for physical, infos in groups.items():
            found.add(physical)
            self._paths[physical] = {i.get("path") for i in infos}
            info = self._pick(infos)
            if info is None:
                self._release(physical)
                if physical in self._last and any(product_allowed(i.get("product_string")) for i in infos):
                    result.append(self._historical(self._last[physical]))
                else:
                    self._last.pop(physical, None)
                continue
            candidates.add(info["product_id"])
            identity = collection_identity(info)
            handle_entry = self._handles.get(physical)
            if handle_entry is None or handle_entry[0] != identity or not handle_entry[3].is_alive():
                self._release(physical)
                try:
                    dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
                    try:
                        dev.open_path(info["path"])
                    except (OSError, ValueError):
                        try:
                            dev.close()
                        except OSError:
                            self._close_errors += 1
                        raise
                except (OSError, ValueError, RuntimeError):
                    self._diag.append("passive input open failed; no new measurement")
                    if physical in self._last:
                        result.append(self._historical(self._last[physical]))
                    continue
                stop, thread, got_first = self._start_reader(physical, dev, info["input_report_length"])
                self._handles[physical] = (identity, dev, stop, thread)
                got_first.wait(timeout=FIRST_OPEN_WAIT_SECONDS)
            with self._lock:
                sample = self._value.get(physical)
            now = time.monotonic()
            if sample is not None and now - sample[2] <= FRESH_SECONDS:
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
                self._last[physical] = status
                result.append(status)
            elif physical in self._last:
                result.append(self._historical(self._last[physical]))
            else:
                self._diag.append("listening on FF05:0001 report 0x09; waiting for push")
        for physical in list(self._handles):
            if physical not in found:
                self._release(physical)
        for physical in list(self._last):
            if physical not in found:
                if not (self._paths.get(physical, set()) & present_paths):
                    self._last.pop(physical, None)
                    self._paths.pop(physical, None)
        self.candidate_count = len(candidates)
        return result

    def diagnostics(self) -> List[str]:
        return list(self._diag)

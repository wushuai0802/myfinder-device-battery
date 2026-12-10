"""Receive-only Dareu EH925 Ultra headset battery (260D:2033), OHID push frames (#1420).

Hardware-verified by the community on 2026-12-03 with the DAREU driver stopped
(Grade C): the headset has no active query channel (OHID GetBatteryStatus returns
false and descriptor declares no feature report); firmware autonomously pushes
a 64-byte Input Report 0x02 battery frame every ~30 s on MI_03 (0x008C:0x0001)
alongside a 1.1 s heartbeat:

  heartbeat  02 10 01 00 01 00 ...   (status nibble 0 = idle)
  battery    02 12 01 00 41 00 ...   (status nibble 2 = done, 0x41 = 65%)

A bounded background reader thread keeps the guarded read-only handle open so the
1.1 s heartbeats do not overflow the OS input queue between 30 s battery pushes.
Nothing is ever written (enforced by hid_guard PASSIVE_READ_ONLY_PROVIDERS).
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

VID = 0x260D
PIDS = {0x2033: "Dareu EH925 Ultra"}
INTERFACE = 3
COLLECTION = (0x008C, 0x0001)
INPUT_ID = 0x02
INPUT_LEN = 64
FRAME_TYPE = 0x10      # high nibble of byte 1
FRAME_DONE = 0x02      # low nibble of byte 1
FRESH_SECONDS = 90     # push cadence ~30 s; silence beyond this is stale
READ_LOOP_MS = 200
THREAD_JOIN_SECONDS = 0.5


def parse_battery(raw: object) -> Optional[int]:
    """02 12 01 00 41 -> 65. Byte 2 echoes payload length (1)."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 5:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw[:5]):
            return None
    if (raw[0] != INPUT_ID
            or (raw[1] & 0xF0) != FRAME_TYPE
            or (raw[1] & 0x0F) != FRAME_DONE
            or not 1 <= raw[4] <= 100):
        return None
    return int(raw[4])


def reports_proven(info: dict) -> bool:
    sizes = info.get("input_report_sizes")
    return (
        info.get("input_report_length") == INPUT_LEN
        and isinstance(sizes, dict)
        and sizes.get(str(INPUT_ID)) == INPUT_LEN
    )


def collection_identity(info: dict) -> Tuple[object, ...]:
    return tuple(info.get(key) for key in (
        "path", "vendor_id", "product_id", "physical_id", "usage_page", "usage"))


class DareuHeadsetProvider(Provider):
    name = "dareu_headset"
    kind = "headset"

    def __init__(self):
        self._diag: List[str] = []
        self._last: Dict[str, DeviceStatus] = {}
        self._paths: Dict[str, set] = {}
        self._handles: Dict[str, Tuple[Tuple[object, ...], object, threading.Event, threading.Thread]] = {}
        self._value: Dict[str, Tuple[int, float]] = {}

    def _pick(self, infos: List[dict]) -> Optional[dict]:
        candidates = [
            d for d in infos
            if d.get("vendor_id") == VID
            and d.get("product_id") in PIDS
            and d.get("interface_number") == INTERFACE
            and (d.get("usage_page"), d.get("usage")) == COLLECTION
        ]
        if len(candidates) != 1 or not candidates[0].get("path"):
            self._diag.append("passive input collection missing or ambiguous; not opened")
            return None
        info = candidates[0]
        if not reports_proven(info):
            self._diag.append(
                "input report 02/64 unproven"
                + report_proof_summary(info, "input", include_declared=True)
                + "; not opened"
            )
            return None
        return info

    def _start_reader(self, physical: str, dev) -> Tuple[threading.Event, threading.Thread]:
        stop = threading.Event()

        def loop():
            try:
                while not stop.is_set():
                    try:
                        raw = dev.read(INPUT_LEN, READ_LOOP_MS)
                    except OSError:
                        return
                    if raw:
                        parsed = parse_battery(bytes(raw))
                        if parsed is not None:
                            self._value[physical] = (parsed, time.monotonic())
            finally:
                # Single-owner teardown: only the reader thread closes `dev` once
                # `dev.read()` has returned, preventing any close-during-read race.
                try:
                    dev.close()
                except OSError:
                    self._diag.append("HID handle close failed")

        thread = threading.Thread(target=loop, daemon=True, name=self.name)
        thread.start()
        return stop, thread

    def _release(self, physical: str) -> None:
        entry = self._handles.pop(physical, None)
        if entry is not None:
            _, _dev, stop, thread = entry
            stop.set()
            if thread is not None and thread.is_alive():
                thread.join(timeout=THREAD_JOIN_SECONDS)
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
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("enumeration failed; retaining history")
            return [self._historical(s) for s in self._last.values()]
        groups: Dict[str, List[dict]] = {}
        present_paths = set()
        for info in inventory:
            if info.get("vendor_id") != VID or info.get("product_id") not in PIDS:
                continue
            present_paths.add(info.get("path"))
            physical = info.get("physical_id", "")
            if not isinstance(physical, str) or not physical or physical.startswith("collection:"):
                self._diag.append("USB parent unproven; not opened")
                continue
            groups.setdefault(physical, []).append(info)
        result: List[DeviceStatus] = []
        found = set()
        for physical, infos in groups.items():
            self._paths[physical] = {d.get("path") for d in infos if d.get("path")}
            info = self._pick(infos)
            value = self._value.get(physical)
            if info is None:
                self._release(physical)
            else:
                identity = collection_identity(info)
                entry = self._handles.get(physical)
                if entry is not None and entry[0] != identity:
                    self._release(physical)
                    entry = None
                if entry is None:
                    try:
                        dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
                        try:
                            dev.open_path(info["path"])
                        except (OSError, ValueError):
                            try:
                                dev.close()
                            except OSError:
                                self._diag.append("HID handle close failed")
                            raise
                        stop, thread = self._start_reader(physical, dev)
                        self._handles[physical] = (identity, dev, stop, thread)
                        self._diag.append("passive reader started")
                    except (OSError, ValueError):
                        self._diag.append("input open failed; retaining last value")
                        self._release(physical)
            if info is not None and value is not None and time.monotonic() - value[1] <= FRESH_SECONDS:
                received = datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")
                status = DeviceStatus(
                    f"{self.name}:{physical}", PIDS[info["product_id"]],
                    value[0], False, True, self.name, kind=self.kind,
                    physical_id=physical, connection_known=True,
                    charging_known=False, verification_level="C",
                    measured_at_utc=received, queried_at_utc=received)
                self._last[physical] = status
                found.add(physical)
                result.append(status)
            elif info is not None:
                # Device present, push not seen yet (~30 s cadence). Report an
                # online, level-unavailable slot so the host keeps polling.
                received = datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")
                status = DeviceStatus(
                    f"{self.name}:{physical}", PIDS[info["product_id"]],
                    None, False, True, self.name, kind=self.kind,
                    approx=False, physical_id=physical, connection_known=True,
                    charging_known=False, verification_level="C",
                    level_unavailable=True, measured_at_utc=received,
                    queried_at_utc=received)
                found.add(physical)
                result.append(status)
        for physical in list(self._paths):
            if physical in found:
                continue
            if physical in groups or self._paths[physical] & present_paths:
                if physical in self._last:
                    result.append(self._historical(self._last[physical]))
            else:
                self._last.pop(physical, None)
                del self._paths[physical]
        for physical in [p for p in self._handles if p not in groups]:
            self._release(physical)
        return result

    def diagnostics(self) -> List[str]:
        return list(self._diag)

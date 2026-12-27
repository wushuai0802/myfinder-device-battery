"""HyperX Cloud Flight 2 Wireless (03F0:0AC1) passive zero-write battery reader (Grade C).

Protocol facts referenced cleanly from vigil-watt (docs/hardware/brands/hyperx-cf2.md)
and ferloom/Wireless-Device-Battery-Monitor (GPL-3.0, src/drivers/hyperx_flight2.rs;
no upstream code copied), corroborated by user diagnostics (#111, #612, #1421, #2286, #2316):
- Target: 03F0:0AC1, vendor collection FF90:FF00 (64-byte Input reports).
- Strictly read-only / zero writes: the dongle pushes state frames spontaneously
  and takes NO request. Because the dongle emits `45 02 ...` heartbeat frames at
  ~70 Hz, draining only during 60-second polls overflows the Windows HID input ring
  buffer and drops `FB 0A 01` (power-on) and `51 02 <LL>` (reconnect battery) frames
  (#2316/#2286). A lightweight read-only daemon thread keeps the collection open
  and continuously discards `0x45` heartbeats while recording real state updates.
  * `FB 13 00 <LL>` or `51 02 <LL>`: battery percent `0..100`
  * `FB 09 <00|01>`: charging off / on
  * `FB 0A <00|01>`: headset off / on
  * `45 02 ...`: heartbeat frames (~70/s, ignored)
Never calls write() or send_feature_report().
"""
from __future__ import annotations

from dataclasses import dataclass
from datetime import datetime, timezone
import math
import threading
import time
from typing import Dict, List, Optional

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from hid_guard import open_device as open_hid_device
from topology import physical_groups
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x03F0
PIDS = {
    0x0AC1: "HyperX Cloud Flight 2 Wireless",
}
COLLECTION = (0xFF90, 0xFF00)
REPORT_LEN = 64
READ_TIMEOUT_MS = 500
MAX_FAST_FAILS = 10
STALE_SECONDS = 600.0
CACHE_STALE_SECONDS = 600.0
FIRST_LISTEN_S = 0.12
MAX_HEARTBEAT_COUNT = 1_000_000


def _now_utc() -> str:
    return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")


@dataclass
class _HeadsetState:
    level: Optional[int] = None
    charging: bool = False
    charging_known: bool = False
    off: bool = False
    measured_at: Optional[str] = None
    measured_monotonic: Optional[float] = None
    heartbeats: int = 0


def apply_pushed_frame(
    state: _HeadsetState,
    raw: object,
    now_utc: Optional[str] = None,
    *,
    now_monotonic: Optional[float] = None,
) -> bool:
    """Fold one pushed 64-byte HID frame into `state`. Returns True if battery/power updated."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 3:
        return False
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return False
    buf = bytes(raw)
    if buf[0] == 0x45:
        return False
    mono = time.monotonic() if now_monotonic is None else now_monotonic
    if len(buf) >= 4 and buf[0] == 0xFB and buf[1] == 0x13 and buf[3] <= 100:
        state.level = buf[3]
        state.off = False
        state.measured_at = now_utc or _now_utc()
        state.measured_monotonic = mono if isinstance(mono, (int, float)) and math.isfinite(mono) else None
        return True
    if buf[0] == 0x51 and buf[1] == 0x02 and buf[2] <= 100:
        state.level = buf[2]
        state.off = False
        state.measured_at = now_utc or _now_utc()
        state.measured_monotonic = mono if isinstance(mono, (int, float)) and math.isfinite(mono) else None
        return True
    if buf[0] == 0xFB and buf[1] == 0x09 and buf[2] in (0, 1):
        state.charging = (buf[2] == 1)
        state.charging_known = True
        return True
    if buf[0] == 0xFB and buf[1] == 0x0A and buf[2] in (0, 1):
        state.off = (buf[2] == 0)
        return True
    return False


class _ListenerSlot:
    """One background read-only HID drain thread bound to one active dongle path."""

    def __init__(self, provider_name: str, path, state: _HeadsetState, lock: threading.Lock):
        self.provider_name = provider_name
        self.path = path
        self.state = state
        self.lock = lock
        self.stop_event = threading.Event()
        self.first_update = threading.Event()
        self.last_seen = time.monotonic()
        self.alive = False
        self.error: Optional[str] = None
        self._thread: Optional[threading.Thread] = None

    def start(self) -> None:
        self.alive = True
        self._thread = threading.Thread(
            target=self._run,
            name="hyperx-flight2-listen",
            daemon=True,
        )
        self._thread.start()

    def touch(self) -> None:
        self.last_seen = time.monotonic()

    def stop(self) -> None:
        self.stop_event.set()

    def _run(self) -> None:
        dev = None
        try:
            dev = open_hid_device(self.provider_name, allowed_paths=(self.path,))
            dev.open_path(self.path)
            fast_fails = 0
            while not self.stop_event.is_set():
                now = time.monotonic()
                if not math.isfinite(now) or (now - self.last_seen) >= STALE_SECONDS:
                    break
                started = now
                try:
                    raw = dev.read(REPORT_LEN, READ_TIMEOUT_MS)
                except (OSError, ValueError):
                    self.error = "HyperX Flight 2 HID read failed"
                    break
                if isinstance(raw, (bytes, bytearray, list, tuple)) and raw:
                    fast_fails = 0
                    if raw[0] == 0x45:
                        with self.lock:
                            if self.state.heartbeats < MAX_HEARTBEAT_COUNT:
                                self.state.heartbeats += 1
                    else:
                        try:
                            with self.lock:
                                updated = apply_pushed_frame(self.state, raw)
                        except (OSError, ValueError, TypeError):
                            self.error = "HyperX Flight 2 frame parse failed"
                            updated = False
                        if updated:
                            self.first_update.set()
                else:
                    ended = time.monotonic()
                    elapsed_ms = (ended - started) * 1000.0 if math.isfinite(ended) else 0.0
                    if elapsed_ms < READ_TIMEOUT_MS * 0.25:
                        fast_fails += 1
                        if fast_fails >= MAX_FAST_FAILS:
                            self.error = "read stopped: repeated empty fast returns"
                            break
                        self.stop_event.wait(0.05)
                    else:
                        fast_fails = 0
        except (OSError, ValueError):
            self.error = "HyperX Flight 2 HID open failed"
        finally:
            self.alive = False
            self.first_update.set()
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self.error = self.error or "HyperX Flight 2 HID close failed"


class HyperxFlight2Provider(Provider):
    name = "hyperx_flight2"

    def __init__(self):
        self._diag: List[str] = []
        self._lock = threading.Lock()
        self._slots: Dict[str, _ListenerSlot] = {}
        self._states: Dict[str, _HeadsetState] = {}

    def _stop_key(self, physical: str):
        slot = self._slots.pop(physical, None)
        if slot is not None:
            slot.stop()

    def close(self) -> None:
        for key in list(self._slots):
            self._stop_key(key)

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            infos = [
                d for d in hidlist.enumerate(VID)
                if isinstance(d, dict)
                and type(d.get("product_id")) is int
                and d["product_id"] in PIDS
            ]
        except (OSError, ValueError):  # pragma: no cover
            self._diag.append("HyperX Flight 2 enumeration failed")
            return []
        groups = physical_groups(infos)
        for stale in list(self._slots):
            if stale not in groups:
                self._stop_key(stale)
                with self._lock:
                    self._states.pop(stale, None)

        out: List[DeviceStatus] = []
        for physical, group in groups.items():
            candidates = [
                d for d in group
                if isinstance(d, dict)
                and type(d.get("usage_page")) is int and type(d.get("usage")) is int
                and (d["usage_page"], d["usage"]) == COLLECTION
                and type(d.get("input_report_length")) is int and d["input_report_length"] == REPORT_LEN
                and isinstance(d.get("path"), (bytes, str)) and bool(d["path"])
                and (b"\0" if isinstance(d["path"], bytes) else "\0") not in d["path"]
            ]
            if len(candidates) != 1:
                self._diag.append("03F0:0AC1 FF90:FF00 64B collection not uniquely present")
                continue
            path = candidates[0]["path"]
            with self._lock:
                state = self._states.setdefault(physical, _HeadsetState())
            slot = self._slots.get(physical)
            if slot is None or slot.path != path or not slot.alive:
                if slot is not None and slot.error:
                    self._diag.append(slot.error)
                self._stop_key(physical)
                slot = _ListenerSlot(self.name, path, state, self._lock)
                self._slots[physical] = slot
                slot.start()
                slot.first_update.wait(FIRST_LISTEN_S)
            else:
                slot.touch()
            if slot.error:
                self._diag.append(slot.error)

            with self._lock:
                snap_off = state.off
                snap_level = state.level
                snap_charging = state.charging
                snap_charging_known = state.charging_known
                snap_measured = state.measured_at
                snap_measured_mono = state.measured_monotonic
                snap_heartbeats = state.heartbeats

            if snap_off:
                out.append(DeviceStatus(
                    f"hyperx_flight2:{physical}", PIDS[0x0AC1], None, False, False, self.name,
                    kind="headset", connection_known=True, charging_known=False,
                    physical_id=physical, verification_level="C", level_unavailable=True,
                ))
            elif snap_level is not None:
                now_mono = time.monotonic()
                is_cached = (
                    snap_measured_mono is None
                    or not math.isfinite(now_mono)
                    or not math.isfinite(snap_measured_mono)
                    or (now_mono - snap_measured_mono) < 0
                    or (now_mono - snap_measured_mono) >= CACHE_STALE_SECONDS
                )
                if is_cached:
                    self._diag.append("opened; cached battery reading; awaiting headset push")
                out.append(DeviceStatus(
                    f"hyperx_flight2:{physical}", PIDS[0x0AC1], snap_level, snap_charging, True,
                    self.name, kind="headset", measured_at_utc=snap_measured,
                    cached=is_cached, wake_on_input=is_cached,
                    connection_known=not is_cached, charging_known=(snap_charging_known and not is_cached),
                    physical_id=physical, verification_level="C",
                ))
            elif not slot.error:
                if snap_heartbeats > 0:
                    self._diag.append("opened; receiving dongle heartbeats; awaiting headset battery push")
                else:
                    self._diag.append("opened; listening passively; awaiting headset battery push")
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

"""Per-receiver rate gating and exponential failure backoff for sensitive dongles.

Clean-room Python implementation inspired by BatteryHub v2.6 (GPL-3.0,
`ferloom/Wireless-Device-Battery-Monitor`, `src/drivers/gate.rs`):
- Sensitive wireless headset receivers (e.g. Razer Barracuda X 1532:0550/0552,
  HyperX Cloud Stinger Core) can drop audio or lose their radio link when
  polled too frequently or immediately on hot-plug.
- Enforces:
  1. Hot-plug settle window (`HOTPLUG_SETTLE_SECONDS = 15s`) for receivers that
     appear after the startup window (`STARTUP_WINDOW_SECONDS = 30s`).
  2. Minimum query interval (`MIN_INTERVAL_SECONDS = 60s`) after any valid reply,
     reusing the last valid reading with its original `measured_at_utc` in between.
  3. Exponential failure backoff (`120s -> 240s -> 300s`), marking the first
     consecutive failure after a valid reading as asleep (`online=False`,
     `cached=True`, `wake_on_input=True`) and the second+ failure as offline.
  4. Automatic slot reset when a receiver has been absent for > `150s`.
"""
from __future__ import annotations

from dataclasses import dataclass, replace
from datetime import datetime, timezone
import math
import threading
import time
from typing import Callable, Dict, Optional, Tuple

from providers.base import DeviceStatus

MIN_INTERVAL_SECONDS = 60.0
HOTPLUG_SETTLE_SECONDS = 15.0
STARTUP_WINDOW_SECONDS = 30.0
BACKOFF_BASE_SECONDS = 120.0
BACKOFF_MAX_SECONDS = 300.0
GONE_RESET_SECONDS = 150.0
MAX_SLOTS = 256


def _utcnow_iso() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")


@dataclass
class _GateSlot:
    seen: float
    next_at: float
    failures: int = 0
    in_flight: bool = False
    good: Optional[DeviceStatus] = None
    shown: Optional[DeviceStatus] = None


def _finite_nonneg(value: object, default: float) -> float:
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        return default
    num = float(value)
    return num if math.isfinite(num) and num >= 0.0 else default


class ReceiverRateGate:
    """Thread-safe per-receiver query rate limiter and failure backoff gate."""

    def __init__(
        self,
        *,
        clock: Callable[[], float] = time.monotonic,
        min_interval: float = MIN_INTERVAL_SECONDS,
        settle_seconds: float = HOTPLUG_SETTLE_SECONDS,
        startup_window: float = STARTUP_WINDOW_SECONDS,
        backoff_base: float = BACKOFF_BASE_SECONDS,
        backoff_max: float = BACKOFF_MAX_SECONDS,
        gone_reset: float = GONE_RESET_SECONDS,
    ) -> None:
        self._clock = clock
        self._min_interval = _finite_nonneg(min_interval, MIN_INTERVAL_SECONDS)
        self._settle_seconds = _finite_nonneg(settle_seconds, HOTPLUG_SETTLE_SECONDS)
        self._startup_window = _finite_nonneg(startup_window, STARTUP_WINDOW_SECONDS)
        self._backoff_base = _finite_nonneg(backoff_base, BACKOFF_BASE_SECONDS)
        self._backoff_max = max(self._backoff_base, _finite_nonneg(backoff_max, BACKOFF_MAX_SECONDS))
        self._gone_reset = _finite_nonneg(gone_reset, GONE_RESET_SECONDS)
        self._lock = threading.Lock()
        self._started: Optional[float] = None
        self._slots: Dict[str, _GateSlot] = {}

    def _now(self, now: Optional[float]) -> float:
        raw = self._clock() if now is None else now
        if isinstance(raw, bool) or not isinstance(raw, (int, float)):
            return float(time.monotonic())
        value = float(raw)
        return value if math.isfinite(value) else float(time.monotonic())

    def _prune_stale_locked(self, t: float, *, keep_key: Optional[str] = None) -> None:
        stale = [
            k for k, s in self._slots.items()
            if k != keep_key and not s.in_flight and (t - s.seen) > self._gone_reset
        ]
        for k in stale:
            self._slots.pop(k, None)
        while len(self._slots) >= MAX_SLOTS:
            evictable = [
                (s.seen, k) for k, s in self._slots.items()
                if k != keep_key and not s.in_flight
            ]
            if not evictable:
                break
            _, oldest_key = min(evictable)
            self._slots.pop(oldest_key, None)

    def should_query(self, key: str, *, now: Optional[float] = None) -> Tuple[bool, Optional[DeviceStatus]]:
        """Check whether `key` may query hardware now.

        Returns `(True, None)` when hardware may be queried, or `(False, cached)`
        when the gate holds the receiver (returning `None` while settling).
        """
        t = self._now(now)
        with self._lock:
            if self._started is None or t < self._started:
                self._started = t
            slot = self._slots.get(key)
            if slot is None:
                self._prune_stale_locked(t, keep_key=key)
                wait = self._settle_seconds if (t - self._started) > self._startup_window else 0.0
                slot = _GateSlot(seen=t, next_at=t + wait)
                self._slots[key] = slot
            elif not slot.in_flight and t < slot.seen:
                # Guard against clock rollback: re-anchor deadline so receiver is not locked out.
                slot.next_at = min(slot.next_at, t)
            elif not slot.in_flight and (t - slot.seen) > self._gone_reset:
                # Receiver was unplugged (or poll gap > gone_reset): reset cleanly and query now.
                slot = _GateSlot(seen=t, next_at=t)
                self._slots[key] = slot
            slot.seen = t
            if slot.in_flight or t < slot.next_at:
                return False, slot.shown
            slot.in_flight = True
            return True, None

    def release_in_flight(self, key: str) -> None:
        """Clear in_flight reservation if a caller aborts before calling record_result."""
        with self._lock:
            slot = self._slots.get(key)
            if slot is not None:
                slot.in_flight = False

    def has_good_reading(self, key: str) -> bool:
        with self._lock:
            slot = self._slots.get(key)
            return slot is not None and slot.good is not None

    def record_result(
        self,
        key: str,
        status: Optional[DeviceStatus],
        *,
        off: Optional[DeviceStatus] = None,
        now: Optional[float] = None,
    ) -> Optional[DeviceStatus]:
        """Record the outcome of one hardware query and return the status to display."""
        t = self._now(now)
        with self._lock:
            if self._started is None or t < self._started:
                self._started = t
            slot = self._slots.get(key)
            if slot is None:
                self._prune_stale_locked(t, keep_key=key)
                slot = _GateSlot(seen=t, next_at=t)
                self._slots[key] = slot
            slot.seen = t
            slot.in_flight = False
            if status is not None:
                slot.failures = 0
                slot.next_at = t + self._min_interval
                stamped = status
                if not stamped.measured_at_utc:
                    ts = _utcnow_iso()
                    stamped = replace(
                        stamped,
                        measured_at_utc=ts,
                        queried_at_utc=stamped.queried_at_utc or ts,
                    )
                if stamped.online and stamped.level is not None:
                    slot.good = stamped
                slot.shown = replace(stamped, cached=True)
                return stamped

            slot.failures += 1
            shift = min(slot.failures - 1, 4)
            wait = min(self._backoff_base * (1 << shift), self._backoff_max)
            slot.next_at = t + wait
            if slot.failures == 1 and slot.good is not None:
                shown: Optional[DeviceStatus] = replace(
                    slot.good,
                    online=False,
                    cached=True,
                    wake_on_input=True,
                    connection_known=False,
                )
            else:
                shown = off
            slot.shown = shown
            return shown

    def run(
        self,
        key: str,
        query_fn: Callable[[], Optional[DeviceStatus]],
        *,
        off: Optional[DeviceStatus] = None,
        now: Optional[float] = None,
    ) -> Optional[DeviceStatus]:
        """Run `query_fn` outside the lock only when permitted by the gate."""
        allowed, cached = self.should_query(key, now=now)
        if not allowed:
            return cached
        try:
            answer = query_fn()
        except BaseException:
            self.release_in_flight(key)
            raise
        return self.record_result(key, answer, off=off, now=now)

    def reset(self, key: Optional[str] = None) -> None:
        with self._lock:
            if key is None:
                self._slots.clear()
                self._started = None
            else:
                self._slots.pop(key, None)

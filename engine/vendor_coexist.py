"""Coexistence with vendor software for read-only battery queries (#3416).

Before, any reader whose vendor tool was running skipped the device for as long as the tool
ran (often: forever, since the tools start with Windows). That is far stricter than needed:
a documented read-only battery query cannot harm the hardware, at worst it competes with the
vendor tool for a reply. The policy is therefore per lane and per unit:

* Passive listen-only readers never stand aside (they send nothing).
* Read-only battery queries run next to the vendor tool. A unit whose read fails while the
  tool runs backs off (2 min doubling to 30 min); three such failures in a row quarantine
  it until the tool exits. One good read clears the record.
* A reader with a documented disruption hazard (e.g. a receiver link reset) stands aside by
  default.
* The user can override either default per device (``allowReadWithVendorApp``): True reads
  even next to the tool (backoff/quarantine still apply), False always stands aside.
* Write/control lanes (DPI, set_control) are not decided here: they always stand aside.

State lives in the long-lived reader child, keyed by a provider scope and the unit's raw
physical id; overrides arrive keyed by the public physical or device id.
"""
from __future__ import annotations

from dataclasses import dataclass
import hashlib
import threading
import time
from typing import Callable, Dict, Iterable, Mapping, Optional

BACKOFF_FIRST_SECONDS = 120.0
BACKOFF_MAX_SECONDS = 1800.0
QUARANTINE_AFTER = 3
MAX_OVERRIDES = 64
MAX_UNITS = 256

_lock = threading.Lock()
_overrides: Dict[str, bool] = {}
_units: Dict[str, "_Unit"] = {}


@dataclass
class _Unit:
    failures: int = 0
    until: float = 0.0
    quarantined: bool = False


@dataclass(frozen=True)
class Decision:
    stand_aside: bool
    contended: bool          # the vendor tool is running and the read goes ahead anyway
    reason: str = ""


def public_id(key: object) -> str:
    """Same projection as server.public_id (kept here to avoid an import cycle)."""
    return "device-" + hashlib.sha256(str(key).encode("utf-8")).hexdigest()[:24]


def _valid_id(value: object) -> bool:
    return (isinstance(value, str) and len(value) == 31 and value.startswith("device-")
            and all(c in "0123456789abcdef" for c in value[7:]))


def sanitize_overrides(raw: object) -> Dict[str, bool]:
    """{public id: bool}, bounded; anything malformed is dropped."""
    out: Dict[str, bool] = {}
    if isinstance(raw, Mapping):
        for key, value in raw.items():
            if len(out) >= MAX_OVERRIDES:
                break
            if _valid_id(key) and isinstance(value, bool):
                out[key] = value
    return out


def set_overrides(raw: object) -> None:
    clean = sanitize_overrides(raw)
    with _lock:
        _overrides.clear()
        _overrides.update(clean)


def overrides() -> Dict[str, bool]:
    with _lock:
        return dict(_overrides)


def _override_for(physical: object, device_keys: Iterable[object] = ()) -> Optional[bool]:
    ids = []
    if isinstance(physical, str) and physical:
        ids.append(public_id(physical))
    ids.extend(public_id(k) for k in device_keys if isinstance(k, str) and k)
    with _lock:
        for pid in ids:
            if pid in _overrides:
                return _overrides[pid]
    return None


def _unit_key(scope: str, physical: object) -> str:
    return f"{scope}|{physical if isinstance(physical, str) else ''}"


def decide(scope: str, physical: object, vendor_running: bool, *, passive: bool = False,
           hazard: bool = False, device_keys: Iterable[object] = (),
           clock: Callable[[], float] = time.monotonic) -> Decision:
    """Whether a read-only poll of one unit should stand aside for a running vendor tool."""
    key = _unit_key(scope, physical)
    if not vendor_running:
        with _lock:
            _units.pop(key, None)      # the conflict ended with the tool
        return Decision(False, False)
    if passive:
        return Decision(False, False, "passive listener never stands aside")
    user = _override_for(physical, device_keys)
    if user is False:
        return Decision(True, False, "user chose to stand aside for vendor software")
    if hazard and user is not True:
        return Decision(True, False, "vendor software running; stepping aside (documented conflict)")
    now = clock()
    with _lock:
        unit = _units.get(key)
        if unit is not None and unit.quarantined:
            return Decision(True, False, "vendor software running; stepping aside (quarantined after repeated conflicts)")
        if unit is not None and now < unit.until:
            return Decision(True, False, "vendor software running; stepping aside (conflict backoff)")
    return Decision(False, True, "vendor software running; reading with conflict backoff")


def record(scope: str, physical: object, decision: Decision, success: bool,
           clock: Callable[[], float] = time.monotonic) -> None:
    """Feed the outcome of a contended read back into the backoff/quarantine state."""
    if not decision.contended:
        return
    key = _unit_key(scope, physical)
    with _lock:
        if success:
            _units.pop(key, None)
            return
        if len(_units) >= MAX_UNITS and key not in _units:
            _units.pop(next(iter(_units)))
        unit = _units.setdefault(key, _Unit())
        unit.failures += 1
        unit.until = clock() + min(BACKOFF_MAX_SECONDS, BACKOFF_FIRST_SECONDS * 2 ** (unit.failures - 1))
        unit.quarantined = unit.failures >= QUARANTINE_AFTER


def reset() -> None:
    """Tests only: forget overrides and conflict state."""
    with _lock:
        _overrides.clear()
        _units.clear()

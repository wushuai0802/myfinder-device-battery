"""Per-device read memory: the trial policy for families with several reads.

Adopted from BrimDeck's device-read policy (Apache-2.0, MoFeng2223/BrimDeck,
docs/zh-CN/devices.md "读取方式与安全"), reimplemented here:

* a device seen for the first time tries its family's reads in order, for at
  most ``MAX_TRIAL_ROUNDS`` polls; the first read that yields a reading is
  remembered and from then on is the only one sent;
* a read that ends in an I/O anomaly is retired for that device; once
  ``MAX_ANOMALIES`` reads are retired, the device is not read again;
* a remembered read that stays silent for ``STALE_POLLS`` polls is forgotten
  once, so the trial can run again (firmware updates change answers);
* a device that never answered its trial is not abandoned: every
  ``RETRY_POLLS`` polls it gets one more trial round;
* the user can switch reading off per device (``disable``);
* a device matched only by a whole-vendor probe is quarantined after
  ``PROBE_QUARANTINE_ANOMALIES`` I/O anomalies: nothing is sent to it again,
  not even on a forced refresh, until the user re-enables it (``disable(False)``).

``snapshot``/``restore`` carry the whole state: the engine manager keeps the
authoritative copy, hands it to the reader child with every families query and
merges the child's result back; the host persists it as family-memory.json.
"""
from __future__ import annotations

from dataclasses import dataclass, field
import threading
from typing import Dict, List, Optional, Set, Tuple

MAX_TRIAL_ROUNDS = 3
MAX_ANOMALIES = 2
MAX_WORKING_ANOMALIES = 3
STALE_POLLS = 40
RETRY_POLLS = 3   # after an unanswered trial, wait this many polls and try one more round
MAX_DEVICES = 512
MAX_RETIRED = 64
MAX_FAMILY_ID_LEN = 64
MAX_DEVICE_KEY_LEN = 128
MAX_READ_NAME_LEN = 64
PROBE_QUARANTINE_ANOMALIES = 2


@dataclass
class DeviceMemory:
    working: Optional[str] = None
    rounds: int = 0
    retired: Set[str] = field(default_factory=set)
    silent_polls: int = 0
    relearned: bool = False
    disabled: bool = False
    working_anomalies: int = 0
    probe_anomalies: int = 0
    quarantined: bool = False


def _bounded(value, limit: int) -> int:
    # Persisted by the host: anything that is not a small non-negative int is 0.
    return min(limit, value) if isinstance(value, int) and not isinstance(value, bool) and value > 0 else 0


def _valid_token(value, limit: int, *, forbid_pipe: bool = False) -> bool:
    if not isinstance(value, str) or not (0 < len(value) <= limit):
        return False
    if forbid_pipe and "|" in value:
        return False
    return not any(ord(c) < 32 or ord(c) == 127 for c in value)


class ReadMemory:
    def __init__(self):
        self._lock = threading.RLock()
        self._devices: Dict[Tuple[str, str], DeviceMemory] = {}

    def _evict_if_full(self) -> None:
        if len(self._devices) < MAX_DEVICES:
            return
        victim = next((k for k, v in self._devices.items() if not v.disabled and not v.quarantined), None)
        if victim is None:
            victim = next(iter(self._devices))
        del self._devices[victim]

    def entry(self, family_id: str, device_key: str) -> DeviceMemory:
        with self._lock:
            key = (family_id, device_key)
            existing = self._devices.get(key)
            if existing is not None:
                return existing
            self._evict_if_full()
            created = DeviceMemory()
            self._devices[key] = created
            return created

    def plan(self, family_id: str, device_key: str, read_names: List[str], force: bool = False, *, allow_retire_recovery: bool = False) -> List[str]:
        """Reads to try this poll, in order. Empty: send nothing."""
        valid_names = list(dict.fromkeys(
            name for name in (read_names or ()) if _valid_token(name, MAX_READ_NAME_LEN)
        ))
        if not valid_names:
            return []
        with self._lock:
            memory = self.entry(family_id, device_key)
            # Persisted state can name reads a newer family file no longer has.
            memory.retired &= set(valid_names)
            if memory.working not in valid_names:
                memory.working = None
            if memory.disabled or memory.quarantined:
                return []
            all_retired = (len(memory.retired) >= MAX_ANOMALIES
                           or not any(name not in memory.retired for name in valid_names))
            if all_retired:
                if memory.probe_anomalies:
                    memory.quarantined = True
                    return []
                if not (force and allow_retire_recovery):
                    return []
                memory.retired.clear()
                memory.working = None
                memory.working_anomalies = 0
                memory.rounds = MAX_TRIAL_ROUNDS - 1
                memory.silent_polls = 0
            if memory.working is not None and memory.working not in memory.retired:
                return [memory.working]
            if memory.rounds >= MAX_TRIAL_ROUNDS:
                # Never give up for good: a receiver whose mouse was off, or a passive
                # read of a device that only reports while in use, gets another trial.
                if force:
                    memory.rounds, memory.silent_polls = MAX_TRIAL_ROUNDS - 1, 0
                else:
                    memory.silent_polls += 1
                    if memory.silent_polls < RETRY_POLLS:
                        return []
                    memory.rounds, memory.silent_polls = MAX_TRIAL_ROUNDS - 1, 0
            memory.rounds += 1
            return [name for name in valid_names if name not in memory.retired]

    def record(self, family_id: str, device_key: str, read_name: str, outcome_kind: str, *, probe: bool = False):
        if not _valid_token(read_name, MAX_READ_NAME_LEN):
            return
        with self._lock:
            memory = self.entry(family_id, device_key)
            if outcome_kind == "anomaly" and probe:
                memory.probe_anomalies = min(PROBE_QUARANTINE_ANOMALIES, memory.probe_anomalies + 1)
                if memory.probe_anomalies >= PROBE_QUARANTINE_ANOMALIES:
                    memory.quarantined = True
            elif outcome_kind == "reading" and probe:
                memory.probe_anomalies = 0
            if outcome_kind == "anomaly":
                if memory.working == read_name:
                    memory.working_anomalies += 1
                    if memory.working_anomalies < MAX_WORKING_ANOMALIES:
                        return
                    memory.working = None
                    memory.working_anomalies = 0
                if read_name in memory.retired or len(memory.retired) < MAX_RETIRED:
                    memory.retired.add(read_name)
                return
            if outcome_kind in ("reading", "asleep"):
                memory.working = read_name
                memory.silent_polls = 0
                memory.working_anomalies = 0
                return
            if memory.working == read_name:
                memory.silent_polls += 1
                if memory.silent_polls >= STALE_POLLS and not memory.relearned:
                    memory.working_anomalies = 0
                    memory.working, memory.rounds, memory.silent_polls, memory.relearned = None, 0, 0, True

    def disable(self, family_id: str, device_key: str, disabled: bool = True):
        with self._lock:
            memory = self.entry(family_id, device_key)
            memory.disabled = bool(disabled)
            if not disabled:
                # The user's explicit re-enable is the override for a probe quarantine.
                if memory.quarantined or memory.probe_anomalies:
                    memory.retired.clear()
                    memory.rounds = memory.working_anomalies = 0
                memory.quarantined = False
                memory.probe_anomalies = 0

    def quarantined(self, family_id: str, device_key: str) -> bool:
        with self._lock:
            memory = self._devices.get((family_id, device_key))
            return bool(memory is not None and memory.quarantined)

    def snapshot(self) -> dict:
        with self._lock:
            return {f"{f}|{d}": {"working": m.working, "rounds": m.rounds, "retired": sorted(m.retired),
                                 **({"workingAnomalies": m.working_anomalies} if m.working_anomalies else {}),
                                 **({"probeAnomalies": m.probe_anomalies} if m.probe_anomalies else {}),
                                 **({"quarantined": True} if m.quarantined else {}),
                                 "silentPolls": m.silent_polls, "relearned": m.relearned, "disabled": m.disabled}
                    for (f, d), m in self._devices.items()}

    def restore(self, data: dict):
        if not isinstance(data, dict):
            return
        with self._lock:
            for key, value in data.items():
                if not isinstance(key, str) or not isinstance(value, dict):
                    continue
                family_id, sep, device_key = key.partition("|")
                if (sep != "|"
                        or not _valid_token(family_id, MAX_FAMILY_ID_LEN, forbid_pipe=True)
                        or not _valid_token(device_key, MAX_DEVICE_KEY_LEN)):
                    continue
                pair = (family_id, device_key)
                if pair not in self._devices and len(self._devices) >= MAX_DEVICES:
                    break
                raw_working = value.get("working")
                working = raw_working if _valid_token(raw_working, MAX_READ_NAME_LEN) else None
                raw_retired = value.get("retired")
                retired: Set[str] = set()
                if isinstance(raw_retired, list):
                    for item in raw_retired:
                        if _valid_token(item, MAX_READ_NAME_LEN):
                            retired.add(item)
                            if len(retired) >= MAX_RETIRED:
                                break
                self._devices[pair] = DeviceMemory(
                    working=working,
                    working_anomalies=_bounded(value.get("workingAnomalies"), MAX_WORKING_ANOMALIES - 1) if working else 0,
                    rounds=_bounded(value.get("rounds"), MAX_TRIAL_ROUNDS),
                    silent_polls=_bounded(value.get("silentPolls"), STALE_POLLS),
                    retired=retired,
                    relearned=value.get("relearned") is True,
                    disabled=value.get("disabled") is True,
                    probe_anomalies=_bounded(value.get("probeAnomalies"), PROBE_QUARANTINE_ANOMALIES),
                    quarantined=(value.get("quarantined") is True or
                                 _bounded(value.get("probeAnomalies"), PROBE_QUARANTINE_ANOMALIES)
                                 >= PROBE_QUARANTINE_ANOMALIES),
                )

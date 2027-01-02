"""Architecture v2: one provider that runs every declarative device family.

Families are data (``engine/families``). This provider groups collections by
physical device, lets ``families.select`` pick the single proven collection per
family, applies the per-device read memory and the vendor-software stand-aside,
and turns replies into ``DeviceStatus`` rows (level C unless the family says
otherwise). It sends nothing to a collection no family selected.
"""
from __future__ import annotations

from dataclasses import replace
from datetime import datetime, timezone
import time

import families
from families import controls as controls_framework, dpi as dpi_framework, processes, runner
from families.memory import ReadMemory
from families.spec import strip_corrupted_product_prefix
import hid_guard
import vendor_coexist

from . import hidlist
from .base import DeviceStatus, Provider

try:
    import hid
except ImportError:          # pragma: no cover
    hid = None

NAME = "families"
DPI_MAX_FAILURES = 3   # consecutive failed DPI reads before DPI is left alone for this device
# Minimum interval between active queries for radios sensitive to rapid polling.
_ACTIVE_COOLDOWN_SECONDS = {
    ("razer_blackshark_v3_pro_rx", "battery-query"): 60.0,
    ("razer_blackshark_v3_pro_xbox_rx", "battery-query"): 60.0,
    ("razer_blackshark_v3", "battery-query"): 60.0,
    ("razer_blackshark_v3_wired", "battery-query-wired"): 60.0,
    ("razer_blackshark_v3_wired", "battery-query-dongle"): 60.0,
    ("razer_blackshark_v2_hs_rx", "battery-query"): 60.0,
    ("razer_blackshark_v2_hs_wired", "battery-query"): 60.0,
}
_FORCE_UNLOCK_MIN_SECONDS = 30.0
_PRELUDE_COOLDOWN_SECONDS = 120.0
_PRELUDE_FORCE_MIN_SECONDS = 15.0


class FamiliesProvider(Provider):
    name = NAME

    def __init__(self, memory=None, running=processes.running, clock=None):
        self._diag = []
        self.memory = memory or ReadMemory()
        self._running = running
        self._clock = clock
        self.candidate_count = 0
        self._dpi_failures = {}
        self._active_cooldown = {}
        self._cooldown_status = {}
        self._force_unlock_at = {}
        self._prelude_cooldown = {}
        self._force_poll = False

    def _inventory(self):
        # One configuration-manager listing and path parse for all families' vendor ids;
        # each vendor keeps its own hidapi cache/short-retry accounting.
        return hidlist.enumerate_many(families.vendor_ids(), on_error=self._enumeration_failed)

    def _enumeration_failed(self, vid, _error):
        self._diag.append(f"enumeration failed for {vid:04x}: nothing sent")

    def poll(self, force=False):
        use_force = bool(force or self._force_poll)
        self._force_poll = False
        self._diag = []
        self.candidate_count = 0
        if hid is None:
            return []
        groups = {}
        for info in self._inventory():
            physical = info.get("physical_id", "")
            if not physical or physical.startswith("collection:"):
                continue  # uniqueness on one device cannot be proven: send nothing
            groups.setdefault(physical, []).append(info)
        present_units = {families.memory_key(p) for p in groups}
        for key in [k for k in self._active_cooldown if k[1] not in present_units]:
            self._active_cooldown.pop(key, None)
        for key in [k for k in self._cooldown_status if k[1] not in present_units]:
            self._cooldown_status.pop(key, None)
        for key in [k for k in self._force_unlock_at if k[1] not in present_units]:
            self._force_unlock_at.pop(key, None)
        for key in [k for k in self._prelude_cooldown if k[1] not in present_units]:
            self._prelude_cooldown.pop(key, None)
        result = []
        for physical, infos in groups.items():
            chosen, notes = families.select(infos)
            self._diag.extend(notes)
            for family, device, info in chosen:
                self.candidate_count += 1
                status = self._read(family, device, info, physical, force=use_force)
                if status is not None:
                    result.append(status)
        return result

    def _throttled_status(self, family_id, unit, read_name):
        cached = self._cooldown_status.get((family_id, unit))
        return replace(cached[1]) if cached is not None and cached[0] == read_name else None

    def _read(self, family, device, info, physical, force=False):
        """Battery poll of one unit, coexisting with the family's vendor software (#3416).

        Passive listen-only families never stand aside. Active read-only queries run next to
        the vendor tool with per-unit conflict backoff/auto-quarantine and the per-device
        user override (allowReadWithVendorApp). The write/control lane (set_device_dpi)
        keeps standing aside unconditionally."""
        unit = families.memory_key(physical)
        vendor_running = bool(family.stand_aside_for) and bool(self._running(family.stand_aside_for))
        passive = bool(family.reads) and all(r.transport == "listen" for r in family.reads)
        decision = vendor_coexist.decide("families:" + family.id, physical, vendor_running, passive=passive,
                                         device_keys=(f"{NAME}:{family.id}:{physical}",))
        if decision.stand_aside:
            self._cooldown_status.pop((family.id, unit), None)
            self._diag.append(f"{family.id}: {decision.reason}")
            return None
        if decision.contended:
            self._diag.append(f"{family.id}: {decision.reason}")
        read_dpi = getattr(self, "_read_dpi_enabled", True)
        if vendor_running:
            # No extra DPI traffic next to the vendor tool; battery only.
            self._read_dpi_enabled = False
        try:
            status = self._read_unit(family, device, info, physical, force, unit)
        finally:
            self._read_dpi_enabled = read_dpi
        vendor_coexist.record("families:" + family.id, physical, decision,
                              status is not None and status.online and not status.cached)
        return status

    def _read_unit(self, family, device, info, physical, force, unit):
        # device_for returns the listed row itself for an exact match and a generic
        # row for a whole-vendor probe match.
        probed = all(device is not listed for listed in family.devices)
        reads = {r.name: r for r in family.reads}
        if family.id == "xiberia":
            # Keep the legacy read/index and memory keys. Only the exact listed
            # T10 gets the status trial first, falling back to safe battery_556501
            # (55 65 01, which rejects false 55 65 00 64) only when t10_status is silent.
            status_read = reads.pop("t10_status", None)
            if status_read is not None and (
                    device.vendor_id, device.product_id, device.product_string
            ) == (0x36F9, 0xF001, "XIBERIA T10 Wireless"):
                # #4019: on a silent/cold T10 the legacy 55 65 00 00 read answers a
                # constant 55 65 00 64 (false 100%, same as T7 #2259/#2817). Try
                # t10_status first and allow safe battery_556501 only on silence.
                reads = {status_read.name: status_read, **reads}
                legacy = self.memory._devices.get((family.id, families.memory_key(physical)))
                if legacy is not None and (legacy.working == "battery" or "battery" in legacy.retired):
                    # Clean a pre-#4019 memory entry so the status trial starts now
                    # instead of waiting out a back-off earned by the legacy read.
                    legacy.working = None
                    legacy.retired.discard("battery")
                    legacy.rounds = legacy.silent_polls = legacy.working_anomalies = 0
                    self._diag.append("xiberia: T10 legacy battery memory cleared (#4019)")
        now = self._clock() if self._clock else time.monotonic()
        entry = self.memory._devices.get((family.id, unit))
        if entry is not None and entry.quarantined:
            self._diag.append(f"{family.id}: probe device quarantined; nothing sent")
            return None
        if entry is not None and not entry.disabled and entry.working is None:
            for candidate_name in reads:
                if candidate_name in entry.retired:
                    continue
                cooldown = _ACTIVE_COOLDOWN_SECONDS.get((family.id, candidate_name))
                last_at = self._active_cooldown.get((family.id, unit, candidate_name))
                if cooldown is not None and last_at is not None and (now - last_at) < cooldown:
                    # Do not consume MAX_TRIAL_ROUNDS while a candidate active query is cooling down.
                    self._diag.append(f"{family.id}.{candidate_name}: throttled (<{int(cooldown)}s)")
                    return self._throttled_status(family.id, unit, candidate_name)
        allow_force = False
        if force and entry is not None and not entry.disabled:
            needs_unlock = (entry.working is None and entry.rounds >= 3) or (not probed and bool(entry.retired))
            if needs_unlock:
                last_unlock = self._force_unlock_at.get((family.id, unit))
                if last_unlock is None or (now - last_unlock) >= _FORCE_UNLOCK_MIN_SECONDS:
                    self._force_unlock_at[(family.id, unit)] = now
                    allow_force = True
        plan = (self.memory.plan(family.id, unit, list(reads), force=True, allow_retire_recovery=(not probed))
                if allow_force else self.memory.plan(family.id, unit, list(reads)))
        if not plan:
            self._cooldown_status.pop((family.id, unit), None)
            self._diag.append(f"{family.id}: no read left to try for this device; nothing sent")
            return None
        if len(plan) == 1:
            cooldown = _ACTIVE_COOLDOWN_SECONDS.get((family.id, plan[0]))
            last_at = self._active_cooldown.get((family.id, unit, plan[0]))
            if cooldown is not None and last_at is not None and (now - last_at) < cooldown:
                self._diag.append(f"{family.id}.{plan[0]}: throttled (<{int(cooldown)}s)")
                return self._throttled_status(family.id, unit, plan[0])
        output_length = None
        if (family.id == "ajazz_aj200" and family.output_report is not None
                and type(info.get("output_report_length")) is int
                and info["output_report_length"] in (128, 256)
                and info["output_report_length"] > family.output_report.length):
            output_length = info["output_report_length"]
        dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
        dev.bind_family_queries(info["path"], family, [reads[name] for name in plan],
                                output_length, getattr(self, "_read_dpi_enabled", True))
        try:
            dev.open_path(info["path"])
        except (OSError, ValueError):
            self._cooldown_status.pop((family.id, unit), None)
            self._diag.append(f"{family.id}: open failed; nothing sent")
            return None
        try:
            for name in plan:
                cooldown = _ACTIVE_COOLDOWN_SECONDS.get((family.id, name))
                last_at = self._active_cooldown.get((family.id, unit, name))
                if cooldown is not None and last_at is not None and (now - last_at) < cooldown:
                    self._diag.append(f"{family.id}.{name}: throttled (<{int(cooldown)}s)")
                    return self._throttled_status(family.id, unit, name)
                self._cooldown_status.pop((family.id, unit), None)
                if cooldown is not None:
                    # Arm cooldown immediately before the write so timeouts/errors/asleep
                    # all honor the minimum interval.
                    self._active_cooldown[(family.id, unit, name)] = now
                kwargs = {"clock": self._clock} if self._clock else {}
                read_obj = reads[name]
                if output_length is not None:
                    kwargs["output_length"] = output_length
                if read_obj.prelude:
                    last_prelude = self._prelude_cooldown.get((family.id, unit, name))
                    min_gap = _PRELUDE_FORCE_MIN_SECONDS if force else _PRELUDE_COOLDOWN_SECONDS
                    allow_prelude = last_prelude is None or (now - last_prelude) >= min_gap
                    kwargs["allow_prelude"] = allow_prelude
                if read_obj.control_fallback:
                    kwargs["identity"] = (info.get("vendor_id"), info.get("product_id"))
                kwargs["port"] = info
                outcome = runner.run(dev, family, read_obj, **kwargs)
                if read_obj.prelude:
                    if outcome.kind == "reading":
                        self._prelude_cooldown.pop((family.id, unit, name), None)
                    elif outcome.kind in ("asleep", "anomaly") and kwargs.get("allow_prelude", True):
                        self._prelude_cooldown[(family.id, unit, name)] = now
                self.memory.record(family.id, unit, name, outcome.kind, probe=probed)
                if probed and self.memory.quarantined(family.id, unit):
                    self._diag.append(f"{family.id}: probe device quarantined after repeated anomalies; "
                                      "nothing is sent until the user re-enables it")
                self._diag.append(f"{family.id}.{name}: {outcome.kind}" + (f" ({outcome.note})" if outcome.note else ""))
                if outcome.kind == "reading":
                    stamp = datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")
                    dpi, dpi_target = (self._read_dpi(dev, family, info, unit)
                                       if not probed and getattr(self, "_read_dpi_enabled", True) else (None, None))
                    controls, control_target = (self._read_controls(dev, family, info)
                                                if not probed else (None, None))
                    from_pack = (device.vendor_id, device.product_id) in family.pack_device_pairs
                    status = DeviceStatus(
                        f"{NAME}:{family.id}:{physical}",
                        (strip_corrupted_product_prefix(info.get("product_string")) or device.name) if family.prefer_product_name else device.name, outcome.level, outcome.charging, True, NAME,
                        kind=device.kind or family.kind, physical_id=physical, connection_known=True,
                        charging_known=outcome.charging_known, verification_level="C" if from_pack else family.level,
                        model_reference="family:" + family.id if from_pack else "",
                        model_source="family:" + family.id, dpi=dpi, dpi_target=dpi_target,
                        controls=controls, control_target=control_target,
                        family_probe=probed, measured_at_utc=stamp, queried_at_utc=stamp,
                        pack_version=family.pack_version if from_pack else None)
                    if cooldown is not None:
                        self._cooldown_status[(family.id, unit)] = (name, status)
                    return status
                if outcome.kind in ("asleep", "anomaly"):
                    break
                if family.id == "xiberia" and name == "t10_status" and outcome.kind != "silent":
                    break  # Only silence permits the legacy early-firmware fallback.
            return None
        finally:
            try:
                dev.close()
            except OSError:
                self._diag.append("HID handle close failed")

    def _read_dpi(self, dev, family, info, unit):
        """DPI evidence after a battery reading; never affects the battery result.
        Writable (token + target) only through a reviewed adapter (families/dpi)."""
        key = (family.id, unit)
        if (family.dpi is None and dpi_framework.adapter_for(family) is None) or \
                self._dpi_failures.get(key, 0) >= DPI_MAX_FAILURES:
            return None, None
        view, target, note = dpi_framework.read(dev, family, info, self._clock)
        if view is None:
            self._dpi_failures[key] = self._dpi_failures.get(key, 0) + 1
            self._diag.append(f"{family.id}: {note}")
            return None, None
        self._dpi_failures.pop(key, None)
        return view, target

    def _read_controls(self, dev, family, info):
        """Read-only declarative control capabilities; failures never affect battery reads."""
        if controls_framework.adapter_for(family) is None:
            return None, None
        controls, target, note = controls_framework.read(dev, family, info, self._clock)
        if controls is None:
            if note:
                self._diag.append(f"{family.id}: {note}")
            return None, None
        return controls, target

    def set_device_dpi(self, inventory, target, value, expected_dpi, target_token,
                       *, mode="stage", stage_index=None):
        return set_device_dpi(
            inventory, target, value, expected_dpi, target_token,
            self._clock, self._running, mode=mode, stage_index=stage_index,
        )

    def set_control(self, target, op, value):
        """Run one reviewed declarative family control operation inside dispatch_control."""
        refused = {"success": False, "outcomeUnknown": False, "confirmedValue": None}
        if not isinstance(target, dict) or target.get("provider") != NAME:
            return dict(refused, error="control_invalid_target")
        family = families.builtin_families().get(target.get("family"))
        if family is not None and "packVersion" in target:
            family = families.families().get(target["family"])
            if (family is None or family.pack_version != target["packVersion"] or
                    (target.get("vendor_id"), target.get("product_id")) not in family.pack_device_pairs):
                return dict(refused, error="control_target_changed")
        if family is None or controls_framework.adapter_for(family) is None:
            return dict(refused, error="control_unsupported")
        if family.stand_aside_for and self._running(family.stand_aside_for):
            return dict(refused, error="control_vendor_software")
        inventory = self._inventory()
        if "packVersion" in target:
            selected, _ = families.select(inventory)
            inventory = [row for f, _, row in selected if f is family]
        wanted = {key: target.get(key) for key in controls_framework.IDENTITY_KEYS}
        matches = [
            info for info in inventory
            if isinstance(info, dict)
            and controls_framework.identity(info) == wanted
            and family.device_for(info.get("vendor_id"), info.get("product_id"), info.get("product_string"), probe=False)
            and families.proven(family, info)
        ]
        if len(matches) != 1 or hid is None:
            return dict(refused, error="control_target_changed")
        dev = hid_guard.open_device(NAME, allowed_paths=(matches[0]["path"],))
        try:
            dev.open_path(matches[0]["path"])
        except (OSError, ValueError):
            return dict(refused, error="control_read_failed")
        try:
            return controls_framework.execute(dev, family, matches[0], target, op, value, self._clock)
        finally:
            try:
                dev.close()
            except OSError:
                pass

    def diagnostics(self):
        return list(self._diag)


def set_device_dpi(inventory, target, value, expected_dpi, target_token, clock=None, running=processes.running,
                   *, mode="stage", stage_index=None):
    """Engine set_dpi entry: one adapter-guarded stage switch or DPI edit on one exact collection."""
    failure = {"dpi": None, "success": False, "outcomeUnknown": False, "confirmedDpi": None}
    # families() includes signed-pack familyRef devices; adapter_for still requires the
    # audited builtin protocol, so a pack can add identities but never a write path.
    family = families.builtin_families().get(target.get("family")) if isinstance(target, dict) else None
    if family is not None and "packVersion" in target:
        family = families.families().get(target["family"])
        if (family is None or family.pack_version != target["packVersion"] or
                (target.get("vendor_id"), target.get("product_id")) not in family.pack_device_pairs):
            return dict(failure, error="dpi_target_changed")
    if family is None or dpi_framework.adapter_for(family) is None:
        return dict(failure, error="dpi_invalid_target")
    if family.stand_aside_for and running(family.stand_aside_for):
        return dict(failure, error="dpi_vendor_software")   # never race the vendor tool
    if "packVersion" in target:
        policy = hid_guard.active_policy()
        if (policy is None or not policy.explicit_user_control or policy.provider != NAME
                or policy.control_op or mode != "stage"):
            return dict(failure, error="dpi_device_readonly")
        selected, _ = families.select(inventory)
        inventory = [row for f, _, row in selected if f is family]
    wanted = {key: target.get(key) for key in dpi_framework.IDENTITY_KEYS}
    matches = [info for info in inventory if isinstance(info, dict)
               and dpi_framework.identity(info) == wanted
               and family.device_for(info.get("vendor_id"), info.get("product_id"), info.get("product_string"), probe=False)
               and families.proven(family, info)]
    if len(matches) != 1 or hid is None:
        return dict(failure, error="dpi_target_changed")
    dev = hid_guard.open_device(NAME, allowed_paths=(matches[0]["path"],), allow_dpi_write=True)
    try:
        dev.open_path(matches[0]["path"])
    except (OSError, ValueError):
        return dict(failure, error="dpi_read_failed")
    try:
        return dpi_framework.select(
            dev, family, matches[0], target, value, expected_dpi, target_token, clock,
            mode=mode, stage_index=stage_index,
        )
    finally:
        try:
            dev.close()
        except OSError:
            pass


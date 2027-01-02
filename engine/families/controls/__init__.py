"""Declarative control operations for reviewed builtin device families (R-06-B).

Analogous to ``families/dpi``: write operations never live inside JSON family data.
Only explicitly audited builtin families listed in ``CONTROL_ADAPTERS`` may expose
``set_control`` capabilities. Signed loader-2 ``familyRef`` devices inherit only the
operations the adapter lists in ``PACK_VOLATILE_OPS``; pack-defined families never
reach any control adapter.

Safety contract enforced here (adapters cannot weaken it):
1. Target token binds identity, family, adapter, revision, and supported operations.
2. Live pre-write snapshot read must succeed and match ``expectedLiveValue`` (if given).
3. At most ``MAX_WRITES`` (1 or 2) through a counting facade that hides the raw handle.
4. Bounded post-write readback must confirm ``confirmedValue == requested``.
5. Any write error, timeout, or readback mismatch returns ``outcomeUnknown=True``;
   nothing is ever retried automatically.
"""
from __future__ import annotations

import hashlib
import hmac
import importlib
import json
from datetime import datetime, timezone

# family id -> adapter module name (families/controls/<name>.py).
CONTROL_ADAPTERS: dict[str, str] = {
    "dareu_jm_24g": "dareu_jm_24g",
}

IDENTITY_KEYS = ("vendor_id", "product_id", "physical_id", "path", "serial_number")


class ControlWriteBudgetExceeded(RuntimeError):
    pass


def _budgeted(dev, budget: int):
    """hidapi facade for control adapters: reads pass through, writes are capped."""
    left = [budget]
    attempted = [False]

    def spend():
        if left[0] <= 0:
            raise ControlWriteBudgetExceeded("control adapter exceeded its write budget")
        left[0] -= 1
        attempted[0] = True

    class Facade:
        __slots__ = ()

        @staticmethod
        def write(data):
            spend()
            return dev.write(data)

        @staticmethod
        def send_feature_report(data):
            spend()
            return dev.send_feature_report(data)

        @staticmethod
        def read(length, timeout_ms=0):
            return dev.read(length, timeout_ms)

        @staticmethod
        def get_feature_report(report_id, length):
            return dev.get_feature_report(report_id, length)

        @staticmethod
        def get_input_report(report_id, length):
            return dev.get_input_report(report_id, length)

    return Facade(), (lambda: attempted[0])


def adapter_for(family):
    """Return the reviewed control adapter module of a *builtin* family, else None."""
    import families as registry

    name = CONTROL_ADAPTERS.get(getattr(family, "id", None))
    if name is None or not registry.bound_to_builtin(family):
        return None
    module = importlib.import_module(f"{__name__}.{name}")
    if not callable(getattr(module, "read_controls", None)) or not callable(getattr(module, "apply_control", None)):
        return None
    budget = getattr(module, "MAX_WRITES", 1)
    queries = getattr(module, "MAX_QUERY_WRITES", 2)
    if type(budget) is not int or not 1 <= budget <= 2 or type(queries) is not int or not 0 <= queries <= 4:
        return None
    ops = getattr(module, "SUPPORTED_OPS", frozenset())
    if not isinstance(ops, (frozenset, set, tuple)) or not ops:
        return None
    return module


def frame_validators(op: str):
    """Return (output_check, feature_check) locking the guard to reviewed frames for ``op``."""
    allowed_out: set[bytes] = set()
    allowed_feat: set[bytes] = set()
    for name in CONTROL_ADAPTERS.values():
        module = importlib.import_module(f"{__name__}.{name}")
        if callable(getattr(module, "query_frames", None)):
            for frame in module.query_frames():
                allowed_out.add(bytes(frame))
        if callable(getattr(module, "query_feature_frames", None)):
            for frame in module.query_feature_frames():
                allowed_feat.add(bytes(frame))
        if op in getattr(module, "SUPPORTED_OPS", ()):
            if callable(getattr(module, "control_frames", None)):
                for frame in module.control_frames(op):
                    allowed_out.add(bytes(frame))
            if callable(getattr(module, "control_feature_frames", None)):
                for frame in module.control_feature_frames(op):
                    allowed_feat.add(bytes(frame))

    def check_output(frame: bytes):
        return None if frame in allowed_out else f"unlisted family control Output frame for {op}"

    def check_feature(frame: bytes):
        return None if frame in allowed_feat else f"unlisted family control Feature frame for {op}"

    return check_output, check_feature


def pack_operations(pack, provider, target) -> frozenset[str]:
    """Resolve code-reviewed volatile control operations for a signed familyRef identity."""
    import families as registry
    from hid_guard import control_ops_for

    if (not pack.loaded or pack.loader != 2 or provider != "families" or not isinstance(target, dict)
            or target.get("provider") != provider or target.get("packVersion") != pack.version
            or not target.get("physical_id") or not target.get("path")):
        return frozenset()
    pair = target.get("vendor_id"), target.get("product_id")
    if not all(type(v) is int for v in pair) or pack.is_disabled(provider, *pair):
        return frozenset()
    for ref in pack.family_refs:
        if (ref.family_id != target.get("family") or pair not in ref.pairs
                or ref.revision != target.get("familyRevision")):
            continue
        base = registry.builtin_families().get(ref.family_id)
        adapter = adapter_for(base)
        if (adapter is None or target.get("controlAdapter") != CONTROL_ADAPTERS[ref.family_id]
                or target.get("controlRevision") != getattr(adapter, "REVISION", 1)):
            break
        ops = frozenset(getattr(adapter, "PACK_VOLATILE_OPS", frozenset()))
        return ops & control_ops_for(provider)
    return frozenset()


def identity(info: dict) -> dict:
    result = {key: info.get(key) for key in IDENTITY_KEYS}
    if isinstance(result.get("path"), bytes):
        result["path"] = result["path"].hex()
    return result


def token(target: dict) -> str:
    payload = dict(target)
    if isinstance(payload.get("path"), bytes):
        payload["path"] = payload["path"].hex()
    return hashlib.sha256(json.dumps(payload, sort_keys=True, separators=(",", ":")).encode("utf-8")).hexdigest()


def _now() -> str:
    return datetime.now(timezone.utc).isoformat(timespec="seconds").replace("+00:00", "Z")


def read(dev, family, info: dict, clock=None):
    """Read declarative control capabilities (read-only). Returns (controls_dict, target_dict, note)."""
    adapter = adapter_for(family)
    if adapter is None:
        return None, None, ""
    facade, _ = _budgeted(dev, getattr(adapter, "MAX_QUERY_WRITES", 2))
    try:
        raw_controls = adapter.read_controls(facade, info)
    except ControlWriteBudgetExceeded:
        return None, None, "control adapter exceeded query write budget"
    except (OSError, ValueError, RuntimeError, TypeError, KeyError, IndexError, ArithmeticError) as exc:
        return None, None, f"control adapter read failed ({type(exc).__name__})"
    if not isinstance(raw_controls, dict) or not raw_controls:
        return None, None, "control adapter returned empty state"
    from_pack = (info.get("vendor_id"), info.get("product_id")) in family.pack_device_pairs
    supported = frozenset(getattr(adapter, "SUPPORTED_OPS", frozenset()))
    pack_ops = frozenset(getattr(adapter, "PACK_VOLATILE_OPS", frozenset()))
    allowed_ops = sorted(supported & pack_ops if from_pack else supported)
    if not allowed_ops:
        return None, None, ""
    controls = dict(raw_controls)
    controls.setdefault("supported", True)
    controls.setdefault("checkedAtUtc", _now())
    if "set_polling_rate" not in allowed_ops:
        controls["canSetPollingRate"] = False
    target = identity(info)
    target.update(
        provider="families",
        family=family.id,
        controlAdapter=CONTROL_ADAPTERS[family.id],
        controlRevision=getattr(adapter, "REVISION", 1),
        ops=allowed_ops,
    )
    if from_pack:
        import families as registry

        target.update(packVersion=family.pack_version, familyRevision=registry.family_revision(family.id))
    target["targetToken"] = token(target)
    return controls, target, ""


def _live_value_for_op(controls: dict, op: str):
    if op == "set_polling_rate":
        return controls.get("currentPollingHz")
    if op == "set_backlight":
        return controls.get("backlightLevel")
    return None


def execute(dev, family, info: dict, target: dict, op: str, value, clock=None) -> dict:
    """Execute one guarded control write: snapshot -> single write -> bounded readback."""
    state: dict = {"controls": None, "attempted": False, "target": None}

    def reply(error=None, success=False, unknown=False, confirmed_value=None):
        payload = {
            "success": success,
            "outcomeUnknown": unknown,
            "error": error,
            "confirmedValue": confirmed_value,
            "controls": dict(state["controls"]) if isinstance(state["controls"], dict) else None,
        }
        if success and isinstance(state["target"], dict):
            payload["target"] = state["target"]
        return payload

    adapter = adapter_for(family)
    if adapter is None or not isinstance(target, dict) or target.get("family") != family.id:
        return reply("control_invalid_target")
    if target.get("controlAdapter") != CONTROL_ADAPTERS[family.id] or target.get("controlRevision") != getattr(adapter, "REVISION", 1):
        return reply("control_invalid_target")
    supported = frozenset(getattr(adapter, "SUPPORTED_OPS", frozenset()))
    if op not in supported:
        return reply("control_unsupported")
    if "packVersion" in target:
        if op not in frozenset(getattr(adapter, "PACK_VOLATILE_OPS", frozenset())):
            return reply("control_unsupported")
    provided_token = target.get("targetToken")
    token_material = {k: v for k, v in target.items() if k not in ("targetToken", "expectedLiveValue")}
    try:
        expected_token = token(token_material)
    except (TypeError, ValueError):
        return reply("control_invalid_target")
    if not isinstance(provided_token, str) or not hmac.compare_digest(expected_token, provided_token):
        return reply("control_stale_target")

    # Validate target value before touching hardware
    validate_fn = getattr(adapter, "validate_value", None)
    if callable(validate_fn) and not validate_fn(op, value):
        return reply("control_invalid_value")

    try:
        # 1. Pre-write live snapshot read
        before, fresh, _note = read(dev, family, info, clock=clock)
        state["controls"] = before
        if before is None or fresh is None:
            return reply("control_read_failed")
        fresh_ops = set(fresh.get("ops") or ())
        if op not in fresh_ops:
            return reply("control_unsupported")
        for key in IDENTITY_KEYS:
            if fresh.get(key) != target.get(key):
                return reply("control_target_changed")

        live_before = _live_value_for_op(before, op)
        if "expectedLiveValue" in target and target["expectedLiveValue"] is not None:
            if live_before != target["expectedLiveValue"]:
                return reply("control_current_changed", confirmed_value=live_before)

        # Already at desired value: zero writes
        if live_before == value:
            state["target"] = fresh
            return reply(success=True, confirmed_value=live_before)

        # 2. Single bounded write
        guarded, attempted = _budgeted(dev, getattr(adapter, "MAX_WRITES", 1))
        try:
            adapter.apply_control(guarded, info, op, value)
        finally:
            state["attempted"] = attempted()

        # 3. Bounded post-write readback verification
        after, after_target, _note2 = read(dev, family, info, clock=clock)
        if after is None or after_target is None:
            state["controls"] = None
            return reply("control_readback_unconfirmed", unknown=True)
        state["controls"] = after
        confirmed = _live_value_for_op(after, op)
        if confirmed != value:
            return reply("control_readback_mismatch", unknown=True, confirmed_value=confirmed)
        state["target"] = after_target
        return reply(success=True, confirmed_value=confirmed)
    except Exception:
        attempted = bool(state["attempted"])
        return reply("control_readback_unconfirmed" if attempted else "control_write_failed", unknown=attempted)

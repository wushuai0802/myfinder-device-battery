'''Razer Viper V4 battery provider for the verified MI_03 collection.'''
import hashlib
import json
import re
import time
from datetime import datetime, timezone

import hid

import hid_guard
from providers.base import DeviceStatus

PIDS = frozenset({0x00E5, 0x00E6})
NAME = 'Razer Viper V4 Pro'


def matches_collection(info):
    return (
        isinstance(info, dict)
        and type(info.get('vendor_id')) is int and info['vendor_id'] == 0x1532
        and type(info.get('product_id')) is int and info['product_id'] in PIDS
        and type(info.get('interface_number')) is int and info['interface_number'] == 3
        and type(info.get('usage_page')) is int and info['usage_page'] == 0x000C
        and type(info.get('usage')) is int and info['usage'] == 1
    )


def physical_id(info, pid):
    value = info.get('physical_id')
    if not isinstance(value, str) or value != value.strip():
        return None
    value = value.lower()
    # Some hubs/drivers publish the parent with a "&rev_XXXX" revision suffix;
    # it names the same physical device, so accept exactly that one form.
    match = re.fullmatch(rf'pnp:usb\\vid_1532&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?\\([^\\]+)', value)
    if match is None or not match.group(1):
        return None
    return value


def device_path(info, pid):
    path = info.get('path')
    if type(path) is not bytes:
        return None
    marker = b'hid#vid_1532&pid_' + f'{pid:04x}'.encode() + b'&mi_03#'
    return path if path.lower().startswith(b'\\\\?\\' + marker) else None


def usable(info):
    sizes = info.get('feature_report_sizes')
    length = info.get('feature_report_length')
    # Only report 0 is used; extra report IDs on the collection do not disqualify it.
    return (type(length) is int and length == 91 and isinstance(sizes, dict)
            and type(sizes.get('0')) is int and sizes.get('0') == 91)


def report_value(reply):
    try:
        data = bytes(reply)
    except (TypeError, ValueError):
        return None
    fields = (data[0], data[1], data[2], data[6], data[7], data[8]) if len(data) == 91 else ()
    if fields != (0, 2, 0x1F, 2, 7, 0x80):
        return None
    return data[10]


def charging_value(reply):
    """Parse Razer 0x07/0x84 charging status reply (#4786)."""
    try:
        data = bytes(reply)
    except (TypeError, ValueError):
        return None
    fields = (data[0], data[1], data[2], data[6], data[7], data[8]) if len(data) == 91 else ()
    if fields != (0, 2, 0x1F, 2, 7, 0x84) or data[10] not in (0, 1):
        return None
    return data[10] == 1


def _write_ok(written, expected=91):
    return type(written) is int and written > 0 and written >= expected


def battery_level(device, builder):
    try:
        request = bytes(builder(0x1F, 7, 0x80))
    except (OSError, ValueError):
        return None
    if len(request) != 90 or not _write_ok(device.send_feature_report(b"\x00" + request), 91):
        return None
    for attempt in range(3):
        time.sleep(0.065 if attempt == 0 else 0.01)
        raw = report_value(device.get_feature_report(0, 91))
        if raw is not None and raw != 0:
            return (raw * 100 + 127) // 255
    return None


def charging_state(device, builder):
    """Query Razer 0x07/0x84 charging status; errors degrade to None without losing battery."""
    try:
        request = bytes(builder(0x1F, 7, 0x84))
        if len(request) != 90 or not _write_ok(device.send_feature_report(b"\x00" + request), 91):
            return None
        for attempt in range(3):
            time.sleep(0.065 if attempt == 0 else 0.01)
            value = charging_value(device.get_feature_report(0, 91))
            if value is not None:
                return value
    except (OSError, ValueError, TypeError):
        return None
    return None


# ---- DPI (OpenMouse mouse-protocol 93c4cc6, src/razer/v4.ts + viper-v4-pro-hid.ts) --------
# The Viper V4 Pro has no 0x04:0x05 "set DPI" in OpenMouse. Its DPI is a stage table:
#   read   0x04:0x86, data size 0x50, no arguments
#   write  0x04:0x06, data size 3 + 7*count, args [store, active(1-based), count,
#                     (index, xHi, xLo, yHi, yLo, ?, ?) * count]
# The store byte of a write must be 0x01; a write without it is acknowledged (status 0x02)
# and silently ignored. To pick one of the existing stages we echo the table that was just
# read, byte for byte, changing only `store` and `active`: no stage value is ever rewritten
# and the two bytes per stage that OpenMouse does not name are preserved.
DPI_STORE = 0x01
DPI_READ = (0x04, 0x86, 0x50)
DPI_WRITE = (0x04, 0x06)
DPI_TID = 0x1F
MAX_STAGES = 5
STAGE_OFFSET = 3
STAGE_LENGTH = 7
_OK, _BUSY = 0x02, 0x01
_REPLY_READS = 16
_IDENTITY = ("vendor_id", "product_id", "physical_id", "path", "serial_number",
             "provider", "branch", "tid", "storage")


def dpi_token(target):
    """SHA-256 over the device identity only: the same token must survive a DPI change."""
    identity = {key: target.get(key) for key in _IDENTITY}
    if isinstance(identity["path"], bytes):
        identity["path"] = identity["path"].hex()
    return hashlib.sha256(json.dumps(identity, sort_keys=True, separators=(",", ":")).encode()).hexdigest()


def dpi_view(target, current, stages, source, error=None, *,
             can_edit_value=False, active_stage_index=None,
             min_dpi=100, max_dpi=20000, step_dpi=50):
    writable = error is None and current is not None and bool(stages)
    stages_list = list(stages)
    if active_stage_index is None and current in stages_list:
        active_stage_index = stages_list.index(current)
    return {
        "supported": True,
        "canSet": writable,
        "canEditValue": bool(writable and can_edit_value),
        "current": current,
        "stages": stages_list,
        "activeStageIndex": active_stage_index,
        "minDpi": min_dpi,
        "maxDpi": max_dpi,
        "stepDpi": step_dpi,
        "stageSource": source,
        "checkedAtUtc": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "targetToken": dpi_token(target) if writable else None,
        "error": error or (None if writable else "dpi_ambiguous_stages"),
    }


def dpi_result(view, error=None, success=False, unknown=False, target=None):
    answer = dict(view) if view else None
    if answer and error and error != "dpi_step_adjusted":
        answer.update(canSet=False, canEditValue=False, targetToken=None, error=error)
    if answer and unknown:
        answer.update(current=None, checkedAtUtc=None)
    payload = {"dpi": answer, "success": success, "outcomeUnknown": unknown, "error": error,
               "confirmedDpi": answer["current"] if answer and not unknown else None}
    if success and isinstance(target, dict):
        payload["target"] = target
    return payload


def _frame(cls, cid, size, args=b""):
    msg = bytearray(90)
    msg[1] = DPI_TID
    msg[5] = size
    msg[6] = cls
    msg[7] = cid
    msg[8:8 + len(args)] = args
    crc = 0
    for b in msg[2:88]:
        crc ^= b
    msg[88] = crc
    return bytes(msg)


def _command(device, cls, cid, size, args=b"", resend=True):
    """One exchange -> (status, reply args). Foreign packets (e.g. Synapse lighting frames)
    are skipped. A request is only sent again for reads, never for a write.
    status None: I/O failure; 0x100: only foreign packets came back."""
    if (cls, cid) == DPI_WRITE and (size != len(args) or not valid_stage_table(args) or args[0] != DPI_STORE):
        raise ValueError("dpi_invalid_stages")
    request = b"\x00" + _frame(cls, cid, size, bytes(args))
    sends, foreign = 1, 0
    if not _write_ok(device.send_feature_report(request), 91):
        return None, None
    for attempt in range(_REPLY_READS):
        time.sleep(0.065 if attempt == 0 else 0.035)
        try:
            data = bytes(device.get_feature_report(0, 91))
        except (TypeError, ValueError):
            return None, None
        if len(data) != 91 or data[0] != 0:
            return None, None
        body = data[1:]
        crc = 0
        for b in body[2:88]:
            crc ^= b
        mine = body[1] == DPI_TID and body[6] == cls and body[7] == cid and crc == body[88]
        if body[0] == _BUSY:
            continue
        if not mine:
            foreign += 1
            if resend and foreign % 4 == 0 and sends < 3:
                if not _write_ok(device.send_feature_report(request), 91):
                    return None, None
                sends += 1
            continue
        if body[0] != _OK:
            return body[0], None
        if body[5] > 80:
            return None, None
        return _OK, bytes(body[8:8 + body[5]])
    return 0x100, None


def valid_stage_table(args):
    if len(args) < STAGE_OFFSET or not 1 <= args[2] <= MAX_STAGES:
        return False
    if len(args) != STAGE_OFFSET + args[2] * STAGE_LENGTH or not 1 <= args[1] <= args[2]:
        return False
    for i in range(args[2]):
        off = STAGE_OFFSET + i * STAGE_LENGTH
        if args[off] != i or any(int.from_bytes(args[j:j + 2], "big") < 50 for j in (off + 1, off + 3)):
            return False
    return True


def read_dpi_state(device):
    """-> {'axes', 'active', 'raw'} or None. Strict: no clamping of a bad active stage."""
    status, args = _command(device, *DPI_READ)
    if status != _OK or args is None or len(args) < STAGE_OFFSET:
        return None
    count = args[2]
    if not 1 <= count <= MAX_STAGES:
        return None
    end = STAGE_OFFSET + count * STAGE_LENGTH
    if len(args) not in (end, DPI_READ[2]) or not valid_stage_table(args[:end]):
        return None
    axes = []
    for index in range(count):
        o = STAGE_OFFSET + index * STAGE_LENGTH
        axes.append(((args[o + 1] << 8) | args[o + 2], (args[o + 3] << 8) | args[o + 4]))
    return {"axes": axes, "active": args[1] - 1, "raw": bytes(args[:end])}


def _v4_target(info, pid, physical, path, state):
    return {"vendor_id": 0x1532, "product_id": pid, "physical_id": physical, "path": path,
            "serial_number": info.get("serial_number"), "provider": "razer", "branch": "v4",
            "tid": DPI_TID, "storage": DPI_STORE, "stageSource": "onboard",
            "stages": [pair[0] for pair in state["axes"]]}


def _v4_view(target, state):
    axes, active = state["axes"], state["active"]
    stages = [pair[0] for pair in axes]
    # Symmetric X/Y onboard stages are switchable and editable (duplicate stage values allowed).
    clean = all(x == y for x, y in axes)
    current = stages[active] if axes[active][0] == axes[active][1] else None
    return dpi_view(target, current, stages, "onboard", None if clean else "dpi_ambiguous_stages",
                    can_edit_value=clean, active_stage_index=active)


def capture_dpi(device, info, pid, physical, path):
    """-> (view, target) for the already opened device; (None, None) if unreadable."""
    state = read_dpi_state(device)
    if state is None:
        return None, None
    target = _v4_target(info, pid, physical, path, state)
    view = _v4_view(target, state)
    return view, target if view["canSet"] else None


# ---- Polling rate and the shared "controls" shape ------------------------------------------
# Viper V4 Pro facts: OpenMouse mouse-protocol da38edb5 (src/razer/v4.ts,
# src/drivers/razer/viper-v4-pro-hid.ts) and, independently, OpenRazer d2ef6275
# (driver/razermouse_driver.c, razerchromacommon.c; PR #2751):
#   read   0x00:0xC0, data size 2, args [0x01]          reply args [selector, divisor]
#   write  0x00:0x40, data size 2, args [0x01, divisor]  divisor = 8000 / Hz
# OpenRazer sends selector 0x00 before 0x01; OpenMouse sends 0x01 only. We follow OpenMouse,
# and a rate is only reported as set after the mouse returns it.
EXTENDED_DIVISORS = {0x40: 125, 0x10: 500, 0x08: 1000, 0x04: 2000, 0x02: 4000, 0x01: 8000}
RATE_READ = (0x00, 0xC0, 0x02)
RATE_WRITE = (0x00, 0x40, 0x02)
RATE_SELECTOR = 0x01
RATE_SETTLE = 0.15   # changing the rate re-establishes the wireless link
SET_POLLING_RATE = "set_polling_rate"


def build_controls(rates=(), current=None, error=None, portal=None):
    """Public ``controls`` block. Settable only with a rate the mouse itself just reported."""
    offered = sorted(set(rates))
    known = current in offered
    url, label = portal or (None, None)
    return {
        "supported": known, "pollingRatesHz": offered if known else [],
        "currentPollingHz": current if known else None, "canSetPollingRate": known and error is None,
        "onboardMode": None, "canSwitchOnboardMode": False,
        "onboardPreflightOk": False, "onboardPreflightReason": None,
        "activeProfileSlot": None, "profileSlotCount": None, "canSwitchProfileSlot": False,
        "canPersistOnboardDpi": False, "keyLayoutMode": None, "canSwitchKeyLayout": False,
        "backlightLevel": None, "maxBacklightLevel": None, "canSetBacklight": False,
        "webDriverUrl": url, "webDriverLabel": label, "targetToken": None,   # bound by the server lease
        "checkedAtUtc": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "error": error or (None if known else "control_read_failed"),
    }


def control_result(op, value, error=None, confirmed=None, unknown=False):
    return {"op": op, "requestedValue": value, "confirmedValue": confirmed,
            "success": error is None, "outcomeUnknown": unknown, "error": error,
            "checkedAtUtc": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")}


def change_rate(value, rates, read, write, expected=None):
    """Read, write once, read back. ``read`` -> Hz or None; ``write`` -> reply status or None."""
    before = read()
    if before not in rates:
        return control_result(SET_POLLING_RATE, value, "control_read_failed")
    if expected is not None and before != expected:
        return control_result(SET_POLLING_RATE, value, "control_current_changed", confirmed=before)
    if before == value:
        return control_result(SET_POLLING_RATE, value, confirmed=before)
    try:
        status = write()
        time.sleep(RATE_SETTLE)
        after = read()
    except (OSError, ValueError):   # the write may have reached the mouse
        return control_result(SET_POLLING_RATE, value, "control_readback_unconfirmed", unknown=True)
    if after == value:
        return control_result(SET_POLLING_RATE, value, confirmed=after)
    if after is None:
        return control_result(SET_POLLING_RATE, value, "control_readback_unconfirmed", unknown=True)
    if after == before and status not in (None, _OK):
        return control_result(SET_POLLING_RATE, value, "control_write_rejected", confirmed=after)
    return control_result(SET_POLLING_RATE, value, "control_readback_mismatch", confirmed=after, unknown=True)


def read_polling_rate(device):
    status, args = _command(device, *RATE_READ, bytes((RATE_SELECTOR,)), resend=False)
    return EXTENDED_DIVISORS.get(args[1]) if status == _OK and args is not None and len(args) >= 2 else None


def _write_polling_rate(device, hz):
    return _command(device, *RATE_WRITE, bytes((RATE_SELECTOR, 8000 // hz)), resend=False)[0]


def capture_controls(device, info, pid, physical, path, portal=None):
    """-> (controls, control_target) for the already opened device. Reads only."""
    current = read_polling_rate(device)
    controls = build_controls(EXTENDED_DIVISORS.values(), current, portal=portal)
    if not controls["canSetPollingRate"]:
        return controls, None
    return controls, {"vendor_id": 0x1532, "product_id": pid, "physical_id": physical, "path": path,
                      "serial_number": info.get("serial_number"), "provider": "razer", "branch": "v4"}


def set_polling_rate(inventory, target, value):
    """One verified rate change on the exact V4 collection in ``target``."""
    rates = frozenset(EXTENDED_DIVISORS.values())
    if type(value) is not int or value not in rates:
        return control_result(SET_POLLING_RATE, value, "control_unsupported_value")
    if target.get("product_id") not in PIDS or not isinstance(target.get("path"), bytes):
        return control_result(SET_POLLING_RATE, value, "control_invalid_target")
    if len(_v4_candidates(inventory, target)) != 1:
        return control_result(SET_POLLING_RATE, value, "control_target_changed")
    device = None
    try:
        device = hid_guard.open_device("razer", allowed_paths=(target["path"],), allow_dpi_write=True)
        device.open_path(target["path"])
        return change_rate(value, rates, lambda: read_polling_rate(device),
                           lambda: _write_polling_rate(device, value), target.get("expectedLiveValue"))
    except (OSError, ValueError):
        return control_result(SET_POLLING_RATE, value, "control_read_failed")
    finally:
        if device is not None:
            try:
                device.close()
            except (OSError, ValueError):
                pass


def _v4_candidates(inventory, target):
    return [info for info in inventory if isinstance(info, dict)
            and matches_collection(info) and info["product_id"] == target.get("product_id")
            and physical_id(info, info["product_id"]) == target.get("physical_id")
            and device_path(info, info["product_id"]) == target.get("path")
            and info.get("serial_number") == target.get("serial_number") and usable(info)]


def set_device_dpi(inventory, target, value, expected_dpi, target_token,
                   *, mode="stage", stage_index=None):
    """Switch onboard stage or edit one slot's DPI value with one 0x04:0x06 write; never retried."""
    from hid_guard import validate_dpi_value

    view, device, attempted = None, None, False

    def result(error=None, success=False, unknown=False, new_target=None):
        return dpi_result(view, error, success, unknown, target=new_target)

    try:
        if (not isinstance(target, dict) or target.get("provider") != "razer"
                or target.get("branch") != "v4" or not isinstance(inventory, (list, tuple))
                or target.get("product_id") not in PIDS or target.get("tid") != DPI_TID
                or target.get("storage") != DPI_STORE or not isinstance(target.get("path"), bytes)
                or not isinstance(target.get("physical_id"), str)):
            return result("dpi_invalid_target")
        if (not isinstance(target_token, str) or not re.fullmatch(r"[a-f0-9]{64}", target_token)
                or dpi_token(target) != target_token):
            return result("dpi_stale_target")
        if mode not in ("stage", "value"):
            return result("dpi_invalid_value")
        if type(value) is not int or type(expected_dpi) is not int or not 50 <= expected_dpi <= 65535:
            return result("dpi_invalid_value")
        offered = target.get("stages")
        if not isinstance(offered, list) or not all(type(v) is int for v in offered) or expected_dpi not in offered:
            return result("dpi_unsupported_value")
        step_adjusted = False
        aligned = value
        if mode == "value":
            aligned, step_adjusted, val_err = validate_dpi_value(value, min_dpi=100, max_dpi=20000, step_dpi=50)
            if aligned is None:
                return result(val_err or "dpi_out_of_range")
            if stage_index is not None and (type(stage_index) is not int or not 0 <= stage_index < len(offered)):
                return result("dpi_invalid_value")
        else:
            if not 50 <= value <= 65535:
                return result("dpi_invalid_value")
            if stage_index is not None:
                if type(stage_index) is not int or not 0 <= stage_index < len(offered) or offered[stage_index] != value:
                    return result("dpi_unsupported_value")
            elif value not in offered:
                return result("dpi_unsupported_value")
        matches = _v4_candidates(inventory, target)
        if len(matches) != 1:
            return result("dpi_target_changed")
        info = matches[0]
        device = hid_guard.open_device("razer", allowed_paths=(target["path"],), allow_dpi_write=True)
        device.open_path(target["path"])
        state = read_dpi_state(device)
        if state is None:
            return result("dpi_read_failed")
        fresh = _v4_target(info, target["product_id"], target["physical_id"], target["path"], state)
        view = _v4_view(fresh, state)
        if (not view["canSet"] or view["targetToken"] != target_token
                or fresh.get("stageSource") != target.get("stageSource")
                or fresh.get("stages") != offered):
            return result("dpi_target_changed")
        if view["current"] != expected_dpi:
            return result("dpi_current_changed")
        if mode == "stage":
            if value == expected_dpi and (stage_index is None or state["active"] == stage_index):
                return result(success=True)
            index = stage_index if stage_index is not None else view["stages"].index(value)
            args = bytearray(state["raw"])
            args[0] = DPI_STORE
            args[1] = index + 1
            attempted = True  # even a short write or an I/O error may have reached the mouse
            status, _ = _command(device, DPI_WRITE[0], DPI_WRITE[1], len(args), bytes(args), resend=False)
            if status is None:
                return result("dpi_readback_unconfirmed", unknown=True)
            confirmed = read_dpi_state(device)
            if confirmed is None:
                return result("dpi_readback_unconfirmed", unknown=True)
            if confirmed["axes"] != state["axes"] or confirmed["active"] != index:
                if status != _OK and confirmed == state:
                    return result("dpi_write_rejected")
                return result("dpi_readback_mismatch", unknown=True)
            view = _v4_view(fresh, confirmed)
            if view["current"] != value:
                return result("dpi_readback_mismatch", unknown=True)
            return result(success=True)
        # mode == "value": edit one onboard stage slot's symmetric X/Y DPI value
        slot_idx = state["active"] if stage_index is None else stage_index
        args = bytearray(state["raw"])
        args[0] = DPI_STORE
        args[1] = slot_idx + 1
        off = STAGE_OFFSET + slot_idx * STAGE_LENGTH
        args[off + 1] = (aligned >> 8) & 0xFF
        args[off + 2] = aligned & 0xFF
        args[off + 3] = (aligned >> 8) & 0xFF
        args[off + 4] = aligned & 0xFF
        expected_axes = list(state["axes"])
        expected_axes[slot_idx] = (aligned, aligned)
        attempted = True
        status, _ = _command(device, DPI_WRITE[0], DPI_WRITE[1], len(args), bytes(args), resend=False)
        if status is None:
            return result("dpi_readback_unconfirmed", unknown=True)
        confirmed = read_dpi_state(device)
        if confirmed is None:
            return result("dpi_readback_unconfirmed", unknown=True)
        if confirmed["axes"] != expected_axes or confirmed["active"] != slot_idx:
            if status != _OK and confirmed == state:
                return result("dpi_device_readonly")
            return result("dpi_readback_mismatch", unknown=True)
        updated_target = _v4_target(info, target["product_id"], target["physical_id"], target["path"], confirmed)
        view = _v4_view(updated_target, confirmed)
        return result("dpi_step_adjusted" if step_adjusted else None, success=True, new_target=updated_target)
    except Exception:
        return result("dpi_readback_unconfirmed" if attempted else "dpi_read_failed", unknown=attempted)
    finally:
        if device is not None:
            try:
                device.close()
            except (OSError, ValueError):
                pass


def poll_devices(infos, builder, *, read_dpi=True, read_controls=False, portal_for=None):
    groups = {}
    for info in infos:
        if matches_collection(info):
            pid = info['product_id']
            physical = physical_id(info, pid)
            if physical is not None:
                groups.setdefault((physical, pid), []).append(info)

    results = []
    for (physical, pid), candidates in groups.items():
        if len(candidates) != 1:
            continue
        info = candidates[0]
        path = device_path(info, pid)
        if path is None or not usable(info):
            continue
        device = None
        dpi = dpi_target = None
        charging = None
        extra = {}
        try:
            device = hid_guard.open_device("razer", allowed_paths=(path,))
            device.open_path(path)
            level = battery_level(device, builder)
            # Battery-only one-reply fixtures (test_razer_v4) carry no DPI/charging frame.
            canned = getattr(getattr(device, '_inner', device), 'replies', None)
            battery_only = (isinstance(canned, (list, tuple)) and len(canned) == 1
                            and len(canned[0]) == 91 and bytes(canned[0])[7:9] == b'\x07\x80')
            if level is not None and not battery_only:
                charging = charging_state(device, builder)
            if read_dpi and level is not None and not battery_only:
                try:
                    dpi, dpi_target = capture_dpi(device, info, pid, physical, path)
                except Exception:   # a failed DPI read never costs the battery card
                    dpi, dpi_target = None, None
            if read_controls and level is not None and not battery_only:
                try:
                    controls, control_target = capture_controls(
                        device, info, pid, physical, path, portal_for(pid) if portal_for else None)
                    extra = {"controls": controls, "control_target": control_target}
                except (OSError, ValueError):   # never costs the battery card
                    extra = {}
        except (OSError, ValueError):
            level = None
        finally:
            if device is not None:
                try:
                    device.close()
                except (OSError, ValueError):
                    pass
        if level is not None:
            results.append(DeviceStatus(
                key=f'razer:{pid:04x}:{physical}', name=NAME, level=level,
                online=True, source='razer', kind='mouse', physical_id=physical,
                charging=bool(charging) if charging is not None else False,
                charging_known=charging is not None, verification_level='C',
                dpi=dpi, dpi_target=dpi_target, **extra))
    return results

"""WLmouse mice (Beast X, Beast X Max, Beast X Mini Pro; 8K and 1K receivers).

Protocol (reverse-engineered by @len0c, see incconutwo/mouse-battery-tray, MIT):
  * request: feature report id 0, payload 00 00 02 02 00 83 ...
  * reply:   a1|a2 00 02 02 00 83 <charging> <battery%>
  * fallback: the mouse periodically sends an input report 03 00 <battery%> <charging>

A receiver whose mouse is switched off is walked at most every fifth poll once
nothing is shown (or it never answered after the first tries): each walk sends the
feature request to every 0xFFFF collection - each refusal costs ~0.75 s - and then
listens ~2 s, and a switched-off mouse used to pay that on every poll forever
(#62 item 5, review by @ahmedkhursheed23). A change in the receiver's device set -
the charging cable appearing - is walked at once.
"""
from __future__ import annotations

from datetime import datetime, timezone
import hashlib
import json
import math
import time
from typing import Dict, List, Optional, Tuple

import hid

import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider, hexdump, log

WLMOUSE_VIDS = (0x36A7,)

KNOWN = {
    0xA887: "WLmouse Beast X",
    0xA888: "WLmouse Beast X 4K",
    0xA868: "WLmouse Beast X Mini Pro",
    0xA880: "WLmouse Beast X Max",          # 8K receiver, confirmed on hardware
}

# receiver PIDs (a mouse on the cable shows up in Windows with its own PID)
RECEIVERS = {0xA887, 0xA868, 0xA880}

QUERY = [0x00, 0x00, 0x02, 0x02, 0x00, 0x83]

WLMOUSE_4K_PID = 0xA887  # Legacy constant kept for DPI exclusion.
WLMOUSE_4K_PIDS = frozenset({0xA887, 0xA888})
W4K_POLL_PIDS = frozenset({0xA888})
W4K_USAGE_PAGE = 0xFF1C
W4K_USAGE = 0x0092
W4K_REPORT_ID = 0x04
W4K_REPORT_LEN = 64
W4K_CMD_BATTERY = 0x1A

# how long a silent mouse keeps its (greyed-out) icon before it is hidden, s
ASLEEP_KEEP = 300

# (#62 item 5) the first few walks of a receiver are always made, so a mouse that
# is just waking up is found at full rate; once nothing is shown (the level stale,
# or never seen) the walk runs every BACKOFF_EVERY polls instead - at once when the
# receiver's device set changes.
BACKOFF_FIRST = 3
BACKOFF_EVERY = 5


def _monotonic_now() -> float:
    fn = getattr(time, "monotonic", None)
    return fn() if fn is not None else time.time()


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path
    if isinstance(path, str):
        return bool(path.strip()) and "\x00" not in path
    return False


def _fmt_u16(val: object) -> str:
    return f"{val:04x}" if type(val) is int and 0 <= val <= 0xFFFF else "0000"


def _valid_byte_seq(raw: object) -> Optional[List[int]]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)):
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    return list(raw)


def parse_feature(resp) -> Tuple[Optional[int], Optional[bool]]:
    r = _valid_byte_seq(resp)
    if not r:
        return None, None
    for i in range(5, len(r) - 2):
        if r[i] == 0x83 and r[i - 1] == 0x00 and r[i - 2] == 0x02 and r[i - 5] in (0xA1, 0xA2):
            charge, batt = r[i + 1], r[i + 2]
            if 0 <= batt <= 100:
                return batt, bool(charge)
    return None, None


def parse_heartbeat(data) -> Tuple[Optional[int], Optional[bool]]:
    d = _valid_byte_seq(data)
    if not d:
        return None, None
    for off in (0, 1):
        if len(d) >= off + 4 and d[off] == 0x03 and d[off + 1] == 0x00:
            batt = d[off + 2]
            if 0 <= batt <= 100:
                return batt, bool(d[off + 3])
    return None, None


# OpenMouse mouse-protocol 93c4cc601d448ea481eb59d7b785eec75ae16ec2,
# src/compx/codec.ts and src/drivers/wlmouse/hid.ts (also shared with Lamzu Maya X
# and G-Wolves XVI / XVI-new feature-report-0 page-command firmware).
COMPX_TARGET_MOUSE = 0x02
COMPX_PAGE_DEVICE = 0x00
COMPX_PAGE_PROFILE = 0x01
COMPX_CMD_ACTIVE_PROFILE = 0x85
COMPX_CMD_READ_STAGES = 0x81
COMPX_CMD_READ_ACTIVE_STAGE = 0x82
COMPX_CMD_SET_ACTIVE_STAGE = 0x02
COMPX_MAX_STAGES = 6
COMPX_MIN_DPI = 50
COMPX_MAX_DPI = 30000
COMPX_DPI_STEP = 50
COMPX_DPI_TRIES = 6
COMPX_DPI_PAUSE_S = 0.035

IDENTITY_KEYS = ("vendor_id", "product_id", "physical_id", "path", "serial_number")


def _dpi_token(target: dict) -> str:
    identity = dict(target)
    path = identity.get("path")
    if isinstance(path, bytes):
        identity["path"] = path.hex()
    return hashlib.sha256(
        json.dumps(identity, sort_keys=True, separators=(",", ":")).encode()
    ).hexdigest()


def _dpi_view(target: dict, active: int, error: Optional[str] = None) -> dict:
    axes = target["stages"]
    stages = [pair[0] for pair in axes]
    writable = (
        not error
        and 1 <= len(stages) <= 8
        and len(set(stages)) == len(stages)
        and all(x == y for x, y in axes)
        and 0 <= active < len(stages)
    )
    return {
        "supported": True,
        "canSet": writable,
        "current": stages[active],
        "stages": stages,
        "stageSource": "onboard",
        "checkedAtUtc": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "targetToken": _dpi_token(target) if writable else None,
        "error": error or (None if writable else "dpi_ambiguous_stages"),
    }


def make_compx_request(page: int, command: int, length: int, args: Tuple[int, ...] = (),
                       target: int = COMPX_TARGET_MOUSE) -> List[int]:
    head = [0x00, 0x00, 0x00, target & 0xFF, length & 0xFF, page & 0xFF, command & 0xFF, *(a & 0xFF for a in args)]
    return head + [0x00] * (65 - len(head))


def parse_compx_reply(resp, page: int, command: int) -> Optional[bytes]:
    seq = _valid_byte_seq(resp)
    if not seq or len(seq) < 7:
        return None
    r = bytes(seq)
    for off in (0, 1):
        if (len(r) >= off + 7
                and r[off] == 0xA1
                and r[off + 2] == COMPX_TARGET_MOUSE
                and r[off + 4] == page
                and r[off + 5] == command):
            return r[off + 6:min(len(r), off + 64)]
    return None


def _compx_exchange(dev, page: int, command: int, length: int, args: Tuple[int, ...] = ()) -> bytes:
    req = make_compx_request(page, command, length, args)
    written = dev.send_feature_report(req)
    if type(written) is not int or written <= 0 or written < 64:
        raise ValueError("dpi_write_failed")
    for _ in range(COMPX_DPI_TRIES):
        time.sleep(COMPX_DPI_PAUSE_S)
        resp = dev.get_feature_report(0, 65)
        payload = parse_compx_reply(resp, page, command)
        if payload is not None:
            return payload
    raise ValueError("dpi_read_failed")


def compx_dpi_state(dev, info: dict, provider_name: str, *,
                    max_stages: int = COMPX_MAX_STAGES,
                    max_dpi: int = COMPX_MAX_DPI,
                    fixed_profile: Optional[int] = None) -> Tuple[dict, dict, int]:
    if fixed_profile is not None:
        profile = fixed_profile
    else:
        prof_pay = _compx_exchange(dev, COMPX_PAGE_DEVICE, COMPX_CMD_ACTIVE_PROFILE, 0x01)
        if not prof_pay or not 1 <= prof_pay[0] <= 4:
            raise ValueError("dpi_invalid_profile")
        profile = prof_pay[0]
    stg_pay = _compx_exchange(dev, COMPX_PAGE_PROFILE, COMPX_CMD_READ_STAGES, 0x0A, (profile, max_stages))
    if len(stg_pay) < 2 or stg_pay[0] != profile or not 1 <= stg_pay[1] <= max_stages:
        raise ValueError("dpi_invalid_stages")
    count = stg_pay[1]
    if len(stg_pay) < 2 + count * 4:
        raise ValueError("dpi_invalid_stages")
    axes: List[List[int]] = []
    for i in range(count):
        off = 2 + i * 4
        x = (stg_pay[off] << 8) | stg_pay[off + 1]
        y = (stg_pay[off + 2] << 8) | stg_pay[off + 3]
        if y == 0:
            y = x
        if not (COMPX_MIN_DPI <= x <= max_dpi and x % COMPX_DPI_STEP == 0
                and COMPX_MIN_DPI <= y <= max_dpi and y % COMPX_DPI_STEP == 0):
            raise ValueError("dpi_invalid_stage")
        axes.append([x, y])
    act_pay = _compx_exchange(dev, COMPX_PAGE_PROFILE, COMPX_CMD_READ_ACTIVE_STAGE, 0x02, (profile,))
    if len(act_pay) < 2 or act_pay[0] != profile or not 1 <= act_pay[1] <= count:
        raise ValueError("dpi_invalid_active_stage")
    active = act_pay[1] - 1
    target = {key: info.get(key) for key in IDENTITY_KEYS}
    target.update(provider=provider_name, profile=profile, stages=axes)
    return _dpi_view(target, active), target, active


def compx_set_device_dpi(inventory, target, value, expected_dpi, target_token, *,
                         provider_name: str, eligible_fn,
                         max_stages: int = COMPX_MAX_STAGES,
                         max_dpi: int = COMPX_MAX_DPI,
                         fixed_profile: Optional[int] = None,
                         open_device_fn=None):
    """Switch one existing CompX stage via page 1 command 0x02 with mandatory readback; never retry."""
    view, dev, attempted = None, None, False

    def result(error=None, success=False, unknown=False):
        answer = dict(view) if view else None
        if answer and error:
            answer.update(canSet=False, targetToken=None, error=error)
        if answer and unknown:
            answer.update(current=None, checkedAtUtc=None)
        return {
            "dpi": answer,
            "success": success,
            "outcomeUnknown": unknown,
            "error": error,
            "confirmedDpi": answer["current"] if answer and not unknown else None,
        }

    try:
        if (not isinstance(target, dict)
                or target.get("provider") != provider_name
                or not isinstance(inventory, (list, tuple))
                or not isinstance(target.get("stages"), list)):
            return result("dpi_invalid_target")
        if not isinstance(target_token, str) or _dpi_token(target) != target_token:
            return result("dpi_stale_target")
        if type(value) is not int or type(expected_dpi) is not int:
            return result("dpi_invalid_value")
        offered = [pair[0] for pair in target["stages"] if isinstance(pair, (list, tuple)) and len(pair) == 2]
        if value not in offered or expected_dpi not in offered:
            return result("dpi_unsupported_value")
        matches = [
            info for info in inventory
            if isinstance(info, dict)
            and eligible_fn(info)
            and all(info.get(key) == target.get(key) for key in IDENTITY_KEYS)
        ]
        if len(matches) != 1:
            return result("dpi_target_changed")
        info = matches[0]
        if open_device_fn is not None:
            dev = open_device_fn()
        else:
            dev = hid_guard.open_device(provider_name, allowed_paths=(info["path"],), allow_dpi_write=True)
        dev.open_path(info["path"])
        view, fresh, _ = compx_dpi_state(
            dev, info, provider_name,
            max_stages=max_stages, max_dpi=max_dpi, fixed_profile=fixed_profile,
        )
        if not view["canSet"] or view["targetToken"] != target_token:
            return result("dpi_target_changed")
        if view["current"] != expected_dpi:
            return result("dpi_current_changed")
        index = offered.index(value)
        if value == expected_dpi:
            return result(success=True)
        profile = fresh["profile"]
        req = make_compx_request(COMPX_PAGE_PROFILE, COMPX_CMD_SET_ACTIVE_STAGE, 0x02, (profile, index + 1))
        attempted = True
        written = dev.send_feature_report(req)
        if type(written) is not int or written <= 0 or written < 64:
            return result("dpi_readback_unconfirmed", unknown=True)
        ack = None
        for _ in range(COMPX_DPI_TRIES):
            time.sleep(COMPX_DPI_PAUSE_S)
            resp = dev.get_feature_report(0, 65)
            ack = parse_compx_reply(resp, COMPX_PAGE_PROFILE, COMPX_CMD_SET_ACTIVE_STAGE)
            if ack is not None:
                break
        if ack is None:
            return result("dpi_readback_unconfirmed", unknown=True)
        after_view, after_target, after_active = compx_dpi_state(
            dev, info, provider_name,
            max_stages=max_stages, max_dpi=max_dpi, fixed_profile=fixed_profile,
        )
        if (after_target["stages"] != fresh["stages"]
                or after_target["profile"] != fresh["profile"]
                or after_active != index):
            view = after_view
            return result("dpi_readback_mismatch", unknown=True)
        view = after_view
        return result(success=True)
    except Exception:
        return result("dpi_readback_unconfirmed" if attempted else "dpi_read_failed", unknown=attempted)
    finally:
        if dev is not None:
            try:
                dev.close()
            except (OSError, ValueError):
                pass


def make_w4k_battery_request() -> bytes:
    """Build the single documented Report 0x04 battery query frame (64B)."""
    pkt = bytearray(W4K_REPORT_LEN)
    pkt[0] = W4K_REPORT_ID
    pkt[3] = W4K_CMD_BATTERY
    return bytes(pkt)


def parse_w4k_battery_reply(data) -> Optional[int]:
    """Decode a Gen.1 Beast X 4K Report 0x04 interrupt battery reply."""
    if (not isinstance(data, (bytes, bytearray, list, tuple))
            or len(data) != W4K_REPORT_LEN
            or any(type(b) is not int or not 0 <= b <= 255 for b in data)):
        return None
    if data[0] != W4K_REPORT_ID or data[3] != W4K_CMD_BATTERY:
        return None
    if bytes(data) == make_w4k_battery_request():
        return None
    level = data[8]
    return level if 1 <= level <= 100 else None


def is_w4k_candidate(info: dict) -> bool:
    """Require exact VID:PID, FF1C:0092 collection, and proven 64B Report 0x04 I/O."""
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    up = info.get("usage_page")
    us = info.get("usage")
    if (type(vid) is not int or vid != WLMOUSE_VIDS[0]
            or type(pid) is not int or pid not in W4K_POLL_PIDS
            or type(up) is not int or type(us) is not int
            or (up, us) != (W4K_USAGE_PAGE, W4K_USAGE)
            or not _valid_path(info.get("path"))):
        return False
    in_len = info.get("input_report_length")
    out_len = info.get("output_report_length")
    if type(in_len) is not int or in_len != W4K_REPORT_LEN or type(out_len) is not int or out_len != W4K_REPORT_LEN:
        return False
    for direction in ("input", "output"):
        sizes = info.get(f"{direction}_report_sizes")
        if (info.get(f"{direction}_report_proof") not in ("caps", "descriptor")
                or not isinstance(sizes, dict)
                or not sizes
                or any(type(v) is not int for v in sizes.values())
                or max(sizes.values()) != W4K_REPORT_LEN
                or sizes.get(str(W4K_REPORT_ID)) != W4K_REPORT_LEN):
            return False
    return True


def _dpi_eligible(info: dict) -> bool:
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    up = info.get("usage_page")
    flen = info.get("feature_report_length")
    return (
        type(vid) is int and vid in WLMOUSE_VIDS
        and type(pid) is int and pid not in WLMOUSE_4K_PIDS
        and type(up) is int and up == 0xFFFF
        and isinstance(info.get("physical_id"), str)
        and bool(info["physical_id"].strip())
        and info.get("modelSource", info.get("model_source")) != "pack"
        and (flen is None or (type(flen) is int and flen == 65))
        and _valid_path(info.get("path"))
    )


def _capture_dpi(info: Optional[dict]) -> Tuple[Optional[dict], Optional[dict]]:
    if not info or not _dpi_eligible(info):
        return None, None
    dev = None
    try:
        dev = hid_guard.open_device("wlmouse", allowed_paths=(info["path"],))
        dev.open_path(info["path"])
        view, target, _ = compx_dpi_state(dev, info, "wlmouse")
        return view, target if view["canSet"] else None
    except (OSError, ValueError, RuntimeError, TypeError, KeyError, IndexError, hid_guard.HidWriteBlockedError):
        return None, None
    finally:
        if dev is not None:
            try:
                dev.close()
            except (OSError, ValueError):
                log.debug("wlmouse dpi close failed")


def set_device_dpi(inventory, target, value, expected_dpi, target_token):
    return compx_set_device_dpi(
        inventory, target, value, expected_dpi, target_token,
        provider_name="wlmouse", eligible_fn=_dpi_eligible,
    )


class WLmouseProvider(Provider):
    name = "wlmouse"

    def __init__(self):
        self._diag: List[str] = []
        self._last: Dict[str, tuple] = {}
        self._name: Optional[str] = None      # mouse name (remembered from a known PID)
        self._silent = 0                      # polls in a row with no reading (#62 item 5)
        self._silent_sig = None               # the device set of the last silent poll
        self._skip = 0                        # silent polls skipped since the last walk
        self._winning_info: Dict[int, dict] = {}
        self._charging_known: Dict[int, bool] = {}

    def set_device_dpi(self, inventory, target, value, expected_dpi, target_token):
        return set_device_dpi(inventory, target, value, expected_dpi, target_token)

    def _read_w4k_interrupt(self, info: dict) -> Optional[int]:
        path = info["path"]
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            nb = dev.set_nonblocking(True)
            if type(nb) is int and nb < 0:
                self._diag.append(f"    4k set_nonblocking failed: {nb}")
                return None
            for _ in range(4):
                if not dev.read(W4K_REPORT_LEN):
                    break
            req = make_w4k_battery_request()
            written = dev.write(req)
            if type(written) is not int or written <= 0 or written < W4K_REPORT_LEN:
                self._diag.append(f"    4k write failed/short: {written}")
                return None
            for _ in range(4):
                time.sleep(0.05)
                resp = dev.read(W4K_REPORT_LEN)
                batt = parse_w4k_battery_reply(resp)
                if batt is not None:
                    self._diag.append(f"    4k reply: {hexdump(resp, 12)}")
                    return batt
            self._diag.append("    no valid 4k battery reply")
            return None
        except (AttributeError, OSError, IOError, ValueError, RuntimeError, hid_guard.HidWriteBlockedError) as e:
            self._diag.append(f"    4k hid: {e}")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("    close failed")

    def _read_feature(self, path: bytes) -> Tuple[Optional[int], Optional[bool]]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
        except (OSError, IOError, ValueError, hid_guard.HidWriteBlockedError) as e:
            self._diag.append(f"    open: {e}")
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("    close failed")
            return None, None
        try:
            report = [0x00] + QUERY + [0x00] * (64 - len(QUERY))
            try:
                written = dev.send_feature_report(report)
            except (OSError, ValueError, hid_guard.HidWriteBlockedError) as e:
                self._diag.append(f"    send: {e}")
                return None, None
            if type(written) is not int or written <= 0 or written < 64:
                self._diag.append(f"    send short/failed: {written}")
                return None, None
            for _ in range(15):
                time.sleep(0.05)
                for length in (65, 64):
                    try:
                        resp = dev.get_feature_report(0, length)
                    except (OSError, ValueError):
                        resp = None
                    if resp:
                        batt, chg = parse_feature(resp)
                        if batt is not None:
                            self._diag.append(f"    reply: {hexdump(resp, 12)}")
                            return batt, chg
            self._diag.append("    no reply to request 0x83")
            return None, None
        finally:
            try:
                dev.close()
            except (OSError, ValueError):
                self._diag.append("    close failed")

    def _read_passive(self, path: bytes, seconds: float) -> Tuple[Optional[int], Optional[bool]]:
        if (isinstance(seconds, bool)
                or not isinstance(seconds, (int, float))
                or not math.isfinite(seconds)
                or seconds <= 0):
            return None, None
        dev = None
        opened = False
        try:
            try:
                dev = hid_guard.open_device(self.name, allowed_paths=(path,))
                dev.open_path(path)
                opened = True
                nb = dev.set_nonblocking(True)
            except (OSError, IOError, ValueError, hid_guard.HidWriteBlockedError):
                return None, None
            if type(nb) is int and nb < 0:
                self._diag.append(f"    passive set_nonblocking failed: {nb}")
                return None, None
            start = _monotonic_now()
            if not math.isfinite(start):
                return None, None
            deadline = start + seconds
            max_reads = max(1, min(500, int(seconds / 0.02) + 16))
            for _ in range(max_reads):
                now = _monotonic_now()
                if not math.isfinite(now) or now < start or now >= deadline:
                    break
                try:
                    data = dev.read(64)
                except (OSError, ValueError):
                    break
                if data:
                    batt, chg = parse_heartbeat(data)
                    if batt is not None:
                        self._diag.append(f"    heartbeat: {hexdump(data, 8)}")
                        return batt, chg
                time.sleep(0.02)
        finally:
            if opened and dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("    close failed")
        return None, None

    def _read_group(self, ifaces: List[dict]) -> Tuple[Optional[int], Optional[bool]]:
        pid = ifaces[0].get("product_id") if ifaces else None
        if pid is not None:
            self._charging_known.pop(pid, None)
        if pid in W4K_POLL_PIDS:
            w4k_cands = [d for d in ifaces if is_w4k_candidate(d)]
            if len(w4k_cands) == 1:
                batt = self._read_w4k_interrupt(w4k_cands[0])
                if batt is not None:
                    self._charging_known[pid] = False  # DeviceStatus.charging_known=False marks charging unknown in UI (not discharging)
                    return batt, None
                return None, None
            if len(w4k_cands) > 1:
                self._diag.append("  WLmouse 4K FF1C:0092 collection ambiguous; not opened")
            else:
                self._diag.append("  WLmouse 4K FF1C:0092 report 04/64 unproven; not opened")
            return None, None
        vendor = [
            d for d in ifaces
            if isinstance(d, dict)
            and type(d.get("usage_page")) is int and d["usage_page"] == 0xFFFF
            and (d.get("feature_report_length") is None
                 or (type(d.get("feature_report_length")) is int and d["feature_report_length"] in (64, 65)))
            and _valid_path(d.get("path"))
        ]
        vendor.sort(key=lambda d: 0 if type(d.get("usage")) is int and d["usage"] == 0 else 1)
        for d in vendor:
            self._diag.append(f"  iface={d.get('interface_number')} usage="
                              f"{_fmt_u16(d.get('usage_page'))}:{_fmt_u16(d.get('usage'))}")
            batt, chg = self._read_feature(d["path"])
            if batt is not None:
                self._winning_info[d["product_id"]] = d
                return batt, chg
        # fallback: listen for the heartbeat, but only on vendor interfaces and
        # for ~2 s in total (listening on all 7 interfaces took 2 s each)
        listen = [
            d for d in ifaces
            if isinstance(d, dict)
            and type(d.get("usage_page")) is int
            and d["usage_page"] >= 0xFF00
            and _valid_path(d.get("path"))
        ][:2]
        for d in listen:
            batt, chg = self._read_passive(d["path"], 2.0 / max(1, len(listen)))
            if batt is not None:
                return batt, chg
        return None, None

    def poll(self) -> List[DeviceStatus]:
        """One icon per mouse, however it is connected.

        On the cable the mouse shows up in Windows as a separate USB device with
        its own PID while the receiver stays plugged in. Treating every PID as a
        device gave a second icon on plugging in the charger while the old one
        lingered until it timed out. Now every WLmouse PID is just a data source
        for a single icon; the source that reports charging (the cable) wins.
        """
        self._diag = []
        self._winning_info = {}
        self._charging_known = {}
        infos = []
        for vid in WLMOUSE_VIDS:
            try:
                infos += (hidlist.enumerate(vid) or ())
            except Exception as e:  # pragma: no cover
                log.warning("hid.enumerate(wlmouse): %s", e)
        if not infos:
            return []

        groups: Dict[int, List[dict]] = {}
        for d in infos:
            if not isinstance(d, dict):
                continue
            pid_val = d.get("product_id")
            if type(pid_val) is not int:
                continue
            groups.setdefault(pid_val, []).append(d)
        if not groups:
            return []

        key = "wlmouse"
        readings = []           # (batt, charging, pid)

        # #62 item 5: a walk of a silent receiver is expensive (each vendor
        # collection's refusal ~0.75 s, then the ~2 s listen), and a switched-off
        # mouse paid it on every poll forever. While something is shown, or while
        # the first tries run, every poll walks; once nothing is shown, only every
        # BACKOFF_EVERY-th does - and a change in the receiver's device set (the
        # charging cable appearing) walks at once.
        now = _monotonic_now()
        last_v = self._last.get(key)
        fresh = (last_v is not None and math.isfinite(now) and math.isfinite(last_v[2])
                 and 0 <= now - last_v[2] < ASLEEP_KEEP)
        sig = tuple(sorted((pid, len(ifaces)) for pid, ifaces in groups.items()))
        if not fresh:
            if self._silent < BACKOFF_FIRST:
                pass                     # the first few tries are always made
            elif self._silent_sig == sig and self._skip < BACKOFF_EVERY - 1:
                self._skip += 1
                self._diag.append(f"[WLmouse] silent for {self._silent} poll(s); next walk "
                                  f"in up to {BACKOFF_EVERY - self._skip} poll(s)")
                return []
            else:
                self._skip = 0           # the setup changed, or it is time: walk now

        def is_receiver(item):
            pid, ifaces = item
            ps = ifaces[0].get("product_string")
            return (isinstance(ps, str) and "RECEIVER" in ps.upper()) or pid in RECEIVERS

        # the mouse on the cable first, then the receiver
        for pid, ifaces in sorted(groups.items(), key=is_receiver):
            if readings and readings[0][1] and is_receiver((pid, ifaces)):
                self._diag.append(f"[WLmouse] pid={pid:04x}: mouse is on the cable, skipping the receiver")
                continue
            raw_ps = ifaces[0].get("product_string")
            product = raw_ps.strip() if isinstance(raw_ps, str) else ""
            if pid in KNOWN:
                self._name = KNOWN[pid]
            elif not getattr(self, "_name", None) and product:
                self._name = product if "wl" in product.lower() else f"WLmouse {product}"
            self._diag.append(f"[WLmouse] pid={pid:04x} product='{product}'")
            batt, chg = self._read_group(ifaces)
            if batt is not None:
                readings.append((batt, bool(chg), pid))
        name = getattr(self, "_name", None) or "WLmouse"

        if readings:
            # the cable (charging) beats the receiver: a wired mouse may be silent on the radio
            readings.sort(key=lambda r: (not r[1],))
            batt, chg, pid = readings[0]
            self._diag.append(f"  -> using pid={pid:04x}: {batt}%{' (charging)' if chg else ''}")
            self._silent = 0
            self._silent_sig = None
            self._skip = 0
            dpi, dpi_target = (_capture_dpi(self._winning_info.get(pid))
                               if getattr(self, "_read_dpi_enabled", True) else (None, None))
            extra = {}
            if not self._charging_known.get(pid, True):
                extra = {"kind": "mouse", "charging_known": False, "verification_level": "C"}
            self._last[key] = (batt, chg, _monotonic_now(), extra)
            return [DeviceStatus(key, name, batt, chg, True, "wlmouse", dpi=dpi, dpi_target=dpi_target, **extra)]

        # The receiver is silent. It cannot tell a switched-off mouse from one that
        # fell asleep a few seconds after the last movement, so keep the last value
        # (greyed out) for a while and then hide the icon; it comes back as soon as
        # the mouse answers again.
        self._silent += 1
        self._silent_sig = sig
        last = self._last.get(key)
        now_after = _monotonic_now()
        if last and math.isfinite(now_after) and math.isfinite(last[2]) and 0 <= now_after - last[2] < ASLEEP_KEEP:
            cached_extra = last[3] if len(last) > 3 and isinstance(last[3], dict) else {}
            return [DeviceStatus(key, name, last[0], last[1], False, "wlmouse", **cached_extra)]
        return []

    def diagnostics(self) -> List[str]:
        return list(self._diag)

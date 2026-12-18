"""Grade-C ROG receiver mouse battery and DPI stage candidates, pending hardware validation.

Protocol facts only: seerge/g-helper 0bda6b55317f (GPL-3.0), documented in
docs/rog-omni-ghelper.md section 2.2. Independent implementation: reads Col01
(01 A0) when proven 01/64 for paired mouse naming and Col03 onboard DPI stage
read/switch (03 51 31 09 00 <stage>); no Booster, keyboard, initialization,
flash write, or custom DPI value writes.
"""
import hashlib
import json
import re
import time
from dataclasses import replace
from datetime import datetime, timezone
from typing import Dict, List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x0B05
PIDS = {
    0x1ACE: "ROG OMNI 接收器（鼠标）",
    0x1AD0: "ROG SPEEDNOVA 8K 接收器（鼠标）",
    0x1DBF: "ROG Gladius IV Ace",
}
INTERFACES = {
    0x1ACE: 2,
    0x1AD0: 2,
    0x1DBF: 3,
}
REPORT_ID = 0x03
PAIR_REPORT_ID = 0x01
REPORT_BYTES = 64
PAIR_REQUEST = bytes([PAIR_REPORT_ID, 0xA0]) + bytes(REPORT_BYTES - 2)
READ_TIMEOUT_MS = 300
MAX_READS = 4
ECHO = (0x03, 0x12, 0x07)
ASLEEP_KEEP = 300
_ASLEEP = object()

# Paired OMNI mouse PIDs from G-Helper PeripheralsProvider.cs (0bda6b55317f).
# pair_pid -> (name, max_stages, min_dpi, max_dpi, dpi_step, dpi_xy, can_change_count)
OMNI_DPI_MODELS: Dict[int, Tuple[str, int, int, int, int, bool, bool]] = {
    0x1C0E: ("ROG Keris II Origin", 4, 100, 42000, 50, True, True),
    0x1D4E: ("ROG Keris II Origin KJP", 4, 100, 42000, 50, True, True),
    0x1B65: ("ROG Harpe Ace Mini", 4, 100, 42000, 50, True, True),
    0x1A94: ("ROG Harpe Ace Aim Lab Edition", 4, 50, 36000, 50, True, False),
    0x1B68: ("ROG Harpe Ace Extreme", 4, 50, 42000, 50, True, False),
    0x1B69: ("ROG Harpe Ace Extreme", 4, 50, 42000, 50, True, False),
    0x1AD7: ("ROG Strix Impact III Wireless", 4, 100, 36000, 50, True, False),
    0x1A72: ("ROG Gladius III Aimpoint", 4, 100, 36000, 50, True, False),
    0x1A68: ("ROG Keris Wireless Aimpoint", 4, 100, 36000, 50, True, False),
    0x1A6A: ("ROG Keris Wireless Aimpoint", 4, 100, 36000, 50, True, False),
    0x1B18: ("ROG Keris II Ace", 4, 100, 42000, 50, True, False),
    0x1B1A: ("ROG Keris II Ace", 4, 100, 42000, 50, True, False),
}
IDENTITY_KEYS = ("vendor_id", "product_id", "physical_id", "path", "serial_number")


def make_request():
    return [0x03, 0x12, 0x07] + [0] * 61


def _frame(reply):
    return (isinstance(reply, (bytes, bytearray, list, tuple))
            and len(reply) == REPORT_BYTES
            and all(type(n) is int and 0 <= n <= 255 for n in reply))


def parse_reply(reply):
    if (not _frame(reply) or tuple(reply[:3]) != ECHO
            or not 1 <= reply[5] <= 100):
        return None
    return reply[5], reply[10] > 0, ""


def _has_control_chars(text):
    return any(ord(ch) < 0x20 or ord(ch) == 0x7F for ch in text)


def _receiver(info):
    if not isinstance(info, dict):
        return False
    return (type(info.get("vendor_id")) is int and info["vendor_id"] == VID
            and type(info.get("product_id")) is int and info["product_id"] in PIDS)


def _collection(info):
    if not isinstance(info, dict):
        return False
    pid = info.get("product_id")
    expected_iface = INTERFACES.get(pid) if type(pid) is int else None
    if (expected_iface is None
            or any(type(info.get(field)) is not int for field in (
                "interface_number", "usage_page", "usage"))
            or (info["interface_number"], info["usage_page"], info["usage"]) != (expected_iface, 0xFF01, 1)):
        return False
    path = info.get("path")
    if not isinstance(path, (bytes, str)) or not path:
        return False
    try:
        text = path.decode("utf-8") if isinstance(path, bytes) else path
    except UnicodeError:
        return False
    # The boundary excludes Col030 and arbitrary suffixes. No other collection
    # or a token in the instance/serial segment can substitute for this route.
    parts = text.split("#")
    return (len(parts) >= 3 and not _has_control_chars(text)
            and re.search(rf"&mi_{expected_iface:02x}&col03(?:&|$)", parts[1], re.I) is not None)


def _reports(info, report_id: str = "3"):
    if not isinstance(info, dict):
        return False
    for direction in ("input", "output"):
        maximum = info.get(direction + "_report_length")
        sizes = info.get(direction + "_report_sizes")
        if (type(maximum) is not int or not REPORT_BYTES <= maximum <= 4096
                or info.get(direction + "_report_proof") not in ("caps", "descriptor")
                or not isinstance(sizes, dict) or not sizes
                or any(not isinstance(key, str) or not key.isascii() or not key.isdecimal()
                       or len(key) > 3 or str(int(key)) != key or not 0 <= int(key) <= 255
                       or type(size) is not int or not 2 <= size <= maximum
                       for key, size in sizes.items())
                or max(sizes.values()) != maximum
                or sizes.get(report_id) != REPORT_BYTES):
            return False
    return True


def _pair_collection(info) -> bool:
    """Match the proven MI_02&Col01 pair-list HID collection on OMNI/SPEEDNOVA receivers."""
    if (not _receiver(info)
            or info.get("product_id") not in (0x1ACE, 0x1AD0)
            or info.get("interface_number") != 2):
        return False
    usage_page = info.get("usage_page")
    if type(usage_page) is not int or not 0xFF00 <= usage_page <= 0xFFFF:
        return False
    path = info.get("path")
    if not isinstance(path, (bytes, str)):
        return False
    try:
        text = path.decode("utf-8") if isinstance(path, bytes) else path
    except UnicodeError:
        return False
    parts = text.split("#")
    return (len(parts) >= 3 and not _has_control_chars(text)
            and re.search(r"&mi_02&col01(?:&|$)", parts[1], re.I) is not None)


def _pick_pair(infos, physical: str) -> Optional[dict]:
    candidates = [
        info for info in infos
        if isinstance(info, dict) and info.get("physical_id") == physical and _pair_collection(info)
    ]
    if len(candidates) != 1 or not _reports(candidates[0], "1"):
        return None
    return candidates[0]


def parse_omni_mouse_pid(frame) -> Optional[int]:
    """Decode the 01 A0 pairing list and return one known OMNI mouse PID or None."""
    if not _frame(frame) or frame[0] != PAIR_REPORT_ID or frame[1] != 0xA0:
        return None
    pids: List[int] = []
    pos = 5
    terminated = False
    while pos + 1 < REPORT_BYTES:
        pid = frame[pos] | (frame[pos + 1] << 8)
        if pid == 0:
            terminated = True
            break
        pids.append(pid)
        if len(pids) > 2:
            return None
        pos += 4
    if not terminated or not pids:
        return None
    if len(pids) == 2 and pids[0] == pids[1]:
        return None
    matched = [pid for pid in pids if pid in OMNI_DPI_MODELS]
    if len(matched) != 1:
        return None
    return matched[0]


def _dpi_token(target: dict) -> str:
    identity = dict(target)
    path = identity.get("path")
    if isinstance(path, bytes):
        identity["path"] = path.hex()
    return hashlib.sha256(
        json.dumps(identity, sort_keys=True, separators=(",", ":")).encode()
    ).hexdigest()


def _dpi_view(
    target: dict,
    active: int,
    min_dpi: int,
    max_dpi: int,
    step_dpi: int,
    error: Optional[str] = None,
) -> dict:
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
        "canEditValue": False,
        "current": stages[active],
        "stages": stages,
        "activeStageIndex": active if 0 <= active < len(stages) else None,
        "minDpi": min_dpi,
        "maxDpi": max_dpi,
        "stepDpi": step_dpi,
        "stageSource": "onboard",
        "checkedAtUtc": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "targetToken": _dpi_token(target) if writable else None,
        "error": error or (None if writable else "dpi_ambiguous_stages"),
    }


def _omni_read_reply(dev, prefix: Tuple[int, ...]) -> List[int]:
    for _ in range(MAX_READS):
        raw = dev.read(REPORT_BYTES, READ_TIMEOUT_MS)
        if raw is None or isinstance(raw, (bytes, bytearray, list, tuple)) and not raw:
            break
        if not _frame(raw):
            continue
        if not any(raw):
            raise ValueError("dpi_read_failed")
        if raw[0] != REPORT_ID:
            continue
        if tuple(raw[1:3]) == (0xFF, 0xAA) or not any(raw[1:4]):
            raise ValueError("dpi_read_failed")
        if len(raw) >= len(prefix) and tuple(raw[:len(prefix)]) == prefix:
            return list(raw)
    raise ValueError("dpi_read_failed")


def _omni_exchange(dev, request_head: List[int], echo_prefix: Tuple[int, ...]) -> List[int]:
    frame = bytes(request_head) + bytes(REPORT_BYTES - len(request_head))
    written = dev.write(frame)
    if written is not None and (type(written) is not int or written != REPORT_BYTES):
        raise ValueError("dpi_write_failed")
    return _omni_read_reply(dev, echo_prefix)


def _dpi_state(dev, info: dict, pair_pid: int) -> Tuple[dict, dict, int]:
    _, max_stages, min_dpi, max_dpi, step, dpi_xy, can_change_count = OMNI_DPI_MODELS[pair_pid]
    r_prof = _omni_exchange(dev, [REPORT_ID, 0x12, 0x00], (REPORT_ID, 0x12, 0x00))
    if len(r_prof) < 13:
        raise ValueError("dpi_invalid_profile")
    count = max_stages
    if can_change_count and len(r_prof) > 19:
        dyn_count = r_prof[19]
        if 2 <= dyn_count <= max_stages:
            count = dyn_count
    profile = r_prof[11] + 1
    stage_raw = r_prof[12]
    if not 1 <= stage_raw <= count:
        raise ValueError("dpi_invalid_active_stage")
    active = stage_raw - 1
    floor_dpi = min(min_dpi, step)
    axes: List[List[int]] = []
    if dpi_xy:
        r_dpi = _omni_exchange(dev, [REPORT_ID, 0x12, 0x04, 0x02], (REPORT_ID, 0x12, 0x04, 0x02))
        if len(r_dpi) < 5 + count * 4:
            raise ValueError("dpi_invalid_stages")
        for i in range(count):
            base = 5 + i * 4
            x_raw = r_dpi[base] | (r_dpi[base + 1] << 8)
            y_raw = r_dpi[base + 2] | (r_dpi[base + 3] << 8)
            x_dpi = x_raw * step + step
            y_dpi = y_raw * step + step
            if not (floor_dpi <= x_dpi <= max_dpi and floor_dpi <= y_dpi <= max_dpi):
                raise ValueError("dpi_invalid_stage")
            axes.append([x_dpi, y_dpi])
    else:
        r_dpi = _omni_exchange(dev, [REPORT_ID, 0x12, 0x04, 0x00], (REPORT_ID, 0x12, 0x04, 0x00))
        if len(r_dpi) < 5 + count * 2:
            raise ValueError("dpi_invalid_stages")
        for i in range(count):
            base = 5 + i * 2
            raw_val = r_dpi[base] | (r_dpi[base + 1] << 8)
            val = raw_val * step + step
            if not (floor_dpi <= val <= max_dpi):
                raise ValueError("dpi_invalid_stage")
            axes.append([val, val])
    target = {key: info.get(key) for key in IDENTITY_KEYS}
    target.update(provider="asus_omni", pair_pid=pair_pid, profile=profile, stages=axes)
    return _dpi_view(target, active, min_dpi, max_dpi, step), target, active


def _read_pair_pid(pair_info: dict) -> Optional[int]:
    dev = None
    try:
        dev = hid_guard.open_device("asus_omni", allowed_paths=(pair_info["path"],))
        dev.open_path(pair_info["path"])
        written = dev.write(PAIR_REQUEST)
        if written is not None and (type(written) is not int or written != REPORT_BYTES):
            return None
        for _ in range(MAX_READS):
            raw = dev.read(REPORT_BYTES, READ_TIMEOUT_MS)
            if raw is None or isinstance(raw, (bytes, bytearray, list, tuple)) and not raw:
                break
            if _frame(raw) and raw[0] == PAIR_REPORT_ID and raw[1] == 0xA0:
                return parse_omni_mouse_pid(raw)
    except (OSError, ValueError, RuntimeError, TypeError, KeyError, IndexError):
        return None
    finally:
        if dev is not None:
            try:
                dev.close()
            except (OSError, ValueError, RuntimeError):
                pass
    return None


def _capture_dpi(info: dict, pair_pid: int) -> Tuple[Optional[dict], Optional[dict]]:
    if info.get("modelSource", info.get("model_source")) == "pack":
        return None, None
    dev = None
    try:
        dev = hid_guard.open_device("asus_omni", allowed_paths=(info["path"],))
        dev.open_path(info["path"])
        view, target, _ = _dpi_state(dev, info, pair_pid)
        return view, target if view["canSet"] else None
    except (OSError, ValueError, RuntimeError, TypeError, KeyError, IndexError):
        return None, None
    finally:
        if dev is not None:
            try:
                dev.close()
            except (OSError, ValueError, RuntimeError):
                pass


def set_device_dpi(inventory, target, value, expected_dpi, target_token, mode="stage", stage_index=None):
    """Switch one existing OMNI mouse stage via 03 51 31 09 00 <stage> without flash save; never retry."""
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
        if mode != "stage":
            return result("dpi_device_readonly")
        if (not isinstance(target, dict)
                or target.get("provider") != "asus_omni"
                or target.get("pair_pid") not in OMNI_DPI_MODELS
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
        if stage_index is not None:
            if type(stage_index) is not int or not 0 <= stage_index < len(offered) or offered[stage_index] != value:
                return result("dpi_unsupported_value")
        physical = target.get("physical_id")
        if not isinstance(physical, str) or not physical:
            return result("dpi_target_changed")
        scoped = [d for d in inventory if isinstance(d, dict) and d.get("physical_id") == physical]
        identities = [d for d in scoped if _receiver(d)]
        col03_candidates = [d for d in identities if _collection(d)]
        if (len(col03_candidates) != 1
                or not _reports(col03_candidates[0], "3")
                or not all(col03_candidates[0].get(key) == target.get(key) for key in IDENTITY_KEYS)):
            return result("dpi_target_changed")
        info = col03_candidates[0]
        if info.get("modelSource", info.get("model_source")) == "pack":
            return result("dpi_target_changed")
        pair_info = _pick_pair(scoped, physical)
        if not pair_info:
            return result("dpi_target_changed")
        fresh_pair_pid = _read_pair_pid(pair_info)
        if fresh_pair_pid != target["pair_pid"]:
            return result("dpi_target_changed")
        dev = hid_guard.open_device("asus_omni", allowed_paths=(info["path"],), allow_dpi_write=True)
        dev.open_path(info["path"])
        view, fresh, fresh_active = _dpi_state(dev, info, fresh_pair_pid)
        if not view["canSet"] or view["targetToken"] != target_token:
            return result("dpi_target_changed")
        if view["current"] != expected_dpi:
            return result("dpi_current_changed")
        index = stage_index if stage_index is not None else offered.index(value)
        if index == fresh_active:
            return result(success=True)
        frame = bytes([REPORT_ID, 0x51, 0x31, 0x09, 0x00, index + 1]) + bytes(REPORT_BYTES - 6)
        attempted = True
        written = dev.write(frame)
        if written is not None:
            if type(written) is not int or written <= 0:
                return result("dpi_write_failed", unknown=False)
            if written < REPORT_BYTES:
                return result("dpi_readback_unconfirmed", unknown=True)
        _omni_read_reply(dev, (REPORT_ID, 0x51, 0x31, 0x09))
        after_view, after_target, after_active = _dpi_state(dev, info, fresh_pair_pid)
        if (after_target["stages"] != fresh["stages"]
                or after_target["profile"] != fresh["profile"]
                or after_target["pair_pid"] != fresh["pair_pid"]
                or after_active != index):
            view = after_view
            return result("dpi_readback_mismatch", unknown=True)
        view = after_view
        return result(success=True)
    except (OSError, ValueError, RuntimeError, TypeError, KeyError, IndexError):
        return result("dpi_readback_unconfirmed" if attempted else "dpi_read_failed", unknown=attempted)
    finally:
        if dev is not None:
            try:
                dev.close()
            except (OSError, ValueError, RuntimeError):
                pass


class AsusOmniProvider(Provider):
    name = "asus_omni"

    def __init__(self):
        self._diag = []
        self._last = {}

    def _pick(self, infos):
        identities = [info for info in infos if _receiver(info)]
        if not identities:
            self._diag.append("OMNI identity mismatch; not opened")
            return None
        # Count routes before report proof: an incomplete second route must
        # not be discarded merely to make the first one eligible for a write.
        candidates = [info for info in identities if _collection(info)]
        if not candidates:
            self._diag.append("OMNI collection mismatch; not opened")
        elif len(candidates) != 1:
            self._diag.append("OMNI collection ambiguous; not opened")
        elif not _reports(candidates[0]):
            self._diag.append("OMNI report 03/64 unproven; not opened")
        else:
            return candidates[0]
        return None

    def _query(self, dev):
        request = make_request()
        try:
            written = dev.write(request)
            if type(written) is not int or written != REPORT_BYTES:
                self._diag.append("OMNI battery query write failed; no retry")
                return None
        except Exception:
            self._diag.append("OMNI battery query write failed; no retry")
            return None
        # No drain, resend or other command. Each read has the same bounded
        # timeout; the engine's existing child/round budgets remain unchanged.
        for _ in range(MAX_READS):
            try:
                raw = dev.read(REPORT_BYTES, READ_TIMEOUT_MS)
            except Exception:
                self._diag.append("OMNI input read failed")
                return None
            if raw is None or isinstance(raw, (bytes, bytearray, list, tuple)) and not raw:
                break
            if not _frame(raw):
                continue
            if not any(raw):
                self._diag.append("OMNI empty reply or asleep; no new reading")
                return None
            if raw[0] != REPORT_ID:
                continue
            if tuple(raw[1:3]) == (0xFF, 0xAA):
                self._diag.append("OMNI mouse offline/asleep (FF AA)")
                self._diag.append("OMNI empty reply or asleep; no new reading")
                return _ASLEEP
            if not any(raw[1:4]):
                self._diag.append("OMNI empty reply or asleep; no new reading")
                return None
            if tuple(raw[:3]) != ECHO:
                continue
            if raw[5] == 0:
                self._diag.append("OMNI zero battery; no new reading")
                return None
            if raw[5] > 100:
                self._diag.append("OMNI battery out of range")
                return None
            return parse_reply(raw)
        self._diag.append("OMNI no echo within read limit")
        return None

    def poll(self):
        self._diag = []
        if hid is None:
            self._diag.append("OMNI HID backend unavailable")
            return []
        try:
            inventory = hidlist.enumerate(VID)
        except Exception:
            self._diag.append("OMNI enumeration failed")
            return []
        groups = {}
        for info in (inventory or ()):
            if not isinstance(info, dict):
                continue
            if not _receiver(info):
                self._diag.append("OMNI identity mismatch; not opened")
                continue
            physical = info.get("physical_id")
            if (not isinstance(physical, str) or not physical.strip()
                    or _has_control_chars(physical)
                    or physical.casefold().startswith("collection:")):
                self._diag.append("OMNI USB parent unproven; not opened")
                continue
            groups.setdefault(physical, []).append(info)
        result = []
        now = time.monotonic()
        self._last = {key: sample for key, sample in self._last.items()
                      if key in groups and 0 <= now - sample[0] <= ASLEEP_KEEP}
        for physical, infos in groups.items():
            info = self._pick(infos)
            if info is None:
                continue
            dev = None
            reading = None
            try:
                dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
                dev.open_path(info["path"])
            except Exception:
                self._diag.append("OMNI open failed")
            else:
                reading = self._query(dev)
            finally:
                if dev is not None:
                    try:
                        dev.close()
                    except Exception:
                        self._diag.append("OMNI HID handle close failed")
            if reading is _ASLEEP:
                sample = self._last.get(physical)
                if (sample and sample[1] == info["path"]
                        and 0 <= time.monotonic() - sample[0] <= ASLEEP_KEEP):
                    result.append(replace(sample[2], online=False, cached=True, charging_known=False))
            elif reading is not None:
                card_name = PIDS[info["product_id"]]
                dpi_view, dpi_target = None, None
                pair_info = _pick_pair(infos, physical)
                if pair_info:
                    pair_pid = _read_pair_pid(pair_info)
                    if pair_pid in OMNI_DPI_MODELS:
                        card_name = OMNI_DPI_MODELS[pair_pid][0]
                        if getattr(self, "_read_dpi_enabled", True):
                            dpi_view, dpi_target = _capture_dpi(info, pair_pid)
                status = DeviceStatus(
                    key=f"{self.name}:{physical}", name=card_name, level=reading[0],
                    charging=reading[1], source=self.name, kind="mouse", physical_id=physical,
                    connection_known=True, charging_known=True, verification_level="C",
                    dpi=dpi_view, dpi_target=dpi_target)
                measured = datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")
                self._last[physical] = (time.monotonic(), info["path"], replace(status, measured_at_utc=measured))
                result.append(status)
        return result

    def diagnostics(self):
        return list(self._diag)

    def set_device_dpi(self, inventory, target, value, expected_dpi, target_token, mode="stage", stage_index=None):
        return set_device_dpi(
            inventory, target, value, expected_dpi, target_token, mode=mode, stage_index=stage_index
        )

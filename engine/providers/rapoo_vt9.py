"""Grade-C Rapoo VT9 PRO read-only status (Feature 0x2A) and passive 0xBB input.

Evidence: OpenMouse 93c4cc601d448ea481eb59d7b785eec75ae16ec2 (docs/rapoo-vt9-pro-testing.md,
src/rapoo/index.ts for 24AE:4405 cable), user diagnostics for
24AE:1221 (Rapoo VT9 PRO Dual 8K exposing FF0B:0104 + FF00:000E), #1172 live capture
for 24AE:1601, #2809 live hardware report for 24AE:1205 (Feature 0x2A overstated +43% vs
official while exposing FF00:0002 Input 0xBB=7B and no FF00:000E 0xBB), and
ferloom/Wireless-Device-Battery-Monitor src/drivers/rapoo.rs@66bdecaa (mapping
24AE:1205 & 24AE:1211 to passive 7B FF00:0002 0xBB B0 .. LL).

Strictly read-only / zero writes: never calls write(), send_feature_report(), or 0xBA.
- Primary channel (24AE:1221): FF0B:0104 GET_FEATURE report 0x2A (ID 42), proven >= 10 bytes.
- Fallback channel (24AE:1221): FF00:000E passive Input report 0xBB (ID 187), proven >= 7 bytes.
- Passive-only channel (24AE:1200/1205/1211/1214/1244/1601/1851/185A/4405): unique Input 0xBB-proven
  FF00:0002 collection (>= 7 bytes; sibling FF00:0002 0xBC / FF00:000E / FF0B:0104 are never
  opened); #2853 live v1.4.3 report showed wired 24AE:4405 Feature 0x2A overstated 98% over
  24AE:1205 (43%); fails closed if any FF00:0002 sibling lacks proven input_report_sizes.
Unverified older VT9 PIDs (e.g. 24AE:1849) remain strictly excluded.
"""
from __future__ import annotations

from dataclasses import replace
from datetime import datetime, timezone
import math
import re
import time

import hid

import hid_guard
from hid_guard import HidWriteBlockedError
from battery_hid import clamp_timeout_ms, report_proof_summary
from . import hidlist
from .base import DeviceStatus, Provider
from .rapoo import (
    DRAIN_TIMEOUT_MS,
    MAX_DRAIN,
    MAX_READS,
    READ_WINDOW_MS,
    RapooProvider,
    _sizes_summary,
)

VID = 0x24AE
PIDS = {
    0x1200: "Rapoo VT9 Air",
    0x1205: "Rapoo VT9 PRO",
    0x1211: "Rapoo VT9 PRO",
    0x1214: "Rapoo Wireless Mouse",
    0x1221: "Rapoo VT9 PRO Dual 8K",
    0x1244: "Rapoo Wireless Mouse",
    0x1851: "Rapoo VT9S",
    0x185A: "Rapoo VT9 PRO",
    0x4405: "Rapoo VT9 PRO",
    0x1601: "Rapoo VT9 PRO",
}
FEATURE_COLLECTION = (0xFF0B, 0x0104)
FEATURE_ID = 0x2A
MIN_FEATURE_LEN = 10

INPUT_COLLECTION = (0xFF00, 0x000E)
PASSIVE_ONLY_COLLECTIONS = {
    0x1200: (0xFF00, 0x0002),
    0x1205: (0xFF00, 0x0002),
    0x1211: (0xFF00, 0x0002),
    0x1214: (0xFF00, 0x0002),
    0x1244: (0xFF00, 0x0002),
    0x1601: (0xFF00, 0x0002),
    0x1851: (0xFF00, 0x0002),
    0x185A: (0xFF00, 0x0002),
    0x4405: (0xFF00, 0x0002),
}
INPUT_ID = 0xBB
MIN_INPUT_LEN = 7


def _identity_consistent(value, prefix: str, pid: int) -> bool:
    """Accept only the Windows topology builder's exact USB parent and HID path."""
    if isinstance(value, bytes):
        try:
            value = value.decode("ascii")
        except UnicodeDecodeError:
            return False
    if not isinstance(value, str) or not value or "\x00" in value:
        return False
    value = value.lower()
    if not value.startswith(prefix) or len(value) <= len(prefix):
        return False
    expected_pid = f"{pid:04x}"
    for key, expected in (("vid", "24ae"), ("pid", expected_pid)):
        values = re.findall(key + r"_([0-9a-f]{4})(?![0-9a-z])", value)
        if (len(values) != value.count(key + "_")
                or any(item != expected for item in values)):
            return False
    return True


def parse_feature_battery(raw, expected_size: int):
    """Decode GET_FEATURE 0x2A on FF0B:0104 -> (percent, False, False) or None."""
    if not raw or len(raw) != expected_size or len(raw) < MIN_FEATURE_LEN:
        return None
    if raw[0] != FEATURE_ID or not any(raw[1:9]):
        return None
    level = raw[9]
    if type(level) is not int or not 0 <= level <= 100:
        return None
    return level, False, False


def parse_input_battery(raw):
    """Decode passive Input 0xBB on FF00:000E -> (percent, False, False) or None."""
    if (len(raw) < MIN_INPUT_LEN or raw[0] != INPUT_ID or raw[1] != 0xB0
            or raw[5] not in (1, 2) or type(raw[6]) is not int
            or not 0 <= raw[6] <= 100):
        return None
    return raw[6], False, False


class RapooVT9Provider(Provider):
    name = "rapoo_vt9"
    product_ids = PIDS
    collection = INPUT_COLLECTION
    input_id = INPUT_ID
    minimum_input_length = MIN_INPUT_LEN
    parse_input = staticmethod(parse_input_battery)

    def __init__(self):
        self._diag = []
        self._last = {}
        self._paths = {}
        self._handles = {}
        self._seen_inputs = {}

    def _valid_identity(self, info) -> bool:
        if not isinstance(info, dict):
            return False
        pid = info.get("product_id")
        if type(pid) is not int or pid not in self.product_ids:
            return False
        physical = info.get("physical_id")
        path = info.get("path")
        if (not isinstance(physical, str) or not physical.strip()
                or physical.strip().casefold().startswith("collection:")
                or not _identity_consistent(physical, f"pnp:usb\\vid_24ae&pid_{pid:04x}\\", pid)):
            self._diag.append("VT9 USB parent unproven; not opened")
            return False
        if not (_identity_consistent(path, f"\\\\?\\hid#vid_24ae&pid_{pid:04x}&", pid)
                or _identity_consistent(path, f"\\\\?\\hid#vid_24ae&pid_{pid:04x}#", pid)):
            self._diag.append("VT9 HID path unproven; not opened")
            return False
        return True

    def _pick_proven(self, infos, collection, direction: str, report_id: int, min_len: int):
        candidates = [
            d for d in infos
            if isinstance(d, dict)
            and type(d.get("usage_page")) is int
            and type(d.get("usage")) is int
            and (d["usage_page"], d["usage"]) == collection
        ]
        if not candidates:
            return None
        if len(candidates) != 1 or not candidates[0].get("path"):
            page, usage = collection
            self._diag.append(f"ambiguous {page:04X}:{usage:04X} collection; not opened")
            return None
        info = candidates[0]
        if not self._valid_identity(info):
            return None
        maximum = info.get(f"{direction}_report_length")
        sizes = info.get(f"{direction}_report_sizes")
        key = str(report_id)
        if (type(maximum) is not int or not min_len <= maximum <= 4096
                or not isinstance(sizes, dict) or not sizes
                or any(type(n) is not int or not 2 <= n <= maximum for n in sizes.values())
                or max(sizes.values()) != maximum
                or type(sizes.get(key)) is not int
                or not min_len <= sizes[key] <= maximum):
            self._diag.append(
                f"report {report_id:02X} unproven; sizes={_sizes_summary(sizes)}"
                + report_proof_summary(info, direction, include_declared=True) + "; not opened")
            return None
        return info

    @staticmethod
    def _has_valid_report_sizes(info, direction: str, min_len: int = 2) -> bool:
        maximum = info.get(f"{direction}_report_length")
        sizes = info.get(f"{direction}_report_sizes")
        return (type(maximum) is int and min_len <= maximum <= 4096
                and isinstance(sizes, dict) and bool(sizes)
                and all(type(n) is int and 2 <= n <= maximum for n in sizes.values())
                and max(sizes.values()) == maximum)

    def _pick_passive_only(self, infos, collection):
        candidates = [
            d for d in infos
            if isinstance(d, dict)
            and type(d.get("usage_page")) is int
            and type(d.get("usage")) is int
            and (d["usage_page"], d["usage"]) == collection
        ]
        if not candidates:
            return None
        page, usage = collection
        key = str(INPUT_ID)
        for info in candidates:
            if not self._has_valid_report_sizes(info, "input", 2):
                sizes = info.get("input_report_sizes")
                self._diag.append(
                    f"report {INPUT_ID:02X} unproven; sizes={_sizes_summary(sizes)}"
                    + report_proof_summary(info, "input", include_declared=True) + "; not opened")
                return None
        bb_candidates = [
            d for d in candidates
            if type(d["input_report_sizes"].get(key)) is int
            and MIN_INPUT_LEN <= d["input_report_sizes"][key] <= d["input_report_length"]
        ]
        if not bb_candidates:
            self._diag.append(f"report {INPUT_ID:02X} unproven on {page:04X}:{usage:04X}; not opened")
            return None
        if len(bb_candidates) != 1 or not bb_candidates[0].get("path"):
            self._diag.append(f"ambiguous {page:04X}:{usage:04X} {INPUT_ID:02X} collection; not opened")
            return None
        info = bb_candidates[0]
        if not self._valid_identity(info):
            return None
        return info

    def _read_feature(self, info):
        size = info["feature_report_sizes"][str(FEATURE_ID)]
        maximum = info["feature_report_length"]
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
            dev.open_path(info["path"])
            raw = list(dev.get_feature_report(FEATURE_ID, maximum) or [])
        except (OSError, ValueError, HidWriteBlockedError):
            self._diag.append("feature read failed; no new measurement"
                              + report_proof_summary(info, "feature"))
            return None, None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("HID handle close failed")
        if len(raw) not in (size, maximum):
            self._diag.append("feature report length mismatch; rejected"
                              + report_proof_summary(info, "feature"))
            return None, info
        parsed = parse_feature_battery(raw[:size], size)
        if parsed is None:
            self._diag.append("feature 2A empty or out of range; no new measurement")
            return None, info
        return parsed, info

    def _observe_input(self, info, raw):
        seen = self._seen_inputs.setdefault(info["path"], set())
        if len(seen) < 32:
            seen.add((raw[0], len(raw)))

    def _no_measurement(self, info):
        seen = sorted(self._seen_inputs.get(info["path"], ()))
        if not seen:
            self._diag.append("opened; no input reports; no new measurement"
                              + report_proof_summary(info, "input"))
        else:
            summary = ",".join(f"{report_id:02X}/{length}" for report_id, length in seen[:6])
            self._diag.append(f"opened; no valid report {INPUT_ID:02X}; seen=" + summary
                              + (",..." if len(seen) > 6 else "") + report_proof_summary(info, "input"))

    def _listen(self, dev, info):
        start = time.monotonic()
        deadline = start + READ_WINDOW_MS / 1000 if math.isfinite(start) else None
        expected_len = info["input_report_sizes"][str(INPUT_ID)]
        for _ in range(MAX_READS):
            if deadline is None:
                remaining_ms = READ_WINDOW_MS
            else:
                remaining = deadline - time.monotonic()
                if not math.isfinite(remaining) or remaining <= 0:
                    break
                remaining_ms = clamp_timeout_ms(remaining, READ_WINDOW_MS)
            raw = dev.read(info["input_report_length"], remaining_ms)
            if not raw:
                break
            self._observe_input(info, raw)
            if raw[0] != INPUT_ID or len(raw) not in (expected_len, info["input_report_length"]):
                continue
            parsed = parse_input_battery(raw)
            if parsed is not None:
                self._seen_inputs.pop(info["path"], None)
                return parsed
        self._no_measurement(info)
        return None

    def _drain(self, dev, info):
        newest = None
        expected_len = info["input_report_sizes"][str(INPUT_ID)]
        for _ in range(MAX_DRAIN):
            raw = dev.read(info["input_report_length"], DRAIN_TIMEOUT_MS)
            if not raw:
                break
            self._observe_input(info, raw)
            if raw[0] != INPUT_ID or len(raw) not in (expected_len, info["input_report_length"]):
                continue
            parsed = parse_input_battery(raw)
            if parsed is not None:
                newest = parsed
                self._seen_inputs.pop(info["path"], None)
        if newest is None:
            self._no_measurement(info)
        return newest

    def _read_passive(self, physical: str, infos):
        pid = infos[0].get("product_id")
        if pid in PASSIVE_ONLY_COLLECTIONS:
            info = self._pick_passive_only(infos, PASSIVE_ONLY_COLLECTIONS[pid])
        else:
            info = self._pick_proven(infos, INPUT_COLLECTION, "input", INPUT_ID, MIN_INPUT_LEN)
        if info is None:
            self._release(physical)
            return None, None
        entry = self._handles.get(physical)
        if entry is not None and entry[0] != info["path"]:
            self._release(physical)
            entry = None
        try:
            if entry is None:
                dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
                try:
                    dev.open_path(info["path"])
                except (OSError, ValueError, HidWriteBlockedError):
                    try:
                        dev.close()
                    except (OSError, ValueError):
                        self._diag.append("HID handle close failed")
                    raise
                self._handles[physical] = (info["path"], dev)
                reading = self._listen(dev, info)
            else:
                reading = self._drain(entry[1], info)
            return reading, info
        except (OSError, ValueError, HidWriteBlockedError):
            self._diag.append("input read failed; no new measurement"
                              + report_proof_summary(info, "input"))
            self._release(physical)
            return None, info

    def _release(self, physical: str):
        entry = self._handles.pop(physical, None)
        if entry is not None:
            self._seen_inputs.pop(entry[0], None)
            try:
                entry[1].close()
            except (OSError, ValueError):
                self._diag.append("HID handle close failed")

    def close(self):
        for physical in list(self._handles):
            self._release(physical)

    def __del__(self):
        try:
            self.close()
        except (OSError, ValueError, RuntimeError, AttributeError):
            pass

    def poll(self):
        self._diag = []
        try:
            inventory = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("enumeration failed; retaining history")
            return [RapooProvider._historical(s) for s in self._last.values()]

        groups = {}
        group_labels = {}
        present_paths = set()
        seen_paths = set()
        ambiguous_paths = False
        for info in inventory or ():
            if not isinstance(info, dict):
                continue
            vid = info.get("vendor_id")
            pid = info.get("product_id")
            if type(vid) is not int or vid != VID or type(pid) is not int or pid not in self.product_ids:
                continue
            path = info.get("path")
            if isinstance(path, bytes):
                if b"\x00" not in path:
                    present_paths.add(path)
                norm_path = path.decode("ascii", "surrogateescape").lower()
            elif isinstance(path, str):
                if "\x00" not in path:
                    present_paths.add(path)
                norm_path = path.lower()
            else:
                norm_path = ""
            if norm_path:
                if norm_path in seen_paths:
                    ambiguous_paths = True
                seen_paths.add(norm_path)
            physical = info.get("physical_id", "")
            if not isinstance(physical, str) or not physical.strip() or physical.strip().casefold().startswith("collection:"):
                self._diag.append("VT9 USB parent unproven; collection uniqueness unknown; not opened")
                continue
            phys_key = physical.casefold()
            group_labels.setdefault(phys_key, physical)
            groups.setdefault(phys_key, []).append(info)

        result = []
        found = set()
        for phys_key, infos in groups.items():
            physical = group_labels[phys_key]
            self._paths[phys_key] = {d.get("path") for d in infos if isinstance(d.get("path"), (bytes, str))}
            if ambiguous_paths or len({d.get("product_id") for d in infos}) != 1:
                self._diag.append("ambiguous VT9 collection path or mixed PIDs; not opened")
                self._release(phys_key)
                continue

            reading = None
            winning = None
            pid = infos[0].get("product_id")
            if pid not in PASSIVE_ONLY_COLLECTIONS:
                feature_info = self._pick_proven(infos, FEATURE_COLLECTION, "feature", FEATURE_ID, MIN_FEATURE_LEN)
                if feature_info is not None:
                    reading, winning = self._read_feature(feature_info)

            if reading is None:
                passive_reading, passive_info = self._read_passive(phys_key, infos)
                if passive_reading is not None:
                    reading, winning = passive_reading, passive_info
            else:
                self._release(phys_key)

            if reading is not None and winning is not None:
                level, charging, charging_known = reading
                received = datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")
                status = DeviceStatus(
                    f"{self.name}:{physical}", self.product_ids[winning["product_id"]],
                    level, charging, True, self.name, kind="mouse",
                    physical_id=physical, connection_known=True,
                    charging_known=charging_known, verification_level="C",
                    measured_at_utc=received, queried_at_utc=received,
                )
                self._last[phys_key] = status
                found.add(phys_key)
                result.append(status)

        for phys_key in list(self._paths):
            if phys_key in found:
                continue
            if phys_key in groups or self._paths[phys_key] & present_paths:
                if phys_key in self._last:
                    result.append(RapooProvider._historical(self._last[phys_key]))
            else:
                self._last.pop(phys_key, None)
                del self._paths[phys_key]
        for phys_key in [p for p in self._handles if p not in groups]:
            self._release(phys_key)
        return result

    def diagnostics(self):
        return list(self._diag)

"""Passive Rapoo VT nrf54L & V700DIY-98 battery notifications; no device requests.

Only the listed wireless/wired IDs below are supported, at evidence level C.
- VT mice (`PIDS`): official A HUB's Ik/dy parser receives report 07 on the
  default FF00:0002 channel. Report length must be proven from that
  collection's descriptor.
- V700DIY-98 Long Battery Edition keyboard (`KEYBOARD_PIDS`: 24AE:1924
  wireless receiver & 24AE:4824 cable): passive input only on the unique
  proven FF00:0002 or FF00:000E collection (report 0xBD sub 0x01 or fallback
  0x07, >=9 bytes); strictly zero writes (never send 0xBA mouse queries).
- VPR8 RT MASTER dock (`DOCK_PIDS`, #3975/#4001): A HUB hands the dock's report 07
  unchanged to the paired mouse's Ik/dy parser when the low nibble of its first
  byte is 0, and treats 2 as "mouse disconnected". Same passive input only.

#120's VT3S exposes a fixed-usage button array: without the opt-in descriptor
proof in topology, _pick refuses to open it. The user observed report 07 about
every 3 s; cadence for other models remains unknown. The collection handle
stays open between polls: Windows queues input reports for an open handle,
and each poll drains that queue and keeps the newest battery report. The
first poll after opening still listens briefly.
See upstream-protocols.md for the host route, UI flags and remaining unknowns.
"""
from __future__ import annotations

from dataclasses import replace
from datetime import datetime, timezone
import json
import time

import hid

from battery_hid import report_proof_summary
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x24AE
PIDS = {
    0x1410: "Rapoo VT0",
    0x1411: "Rapoo VT3S",
    0x1412: "Rapoo VT3",
    0x1413: "Rapoo VT7",
    0x1414: "Rapoo VT9",
    0x1415: "Rapoo VT1",
    0x1416: "Rapoo VT7 MAX",
    0x1417: "Rapoo VT3 MAX",
    0x1418: "Rapoo VT9 MAX",
    0x1420: "Rapoo VT0 MAX",
    0x1421: "Rapoo VT3S MAX",
    0x1422: "Rapoo VT2",
    0x1423: "Rapoo VT2 MAX",
    0x1444: "Rapoo VT1 MAX",
    0x144A: "Rapoo VT0 MAX MASTER",
    0x144B: "Rapoo VT3S MAX MASTER",
    0x1451: "Rapoo VT6",
    0x1452: "Rapoo VT6 MAX",
    0x1453: "Rapoo VT9S V2",
    0x1459: "Rapoo VT7S V2",
    0x145A: "Rapoo 无线鼠标（VPR8 RT MASTER 底座）",
    0x145B: "Rapoo VT4 V2",
    0x145D: "Rapoo VT2S V2",
    0x1460: "Rapoo VT7 V2",
    0x1462: "Rapoo VT3 V2",
    0x1464: "Rapoo VT3S V2",
    0x1466: "Rapoo VT9 V2",
    0x1468: "Rapoo VT2 V2",
    0x146A: "Rapoo VT1S V2",
    0x146C: "Rapoo VT8 V2",
    0x146D: "Rapoo VT3 MAX MASTER V2",
    0x146E: "Rapoo VT3S MAX MASTER V2",
    0x1470: "Rapoo VT7 MAX MASTER V2",
    0x1471: "Rapoo VT7S MAX MASTER V2",
    0x1473: "Rapoo VT9 MAX MASTER V2",
    0x1474: "Rapoo VT9S MAX MASTER V2",
    0x1475: "Rapoo VT2 MAX MASTER V2",
    0x1476: "Rapoo VT2S MAX MASTER V2",
    0x1477: "Rapoo VT4 MAX MASTER V2",
    0x1478: "Rapoo VT8 MAX MASTER V2",
    0x14A1: "Rapoo VT0 Air MAX",
    0x14A2: "Rapoo VT3S Air Max",
    0x14A4: "Rapoo VT2K MAX",
    0x14A5: "Rapoo VT3 PRO V2",
    0x14A6: "Rapoo VT3S PRO V2",
    0x14A7: "Rapoo VT7 PRO V2",
    0x14A8: "Rapoo VT7S PRO V2",
    0x14A9: "Rapoo VT9 PRO V2",
    0x14AA: "Rapoo VT9S PRO V2",
    0x1B01: "Rapoo VT9S MAX V2",
    0x1B02: "Rapoo VT7S MAX V2",
    0x1B03: "Rapoo VT4 MAX V2",
    0x1B04: "Rapoo VT2S MAX V2",
    0x1B05: "Rapoo VT7 MAX V2",
    0x1B06: "Rapoo VT3 MAX V2",
    0x1B07: "Rapoo VT3S MAX V2",
    0x1B08: "Rapoo VT9 MAX V2",
    0x1B09: "Rapoo VT2 MAX V2",
    0x1B0A: "Rapoo VT1S MAX V2",
    0x1B0B: "Rapoo VT8 MAX V2",
    0x1B0C: "Rapoo VT3 Air MAX V2",
    0x1B0D: "Rapoo VT3S Air MAX V2",
    0x1B0E: "Rapoo VT7 Air MAX V2",
    0x1B0F: "Rapoo VT7S Air MAX V2",
    0x1B10: "Rapoo VT9 Air MAX V2",
    0x1B11: "Rapoo VT9S Air MAX V2",
    0x1B12: "Rapoo VT2 Air MAX V2",
    0x1B13: "Rapoo VT2S Air MAX V2",
    0x1B14: "Rapoo VT4 Air MAX V2",
    0x1B15: "Rapoo VT8 Air MAX V2",
}
DOCK_PIDS = frozenset({0x145A})  # listed in PIDS too: the reading belongs to the paired mouse
KEYBOARD_PIDS = {
    0x1924: "Rapoo V700DIY-98 Long Battery Edition",
    0x4824: "Rapoo V700DIY-98 Long Battery Edition",
}
COLLECTION = (0xFF00, 0x0002)
KEYBOARD_COLLECTIONS = (
    (0xFF00, 0x0002),
    (0xFF00, 0x000E),
)
INPUT_ID = 0x07
KEYBOARD_INPUT_ID = 0xBD
KEYBOARD_MIN_INPUT_LEN = 9
READ_WINDOW_MS = 1500
MAX_READS = 32
DRAIN_TIMEOUT_MS = 1   # reading what is already queued, not waiting for more
MAX_DRAIN = 256        # bounded even if other reports keep arriving


def _sizes_summary(sizes):
    """Only descriptor report IDs and numeric lengths, never arbitrary metadata."""
    if not isinstance(sizes, dict):
        return "null"
    safe = {}
    for key, value in sizes.items():
        if (type(key) is int and 0 <= key <= 255
                or isinstance(key, str) and key.isascii() and key.isdecimal()
                and len(key) <= 3 and 0 <= int(key) <= 255):
            safe[str(key)] = value if type(value) is int and 0 <= value <= 4096 else None
    items = sorted(safe.items(), key=lambda item: (item[0] != "7", int(item[0])))
    return json.dumps(dict(items[:6]), separators=(",", ":")) + ("..." if len(items) > 6 else "")


def parse_battery(raw):
    """Offsets include the ID; never default missing battery bytes to zero.

    A HUB's wireless UI marks states 2 and 3 as charging, 1 as not charging.
    It does not distinguish full from charging. State 0 and other values do
    not establish a charging state; a valid percentage is still kept.
    """
    if len(raw) < 9 or raw[0] != INPUT_ID or not 0 <= raw[8] <= 100:
        return None
    state = raw[7]
    return raw[8], state in (2, 3), state in (1, 2, 3)


def parse_keyboard_battery(raw):
    """Parse passive Rapoo V700DIY-98 keyboard reports (0xBD 0x01 or fallback 0x07).

    Protocol facts from HaloBattery RapooProvider.cs@3c325277 (AHUB
    KBForV700DIY BD01 & capture `bd 01 00 07 00 46 00 01 54 ad cf 7d`) and
    BrimDeck DeviceProtocols.cs@ab230702. Strictly passive; never sends 0xBA.
    """
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < KEYBOARD_MIN_INPUT_LEN:
        return None
    if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
        return None
    report_id = raw[0]
    if report_id == KEYBOARD_INPUT_ID:
        if raw[1] != 0x01 or raw[7] not in (1, 2) or not 0 <= raw[8] <= 100:
            return None
        return raw[8], raw[7] == 2, True
    if report_id == INPUT_ID:
        if raw[7] not in (1, 2, 3) or not 0 <= raw[8] <= 100:
            return None
        return raw[8], raw[7] in (2, 3), True
    return None


def _has_valid_input_sizes(info):
    maximum = info.get("input_report_length")
    sizes = info.get("input_report_sizes")
    return (
        type(maximum) is int
        and 2 <= maximum <= 4096
        and isinstance(sizes, dict)
        and bool(sizes)
        and all(type(n) is int and 2 <= n <= maximum for n in sizes.values())
        and max(sizes.values()) == maximum
    )


def _proven_report_size(info, report_id, min_len):
    sizes = info.get("input_report_sizes") or {}
    size = sizes.get(str(report_id))
    maximum = info.get("input_report_length")
    if type(size) is int and type(maximum) is int and min_len <= size <= maximum:
        return size
    return None


def _accepted_keyboard_reports(info):
    accepted = {}
    for report_id in (KEYBOARD_INPUT_ID, INPUT_ID):
        size = _proven_report_size(info, report_id, KEYBOARD_MIN_INPUT_LEN)
        if size is not None:
            accepted[report_id] = size
    return accepted


def parse_dpi(raw):
    """Extract passive current X DPI from Report 07 bytes 3..4 (little-endian).

    Matches official A HUB dy(n) `xCpiVal = kc(n, 2)` after stripping report ID
    (verified against #120 real capture: 07 10 01 40 06 40 06 01 44 -> 1600 DPI).
    Zero or out-of-range values yield None (read-only passive display only).
    """
    if len(raw) < 9 or raw[0] != INPUT_ID:
        return None
    if any(type(b) is not int or not 0 <= b <= 255 for b in raw[3:5]):
        return None
    x_dpi = raw[3] | (raw[4] << 8)
    return x_dpi if 50 <= x_dpi <= 45000 else None


class RapooProvider(Provider):
    name = "rapoo"
    product_ids = PIDS
    keyboard_product_ids = KEYBOARD_PIDS
    collection = COLLECTION
    input_id = INPUT_ID
    minimum_input_length = 9
    parse_input = staticmethod(parse_battery)
    parse_dpi_value = staticmethod(parse_dpi)

    def __init__(self):
        self._diag = []
        self._last = {}  # physical USB parent -> last DeviceStatus and receive time
        self._paths = {}  # keep history if parent resolution temporarily fails
        self._handles = {}  # physical USB parent -> (collection path, open handle)
        self._seen_inputs = {}  # path -> bounded ID/length pairs since open/last valid input

    def _keyboard_pids(self):
        return self.keyboard_product_ids if self.name == "rapoo" else {}

    def _inventory_safe(self, inventory):
        return True

    def _pick(self, infos):
        candidates = [d for d in infos
                      if d.get("vendor_id") == VID and d.get("product_id") in self.product_ids
                      and (d.get("usage_page"), d.get("usage")) == self.collection]
        if len(candidates) != 1 or not candidates[0].get("path"):
            page, usage = self.collection
            self._diag.append(f"missing or ambiguous {page:04X}:{usage:04X} collection; not opened")
            return None
        info = candidates[0]
        maximum = info.get("input_report_length")
        sizes = info.get("input_report_sizes")
        key = str(self.input_id)
        if (type(maximum) is not int or not self.minimum_input_length <= maximum <= 4096
                or not isinstance(sizes, dict) or not sizes
                or any(type(n) is not int or not 2 <= n <= maximum for n in sizes.values())
                or max(sizes.values()) != maximum
                or type(sizes.get(key)) is not int
                or not self.minimum_input_length <= sizes[key] <= maximum):
            self._diag.append(f"report {self.input_id:02X} unproven; sizes={_sizes_summary(sizes)}"
                              + report_proof_summary(info, "input", include_declared=True) + "; not opened")
            return None
        return info

    def _pick_keyboard(self, infos):
        keyboard_pids = self._keyboard_pids()
        candidates = [
            d for d in infos
            if d.get("vendor_id") == VID
            and d.get("product_id") in keyboard_pids
            and (d.get("usage_page"), d.get("usage")) in KEYBOARD_COLLECTIONS
        ]
        if not candidates:
            self._diag.append("missing or ambiguous FF00:0002/FF00:000E collection; not opened")
            return None
        if len({d.get("product_id") for d in infos}) != 1:
            self._diag.append("ambiguous keyboard PIDs on USB parent; not opened")
            return None
        paths = [d.get("path") for d in candidates]
        if any(not p for p in paths) or len(set(paths)) != len(paths):
            self._diag.append("missing or ambiguous FF00:0002/FF00:000E collection; not opened")
            return None
        for info in candidates:
            if not _has_valid_input_sizes(info):
                sizes = info.get("input_report_sizes")
                self._diag.append(
                    f"report BD/07 unproven; sizes={_sizes_summary(sizes)}"
                    + report_proof_summary(info, "input", include_declared=True) + "; not opened"
                )
                return None
        bd_candidates = [
            d for d in candidates
            if _proven_report_size(d, KEYBOARD_INPUT_ID, KEYBOARD_MIN_INPUT_LEN) is not None
        ]
        if len(bd_candidates) == 1:
            return bd_candidates[0]
        if len(bd_candidates) > 1:
            self._diag.append("ambiguous FF00:0002/FF00:000E BD collection; not opened")
            return None
        r07_candidates = [
            d for d in candidates
            if _proven_report_size(d, INPUT_ID, KEYBOARD_MIN_INPUT_LEN) is not None
        ]
        if len(r07_candidates) == 1:
            return r07_candidates[0]
        if len(r07_candidates) > 1:
            self._diag.append("ambiguous FF00:0002/FF00:000E 07 collection; not opened")
            return None
        info = candidates[0]
        self._diag.append(
            f"report BD/07 unproven; sizes={_sizes_summary(info.get('input_report_sizes'))}"
            + report_proof_summary(info, "input", include_declared=True) + "; not opened"
        )
        return None

    def _observe_input(self, info, raw):
        if not isinstance(raw, (bytes, bytearray, list, tuple)) or not raw or type(raw[0]) is not int:
            return
        seen = self._seen_inputs.setdefault(info["path"], set())
        if len(seen) < 32:
            seen.add((raw[0], len(raw)))

    def _no_measurement(self, info, report_label=None):
        seen = sorted(self._seen_inputs.get(info["path"], ()))
        if not seen:
            self._diag.append("opened; no input reports; no new measurement"
                              + report_proof_summary(info, "input"))
        else:
            label = report_label or f"{self.input_id:02X}"
            summary = ",".join(f"{report_id:02X}/{length}" for report_id, length in seen[:6])
            self._diag.append(f"opened; no valid report {label}; seen=" + summary
                              + (",..." if len(seen) > 6 else "") + report_proof_summary(info, "input"))

    def _decode_frame(self, raw):
        parsed = self.parse_input(raw)
        if parsed is None:
            return None
        dpi = self.parse_dpi_value(raw) if self.parse_dpi_value is not None else None
        return parsed[0], parsed[1], parsed[2], dpi

    def _decode_dock_frame(self, raw):
        # A HUB forwards only link type 0 (2.4 GHz) to the mouse; 2 means the mouse left the dock.
        if (not isinstance(raw, (bytes, bytearray, list, tuple))
                or len(raw) < 2 or type(raw[1]) is not int or raw[1] & 0x0F != 0):
            return None
        return self._decode_frame(raw)

    @staticmethod
    def _decode_keyboard_frame(raw):
        parsed = parse_keyboard_battery(raw)
        if parsed is None:
            return None
        return parsed[0], parsed[1], parsed[2], None

    def _match_and_decode(self, info, raw, accepted=None, allow_maximum_length=False, decoder=None):
        if not isinstance(raw, (bytes, bytearray, list, tuple)) or not raw:
            return None
        if accepted is None:
            expected = info["input_report_sizes"][str(self.input_id)]
            if raw[0] != self.input_id or len(raw) != expected:
                return None
            return self._decode_frame(raw)
        expected = accepted.get(raw[0])
        if expected is None:
            return None
        valid_lengths = (expected, info["input_report_length"]) if allow_maximum_length else (expected,)
        if len(raw) not in valid_lengths:
            return None
        return (decoder or self._decode_frame)(raw)

    def _drain(self, dev, info, accepted=None, allow_maximum_length=False, decoder=None, report_label=None):
        """Newest valid battery report already queued on a handle kept open."""
        newest = None
        for _ in range(MAX_DRAIN):
            raw = dev.read(info["input_report_length"], DRAIN_TIMEOUT_MS)
            if not raw:
                break
            self._observe_input(info, raw)
            parsed = self._match_and_decode(info, raw, accepted, allow_maximum_length, decoder)
            if parsed is not None:
                newest = parsed
                self._seen_inputs.pop(info["path"], None)
        if newest is None:
            self._no_measurement(info, report_label)
        return newest

    def _release(self, physical):
        entry = self._handles.pop(physical, None)
        if entry is not None:
            self._seen_inputs.pop(entry[0], None)
            dev = entry[1]
            try:
                dev.close()
            except OSError:
                self._diag.append("HID handle close failed")

    def close(self):
        for physical in list(self._handles):
            self._release(physical)

    def __del__(self):
        try:
            self.close()
        except (OSError, ValueError, AttributeError, TypeError):
            pass

    def _listen(self, dev, info, accepted=None, allow_maximum_length=False, decoder=None, report_label=None):
        deadline = time.monotonic() + READ_WINDOW_MS / 1000
        for _ in range(MAX_READS):
            # Floor the timeout so even the last read fits the remaining budget.
            remaining_ms = min(READ_WINDOW_MS, int((deadline - time.monotonic()) * 1000))
            if remaining_ms <= 0:
                break
            raw = dev.read(info["input_report_length"], remaining_ms)
            if not raw:
                break
            self._observe_input(info, raw)
            parsed = self._match_and_decode(info, raw, accepted, allow_maximum_length, decoder)
            if parsed is not None:
                self._seen_inputs.pop(info["path"], None)
                return parsed
        self._no_measurement(info, report_label)
        return None

    @staticmethod
    def _historical(status):
        return replace(status, online=False, cached=True, wake_on_input=True,
                       connection_known=False, charging_known=False)

    def poll(self):
        self._diag = []
        try:
            inventory = hidlist.enumerate(VID)
        except OSError:
            # Failed enumeration cannot prove that a receiver left the USB tree.
            self._diag.append("enumeration failed; retaining history")
            return [self._historical(s) for s in self._last.values()]
        inventory_safe = self._inventory_safe(inventory)
        keyboard_pids = self._keyboard_pids()
        groups = {}
        present_paths = set()
        for info in inventory:
            pid = info.get("product_id")
            if info.get("vendor_id") != VID or (pid not in self.product_ids and pid not in keyboard_pids):
                continue
            present_paths.add(info.get("path"))
            physical = info.get("physical_id", "")
            if not physical or physical.startswith("collection:"):
                self._diag.append("USB parent unproven; collection uniqueness unknown; not opened")
                continue
            groups.setdefault(physical, []).append(info)
        result = []
        found = set()
        for physical, infos in groups.items():
            self._paths[physical] = {d.get("path") for d in infos if d.get("path")}
            reading = None
            is_keyboard = any(d.get("product_id") in keyboard_pids for d in infos)
            if is_keyboard:
                info = self._pick_keyboard(infos) if inventory_safe else None
                accepted = _accepted_keyboard_reports(info) if info is not None else None
                allow_max = True
                decoder = self._decode_keyboard_frame
                report_label = "BD/07"
                name_map = keyboard_pids
                device_kind = "keyboard"
            else:
                info = self._pick(infos) if inventory_safe else None
                accepted = None
                allow_max = False
                decoder = None
                report_label = None
                if info is not None and self.name == "rapoo" and info["product_id"] in DOCK_PIDS:
                    accepted = {self.input_id: info["input_report_sizes"][str(self.input_id)]}
                    decoder = self._decode_dock_frame
                name_map = self.product_ids
                device_kind = "mouse"
            if info is None:
                self._release(physical)
            else:
                entry = self._handles.get(physical)
                if entry is not None and entry[0] != info["path"]:
                    self._release(physical)
                    entry = None
                try:
                    if entry is None:
                        dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
                        try:
                            dev.open_path(info["path"])
                        except (OSError, ValueError):
                            try:
                                dev.close()
                            except OSError:
                                pass
                            raise
                        self._handles[physical] = (info["path"], dev)
                        reading = self._listen(dev, info, accepted, allow_max, decoder, report_label)
                    else:
                        reading = self._drain(entry[1], info, accepted, allow_max, decoder, report_label)
                except (OSError, ValueError):
                    self._diag.append("input read failed; no new measurement"
                                      + report_proof_summary(info, "input"))
                    self._release(physical)
            if reading is not None:
                level, charging, charging_known, dpi = reading
                received = datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")
                dpi_info = ({
                    "supported": True,
                    "canSet": False,
                    "current": dpi,
                    "stages": [dpi],
                    "stageSource": "onboard",
                    "checkedAtUtc": received,
                } if dpi is not None else None)
                status = DeviceStatus(
                    f"{self.name}:{physical}", name_map[info["product_id"]],
                    level, charging, True, self.name, kind=device_kind,
                    physical_id=physical, connection_known=True,
                    charging_known=charging_known, verification_level="C",
                    measured_at_utc=received, queried_at_utc=received,
                    dpi=dpi_info)
                self._last[physical] = status
                found.add(physical)
                result.append(status)
        # Descriptor loss/ambiguity above does not expire a receiver's history.
        # Only absence from the enumerated USB parents removes it.
        for physical in list(self._paths):
            if physical in found:
                continue
            if physical in groups or self._paths[physical] & present_paths:
                if physical in self._last:
                    result.append(self._historical(self._last[physical]))
            else:
                self._last.pop(physical, None)
                del self._paths[physical]
        for physical in [p for p in self._handles if p not in groups]:
            self._release(physical)
        return result

    def diagnostics(self):
        return list(self._diag)

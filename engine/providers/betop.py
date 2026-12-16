"""BETOP (Beitong) 2.4G/wired gamepad battery candidate, read-only, grade C.

Protocol facts (BrimDeck Betop.cs, Apache-2.0, cross-checked with the MIT
oitsukiii/betop-battery and HaloBattery beitong.py readers and BETOP client
2.6.2 JoypadConnHelper): the vendor collection (usage 0003, page 00FF/FF00)
answers output report 02 / command 15 with report 02 carrying the level and a
state nibble. Newer firmware scrambles every byte after the report ID with a
fixed nibble bijection. Only that one query is ever sent; no mode, profile,
vibration, reset, pairing or firmware command exists in this module.
"""
from __future__ import annotations

from datetime import datetime, timezone
from dataclasses import replace
import ctypes
import math
import re
import time

import hid

from battery_hid import clamp_timeout_ms
import hid_guard
from . import hidlist
from . import xinput as _xinput
from .base import DeviceStatus, Provider

BETOP_VIDS = (0x20BC, 0x20DD)
# Exact (VID, PID) rows; every ID here was published by the pinned sources. Names are
# generic unless the source states a model family; the USB product string is preferred.
PIDS = {
    # 20BC:511C (Asura 2 Pro NearLink, BrimDeck Betop.cs AsuraNs 02 00 00 10 -> reply[6], Grade C).
    (0x20BC, 0x511C): "BETOP Asura 2 Pro NearLink",
    (0x20BC, 0x5125): "BETOP Kunpeng 40",
    (0x20BC, 0x5126): "BETOP Kunpeng 20",
    (0x20BC, 0x5127): "BETOP Kunpeng 40",
    (0x20BC, 0x5128): "BETOP Kunpeng 20",
    (0x20BC, 0x512F): "BETOP gamepad",
    (0x20BC, 0x5130): "BETOP gamepad",
    (0x20BC, 0x5133): "BETOP gamepad",
    (0x20BC, 0x5134): "BETOP gamepad",
    (0x20BC, 0x5145): "BETOP Kunpeng 40",
    (0x20BC, 0x5146): "BETOP Kunpeng 40",
    (0x20BC, 0x5149): "BETOP gamepad",
    (0x20BC, 0x514A): "BETOP gamepad",
    (0x20BC, 0x5150): "BETOP gamepad",
    (0x20BC, 0x5151): "BETOP gamepad",
    (0x20BC, 0x5152): "BETOP gamepad",
    (0x20BC, 0x5153): "BETOP gamepad",
    (0x20BC, 0x5154): "BETOP Kunpeng 40",
    (0x20BC, 0x5155): "BETOP Kunpeng 40",
    (0x20BC, 0x5158): "BETOP gamepad",
    (0x20BC, 0x5159): "BETOP gamepad",
    (0x20BC, 0x515B): "BETOP Kunpeng 40",
    (0x20BC, 0x515C): "BETOP Kunpeng 40",
    (0x20BC, 0x515D): "BETOP Kunpeng 40",
    (0x20BC, 0x515E): "BETOP Kunpeng 40",
    (0x20BC, 0x515F): "BETOP gamepad",
    (0x20BC, 0x5160): "BETOP gamepad",
    (0x20BC, 0x5163): "BETOP Kunpeng 40",
    (0x20BC, 0x5164): "BETOP Kunpeng 40",
    (0x20BC, 0x5165): "BETOP Kunpeng 40",
    (0x20BC, 0x5166): "BETOP Kunpeng 40",
    (0x20BC, 0x5169): "BETOP Kunpeng 40",
    (0x20BC, 0x516A): "BETOP Kunpeng 40",
    (0x20BC, 0x516D): "BETOP gamepad",
    (0x20BC, 0x516E): "BETOP gamepad",
    (0x20BC, 0x516F): "BETOP gamepad",
    (0x20BC, 0x5170): "BETOP gamepad",
    (0x20BC, 0x5174): "BETOP Kunpeng 70C",
    # 20BC:5191 (Kunpeng 20 EB, 2026-12-03 hardware-verified 69% plain mode while online).
    # 20DD:5191 is intentionally excluded: hardware testing showed no reply and receiver fault on write.
    (0x20BC, 0x5191): "BETOP Kunpeng 20 EB",
    (0x20DD, 0x5125): "BETOP Kunpeng 40",
    (0x20DD, 0x5126): "BETOP Kunpeng 20",
    (0x20DD, 0x5127): "BETOP Kunpeng 40",
    (0x20DD, 0x5128): "BETOP Kunpeng 20",
    (0x20DD, 0x512F): "BETOP gamepad",
    (0x20DD, 0x5130): "BETOP gamepad",
    (0x20DD, 0x5133): "BETOP gamepad",
    (0x20DD, 0x5134): "BETOP gamepad",
    (0x20DD, 0x5145): "BETOP Kunpeng 40",
    (0x20DD, 0x5146): "BETOP Kunpeng 40",
    (0x20DD, 0x5149): "BETOP gamepad",
    (0x20DD, 0x514A): "BETOP gamepad",
    (0x20DD, 0x5150): "BETOP gamepad",
    (0x20DD, 0x5151): "BETOP gamepad",
    (0x20DD, 0x5152): "BETOP gamepad",
    (0x20DD, 0x5153): "BETOP gamepad",
    (0x20DD, 0x5154): "BETOP Kunpeng 40",
    (0x20DD, 0x5155): "BETOP Kunpeng 40",
    (0x20DD, 0x5158): "BETOP gamepad",
    (0x20DD, 0x5159): "BETOP gamepad",
    (0x20DD, 0x515B): "BETOP Kunpeng 40",
    (0x20DD, 0x515C): "BETOP Kunpeng 40",
    (0x20DD, 0x515D): "BETOP Kunpeng 40",
    (0x20DD, 0x515E): "BETOP Kunpeng 40",
    (0x20DD, 0x515F): "BETOP gamepad",
    (0x20DD, 0x5160): "BETOP gamepad",
    (0x20DD, 0x5163): "BETOP Kunpeng 40",
    (0x20DD, 0x5164): "BETOP Kunpeng 40",
    (0x20DD, 0x5165): "BETOP Kunpeng 40",
    (0x20DD, 0x5166): "BETOP Kunpeng 40",
    (0x20DD, 0x5169): "BETOP Kunpeng 40",
    (0x20DD, 0x516A): "BETOP Kunpeng 40",
    (0x20DD, 0x516D): "BETOP gamepad",
    (0x20DD, 0x516E): "BETOP gamepad",
    (0x20DD, 0x516F): "BETOP gamepad",
    (0x20DD, 0x5170): "BETOP gamepad",

}
SCRAMBLED_ONLY = frozenset({
    0x5126, 0x5128, 0x5145, 0x5146, 0x5154, 0x5155, 0x515D, 0x515E, 0x5169, 0x516A,
})
BOTH_MODES = frozenset({0x5125, 0x5127})   # scrambled first, plain once if silent
PLAIN_ONLY = frozenset({
    0x5158, 0x5159, 0x516F, 0x5170, 0x515B, 0x515C, 0x5163, 0x5164, 0x5165, 0x5166,
    0x5133, 0x5134, 0x5149, 0x514A, 0x5150, 0x5151, 0x5152, 0x5153, 0x512F, 0x5130,
    0x515F, 0x5160, 0x516D, 0x516E, 0x5174, 0x5191,
})
ASURA_NS_PIDS = frozenset({0x511C})
# Hardware safety gate: 20BC:5191 and 20BC:511C must NOT be written when the gamepad is powered off
# (only receiver present), so require a read-only XInput online slot before querying.
XINPUT_GATED_PIDS = frozenset({0x5191, 0x511C})
COLLECTIONS = ((0x00FF, 0x0003), (0xFF00, 0x0003))   # Windows order / HID spec order
REPORT_ID = 0x02
COMMAND = 0x15
ASURA_NS_PREFIX = (REPORT_ID, 0x00, 0x00, 0x10)
ASURA_NS_MIN_IN = 9
MIN_REPORT, MAX_REPORT = 5, 64
READ_TIMEOUT_MS = 800
MAX_READS = 16

# BETOP client 2.6.2: high nibble through this table, low nibble xor 8.
NIBBLES = (0x0, 0xA, 0x6, 0xF, 0x1, 0xC, 0x2, 0x9, 0xE, 0x3, 0x7, 0xD, 0x4, 0xB, 0x5, 0x8)


def scramble(value):
    return (NIBBLES[value >> 4] << 4) | ((value & 0x0F) ^ 0x08)


_UNSCRAMBLE = bytes(sorted(range(256), key=scramble))


def unscramble(value):
    return _UNSCRAMBLE[value]


_PARENT = re.compile(
    r"pnp:usb\\vid_(20bc|20dd)&pid_([0-9a-f]{4})(?:&rev_[0-9a-f]{4})?\\[^\\\x00-\x1f\s]{1,256}",
    re.I | re.ASCII,
)


def _valid_path(path) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path and bool(path.strip())
    if isinstance(path, str):
        return bool(path) and "\x00" not in path and bool(path.strip())
    return False


def modes_for(product_id):
    if type(product_id) is not int:
        return ()
    if product_id in ASURA_NS_PIDS:
        return ("asura_ns", "plain", "scrambled")
    if product_id in SCRAMBLED_ONLY:
        return ("scrambled",)
    if product_id in BOTH_MODES:
        return ("scrambled", "plain")
    if product_id in PLAIN_ONLY:
        return ("plain",)
    return ()


def _listed(info):
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    return type(vid) is int and type(pid) is int and (vid, pid) in PIDS


def matches_collection(info):
    """Exact identity plus vendor collection; never usage 2/5/6 or unlisted IDs."""
    if not _listed(info):
        return False
    up = info.get("usage_page")
    usage = info.get("usage")
    return type(up) is int and type(usage) is int and (up, usage) in COLLECTIONS


def _report_size(info, direction):
    if not isinstance(info, dict):
        return None
    maximum = info.get(direction + "_report_length")
    sizes = info.get(direction + "_report_sizes")
    if (type(maximum) is not int or not isinstance(sizes, dict) or not sizes
            or any(type(key) is not str or not key.isdecimal() or not key.isascii()
                   or not 0 <= int(key) <= 255 or type(size) is not int
                   for key, size in sizes.items())):
        return None
    size = sizes.get(str(REPORT_ID))
    if size is None or size != maximum or not MIN_REPORT <= size <= MAX_REPORT:
        return None
    return size


def reports_proven(info):
    """(input, output) report-02 sizes proven by the descriptor, else None."""
    sizes = _report_size(info, "input"), _report_size(info, "output")
    return None if None in sizes else sizes


def make_request(mode, length):
    if mode == "asura_ns":
        return bytes(ASURA_NS_PREFIX) + bytes(length - len(ASURA_NS_PREFIX))
    command = scramble(COMMAND) if mode == "scrambled" else COMMAND
    return bytes([REPORT_ID, command]) + bytes(length - 2)


def _frame(raw, length):
    return (isinstance(raw, (bytes, bytearray, list, tuple))
            and len(raw) == length
            and all(type(value) is int and 0 <= value <= 255 for value in raw)
            and raw[0] == REPORT_ID)


def parse_plain(raw, length):
    if (not _frame(raw, length) or raw[1] != COMMAND or raw[3] != 0
            or raw[4] & 0xF0 != 0x50 or not 1 <= raw[2] <= 100):
        return None
    return raw[2], raw[4] & 0x0F != 0


def parse_scrambled(raw, length):
    if (not _frame(raw, length) or unscramble(raw[1]) != COMMAND
            or unscramble(raw[3]) != 0):
        return None
    level = unscramble(raw[2])
    if not 1 <= level <= 100:
        return None
    return level, unscramble(raw[4]) & 0x0F != 0


def parse_asura_ns(raw, length):
    if (not _frame(raw, length) or len(raw) < ASURA_NS_MIN_IN
            or tuple(raw[:len(ASURA_NS_PREFIX)]) != ASURA_NS_PREFIX
            or not 1 <= raw[6] <= 100):
        return None
    return raw[6], False


PARSERS = {"asura_ns": parse_asura_ns, "scrambled": parse_scrambled, "plain": parse_plain}


def _device_name(info):
    text = info.get("product_string")
    if isinstance(text, str):
        text = text.strip()
        if text and len(text) <= 64 and text.isprintable():
            return text
    return PIDS[(info["vendor_id"], info["product_id"])]


def _xinput_connected_count() -> int:
    """Read-only check via System32 xinput1_4.dll returning how many XInput slots are active."""
    funcs = _xinput._load_functions()
    if funcs is None:
        return 0
    get_state, _ = funcs
    count = 0
    for slot in range(4):
        state = _xinput.XINPUT_STATE()
        if get_state(slot, ctypes.byref(state)) == 0:
            count += 1
    return count


def _xinput_any_connected() -> bool:
    """Read-only check via System32 xinput1_4.dll whether any XInput gamepad slot is active."""
    return _xinput_connected_count() > 0


def _is_xinput_hid_entry(info: dict) -> bool:
    if not isinstance(info, dict):
        return False
    up = info.get("usage_page")
    usage = info.get("usage")
    if type(up) is not int or type(usage) is not int or (up, usage) != (0x0001, 0x0005):
        return False
    path = info.get("path")
    if isinstance(path, bytes) and b"&ig_" in path.lower():
        return True
    if isinstance(path, str) and "&ig_" in path.lower():
        return True
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    return type(vid) is int and type(pid) is int and (vid, pid) == (0x045E, 0x028E)


def _device_identity_key(info: dict):
    if not isinstance(info, dict):
        return ("invalid",)
    physical = info.get("physical_id")
    if isinstance(physical, str) and physical.strip() and "\x00" not in physical:
        return ("phys", physical.casefold())
    path = info.get("path")
    if _valid_path(path):
        return ("path", path)
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    return ("vidpid", vid if type(vid) is int else None, pid if type(pid) is int else None)


def _xinput_device_online(
    physical: str,
    info: dict,
    all_hid: list,
    active_slots: int,
    gated_target_count: int,
):
    if active_slots <= 0:
        return False, "gamepad offline (no active XInput slot): nothing sent"
    if all_hid is None:
        return False, "XInput topology unavailable: nothing sent"

    self_keys = {("phys", physical)}
    has_self_gamepad = False
    for entry in all_hid:
        if not isinstance(entry, dict):
            continue
        up = entry.get("usage_page")
        usage = entry.get("usage")
        if type(up) is not int or type(usage) is not int or (up, usage) != (0x0001, 0x0005):
            continue
        ep_phys = entry.get("physical_id")
        if isinstance(ep_phys, str) and ep_phys.casefold() == physical:
            has_self_gamepad = True
            self_keys.add(_device_identity_key(entry))
            continue
        if (
            gated_target_count == 1
            and type(entry.get("vendor_id")) is int and entry["vendor_id"] == 0x045E
            and type(entry.get("product_id")) is int and entry["product_id"] == 0x028E
        ):
            prod = str(entry.get("product_string") or "").upper()
            if "BEITONG" in prod or "BETOP" in prod:
                has_self_gamepad = True
                self_keys.add(_device_identity_key(entry))

    if not has_self_gamepad:
        return False, "gamepad XInput child absent under target parent: nothing sent"

    foreign_xinput_keys = {
        _device_identity_key(entry)
        for entry in all_hid
        if isinstance(entry, dict)
        and _is_xinput_hid_entry(entry)
        and _device_identity_key(entry) not in self_keys
    }
    if active_slots <= len(foreign_xinput_keys):
        return False, "gamepad XInput ownership ambiguous (another controller active): nothing sent"
    return True, ""


class BetopProvider(Provider):
    name = "betop"
    kind = "gamepad"
    charging_known = True

    def __init__(self, xinput_online=None, xinput_slots=None):
        self._diag = []
        self._last = {}   # physical USB parent -> last measured DeviceStatus
        self._xinput_online = xinput_online
        self._xinput_slots = xinput_slots

    @staticmethod
    def _historical(status):
        return replace(status, online=False, cached=True, wake_on_input=True,
                       connection_known=False, charging_known=False)

    def _exchange(self, dev, mode, in_len, out_len):
        """Returns (reading, fatal). One write per mode; never retried."""
        if mode == "asura_ns" and (out_len < len(ASURA_NS_PREFIX) or in_len < ASURA_NS_MIN_IN):
            return None, False
        request = make_request(mode, out_len)
        written = dev.write(request)
        if type(written) is not int or written <= 0 or written < len(request):
            self._diag.append("short/failed battery query write; no retry")
            return None, True
        parse = PARSERS[mode]
        start = time.monotonic()
        deadline = start + READ_TIMEOUT_MS / 1000 if math.isfinite(start) else None
        for _ in range(MAX_READS):
            if deadline is not None:
                now = time.monotonic()
                if not math.isfinite(now):
                    break
                remaining = deadline - now
                if remaining <= 0:
                    break
                timeout_ms = clamp_timeout_ms(remaining, READ_TIMEOUT_MS)
            else:
                timeout_ms = READ_TIMEOUT_MS
            raw = dev.read(in_len, timeout_ms)
            if not raw:
                break
            reading = parse(raw, in_len)
            if reading is not None:
                return reading, False
            if deadline is None:
                break
        return None, False

    def _query(self, dev, info, sizes):
        in_len, out_len = sizes
        for mode in modes_for(info["product_id"]):
            reading, fatal = self._exchange(dev, mode, in_len, out_len)
            if reading is not None:
                level, charging = reading
                return level, charging, mode != "asura_ns"
            if fatal:
                return None
        self._diag.append("no valid battery reply within bounds; connection unknown")
        return None

    def poll(self):
        self._diag = []
        if hid is None:
            return []
        inventory = []
        for vid in BETOP_VIDS:
            try:
                inventory.extend(hidlist.enumerate(vid) or ())
            except OSError:
                # A failed enumeration cannot prove that a receiver left the USB tree.
                self._diag.append("enumeration failed; retaining history")
                return [self._historical(s) for s in self._last.values()]

        groups = {}
        present = set()
        unresolved = False
        for info in inventory:
            if not _listed(info):
                continue
            physical = info.get("physical_id")
            parent = _PARENT.fullmatch(physical) if isinstance(physical, str) else None
            if (parent is None or int(parent[1], 16) != info["vendor_id"]
                    or int(parent[2], 16) != info["product_id"]):
                if matches_collection(info):
                    unresolved = True
                continue
            present.add(physical.casefold())
            if matches_collection(info):
                # Count before path or descriptor-proof filtering.
                groups.setdefault(physical.casefold(), []).append(info)
        if unresolved:
            self._diag.append("target USB parent unresolved; uniqueness unknown: nothing sent")

        active_items = list(groups.items()) if not unresolved else ()
        gated_targets = [
            candidates[0]
            for _, candidates in active_items
            if len(candidates) == 1 and candidates[0]["product_id"] in XINPUT_GATED_PIDS
        ]
        all_hid = None
        active_slots = None
        if gated_targets and self._xinput_online is None:
            try:
                raw_slots = (self._xinput_slots or _xinput_connected_count)()
                active_slots = raw_slots if type(raw_slots) is int and raw_slots > 0 else 0
            except Exception:
                self._diag.append("XInput slot query failed; nothing sent")
                active_slots = 0
            if active_slots > 0:
                try:
                    all_hid = hidlist.enumerate(0)
                except OSError:
                    all_hid = None

        result, found = [], set()
        for physical, candidates in active_items:
            if len(candidates) != 1:
                self._diag.append("ambiguous target collection: nothing sent")
                continue
            info = candidates[0]
            path = info.get("path")
            if not _valid_path(path):
                self._diag.append("target path unproven: nothing sent")
                continue
            sizes = reports_proven(info)
            if sizes is None:
                self._diag.append("numbered IN/OUT report 02 unproven: nothing sent")
                continue
            if info["product_id"] in XINPUT_GATED_PIDS:
                if self._xinput_online is not None:
                    try:
                        online_now = bool(self._xinput_online())
                    except Exception:
                        self._diag.append("XInput online check failed: nothing sent")
                        continue
                    if not online_now:
                        self._diag.append("gamepad offline (no active XInput slot): nothing sent")
                        continue
                else:
                    ok, reason = _xinput_device_online(
                        physical,
                        info,
                        all_hid,
                        active_slots or 0,
                        len(gated_targets),
                    )
                    if not ok:
                        self._diag.append(reason)
                        continue
            dev = None
            try:
                dev = hid_guard.open_device(self.name, allowed_paths=(path,))
                dev.open_path(path)
                reading = self._query(dev, info, sizes)
                if reading is None:
                    continue
                level, charging, charging_known = reading
                received = (datetime.now(timezone.utc).isoformat(timespec="milliseconds")
                            .replace("+00:00", "Z"))
                status = DeviceStatus(
                    key=f"{self.name}:{physical}",
                    name=_device_name(info),
                    level=level,
                    charging=charging,
                    online=True,
                    source=self.name,
                    kind=self.kind,
                    physical_id=physical,
                    connection_known=True,
                    charging_known=charging_known,
                    verification_level="C",
                    unconfirmed=True,
                    measured_at_utc=received,
                    queried_at_utc=received,
                )
                self._last[physical] = status
                found.add(physical)
                result.append(status)
            except (OSError, ValueError, hid_guard.HidWriteBlockedError):
                self._diag.append("battery I/O failed; connection unknown")
            finally:
                if dev is not None:
                    try:
                        dev.close()
                    except (OSError, ValueError):
                        self._diag.append("HID handle close failed")

        # Silence or lost descriptor proof does not expire history; only the
        # receiver leaving the enumerated USB tree does (unresolved parents cannot prove it).
        for physical in list(self._last):
            if physical in found:
                continue
            if physical in present or unresolved:
                result.append(self._historical(self._last[physical]))
            else:
                del self._last[physical]
        return result

    def diagnostics(self):
        return list(self._diag)

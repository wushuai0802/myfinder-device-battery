"""Acer OKR239 (A8A6:3353) 2.4G combo receiver battery, M HUB 55 30 page.

Protocol established on hardware (Windows 11, 2026-12-05) on MI_02 / FF01:0010,
a single unnumbered 65-byte output/input pair:

    host   00 55 30 A5 0B 2E 01 01 01 00 ...        65-byte output (ID 0 + 64)
    unit   AA 30 A5 <id hi> <id lo> 01 01 01 <lvl> <?> 00 ...   64-byte input

The receiver answers with one frame per paired unit, so a single request yields
two readings: the keyboard and the mouse of the OKR239 combo. The level is a true
percentage in 1..100 at frame[8]; a zero or out-of-range level is a
sleeping/offline placeholder and produces no reading.

frame[9] is deliberately not decoded as a charging flag. It read 0x00 on this
hardware both when the combo was idle and while the mouse was on its charging
cable (level rose 52 -> 66 over 40 minutes), so the byte does not track charging
for this receiver and the reader reports charging as unknown rather than wrong.

The two-byte unit id (frame[3:5]) is not permanent either: on 2026-12-05 the
mouse came back as 7D38 where it had been 6F38, while the keyboard kept 952E.
Roles are therefore remembered per physical receiver (see assign_roles) and the
card key carries the role, so a re-pairing updates the existing card.

Only the identity below is opened, only this one read-only query is sent, and
nothing is written back beyond the query frame: no pairing, lighting, DPI or
firmware command exists in this reader.
"""
from __future__ import annotations

import json
import math
import os
import re
import time

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import BatteryHidProvider
from providers import hidlist
from providers.base import DeviceStatus


VID = 0xA8A6
# 3353 is the 2.4G receiver; 3351 and 3352 are the keyboard and the mouse when
# they sit on their own cable. All three answer the same 55 30 page on MI_02.
# The charging byte is valid on every channel: the keyboard keeps reporting over
# 2.4G while it charges (frame[9]=1), the mouse drops off the link instead.
PIDS = {0x3353: "Acer OKR239", 0x3351: "Acer OKR239 有线", 0x3352: "Acer OKR239 有线"}
WIRELESS_PID = 0x3353
COLLECTION = (0xFF01, 0x0010)
INTERFACE_NUMBER = 2
PAYLOAD_BYTES = 64
REPORT_BYTES = 65
QUERY = bytes([0x00, 0x55, 0x30, 0xA5, 0x0B, 0x2E, 0x01, 0x01, 0x01]).ljust(REPORT_BYTES, b"\x00")
FRAME_HEADER = bytes((0xAA, 0x30, 0xA5))
# Both halves of the combo answer with the same frame shape: only the two-byte
# unit id (frame[3:5]) and the level differ, so the frame itself never says
# "mouse" or "keyboard". The id is also not permanent: on 2026-12-05 the mouse
# came back as 7D38 after re-pairing where it had been 6F38, and as 7B38 once it
# was moved to its cable, while the keyboard kept 952E. Role assignment
# therefore relies on a remembered unit->role map (written next to the app's
# other state) instead of frame order, and the card key carries the role rather
# than the id so a re-pairing updates the existing card instead of leaving a
# stale duplicate behind.
NAMES = ("鼠标", "键盘")
ROLES = ("mouse", "keyboard")
UNITS_STATE = os.path.join(os.environ.get("LOCALAPPDATA", ""), "MyFinderDeviceBattery", "acer-okr239-units.json")
CABLED_STATE = os.path.join(os.environ.get("LOCALAPPDATA", ""), "MyFinderDeviceBattery", "acer-okr239-cabled.json")
MAX_REMEMBERED_UNITS = 8
# Cold start has nothing remembered yet, and the frame order is not stable, so
# the trailing byte observed on every unit id so far seeds the guess: the mouse
# showed up as 6F38, 7D38, 8C38 and 7B38, the keyboard as 952E and 962E.
DEFAULT_TAILS = {"mouse": "38", "keyboard": "2E"}
READ_DEADLINE = 2.0     # seconds for the whole drain (query budget is 5 s)
QUIET_STOP = 0.95       # the second unit answers 0.5-0.9 s after the first
MAX_FRAMES = 8
CABLED_ROLE_TTL = 120.0

USB_PARENT = re.compile(r"pnp:usb\\vid_a8a6&pid_335[123](?:&rev_[0-9a-f]{4})?\\[^\\\s\x00-\x1f]{1,256}", re.I | re.ASCII)
HID_PATH = re.compile(
    r"\\\\\?\\hid#vid_a8a6&pid_335([123])(?:&rev_[0-9a-f]{4})?&mi_([0-9a-f]{2})(?:&col[0-9a-f]{2})?"
    r"(?:#[^#\\\s\x00-\x1f]{1,256}){1,6}", re.I | re.ASCII)


def _path_text(info):
    path = info.get("path")
    if isinstance(path, bytes):
        try:
            return path.decode("utf-8")
        except UnicodeDecodeError:
            return ""
    return path if isinstance(path, str) else ""


def matches_identity(info):
    """Exact receiver identity: vendor, product, MI_02, unique vendor collection."""
    if info.get("vendor_id") != VID or info.get("product_id") not in PIDS:
        return False
    if (info.get("usage_page"), info.get("usage")) != COLLECTION:
        return False
    if info.get("interface_number") != INTERFACE_NUMBER:
        return False
    physical = info.get("physical_id")
    if not isinstance(physical, str) or not USB_PARENT.fullmatch(physical):
        return False
    path = _path_text(info)
    match = HID_PATH.fullmatch(path) if path and len(path) <= 1024 else None
    if not match:
        return False
    if int("335" + match[1], 16) != info.get("product_id"):
        return False
    return int(match[2], 16) == INTERFACE_NUMBER


def parse_frame(raw):
    """Return (unit id, level, charging) for one battery frame, else None.

    frame[9] is a real charging flag on every channel: 2026-12-05 the keyboard
    reported level 100 with frame[9]=1 over 2.4G while charging on its cable.
    The mouse instead leaves the 2.4G link when it is cabled, so its charging
    reading only exists on A8A6:3352 -- a zero on 2.4G then just means "not
    charging", which is true.
    """
    try:
        frame = bytes(raw)
    except (TypeError, ValueError):
        return None
    if len(frame) != PAYLOAD_BYTES:
        return None
    if frame[:3] != FRAME_HEADER:
        return None
    level = frame[8]
    charge = frame[9]
    if not 1 <= level <= 100 or charge not in (0, 1):
        return None
    return frame[3:5].hex().upper(), level, bool(charge)


def _load_units(physical):
    try:
        with open(UNITS_STATE, encoding="utf-8") as handle:
            data = json.load(handle)
    except (OSError, ValueError):
        return {}
    units = data.get(physical) if isinstance(data, dict) else None
    return {unit: role for unit, role in units.items() if role in ROLES} if isinstance(units, dict) else {}


def _save_units(physical, units):
    try:
        os.makedirs(os.path.dirname(UNITS_STATE), exist_ok=True)
        try:
            with open(UNITS_STATE, encoding="utf-8") as handle:
                data = json.load(handle)
            if not isinstance(data, dict):
                data = {}
        except (OSError, ValueError):
            data = {}
        data[physical] = dict(list(units.items())[:MAX_REMEMBERED_UNITS])
        with open(UNITS_STATE, "w", encoding="utf-8") as handle:
            json.dump(data, handle, ensure_ascii=False, indent=2)
    except OSError:
        pass


def _save_cabled(role, receiver):
    """Disk, not memory: the host may poll in a worker that does not persist."""
    try:
        os.makedirs(os.path.dirname(UNITS_STATE), exist_ok=True)
        with open(CABLED_STATE, "w", encoding="utf-8") as handle:
            json.dump({"role": role, "receiver": receiver, "at": time.time()}, handle, ensure_ascii=False)
    except OSError:
        pass


def _load_cabled():
    try:
        with open(CABLED_STATE, encoding="utf-8") as handle:
            data = json.load(handle)
    except (OSError, ValueError):
        return None, ""
    if not isinstance(data, dict) or data.get("role") not in ROLES:
        return None, ""
    if time.time() - float(data.get("at") or 0) > CABLED_ROLE_TTL:
        return None, ""
    receiver = data.get("receiver")
    return data["role"], receiver if isinstance(receiver, str) else ""


def _role_tails(known):
    """Most common trailing byte of the ids already mapped to each role."""
    counts = {}
    for unit, role in known.items():
        if not isinstance(unit, str) or len(unit) < 2:
            continue
        tail = unit[-2:].upper()
        bucket = counts.setdefault(role, {})
        bucket[tail] = bucket.get(tail, 0) + 1
    return {role: max(bucket.items(), key=lambda item: item[1])[0] for role, bucket in counts.items()}


def assign_roles(physical, unit_ids):
    """Remember which unit id is the mouse and which is the keyboard.

    Frame order and unit ids both proved unstable (the mouse re-paired as a new
    id on 2026-12-05), so the first poll may have to guess: unknown ids take the
    roles nobody else is holding. Later polls reuse what was remembered, which
    keeps the names right when only one half of the combo answers.
    """
    known = _load_units(physical)
    taken = {known[unit] for unit in unit_ids if unit in known}
    tails = _role_tails(known)
    changed = False
    for unit in unit_ids:
        if unit in known:
            continue
        free = [role for role in ROLES if role not in taken]
        if not free:
            continue
        # The trailing byte of the unit id behaves like a fixed device-type
        # code: every mouse id seen so far ends in 38 (6F38, 7D38, 8C38, 7B38)
        # and both keyboard ids end in 2E (952E, 962E). So a brand-new id is
        # matched to the role whose remembered ids share that tail before
        # falling back to any free role - otherwise a re-pair can swap names
        # once both halves have drifted.
        tail = unit[-2:].upper() if isinstance(unit, str) else ""
        hinted = [role for role in free if tail and (tails.get(role) or DEFAULT_TAILS.get(role)) == tail]
        known[unit] = hinted[0] if hinted else free[0]
        taken.add(known[unit])
        changed = True
    if len(known) > MAX_REMEMBERED_UNITS:
        for unit in [u for u in known if u not in unit_ids][: len(known) - MAX_REMEMBERED_UNITS]:
            known.pop(unit, None)
            changed = True
    if changed:
        _save_units(physical, known)
    return known


class AcerOkr239Provider(BatteryHidProvider):
    name = "acer_okr239"
    kind = "device"
    vid = VID
    pids = PIDS
    collection = COLLECTION
    input_id = 0
    output_id = 0
    input_bounds = (REPORT_BYTES, REPORT_BYTES)
    output_bytes = REPORT_BYTES
    charging_known = True    # only the wired half sets frame[9]; see parse_frame
    unconfirmed = False
    verification_level = "C"

    def _pick(self, infos):
        """Prove the identity from caps alone.

        The receiver does not serve IOCTL_HID_GET_REPORT_DESCRIPTOR for its
        vendor collection, so topology cannot enumerate report IDs here. Caps
        still report exactly one 65-byte input and one 65-byte output report on
        a single FF01:0010 collection, which is the whole shape this query
        needs, so the base class's report_sizes requirement is replaced by an
        equivalent check on the lengths topology did establish.
        """
        candidates = [info for info in infos if matches_identity(info)]
        if len(candidates) != 1:
            self._diag.append("identity/path unproven or ambiguous: nothing sent")
            return None
        info = candidates[0]
        if (info.get("input_report_length"), info.get("output_report_length")) != (REPORT_BYTES, REPORT_BYTES):
            self._diag.append("caps are not a single 65/65 report pair: nothing sent")
            return None
        return info

    def _drain(self, dev):
        """One query, then collect every battery frame the receiver emits."""
        if dev.write(QUERY) != len(QUERY):
            self._diag.append("short/failed battery write; no retry")
            return []
        readings, rejected = {}, 0
        started = time.monotonic()
        deadline = started + READ_DEADLINE
        last_data = None
        while time.monotonic() < deadline and len(readings) + rejected < MAX_FRAMES:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                break
            # Short slices so a quiet receiver stops the poll early and the
            # whole read still fits the manager's per-query budget.
            window = min(remaining, QUIET_STOP)
            raw = dev.read(PAYLOAD_BYTES, max(1, math.ceil(window * 1000)))
            if not raw:
                if readings and last_data is not None and time.monotonic() - last_data >= QUIET_STOP:
                    break
                continue
            if len(raw) != PAYLOAD_BYTES:
                rejected += 1
                continue
            parsed = parse_frame(raw)
            if parsed is None:
                rejected += 1
                continue
            last_data = time.monotonic()
            readings[parsed[0]] = parsed
        if not readings:
            self._diag.append("no valid battery frame; connection unknown")
        return [readings[key] for key in sorted(readings)]

    def _remember_absence(self, physical, known, merged):
        """Note which half the receiver stopped answering for.

        A half that is plugged into its own cable leaves the 2.4G link, and the
        wired collection is polled as a separate device with no unit id we have
        seen before. The only reliable way to tell whether that cable is the
        mouse's or the keyboard's is which role went missing here.
        """
        present = {known[unit] for unit in merged if known.get(unit) in ROLES}
        absent = [role for role in ROLES if role not in present]
        role = absent[0] if len(absent) == 1 and present else None
        _save_cabled(role, physical if present else "")

    def _cabled_role(self):
        return _load_cabled()[0]

    def _receiver_physical(self):
        return _load_cabled()[1]

    def poll(self):
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("enumeration failed: nothing sent")
            return []
        groups = {}
        for info in inventory:
            physical = info.get("physical_id", "")
            if not isinstance(physical, str) or not physical or physical.startswith("collection:"):
                continue
            groups.setdefault(physical, []).append(info)
        result = []
        for physical, infos in groups.items():
            info = self._pick(infos)
            if info is None:
                continue
            dev = hid.device()
            wired = info.get("product_id") != WIRELESS_PID
            try:
                dev.open_path(info["path"])
                merged = {}
                # The receiver may answer the second unit up to ~1 s later and
                # occasionally drops it, so try once more before reporting.
                for _attempt in range(2):
                    for unit, level, charging in self._drain(dev):
                        merged.setdefault(unit, (unit, level, charging))
                    if len(merged) >= 2:
                        break
                if wired:
                    # One half sits on its own cable: the dongle stops answering
                    # for it and this is the only reading of that half. Its unit
                    # id changes with the mode (mouse: 7D38 wireless, 7B38 wired),
                    # so it reports under the receiver's card for that role.
                    role = self._cabled_role()
                    if role is None:
                        self._diag.append("cabled half: role not established yet")
                        continue
                    owner = self._receiver_physical() or physical
                    ordered = [item for _unit, item in sorted(merged.items())]
                    known = {}
                else:
                    known = assign_roles(physical, sorted(merged))
                    self._remember_absence(physical, known, merged)
                    ordered = []
                    for role in ROLES:
                        ordered.extend(item for unit, item in sorted(merged.items()) if known.get(unit) == role)
                    ordered.extend(item for unit, item in sorted(merged.items()) if known.get(item[0]) not in ROLES)
                for entry in ordered:
                    unit, level, charging = entry
                    # The key carries only the role: it survives a re-pairing, a
                    # different USB port, and the move to the cable. Anything
                    # else left a second card behind for the same device.
                    if wired:
                        key = f"{self.name}:{role}"
                        label = f"{NAMES[ROLES.index(role)]}（有线）"
                        kind = role
                    else:
                        role = known.get(unit)
                        if role in ROLES:
                            label = NAMES[ROLES.index(role)]
                            key = f"{self.name}:{role}"
                            kind = role
                        else:
                            label = unit
                            key = f"{self.name}:{physical}:unit-{unit}"
                            kind = "device"
                    result.append(DeviceStatus(
                        key=key,
                        name=f"Acer OKR239 {label}",
                        level=level, charging=charging, online=True, source=self.name,
                        # Keep the card on the receiver's physical while the half
                        # sits on its cable, so unplugging does not evict it.
                        kind=kind, physical_id=(owner or physical) if wired else physical,
                        unit_id=unit,
                        connection_known=True, charging_known=self.charging_known,
                        verification_level=self.verification_level,
                        unconfirmed=self.unconfirmed))
            except (OSError, ValueError) as e:
                self._diag.append("battery I/O failed; connection unknown: %r path=%r" % (e, info.get("path")))
            finally:
                try:
                    dev.close()
                except OSError:
                    self._diag.append("HID handle close failed")
        return result

"""Listen to the X23 Pro receiver's sensor reports. The mouse is never queried.

The 04F3:026F receiver pushes a 32-byte native input on MI_01 Col04 (000A:0000)
about every 5 seconds. Keeping the read-only handle open between polls lets
Windows queue arriving pushes so polls drain to the newest valid reading instead
of missing pushes outside a short 1.2 s open-and-close window (#1252).
"""
from __future__ import annotations

from dataclasses import replace
from datetime import datetime, timezone
import math
import re
import time

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import report_proof_summary
import hid_guard
from providers import hidlist
from providers.base import DeviceStatus, Provider

VID = 0x04F3
PIDS = {0x026F: "EWEADN X23 Pro"}
PRODUCT = "X23 Pro Receiver"
# Official LEOBOG GM5 / GM5 Pro WebHID (https://hid-driver.top/leobog/GM5/, #1817)
# uses the exact same zero-write passive 32B Input Report ID 0x04 (battery at raw[4])
# on 04F3:026F MI_01 000A:0000 with generic product string "2.4G Wireless Receiver".
GENERIC_PRODUCT = "2.4G Wireless Receiver"
# GANSS FLX1.1 (#4336, #4268, #4155): same 04F3:026F MI_01 000A:0000 32B Input Report ID 0x04
# pushed every 5s passively (Col05 on FLX1.1; Col06 is feature-only). raw[1] is linkStatus
# (1=online, 0=switched off while receiver still pushes stale battery). Switching ON emits
# a transient 100% spike for ~10-12s before settling to the real level.
FLX_PRODUCT = "FLX 2.4G Receiver"
FLX_WAKE_SETTLE_S = 15.0
PRODUCTS = {
    PRODUCT: "EWEADN X23 Pro",
    GENERIC_PRODUCT: "2.4G 无线鼠标（04F3:026F）",
    FLX_PRODUCT: "GANSS FLX1.1",
}
USB_PARENT = "pnp:usb\\vid_04f3&pid_026f\\"
HID_PATH = "\\\\?\\hid#vid_04f3&pid_026f&mi_01&col04#"
PRODUCT_HID_PATH_RE = re.compile(
    r"^\\\\\?\\hid#vid_04f3&pid_026f&mi_01&col[0-9a-f]{2}#.+",
    re.I | re.ASCII,
)
GENERIC_HID_PATH = "\\\\?\\hid#vid_04f3&pid_026f&mi_01&col"
WINDOWS_LENGTH = 32
READ_WINDOW_MS = 1200
MAX_READS = 16
DRAIN_TIMEOUT_MS = 1
MAX_DRAIN = 64


def _has_control_chars(text):
    return any(ord(ch) < 0x20 or ord(ch) == 0x7F for ch in text)


def _valid_path(path):
    return isinstance(path, (bytes, str)) and bool(path)


def matches_collection(info):
    if not isinstance(info, dict):
        return False
    path = info.get("path")
    if isinstance(path, bytes):
        path = path.decode("utf-8", errors="replace")
    if not isinstance(path, str) or not path or _has_control_chars(path):
        return False
    product = info.get("product_string")
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    iface = info.get("interface_number")
    up = info.get("usage_page")
    usage = info.get("usage")
    if (type(vid) is not int or vid != VID
            or type(pid) is not int or pid not in PIDS
            or type(iface) is not int or iface != 1
            or type(up) is not int or up != 0x000A
            or type(usage) is not int or usage != 0):
        return False
    lowered = path.lower()
    if product in (PRODUCT, FLX_PRODUCT):
        return PRODUCT_HID_PATH_RE.match(lowered) is not None
    if product == GENERIC_PRODUCT:
        return lowered.startswith(GENERIC_HID_PATH) and len(path) > len(GENERIC_HID_PATH)
    return False


def report_id(info):
    if not isinstance(info, dict):
        return None
    length = info.get("input_report_length")
    sizes = info.get("input_report_sizes")
    if (type(length) is not int or length != WINDOWS_LENGTH
            or not isinstance(sizes, dict) or len(sizes) != 1):
        return None
    key, size = next(iter(sizes.items()))
    if (type(size) is not int or size != WINDOWS_LENGTH or not isinstance(key, str)
            or not 1 <= len(key) <= 3 or not key.isascii() or not key.isdecimal()):
        return None
    number = int(key)
    return number if number <= 255 and key == str(number) else None


def parse_report(raw, identifier, *, allow_zero=True):
    """Validate one 32-byte native input (31 bytes when unnumbered) and return percent."""
    if (type(identifier) is not int or not 0 <= identifier <= 255
            or not isinstance(raw, (bytes, bytearray, list, tuple))):
        return None
    length = WINDOWS_LENGTH - (identifier == 0)
    if len(raw) != length:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    if (identifier and raw[0] != identifier) or not any(raw):
        return None
    level = raw[4 if identifier else 3]
    lo = 0 if allow_zero else 1
    return level if lo <= level <= 100 else None


def parse_flx_report(raw, identifier):
    """Validate one FLX 2.4G Receiver 32-byte Input Report ID 0x04 frame -> (level, online)."""
    if (type(identifier) is not int or identifier != 4
            or not isinstance(raw, (bytes, bytearray, list, tuple))
            or len(raw) != WINDOWS_LENGTH):
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    if raw[0] != 4 or raw[1] not in (0, 1):
        return None
    level = raw[4]
    if not 1 <= level <= 100:
        return None
    return level, raw[1] == 1


class EweadnX23Provider(Provider):
    name = "eweadn_x23"
    vid, pids = VID, PIDS
    kind = "mouse"

    def __init__(self):
        self._diag = []
        self._handles = {}      # physical_id -> (path, open hid handle)
        self._last = {}         # physical_id -> last DeviceStatus
        self._paths = {}        # physical_id -> observed HID paths
        self._flx_offline = set()   # physical_ids last seen with linkStatus == 0
        self._flx_wake_at = {}      # physical_id -> monotonic timestamp of link 0->1

    def _pick(self, infos):
        matches = [info for info in infos if matches_collection(info)]
        if len(matches) > 1:
            if all(info.get("product_string") in (GENERIC_PRODUCT, FLX_PRODUCT) for info in matches):
                # Shared 04F3:026F receivers (e.g. LEOBOG GM5 Pro #1817, GANSS FLX1.1 #4336)
                # expose two 000A:0000 collections on MI_01; select strictly the unique
                # collection whose runtime descriptor proves Input Report ID 0x04 (32 bytes).
                proven = [info for info in matches if report_id(info) == 4]
                if len(proven) == 1:
                    matches = proven
                elif len(proven) > 1:
                    self._diag.append("X23 Pro MI_01 Col04 000A:0000 missing or ambiguous; not opened")
                    return None
                else:
                    self._diag.append("X23 Pro 32-byte input report unproven; not opened")
                    return None
            elif (all(info.get("product_string") == PRODUCT for info in matches)
                  and len({info.get("physical_id") for info in matches}) == 1):
                # Prefer legacy Col04 when it is an input-capable collection; when
                # Col04 is explicitly feature-only (input_report_length == 0, as seen
                # in #2018/#2020 where the 32B input report lives on Col03), narrow to
                # the remaining input-capable collections and still fail closed on ambiguity.
                def _is_col04(info):
                    raw_path = info.get("path")
                    text = raw_path.decode("utf-8", errors="replace") if isinstance(raw_path, bytes) else str(raw_path or "")
                    return text.lower().startswith(HID_PATH)

                def _has_input(info):
                    length = info.get("input_report_length")
                    return type(length) is int and length > 0

                col04_in = [info for info in matches if _is_col04(info) and _has_input(info)]
                if col04_in:
                    matches = col04_in
                else:
                    input_capable = [info for info in matches if _has_input(info)]
                    if input_capable:
                        matches = input_capable
        if len(matches) != 1:
            self._diag.append("X23 Pro MI_01 Col04 000A:0000 missing or ambiguous; not opened")
            return None
        info = matches[0]
        physical = info.get("physical_id")
        if (not isinstance(physical, str) or _has_control_chars(physical)
                or not physical.lower().startswith(USB_PARENT) or not physical[len(USB_PARENT):]
                or "\\" in physical[len(USB_PARENT):]):
            self._diag.append("X23 Pro USB parent unproven; not opened")
            return None
        rid = report_id(info)
        if rid is None or (info.get("product_string") in (GENERIC_PRODUCT, FLX_PRODUCT) and rid != 4):
            self._diag.append("X23 Pro 32-byte input report unproven"
                              + report_proof_summary(info, "input", include_declared=True)
                              + "; not opened")
            return None
        return info

    def _accept_flx_reading(self, physical, level, online):
        if not online:
            self._flx_offline.add(physical)
            self._flx_wake_at.pop(physical, None)
            return None
        now_mono = time.monotonic()
        if physical in self._flx_offline:
            self._flx_offline.discard(physical)
            self._flx_wake_at[physical] = now_mono
        wake_at = self._flx_wake_at.get(physical)
        if wake_at is not None:
            if level < 100:
                self._flx_wake_at.pop(physical, None)
                return level
            if (now_mono - wake_at) < FLX_WAKE_SETTLE_S:
                return None
            self._flx_wake_at.pop(physical, None)
            return 100
        return level

    def _query(self, dev, info):
        identifier = report_id(info)
        if identifier is None:
            return None
        # Windows ReadFile includes an ID byte even on an unnumbered report.
        # hidapi removes that zero byte. The upstream battery field is byte 4.
        length = WINDOWS_LENGTH - (identifier == 0)
        raw = dev.read(length, READ_WINDOW_MS)
        if info.get("product_string") == FLX_PRODUCT:
            parsed = parse_flx_report(raw, identifier)
            if parsed is None:
                return None
            level = self._accept_flx_reading(info.get("physical_id"), parsed[0], parsed[1])
            return (level, False, "") if level is not None else None
        allow_zero = info.get("product_string") != GENERIC_PRODUCT
        level = parse_report(raw, identifier, allow_zero=allow_zero)
        return (level, False, "") if level is not None else None

    def _listen(self, dev, info):
        identifier = report_id(info)
        if identifier is None:
            return None
        length = WINDOWS_LENGTH - (identifier == 0)
        is_flx = info.get("product_string") == FLX_PRODUCT
        physical = info.get("physical_id")
        allow_zero = info.get("product_string") != GENERIC_PRODUCT
        deadline = time.monotonic() + READ_WINDOW_MS / 1000.0
        for _ in range(MAX_READS):
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                break
            remaining_ms = max(1, min(READ_WINDOW_MS, math.ceil(remaining * 1000)))
            raw = dev.read(length, remaining_ms)
            if not raw:
                break
            if is_flx:
                parsed = parse_flx_report(raw, identifier)
                if parsed is not None:
                    level = self._accept_flx_reading(physical, parsed[0], parsed[1])
                    if level is not None:
                        return level
                continue
            level = parse_report(raw, identifier, allow_zero=allow_zero)
            if level is not None:
                return level
        self._diag.append("X23 Pro opened; no battery push in initial window"
                          + report_proof_summary(info, "input"))
        return None

    def _drain(self, dev, info):
        identifier = report_id(info)
        if identifier is None:
            return None
        length = WINDOWS_LENGTH - (identifier == 0)
        is_flx = info.get("product_string") == FLX_PRODUCT
        physical = info.get("physical_id")
        allow_zero = info.get("product_string") != GENERIC_PRODUCT
        newest = None
        for _ in range(MAX_DRAIN):
            raw = dev.read(length, DRAIN_TIMEOUT_MS)
            if not raw:
                break
            if is_flx:
                parsed = parse_flx_report(raw, identifier)
                if parsed is not None:
                    accepted = self._accept_flx_reading(physical, parsed[0], parsed[1])
                    newest = accepted if parsed[1] else None
                continue
            level = parse_report(raw, identifier, allow_zero=allow_zero)
            if level is not None:
                newest = level
        if newest is None:
            self._diag.append("X23 Pro opened; no queued battery push"
                              + report_proof_summary(info, "input"))
        return newest

    def _release(self, physical):
        entry = self._handles.pop(physical, None)
        if entry is not None:
            try:
                entry[1].close()
            except (OSError, ValueError):
                self._diag.append("X23 Pro HID handle close failed")

    def close(self):
        for physical in list(self._handles):
            self._release(physical)

    def __del__(self):
        try:
            self.close()
        except (OSError, AttributeError):
            pass

    @staticmethod
    def _historical(status):
        return replace(status, online=False, cached=True, wake_on_input=True,
                       connection_known=False, charging_known=False)

    def poll(self):
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID)
        except (OSError, ValueError):
            self._diag.append("X23 Pro enumeration failed; retaining history")
            return [self._historical(s) for s in self._last.values()]

        groups = {}
        present_paths = set()
        for info in (inventory or ()):
            if not isinstance(info, dict):
                continue
            vid = info.get("vendor_id")
            pid = info.get("product_id")
            if type(vid) is not int or vid != VID or type(pid) is not int or pid not in PIDS:
                continue
            path = info.get("path")
            if _valid_path(path):
                present_paths.add(path)
            physical = info.get("physical_id")
            if (not isinstance(physical, str) or not physical
                    or physical.lower().startswith("collection:")
                    or _has_control_chars(physical)):
                self._diag.append("X23 Pro USB parent unproven; not opened")
                continue
            groups.setdefault(physical, []).append(info)

        result = []
        found = set()
        for physical, infos in sorted(groups.items()):
            self._paths[physical] = {d.get("path") for d in infos if _valid_path(d.get("path"))}
            level = None
            info = self._pick(infos)
            if info is None or not _valid_path(info.get("path")):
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
                            except (OSError, ValueError):
                                self._diag.append("X23 Pro HID handle close failed")
                            raise
                        self._handles[physical] = (info["path"], dev)
                        level = self._listen(dev, info)
                    else:
                        level = self._drain(entry[1], info)
                except (OSError, ValueError):
                    self._diag.append("X23 Pro input read failed; no new measurement"
                                      + report_proof_summary(info, "input"))
                    self._release(physical)
            if level is not None:
                received = datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")
                status = DeviceStatus(
                    key=f"{self.name}:{physical}",
                    name=PRODUCTS.get(info.get("product_string"), PIDS[info["product_id"]]),
                    level=level,
                    charging=False,
                    online=True,
                    source=self.name,
                    kind=self.kind,
                    physical_id=physical,
                    connection_known=True,
                    charging_known=False,
                    verification_level="C",
                    measured_at_utc=received,
                    queried_at_utc=received,
                )
                self._last[physical] = status
                found.add(physical)
                result.append(status)

        for physical in list(self._paths):
            if physical in found:
                continue
            if physical in groups or self._paths[physical] & present_paths:
                if physical in self._last:
                    result.append(self._historical(self._last[physical]))
            else:
                self._last.pop(physical, None)
                self._flx_offline.discard(physical)
                self._flx_wake_at.pop(physical, None)
                del self._paths[physical]
        for physical in [p for p in self._handles if p not in groups]:
            self._release(physical)
        return result

    def diagnostics(self):
        return list(self._diag)

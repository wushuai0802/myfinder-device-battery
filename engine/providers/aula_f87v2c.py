"""AULA / LANGTU HFD 2.4G dongle battery query (0C45:FEFC, FF80:0001).

Supported 2.4G dongle modes on 0C45:FEFC (unnumbered 33-byte input/output report 0):
- Mode B (MI_02 or MI_03, product "AULA F87ProV2* Dongle"):
    request  00 AA 10 18 00 ...
    reply    55 10 18 00 ... identity 38A6:2712 (#1325), 38A6:2738 (#2478 rev 0113),
             or 38A6:2747 (#864/#3412) at reply[12..16], level reply[25]
- Mode C (MI_03, LANGTU T87 Ultra / AULA MINI60HE MAX / AULA NOVA98 Dongle;
  MINI60HE MAX rev 0113 carries the same collection on MI_02, #3894):
    request  00 AA 10 18 00 ...
    reply    55 10 18 00 ... level reply[25] (1..100%)

Note: Wired USB Mode A (38A6:2712 / 38A6:273B AA 10 38 on FF68:0061) was retired per
#2738/#2763: the 64-byte wired reply carried static metadata `0C 11 0A 10` at bytes
22..25 (causing a false 16% reading while 2.4G reported 80%), or failed reply validation.

Read-only: one fixed output report per endpoint, no configuration, RGB, pairing
or macro command. Zero percentage is rejected as a sleep/offline placeholder;
charging state is not exposed by these collections and stays unknown (Grade C).
"""
from __future__ import annotations

import math
import re
import time

import battery_hid
from battery_hid import MAX_READS, READ_TIMEOUT_MS, BatteryHidProvider, clamp_timeout_ms, report_proof_summary
import hid_guard
from providers import hidlist
from providers.base import DeviceStatus

PRODUCT_PREFIX = "aula f87prov2"
NAME = "AULA F87 Pro V2 C"
LANGTU_T87_PRODUCT = "t87ultra-2.4g"
LANGTU_T87_NAME = "LANGTU T87 Ultra"
LANGTU_T87_INTERFACE = 3
MODE_C_PRODUCTS = {
    LANGTU_T87_PRODUCT: LANGTU_T87_NAME,
    "mini60he max dongle": "AULA MINI60HE MAX",
    "aula nova98 dongle": "AULA NOVA98",
}

# Interfaces seen in user descriptors. MINI60HE MAX: rev 0116 MI_03 (#2162), rev 0113 MI_02 (#3894).
MODE_C_INTERFACES = {
    LANGTU_T87_PRODUCT: (LANGTU_T87_INTERFACE,),
    "mini60he max dongle": (2, 3),
    "aula nova98 dongle": (LANGTU_T87_INTERFACE,),
}

# ---- 2.4G dongle endpoints: 0C45:FEFC, FF80:0001, 33-byte unnumbered reports ----
DONGLE_VENDOR = 0x0C45
DONGLE_PIDS = {0xFEFC: NAME}
DONGLE_COLLECTION = (0xFF80, 0x0001)
DONGLE_INTERFACE = 2
DONGLE_INTERFACES = (2, 3)
DONGLE_INPUT_BOUNDS = (33, 33)
DONGLE_OUTPUT_BYTES = 33
DONGLE_AULA_IDENTITIES = (
    [0xA6, 0x38, 0x12, 0x27],  # 38A6:2712 (PR #1325 hardware capture)
    [0xA6, 0x38, 0x38, 0x27],  # 38A6:2738 (rev 0113, #2478 hardware capture)
    [0xA6, 0x38, 0x47, 0x27],  # 38A6:2747 (#864 / #3412 AULA F87 Pro V2)
)

VID = DONGLE_VENDOR
PIDS = DONGLE_PIDS
COLLECTION = DONGLE_COLLECTION
INTERFACE = DONGLE_INTERFACE
INPUT_BOUNDS = DONGLE_INPUT_BOUNDS
OUTPUT_BYTES = DONGLE_OUTPUT_BYTES


def _valid_path(path):
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path and bool(path.strip())
    if isinstance(path, str):
        return bool(path) and "\x00" not in path and bool(path.strip())
    return False


def _valid_parent(physical, vid, pid):
    if (type(vid) is not int or type(pid) is not int
            or not isinstance(physical, str) or not physical
            or physical.casefold().startswith("collection:")):
        return False
    return re.fullmatch(
        rf"pnp:usb\\vid_{vid:04x}&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?(?:&mi_[0-9a-f]{{2}})?\\[^\\\x00-\x1f\s]{{1,256}}",
        physical,
        re.I | re.ASCII,
    ) is not None


def is_candidate_info(info):
    """True when an enumerated HID interface belongs to supported 0C45:FEFC HFD dongles."""
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    raw_product = info.get("product_string")
    product = raw_product.strip().casefold() if isinstance(raw_product, str) else ""
    if type(vid) is int and vid == DONGLE_VENDOR and type(pid) is int and pid == 0xFEFC:
        return (product.startswith(PRODUCT_PREFIX) and "dongle" in product) or product in MODE_C_PRODUCTS
    return False


def make_dongle_request():
    return [0x00, 0xAA, 0x10, 0x18, 0x00] + [0] * 28


def parse_dongle_reply(reply, *, require_aula_id=True):
    if (not isinstance(reply, (bytes, bytearray, list, tuple))
            or len(reply) != 32
            or any(type(n) is not int or not 0 <= n <= 255 for n in reply)
            or list(reply[:4]) != [0x55, 0x10, 0x18, 0x00]
            or (require_aula_id and list(reply[12:16]) not in DONGLE_AULA_IDENTITIES)
            or not 1 <= reply[25] <= 100):
        return None
    return reply[25], False, ""


def _describe_identity_mismatch(reply, mode):
    """Return a non-private diagnostic when a valid-shape AULA dongle reply carries an unlisted VID:PID."""
    if mode != "B" or not isinstance(reply, (bytes, bytearray, list, tuple)):
        return None
    if any(type(n) is not int or not 0 <= n <= 255 for n in reply):
        return None
    if len(reply) != 32 or list(reply[:4]) != [0x55, 0x10, 0x18, 0x00] or not 1 <= reply[25] <= 100:
        return None
    if list(reply[12:16]) in DONGLE_AULA_IDENTITIES:
        return None
    got_vid = reply[12] | (reply[13] << 8)
    got_pid = reply[14] | (reply[15] << 8)
    return f"unexpected device identity {got_vid:04X}:{got_pid:04X}"


class AulaF87V2CProvider(BatteryHidProvider):
    name = "aula_f87v2c"
    vid, pids = VID, PIDS
    collection = COLLECTION
    input_id = output_id = 0
    input_bounds = INPUT_BOUNDS
    output_bytes = OUTPUT_BYTES
    kind = "keyboard"
    charging_known = False
    verification_level = "C"

    def __init__(self):
        super().__init__()
        self._mode = None

    def device_name(self, info):
        if not isinstance(info, dict):
            return NAME
        raw_product = info.get("product_string")
        product = raw_product.strip().casefold() if isinstance(raw_product, str) else ""
        if (type(info.get("vendor_id")) is int and info["vendor_id"] == DONGLE_VENDOR
                and type(info.get("product_id")) is int and info["product_id"] == 0xFEFC
                and product in MODE_C_PRODUCTS):
            return MODE_C_PRODUCTS[product]
        return NAME

    def _match(self, info):
        if not isinstance(info, dict):
            return None
        vid = info.get("vendor_id")
        pid = info.get("product_id")
        up = info.get("usage_page")
        usage = info.get("usage")
        if (type(vid) is int and vid == DONGLE_VENDOR
                and type(pid) is int and pid == 0xFEFC):
            if type(up) is not int or type(usage) is not int or (up, usage) != DONGLE_COLLECTION:
                return None
            raw_product = info.get("product_string")
            product = raw_product.strip().casefold() if isinstance(raw_product, str) else ""
            if product in MODE_C_PRODUCTS:
                return "C"
            if product.startswith(PRODUCT_PREFIX) and "dongle" in product:
                return "B"
            return None
        return None

    def _pick(self, infos):
        """Require exact 0C45:FEFC, parent, MI interface, product string, and proven unnumbered sizes."""
        for mode in ("B", "C"):
            candidates = [i for i in infos if self._match(i) == mode]
            if len(candidates) != 1:
                continue
            info = candidates[0]
            path = info.get("path")
            if not _valid_path(path):
                self._diag.append("AULA F87 Pro V2 C path unresolved: nothing sent")
                return None
            if not _valid_parent(info.get("physical_id"), DONGLE_VENDOR, 0xFEFC):
                self._diag.append("AULA F87 Pro V2 C USB parent unresolved: nothing sent")
                return None
            product = str(info.get("product_string") or "").strip().casefold()
            allowed_interfaces = MODE_C_INTERFACES[product] if mode == "C" else DONGLE_INTERFACES
            want_in = DONGLE_INPUT_BOUNDS[0]
            want_out = DONGLE_OUTPUT_BYTES
            if type(info.get("interface_number")) is not int or info["interface_number"] not in allowed_interfaces:
                self._diag.append("HFD keyboard interface not proven: nothing sent")
                return None
            if (type(info.get("input_report_length")) is not int
                    or info["input_report_length"] != want_in
                    or type(info.get("output_report_length")) is not int
                    or info["output_report_length"] != want_out):
                self._diag.append("HFD keyboard caps not proven: nothing sent")
                return None
            for direction, expected in (("input", want_in), ("output", want_out)):
                sizes = info.get(direction + "_report_sizes")
                if (not isinstance(sizes, dict) or sizes != {"0": expected}
                        or type(sizes.get("0")) is not int):
                    self._diag.append(
                        "HFD keyboard " + direction + " report 0/" + str(expected)
                        + " unproven" + report_proof_summary(info, direction, include_declared=True)
                        + ": nothing sent"
                    )
                    return None
            if mode == "B":
                if not product.startswith(PRODUCT_PREFIX) or "dongle" not in product:
                    self._diag.append("unverified AULA dongle product string: nothing sent")
                    return None
            elif product not in MODE_C_PRODUCTS:
                self._diag.append("unverified Sonix FEFC dongle product string: nothing sent")
                return None
            self._mode = mode
            return info
        self._diag.append("missing or ambiguous HFD keyboard collection: nothing sent")
        return None

    def _query_mode(self, dev, info, mode):
        request = make_dongle_request()
        parser = parse_dongle_reply if mode == "B" else (lambda raw: parse_dongle_reply(raw, require_aula_id=False))
        written = dev.write(request)
        if type(written) is not int or written <= 0 or written < len(request):
            self._diag.append("short/failed battery query write; no retry")
            return None
        length = info["input_report_length"] - 1
        start = time.monotonic()
        deadline = start + READ_TIMEOUT_MS / 1000.0 if math.isfinite(start) else None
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
            raw = dev.read(length, timeout_ms)
            if not raw:
                break
            if not isinstance(raw, (bytes, bytearray, list, tuple)):
                self._diag.append("rejected battery reply")
                if deadline is None:
                    break
                continue
            if len(raw) != length:
                self._diag.append("rejected input report length")
                if deadline is None:
                    break
                continue
            parsed = parser(raw)
            if parsed is not None:
                return parsed
            mismatch = _describe_identity_mismatch(raw, mode)
            self._diag.append(mismatch or "rejected battery reply")
            if deadline is None:
                break
        self._diag.append("no valid reply within deadline/read limit; connection unknown")
        return None

    def poll(self):
        """Enumerate matching 0C45:FEFC 2.4G dongle endpoints."""
        self._diag = []
        if battery_hid.hid is None:
            return []
        try:
            inventory = hidlist.enumerate(DONGLE_VENDOR) or ()
        except OSError:
            self._diag.append("enumeration failed: nothing sent")
            return []
        groups = {}
        for info in inventory:
            if self._match(info) is None:
                continue
            physical = info.get("physical_id", "")
            if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
                self._diag.append("physical parent unresolved; uniqueness unknown: nothing sent")
                continue
            groups.setdefault(physical.casefold(), []).append(info)
        result = []
        for physical, infos in sorted(groups.items()):
            self._mode = None
            info = self._pick(infos)
            if info is None or self._mode is None:
                continue
            mode = self._mode
            dev = None
            try:
                dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
                dev.open_path(info["path"])
                reading = self._query_mode(dev, info, mode)
                if reading is not None:
                    level, charging, approx = reading
                    controls, control_target = None, None
                    from providers import aula_keyboard
                    if aula_keyboard.hfd_candidate(info):
                        try:
                            controls, control_target = aula_keyboard.read_hfd_controls(dev, info)
                        except (OSError, ValueError, hid_guard.HidWriteBlockedError):
                            self._diag.append("HFD control read failed")
                    result.append(DeviceStatus(
                        self.name + ":" + physical, self.device_name(info), level, charging, True,
                        self.name, approx=approx, kind=self.kind, physical_id=physical,
                        connection_known=True, charging_known=self.charging_known,
                        verification_level=self.verification_level, level_unavailable=level is None,
                        unconfirmed=self.unconfirmed, controls=controls, control_target=control_target))
            except (OSError, ValueError, hid_guard.HidWriteBlockedError):
                self._diag.append("battery I/O failed; connection unknown")
            finally:
                if dev is not None:
                    try:
                        dev.close()
                    except (OSError, ValueError):
                        self._diag.append("HID handle close failed")
        return result

    def set_control(self, target, op, value):
        from providers import aula_keyboard
        return aula_keyboard.set_hfd_control(hidlist.enumerate(DONGLE_VENDOR) or (), target, op, value)

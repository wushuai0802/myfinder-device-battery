"""AULA F87 Pro V2 C battery query for both of this keyboard's HID endpoints.

One provider owns both endpoints so the app keeps one keyboard card per unit:

1. 38A6:2712 (AULA wired/receiver endpoint, product "AULA F87ProV2C", corroborated
   by official AULA HUB `hub.aulacn.com` `vId:0x38a6, pId:0x2712, usagePage:0xff68, usage:0x61`)
   collection FF68:0061 on MI_02, proven unnumbered 65-byte input/output report 0.
       request  00 AA 10 38 00 00 00 01 ...
       reply    55 10 38 00 ... identity 38A6:2712 at reply[12..16], level reply[25]

2. 0C45:FEFC (Sonix/HFD 2.4G dongle, product "AULA F87ProV2C Dongle")
   collection FF80:0001 on MI_02, proven unnumbered 33-byte input/output report 0.
       request  00 AA 10 18 00 ...
       reply    55 10 18 00 ... identity 38A6:2712 at reply[12..16], level reply[25]

Contributor live captures (PR #1325, 2026-11-30):
    38A6:2712 (65B):
        55 10 38 00 00 00 01 00 00 00 00 12 A6 38 12 27 66 01 00 00 66 01 0C 11 0A 10 ...
        reply[25] = 0x10 = 16 %
    0C45:FEFC (33B):
        55 10 18 00 00 00 00 00 00 00 00 12 A6 38 12 27 66 01 00 00 66 01 00 00 02 64 ...
        reply[25] = 0x64 = 100 %

Read-only: one fixed output report per endpoint, no configuration, RGB, pairing
or macro command. Zero percentage is rejected as a sleep/offline placeholder;
charging state is not exposed by these collections and stays unknown (Grade C).
"""
from __future__ import annotations

import math
import re
import time

import battery_hid
from battery_hid import MAX_READS, READ_TIMEOUT_MS, BatteryHidProvider, report_proof_summary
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

# ---- endpoint A: 38A6:2712 / 38A6:273B, FF68:0061, 65-byte unnumbered reports ----
VID = 0x38A6
PIDS = {
    0x2712: NAME,
    0x273B: "AULA NOVA98",
}
COLLECTION = (0xFF68, 0x0061)
INTERFACE = 2
INPUT_BOUNDS = (65, 65)
OUTPUT_BYTES = 65

# ---- endpoint B: 0C45:FEFC, FF80:0001, 33-byte unnumbered reports ----
DONGLE_VENDOR = 0x0C45
DONGLE_PIDS = {0xFEFC: NAME}
DONGLE_COLLECTION = (0xFF80, 0x0001)
DONGLE_INTERFACE = 2
DONGLE_INPUT_BOUNDS = (33, 33)
DONGLE_OUTPUT_BYTES = 33
DONGLE_AULA_IDENTITIES = (
    [0xA6, 0x38, 0x12, 0x27],  # 38A6:2712 (PR #1325 hardware capture)
    [0xA6, 0x38, 0x38, 0x27],  # 38A6:2738 (rev 0113, #2478 hardware capture)
)


def _valid_parent(physical, vid, pid):
    if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    return re.fullmatch(
        rf"pnp:usb\\vid_{vid:04x}&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?(?:&mi_[0-9a-f]{{2}})?\\[^\\\s]+",
        physical,
        re.I | re.ASCII,
    ) is not None


def is_candidate_info(info):
    """True when an enumerated HID interface belongs to supported AULA/LANGTU HFD endpoints."""
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    product = str(info.get("product_string") or "").strip().casefold()
    if vid == VID and pid == 0x2712:
        return product.startswith(PRODUCT_PREFIX) and "dongle" not in product
    if vid == VID and pid == 0x273B:
        return product == "aula nova98"
    if vid == DONGLE_VENDOR and pid == 0xFEFC:
        return (product.startswith(PRODUCT_PREFIX) and "dongle" in product) or product in MODE_C_PRODUCTS
    return False


def make_request():
    return [0x00, 0xAA, 0x10, 0x38, 0x00, 0x00, 0x00, 0x01] + [0] * 57


def parse_reply(reply, *, expected_pid=0x2712):
    expected_id = [VID & 0xFF, (VID >> 8) & 0xFF, expected_pid & 0xFF, (expected_pid >> 8) & 0xFF]
    if (not isinstance(reply, (bytes, bytearray, list, tuple))
            or len(reply) != 64
            or any(type(n) is not int or not 0 <= n <= 255 for n in reply)
            or list(reply[:4]) != [0x55, 0x10, 0x38, 0x00]
            or list(reply[12:16]) != expected_id
            or not 1 <= reply[25] <= 100):
        return None
    return reply[25], False, ""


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


def _describe_identity_mismatch(reply, mode, expected_pid):
    """Return a non-private diagnostic when a valid-shape AULA reply carries an unlisted VID:PID."""
    if not isinstance(reply, (bytes, bytearray, list, tuple)):
        return None
    if any(type(n) is not int or not 0 <= n <= 255 for n in reply):
        return None
    if mode == "B":
        if len(reply) != 32 or list(reply[:4]) != [0x55, 0x10, 0x18, 0x00] or not 1 <= reply[25] <= 100:
            return None
        if list(reply[12:16]) in DONGLE_AULA_IDENTITIES:
            return None
    elif mode == "A":
        expected_id = [VID & 0xFF, (VID >> 8) & 0xFF, expected_pid & 0xFF, (expected_pid >> 8) & 0xFF]
        if len(reply) != 64 or list(reply[:4]) != [0x55, 0x10, 0x38, 0x00] or not 1 <= reply[25] <= 100:
            return None
        if list(reply[12:16]) == expected_id:
            return None
    else:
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
        product = str(info.get("product_string") or "").strip().casefold()
        if (info.get("vendor_id") == DONGLE_VENDOR and info.get("product_id") == 0xFEFC
                and product in MODE_C_PRODUCTS):
            return MODE_C_PRODUCTS[product]
        if info.get("vendor_id") == VID and info.get("product_id") in PIDS:
            return PIDS[info["product_id"]]
        return NAME

    def _match(self, info):
        if info.get("vendor_id") == VID and info.get("product_id") in PIDS:
            return "A" if (info.get("usage_page"), info.get("usage")) == COLLECTION else None
        if info.get("vendor_id") == DONGLE_VENDOR and info.get("product_id") == 0xFEFC:
            if (info.get("usage_page"), info.get("usage")) != DONGLE_COLLECTION:
                return None
            product = str(info.get("product_string") or "").strip().casefold()
            if product in MODE_C_PRODUCTS:
                return "C"
            if product.startswith(PRODUCT_PREFIX) and "dongle" in product:
                return "B"
            return None
        return None

    def _pick(self, infos):
        """Require exact VID/PID, parent, MI interface, product string, and proven unnumbered sizes."""
        for mode in ("A", "B", "C"):
            candidates = [i for i in infos if self._match(i) == mode]
            if len(candidates) != 1:
                continue
            info = candidates[0]
            path = info.get("path")
            if not isinstance(path, (bytes, str)) or not path:
                self._diag.append("AULA F87 Pro V2 C path unresolved: nothing sent")
                return None
            vid = VID if mode == "A" else DONGLE_VENDOR
            pid = info.get("product_id") if mode == "A" else 0xFEFC
            if not _valid_parent(info.get("physical_id"), vid, pid):
                self._diag.append("AULA F87 Pro V2 C USB parent unresolved: nothing sent")
                return None
            interface = INTERFACE if mode == "A" else (LANGTU_T87_INTERFACE if mode == "C" else DONGLE_INTERFACE)
            want_in = INPUT_BOUNDS[0] if mode == "A" else DONGLE_INPUT_BOUNDS[0]
            want_out = OUTPUT_BYTES if mode == "A" else DONGLE_OUTPUT_BYTES
            if type(info.get("interface_number")) is not int or info["interface_number"] != interface:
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
            product = str(info.get("product_string") or "").strip().casefold()
            if mode == "A":
                valid_a = (
                    (pid == 0x2712 and product.startswith(PRODUCT_PREFIX) and "dongle" not in product)
                    or (pid == 0x273B and product == "aula nova98")
                )
                if not valid_a:
                    self._diag.append("unverified AULA receiver product string: nothing sent")
                    return None
            elif mode == "B":
                if not product.startswith(PRODUCT_PREFIX) or "dongle" not in product:
                    self._diag.append("unverified AULA dongle product string: nothing sent")
                    return None
            elif product not in MODE_C_PRODUCTS:
                self._diag.append("unverified Sonix FEFC MI_03 dongle product string: nothing sent")
                return None
            self._mode = mode
            return info
        self._diag.append("missing or ambiguous HFD keyboard collection: nothing sent")
        return None

    def _query_mode(self, dev, info, mode):
        request = make_dongle_request() if mode in ("B", "C") else make_request()
        expected_pid = info.get("product_id", 0x2712)
        if mode == "B":
            parser = parse_dongle_reply
        elif mode == "C":
            parser = lambda raw: parse_dongle_reply(raw, require_aula_id=False)
        else:
            parser = lambda raw: parse_reply(raw, expected_pid=expected_pid)
        if dev.write(request) != len(request):
            self._diag.append("short/failed battery query write; no retry")
            return None
        length = info["input_report_length"] - 1
        deadline = time.monotonic() + READ_TIMEOUT_MS / 1000.0
        for _ in range(MAX_READS):
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                break
            raw = dev.read(length, max(1, min(READ_TIMEOUT_MS, math.ceil(remaining * 1000))))
            if not raw:
                break
            if len(raw) != length:
                self._diag.append("rejected input report length")
                continue
            parsed = parser(raw)
            if parsed is not None:
                return parsed
            mismatch = _describe_identity_mismatch(raw, mode, expected_pid)
            self._diag.append(mismatch or "rejected battery reply")
        self._diag.append("no valid reply within deadline/read limit; connection unknown")
        return None

    def poll(self):
        """Enumerate matching endpoints across both VIDs (38A6 and 0C45)."""
        self._diag = []
        if battery_hid.hid is None:
            return []
        inventory = []
        try:
            for vid in (VID, DONGLE_VENDOR):
                inventory.extend(hidlist.enumerate(vid))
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
            groups.setdefault(physical, []).append(info)
        result = []
        for physical, infos in sorted(groups.items()):
            self._mode = None
            info = self._pick(infos)
            if info is None or self._mode is None:
                continue
            mode = self._mode
            dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
            try:
                dev.open_path(info["path"])
                reading = self._query_mode(dev, info, mode)
                if reading is not None:
                    level, charging, approx = reading
                    result.append(DeviceStatus(
                        self.name + ":" + physical, self.device_name(info), level, charging, True,
                        self.name, approx=approx, kind=self.kind, physical_id=physical,
                        connection_known=True, charging_known=self.charging_known,
                        verification_level=self.verification_level, level_unavailable=level is None,
                        unconfirmed=self.unconfirmed))
            except (OSError, ValueError):
                self._diag.append("battery I/O failed; connection unknown")
            finally:
                try:
                    dev.close()
                except OSError:
                    self._diag.append("HID handle close failed")
        return result

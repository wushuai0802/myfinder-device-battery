"""AULA F87 Pro V2 C battery query for both of this keyboard's 2.4 GHz receivers.

One provider owns both receivers so the app keeps one keyboard card per unit:

1. 38A6:2712 (self-branded receiver, product "AULA F87ProV2C")
   collection FF68:0061 on MI_02, one unnumbered 65-byte input/output report.
       request  00 AA 10 38 00 00 00 01 ...
       reply    55 10 38 00 ... identity 38A6:2712 at reply[12..16], level reply[25]

2. 0C45:FEFC (Sonix/HFD dongle, product "AULA F87ProV2C Dongle", manufacturer HFD)
   the "big" receiver, collection FF80:0001 on MI_02, one unnumbered 33-byte
   input/output report.
       request  00 AA 10 18 00 ...
       reply    55 10 18 00 ... identity 38A6:2712 at reply[12..16], level reply[25]

Captured replies on 2026-11-30:

    38A6:2712 (65B):
        55 10 38 00 00 00 01 00 00 00 00 12 A6 38 12 27 66 01 00 00 66 01 0C 11 0A 10 ...
        reply[25] = 0x10 = 16 %

    0C45:FEFC (33B):
        55 10 18 00 00 00 00 00 00 00 00 12 A6 38 12 27 66 01 00 00 66 01 00 00 02 64 ...
        reply[25] = 0x64 = 100 %

Read-only: one fixed output report per receiver, no configuration, RGB, pairing
or macro command. Charging state is not exposed by these collections and is
never claimed.
"""
from battery_hid import BatteryHidProvider

PRODUCT_PREFIX = "aula f87prov2"
NAME = "AULA F87 Pro V2 C"

# ---- receiver A: 38A6:2712, FF68:0061, 65-byte reports ----
VID = 0x38A6
PIDS = {0x2712: NAME}
COLLECTION = (0xFF68, 0x0061)
INTERFACE = 2
INPUT_BOUNDS = (65, 65)
OUTPUT_BYTES = 65

# ---- receiver B: 0C45:FEFC, FF80:0001, 33-byte reports ----
DONGLE_VENDOR = 0x0C45
DONGLE_PIDS = {0xFEFC: NAME}
DONGLE_COLLECTION = (0xFF80, 0x0001)
DONGLE_INTERFACE = 2
DONGLE_INPUT_BOUNDS = (33, 33)
DONGLE_OUTPUT_BYTES = 33


def make_request():
    return [0x00, 0xAA, 0x10, 0x38, 0x00, 0x00, 0x00, 0x01] + [0] * 57


def parse_reply(reply):
    if (not isinstance(reply, (bytes, bytearray, list, tuple))
            or len(reply) != 64
            or any(type(n) is not int or not 0 <= n <= 255 for n in reply)
            or list(reply[:4]) != [0x55, 0x10, 0x38, 0x00]
            or list(reply[12:16]) != [0xA6, 0x38, 0x12, 0x27]
            or not 0 <= reply[25] <= 100):
        return None
    return reply[25], False, ""


def make_dongle_request():
    return [0x00, 0xAA, 0x10, 0x18, 0x00] + [0] * 28


def parse_dongle_reply(reply):
    if (not isinstance(reply, (bytes, bytearray, list, tuple))
            or len(reply) != 32
            or any(type(n) is not int or not 0 <= n <= 255 for n in reply)
            or list(reply[:4]) != [0x55, 0x10, 0x18, 0x00]
            or list(reply[12:16]) != [0xA6, 0x38, 0x12, 0x27]
            or not 0 <= reply[25] <= 100):
        return None
    return reply[25], False, ""


class AulaF87V2CProvider(BatteryHidProvider):
    name = "aula_f87v2c"
    vid, pids = VID, PIDS
    collection = COLLECTION
    input_id = output_id = 0
    input_bounds = INPUT_BOUNDS
    output_bytes = OUTPUT_BYTES
    kind = "keyboard"
    charging_known = False

    def __init__(self):
        super().__init__()
        self._mode = None

    def device_name(self, info):
        return NAME

    def _match(self, info):
        if info.get("vendor_id") == VID and info.get("product_id") == 0x2712:
            return "A" if (info.get("usage_page"), info.get("usage")) == COLLECTION else None
        if info.get("vendor_id") == DONGLE_VENDOR and info.get("product_id") == 0xFEFC:
            return "B" if (info.get("usage_page"), info.get("usage")) == DONGLE_COLLECTION else None
        return None

    def _pick(self, infos):
        """Caps-only gate: neither receiver's raw descriptor is readable here."""
        for mode in ("A", "B"):
            candidates = [i for i in infos if self._match(i) == mode]
            if len(candidates) != 1:
                continue
            info = candidates[0]
            interface = INTERFACE if mode == "A" else DONGLE_INTERFACE
            want_in = INPUT_BOUNDS[0] if mode == "A" else DONGLE_INPUT_BOUNDS[0]
            want_out = OUTPUT_BYTES if mode == "A" else DONGLE_OUTPUT_BYTES
            if type(info.get("interface_number")) is not int or info["interface_number"] != interface:
                self._diag.append("AULA F87 Pro V2 C interface not proven: nothing sent")
                return None
            if (type(info.get("input_report_length")) is not int
                    or info["input_report_length"] != want_in
                    or type(info.get("output_report_length")) is not int
                    or info["output_report_length"] != want_out):
                self._diag.append("AULA F87 Pro V2 C caps not proven: nothing sent")
                return None
            for direction, expected in (("input", want_in), ("output", want_out)):
                sizes = info.get(direction + "_report_sizes")
                if sizes is not None and sizes != {"0": expected}:
                    self._diag.append(direction + " report ID map is not single unnumbered: nothing sent")
                    return None
            product = str(info.get("product_string") or "").casefold()
            if mode == "A":
                if not product.startswith(PRODUCT_PREFIX) or "dongle" in product:
                    self._diag.append("unverified AULA receiver product string: nothing sent")
                    return None
            elif not product.startswith(PRODUCT_PREFIX) or "dongle" not in product:
                self._diag.append("unverified AULA dongle product string: nothing sent")
                return None
            self._mode = mode
            return info
        self._diag.append("missing or ambiguous AULA F87 Pro V2 C collection: nothing sent")
        return None

    def _query(self, dev, info):
        if self._mode == "B":
            self.make_request = staticmethod(make_dongle_request)
            self.parse_reply = staticmethod(parse_dongle_reply)
        else:
            self.make_request = staticmethod(make_request)
            self.parse_reply = staticmethod(parse_reply)
        return super()._query(dev, info)

    def poll(self):
        """Enumerate all HID devices: this keyboard's two receivers use two VIDs."""
        from battery_hid import hid
        from providers import hidlist
        from providers.base import DeviceStatus
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate()
        except OSError:
            self._diag.append("enumeration failed: nothing sent")
            return []
        groups = {}
        for info in inventory:
            if info.get("vendor_id") not in (VID, DONGLE_VID):
                continue
            physical = info.get("physical_id", "")
            if not isinstance(physical, str) or not physical or physical.startswith("collection:"):
                self._diag.append("physical parent unresolved; uniqueness unknown: nothing sent")
                continue
            groups.setdefault(physical, []).append(info)
        result = []
        for physical, infos in groups.items():
            info = self._pick(infos)
            if info is None:
                continue
            dev = hid.device()
            try:
                dev.open_path(info["path"])
                reading = self._query(dev, info)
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
                    pass
        return result

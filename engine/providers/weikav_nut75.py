"""Single-collection NUT75 / JZ990 Pro battery GET using the documented 2.4G frame."""
from battery_hid import BatteryHidProvider

VID = 0x0C45
PIDS = {0xFEF9: "WEIKAV NUT75"}
PRODUCT = "NUT75 2.4G"
# Verified by user hardware test (#1755): 0C45:FEF9 "JZ990 Pro" answers the exact
# 65-byte 00 AA 10 30 00 00 00 01 frame on FF60:0061 with 55 10 30 00 ... payload[25]=87%.
PRODUCTS = {
    PRODUCT: "WEIKAV NUT75",
    "JZ990 Pro": "京造 JZ990 Pro",
}
_PARENT = "pnp:usb\\vid_0c45&pid_fef9\\"


class Nut75Provider(BatteryHidProvider):
    name = "weikav_nut75"
    vid, pids = VID, PIDS
    collection = (0xFF60, 0x0061)
    input_id = output_id = 0
    input_bounds = (65, 65)
    output_bytes = 65
    kind = "keyboard"

    def device_name(self, info):
        return PRODUCTS.get(info.get("product_string"), self.pids[info["product_id"]])

    def _pick(self, infos):
        info = super()._pick(infos)
        if info is None:
            return None
        parent = info.get("physical_id") or ""
        if (info.get("product_string") not in PRODUCTS or not parent.lower().startswith(_PARENT)
                or not parent[len(_PARENT):] or "\\" in parent[len(_PARENT):]):
            return None
        return info

    @staticmethod
    def make_request():
        return bytes.fromhex("00 AA 10 30 00 00 00 01").ljust(65, b"\x00")

    @staticmethod
    def parse_reply(packet):
        if len(packet) == 64 and list(packet[:2]) == [0x55, 0x10] and 1 <= packet[25] <= 100:
            return packet[25], False, ""
        return None

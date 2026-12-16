"""Read the 2.4G Shine 60 receiver's existing status page. No device writes."""
from battery_hid import BatteryHidProvider

VID = 0x3151
PIDS = {0x5026: "Veekos Shine 60"}
PRODUCT = "Veekos 2.4G Wireless Keyboard"
_PARENT = "pnp:usb\\vid_3151&pid_5026\\"


class Shine60Provider(BatteryHidProvider):
    name = "veekos_shine60"
    vid, pids = VID, PIDS
    kind = "keyboard"

    def _pick(self, infos):
        candidates = [
            d for d in infos
            if isinstance(d, dict)
            and type(d.get("vendor_id")) is int and d["vendor_id"] == VID
            and type(d.get("product_id")) is int and d["product_id"] in PIDS
            and type(d.get("usage_page")) is int and type(d.get("usage")) is int
            and (d["usage_page"], d["usage"]) == (0xFFFF, 2)
        ]
        if len(candidates) != 1:
            return None
        info = candidates[0]
        parent = info.get("physical_id")
        path = info.get("path")
        product = info.get("product_string")
        iface = info.get("interface_number")
        in_len = info.get("input_report_length")
        out_len = info.get("output_report_length")
        feat_len = info.get("feature_report_length")
        sizes = info.get("feature_report_sizes")
        sizes_ok = (
            isinstance(sizes, dict)
            and (
                (len(sizes) == 1 and type(sizes.get("0")) is int and sizes["0"] == 65)
                or ("0" not in sizes and type(sizes.get("131")) is int and sizes["131"] == 65)
            )
        )
        if (not isinstance(product, str) or product != PRODUCT
                or type(iface) is not int or iface != 2
                or not isinstance(path, (bytes, str)) or not path
                or (b"\0" if isinstance(path, bytes) else "\0") in path
                or not isinstance(parent, str) or not parent.lower().startswith(_PARENT)
                or not parent[len(_PARENT):] or "\\" in parent[len(_PARENT):]
                or type(in_len) is not int or in_len != 0
                or type(out_len) is not int or out_len != 0
                or type(feat_len) is not int or feat_len != 65
                or not sizes_ok):
            return None
        return info

    def _query(self, dev, info):
        # The captured state page echoes the requested ID, including zero on an
        # unnumbered collection. Use only the ID proven by this descriptor.
        sizes = info.get("feature_report_sizes") if isinstance(info, dict) else None
        if not isinstance(sizes, dict):
            return None
        report_id = 0 if "0" in sizes else 0x83
        reply = dev.get_feature_report(report_id, 65)
        if not isinstance(reply, (bytes, bytearray, list, tuple)) or len(reply) != 65:
            return None
        if not isinstance(reply, (bytes, bytearray)):
            if any(type(b) is not int or not 0 <= b <= 255 for b in reply[:4]):
                return None
        if list(reply[:2]) == [report_id, 0] and reply[3] == 100 and 0 <= reply[2] <= 100:
            return reply[2], False, ""
        return None

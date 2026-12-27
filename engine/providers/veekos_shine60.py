"""Read 3151:5026 Shine 60 & generic Rongyuan 2.4G keyboard status pages (zero writes).

- Veekos Shine 60 (product "Veekos 2.4G Wireless Keyboard"): reads the descriptor-proven
  65-byte Feature report 0x00 or 0x83 status page `[report_id, 0, level, 100, ...]`.
- Generic Rongyuan 3151:5026 2.4G keyboards (#4236, e.g. "2.4G Wireless Keyboard" with
  MI_02 FFFF:0002 Feature 0x00=65B): reads the passive Feature 0x00 status page with
  Rongyuan status-page decoding (matching engine/families/builtin/rongyuan.json) and
  Shine-style status fallback. Strictly zero writes to preserve the passive hid_guard
  contract; active 0xF7 refresh requires moving capability in hid_guard/topology.
"""
from battery_hid import BatteryHidProvider

VID = 0x3151
PIDS = {0x5026: "Veekos Shine 60"}
PRODUCT = "Veekos 2.4G Wireless Keyboard"
GENERIC_FALLBACK_NAME = "2.4G Wireless Keyboard"
_PARENT = "pnp:usb\\vid_3151&pid_5026\\"
REPORT_LEN = 65
RONGYUAN_BARE_F7_REQUEST = bytes((0x00, 0xF7)) + bytes(REPORT_LEN - 2)


def _valid_frame(reply):
    if not isinstance(reply, (bytes, bytearray, list, tuple)) or len(reply) != REPORT_LEN:
        return False
    if isinstance(reply, (bytes, bytearray)):
        return True
    return all(type(b) is int and 0 <= b <= 255 for b in reply)


def parse_shine60_reply(reply, report_id):
    if not _valid_frame(reply):
        return None
    if list(reply[:2]) == [report_id, 0] and reply[3] == 100 and 0 <= reply[2] <= 100:
        return reply[2], False, ""
    return None


def parse_rongyuan_status(reply):
    """Parse 65B Rongyuan 2.4G Feature 0x00 status reply (per rongyuan.json, read-only).

    Header checks:
      - byte[0] == 0x00 (unnumbered report ID)
      - (byte[1] & 0xFE) == 0x00
      - (byte[9] & 0x01) == 0x00
    Variants:
      - byte[7] in (0x01, 0x03): keyboard slot -> asleep when byte[4]==0x01; active when
        byte[4]==0x00 and 1 <= byte[2] <= 100.
      - byte[7] == 0x02: secondary/mouse slot -> asleep when byte[5]==0x01; active when
        byte[5]==0x00 and 1 <= byte[3] <= 100.
    """
    if not _valid_frame(reply):
        return None
    if reply[0] != 0x00 or (reply[1] & 0xFE) != 0x00 or (reply[9] & 0x01) != 0x00:
        return None
    slot = reply[7]
    if slot in (0x01, 0x03):
        if reply[4] != 0x00:
            return None
        level = reply[2]
        return (level, False, "") if 1 <= level <= 100 else None
    if slot == 0x02:
        if reply[5] != 0x00:
            return None
        level = reply[3]
        return (level, False, "") if 1 <= level <= 100 else None
    return None


class Shine60Provider(BatteryHidProvider):
    name = "veekos_shine60"
    vid, pids = VID, PIDS
    kind = "keyboard"

    def device_name(self, info):
        if isinstance(info, dict) and info.get("_rongyuan_generic"):
            product = info.get("product_string")
            if isinstance(product, str) and product.strip():
                return product.strip()
            return GENERIC_FALLBACK_NAME
        return self.pids[info["product_id"]]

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
        has_report_0 = (
            isinstance(sizes, dict)
            and len(sizes) == 1
            and type(sizes.get("0")) is int
            and sizes["0"] == REPORT_LEN
        )
        has_report_83 = (
            isinstance(sizes, dict)
            and "0" not in sizes
            and type(sizes.get("131")) is int
            and sizes["131"] == REPORT_LEN
        )
        if (not isinstance(product, str) or not product.strip()
                or type(iface) is not int or iface != 2
                or not isinstance(path, (bytes, str)) or not path
                or (b"\0" if isinstance(path, bytes) else "\0") in path
                or not isinstance(parent, str) or not parent.lower().startswith(_PARENT)
                or not parent[len(_PARENT):] or "\\" in parent[len(_PARENT):]
                or type(in_len) is not int or in_len != 0
                or type(out_len) is not int or out_len != 0
                or type(feat_len) is not int or feat_len != REPORT_LEN):
            return None
        if product == PRODUCT:
            return info if (has_report_0 or has_report_83) else None
        # Generic Rongyuan 3151:5026 keyboards (#4236): only allow unnumbered Feature 0x00=65B.
        if has_report_0:
            return dict(info, _rongyuan_generic=True)
        return None

    def _query(self, dev, info):
        # The captured state page echoes the requested ID, including zero on an
        # unnumbered collection. Use only the ID proven by this descriptor.
        sizes = info.get("feature_report_sizes") if isinstance(info, dict) else None
        if not isinstance(sizes, dict):
            return None
        report_id = 0 if "0" in sizes else 0x83
        reply = dev.get_feature_report(report_id, REPORT_LEN)
        if isinstance(info, dict) and info.get("_rongyuan_generic"):
            if report_id != 0:
                return None
            reading = parse_rongyuan_status(reply)
            if reading is not None:
                return reading
            return parse_shine60_reply(reply, 0)
        return parse_shine60_reply(reply, report_id)

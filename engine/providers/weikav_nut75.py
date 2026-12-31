"""Single-collection 0C45:FEF9 Sonix device-info battery GET (NUT75 / JZ990 Pro / 2.4G Dongle).

Supports:
- 0C45:FEF9 "NUT75 2.4G" / "JZ990 Pro" (#1755, user hardware verified): 65-byte
  unnumbered Report 0 `00 AA 10 30 00 00 00 01` on FF60:0061 -> `55 10 ... [25]`.
- 0C45:FEF9 "2.4G Dongle" (#1780 EWEADN X87 V2 & sibling Sonix info-only dongles,
  MI_03 FF60:0061, Clean-Room reference BatteryHub v2.6 sonix.rs):
  * 33-byte collection: 3-frame read-only device-info transfer
    `00 AA 10 18 00`, `00 AA 10 18 18`, `00 AA 10 08 30 00 00 01` -> head `55 10 18 00 ... [25]`.
  * 65-byte collection: `00 AA 10 30 00 00 00 01` with fallback `00 AA 10 38 00 00 00 01`.
"""
import re

from battery_hid import BatteryHidProvider

VID = 0x0C45
PIDS = {0xFEF9: "WEIKAV NUT75", 0xFEFA: "WEIKAV NUT21"}
# 0C45:FEFA is enrolled only for the exact NUT21 product string (#3123): same MI_03 FF60:0061
# 65/65 unnumbered layout as the hardware-verified FEF9 NUT75; BrimDeck SonixQuery.cs L62-82
# lists FEFA among the same vendors' receivers (not measured). Grade C.
NUT21_PRODUCT = "NUT21 2.4G Wireless"
PRODUCT = "NUT75 2.4G"
GENERIC_PRODUCT = "2.4G Dongle"
# Verified by user hardware test (#1755): 0C45:FEF9 "JZ990 Pro" answers the exact
# 65-byte 00 AA 10 30 00 00 00 01 frame on FF60:0061 with 55 10 30 00 ... payload[25]=87%.
PRODUCTS = {
    PRODUCT: "WEIKAV NUT75",
    "NUT87 2.4G": "WEIKAV NUT87",
    "JZ990 Pro": "京造 JZ990 Pro",
    "T87UItra-2.4G": "狼途 T87 Ultra",
    "T87Ultra-2.4G": "狼途 T87 Ultra",
    "VEGA108 2.4G": "VEGA108 2.4G",
    NUT21_PRODUCT: "WEIKAV NUT21",
    GENERIC_PRODUCT: "2.4G 无线键盘（0C45:FEF9）",
}
_PARENT = re.compile(r"pnp:usb\\vid_0c45&pid_fef[9a](?:&rev_[0-9a-f]{4})?\\[^\\\s]+", re.I | re.ASCII)
REQUEST_65_PRIMARY = bytes.fromhex("00 AA 10 30 00 00 00 01").ljust(65, b"\x00")
REQUEST_65_LONG = bytes.fromhex("00 AA 10 38 00 00 00 01").ljust(65, b"\x00")
REQUESTS_33_INFO = (
    bytes.fromhex("00 AA 10 18 00 00 00 00").ljust(33, b"\x00"),
    bytes.fromhex("00 AA 10 18 18 00 00 00").ljust(33, b"\x00"),
    bytes.fromhex("00 AA 10 08 30 00 00 01").ljust(33, b"\x00"),
)


class Nut75Provider(BatteryHidProvider):
    name = "weikav_nut75"
    vid, pids = VID, PIDS
    collection = (0xFF60, 0x0061)
    input_id = output_id = 0
    input_bounds = (33, 65)
    output_bytes = 65
    kind = "keyboard"

    def device_name(self, info):
        if not isinstance(info, dict):
            return ""
        product = info.get("product_string")
        if isinstance(product, str) and product in PRODUCTS:
            return PRODUCTS[product]
        pid = info.get("product_id")
        return self.pids.get(pid, "") if type(pid) is int else ""

    def _pick(self, infos):
        cands = [
            d for d in infos
            if isinstance(d, dict)
            and type(d.get("vendor_id")) is int and d["vendor_id"] == self.vid
            and type(d.get("product_id")) is int and d["product_id"] in self.pids
            and type(d.get("usage_page")) is int and type(d.get("usage")) is int
            and (d["usage_page"], d["usage"]) == self.collection
        ]
        path = cands[0].get("path") if len(cands) == 1 else None
        if (len(cands) != 1 or not isinstance(path, (bytes, str)) or not path
                or (b"\0" if isinstance(path, bytes) else "\0") in path):
            self._diag.append("Sonix FF60:0061 集合缺失、重复或路径为空")
            return None
        info = cands[0]
        product = info.get("product_string")
        parent = info.get("physical_id")
        if (not isinstance(product, str) or product not in PRODUCTS
                or ((info["product_id"] == 0xFEFA) != (product == NUT21_PRODUCT))):
            self._diag.append("Sonix 产品串不在白名单")
            return None
        if not isinstance(parent, str) or not _PARENT.fullmatch(parent):
            self._diag.append("Sonix USB 父节点未证明")
            return None
        in_len = info.get("input_report_length")
        out_len = info.get("output_report_length")
        in_sizes = info.get("input_report_sizes")
        out_sizes = info.get("output_report_sizes")
        if product == GENERIC_PRODUCT:
            iface = info.get("interface_number")
            if (type(iface) is not int or iface != 3
                    or type(in_len) is not int or type(out_len) is not int
                    or in_len != out_len or out_len not in (33, 65)
                    or not isinstance(in_sizes, dict) or len(in_sizes) != 1
                    or type(in_sizes.get("0")) is not int or in_sizes["0"] != out_len
                    or not isinstance(out_sizes, dict) or len(out_sizes) != 1
                    or type(out_sizes.get("0")) is not int or out_sizes["0"] != out_len):
                self._diag.append("Sonix MI_03 的 33B/65B 无编号双向报告未证明")
                return None
            return info
        if (type(in_len) is not int or type(out_len) is not int
                or in_len != 65 or out_len != 65
                or not isinstance(in_sizes, dict) or len(in_sizes) != 1
                or type(in_sizes.get("0")) is not int or in_sizes["0"] != 65
                or not isinstance(out_sizes, dict) or len(out_sizes) != 1
                or type(out_sizes.get("0")) is not int or out_sizes["0"] != 65):
            self._diag.append("Sonix 双向 65B 无编号报告未证明")
            return None
        return info

    @staticmethod
    def make_request():
        return REQUEST_65_PRIMARY

    @staticmethod
    def parse_reply(packet):
        if not isinstance(packet, (bytes, bytearray, list, tuple)) or len(packet) not in (32, 64):
            return None
        if not isinstance(packet, (bytes, bytearray)):
            if any(type(b) is not int or not 0 <= b <= 255 for b in packet[:26]):
                return None
        if list(packet[:2]) == [0x55, 0x10] and 1 <= packet[25] <= 100:
            return packet[25], False, ""
        return None

    def _read_matching(self, dev, reply_len, *, require_head18=False):
        for _ in range(4):
            raw = dev.read(reply_len, 600)
            if not raw:
                return None
            if (not isinstance(raw, (bytes, bytearray, list, tuple))
                    or len(raw) != reply_len
                    or (not isinstance(raw, (bytes, bytearray))
                        and any(type(b) is not int or not 0 <= b <= 255 for b in raw[:4]))
                    or list(raw[:2]) != [0x55, 0x10]):
                continue
            if require_head18 and list(raw[2:4]) != [0x18, 0x00]:
                continue
            return raw
        return None

    @staticmethod
    def _write_ok(written, expected):
        return type(written) is int and written > 0 and written >= expected

    def _query(self, dev, info):
        size = info.get("output_report_length", 65) if isinstance(info, dict) else 65
        if size == 33:
            if not self._write_ok(dev.write(REQUESTS_33_INFO[0]), 33):
                self._diag.append("Sonix 33B 设备信息查询未完整发送")
                return None
            head = self._read_matching(dev, 32, require_head18=True)
            if head is None:
                self._diag.append("Sonix 33B 设备信息首段无有效回复")
                return None
            # Complete the remaining 2 chunks of the read-only 56-byte device-info transfer.
            for frame in REQUESTS_33_INFO[1:]:
                if not self._write_ok(dev.write(frame), 33):
                    break
                self._read_matching(dev, 32)
            return self.parse_reply(head)
        # 65-byte path: keep exact primary 00 AA 10 30 query first for NUT75 / JZ990 Pro.
        if not self._write_ok(dev.write(REQUEST_65_PRIMARY), 65):
            self._diag.append("Sonix 65B 设备信息查询未完整发送")
            return None
        raw = self._read_matching(dev, 64)
        if raw is not None:
            parsed = self.parse_reply(raw)
            if parsed is not None:
                return parsed
            if not isinstance(info, dict) or info.get("product_string") != GENERIC_PRODUCT:
                self._diag.append("Sonix 65B 电量字段为空或设备休眠")
                return None
        elif not isinstance(info, dict) or info.get("product_string") != GENERIC_PRODUCT:
            self._diag.append("Sonix AA 10 30 无有效回复")
            return None
        # Fallback to AA 10 38 when AA 10 30 timed out or returned no valid percentage.
        if not self._write_ok(dev.write(REQUEST_65_LONG), 65):
            self._diag.append("Sonix 65B 回退查询未完整发送")
            return None
        raw2 = self._read_matching(dev, 64)
        if raw2 is None:
            self._diag.append("Sonix AA 10 30 和 AA 10 38 均无有效回复")
            return None
        parsed2 = self.parse_reply(raw2)
        if parsed2 is None:
            self._diag.append("Sonix 65B 电量字段为空或设备休眠")
        return parsed2

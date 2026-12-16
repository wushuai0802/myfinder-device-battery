"""M HUB MC battery GET for the V9 Pro 2 and R9 2.4 GHz headsets."""
import re

from battery_hid import BatteryHidProvider

VID = 0x3837
PIDS = {0x6011: "MCHOSE V9 Pro 2", 0x6013: "MCHOSE R9"}
_VALID_TOPICS = (b"\x00\x01\x0B", b"\x00\x04\x22")


def make_request() -> bytes:
    return bytes((0x55, 0xAA, 0x01, 0x00, 0x01, 0x00, 0x01, 0x0B, 0x00)).ljust(64, b"\0")


def parse_reply(frame: bytes) -> tuple[int | None, bool, str] | None:
    if not isinstance(frame, (bytes, bytearray, list, tuple)) or len(frame) != 64:
        return None
    if not isinstance(frame, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in frame):
            return None
    if frame[0] != 0x55:
        return None

    payload = bytes(frame[1:])
    if payload[0] != 0xAA or payload[1] != 0x01:
        return None

    flags = payload[2]
    length = payload[3]
    checksum_index = 6 + length

    if flags not in (0, 1) or length < 3 or checksum_index >= len(payload):
        return None
    if payload[4:7] not in _VALID_TOPICS:
        return None

    if flags == 0:
        checksum_valid = payload[checksum_index] == 0
    else:
        checksum = 0
        for value in payload[2:checksum_index]:
            checksum ^= value
        checksum_valid = payload[checksum_index] == checksum

    if not checksum_valid:
        return None

    body = payload[7:checksum_index]
    if body[0] == 0:
        return None, False, ""

    battery = body[1]
    level = battery & 0x7F
    if level > 100:
        return None

    return level, bool(battery & 0x80), ""


class MchoseV9Pro2Provider(BatteryHidProvider):
    name = "mchose_v9pro2"
    vid, pids = VID, PIDS
    collection = (0xFF07, 0x0222)
    input_id = output_id = 0x55
    input_bounds = (64, 64)
    output_bytes = 64
    kind = "headset"
    charging_known = True
    make_request = staticmethod(make_request)
    parse_reply = staticmethod(parse_reply)

    def _pick(self, infos):
        info = super()._pick(infos)
        if info is None:
            return None
        pid = info.get("product_id")
        if type(pid) is not int or pid not in PIDS:
            return None
        parent = info.get("physical_id")
        product = info.get("product_string")
        iface = info.get("interface_number")
        parent_re = rf"pnp:usb\\vid_3837&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?\\[^\\\s]+"
        if ((pid == 0x6011 and (type(iface) is not int or iface != 3))
                or not isinstance(product, str)
                or product.casefold() != PIDS[pid].casefold()
                or not isinstance(parent, str)
                or re.fullmatch(parent_re, parent, re.I | re.ASCII) is None):
            return None
        if pid == 0x6013 and sum(
                isinstance(item, dict)
                and type(item.get("usage_page")) is int
                and type(item.get("usage")) is int
                and (item["usage_page"], item["usage"]) == self.collection
                for item in infos) != 1:
            return None
        return info

    def no_reading_reply(self, reply):
        result = parse_reply(reply)
        return result is not None and result[0] is None

"""ATK N9 V2 receivers, battery-only Bolutek protocol (verification C).

Facts from ATK Hub 3.2.31; see upstream-protocols.md. Only the two diagnosed
receiver IDs and FF90:0001 are enabled. Report 55 must be proven per ID by
the runtime descriptor: output 64 bytes, input 22..64 bytes including ID.
The source requires at least 21 input payload bytes, not a fixed input size;
64 is our conservative receive ceiling. The actual reply must match its caps.

No initialization, register binding, feature, EQ, pairing or OTA commands.
Initial N9 Ultra 373B:1204 uses a different serial protocol and is not enabled.
"""
from battery_hid import BatteryHidProvider

VID = 0x373B
PIDS = {
    0x1261: "ATK N9 V2 Ultimate",
    0x1262: "ATK N9 V2 Ultimate",
    0x12D3: "ATK N9 V2 PRO",
    0x12D4: "ATK N9 V2 PRO",
    0x12D5: "ATK N9 V2 ULTRA",
    0x12D6: "ATK N9 V2 ULTRA",
}


def make_request():
    # WebHID report 55, 63-byte payload: GetBattery 65, Headset target 01.
    return [0x55, 0x65, 0x01] + [0] * 61


def _valid_reply(reply):
    if not isinstance(reply, (bytes, bytearray, list, tuple)) or not 22 <= len(reply) <= 64:
        return False
    if isinstance(reply, (bytes, bytearray)):
        return True
    return all(type(b) is int and 0 <= b <= 255 for b in reply[:4])


def parse_reply(reply):
    if (not _valid_reply(reply) or list(reply[:2]) != [0x55, 0x65]
            or not 0 <= reply[2] <= 100 or reply[3] not in (0x02, 0x03, 0x04)):
        return None
    # ATK's states differ from MCHOSE: 04 is full, 00 is not a known state.
    return reply[2], reply[3] == 0x03, ""


def no_reading_reply(reply):
    return (_valid_reply(reply) and reply[0] == 0x55
            and (reply[1] == 0x65 and reply[3] == 0x1A
                 or tuple(reply[1:3]) == (0x0A, 0x01)))


def _constant_output_proven(info):
    """Allow C-Media/Bolutek 373B FF90:0001 constant-only 0x55/64 output reports (#1127).

    Windows HidP exposes Input 0x55 within 22..64B and OutputReportByteLength = 64
    with zero output value/button caps when firmware marks Output 0x55 as Constant.
    """
    if not isinstance(info, dict):
        return False
    in_len = info.get("input_report_length")
    out_len = info.get("output_report_length")
    in_sizes = info.get("input_report_sizes")
    key = str(AtkHeadsetProvider.input_id)
    return (type(in_len) is int and 22 <= in_len <= 64
            and isinstance(in_sizes, dict) and len(in_sizes) == 1
            and type(in_sizes.get(key)) is int and in_sizes[key] == in_len
            and info.get("output_report_sizes") is None
            and info.get("output_constant_only") is True
            and type(out_len) is int and out_len == AtkHeadsetProvider.output_bytes)


class AtkHeadsetProvider(BatteryHidProvider):
    name = "atk_headset"
    vid, pids = VID, PIDS
    collection = (0xFF90, 0x0001)
    input_id = output_id = 0x55
    input_bounds = (22, 64)
    output_bytes = 64
    kind = "headset"
    charging_known = True
    make_request = staticmethod(make_request)
    parse_reply = staticmethod(parse_reply)
    no_reading_reply = staticmethod(no_reading_reply)

    def _pick(self, infos):
        candidates = [info for info in infos
                      if isinstance(info, dict)
                      and type(info.get("vendor_id")) is int and info["vendor_id"] == self.vid
                      and type(info.get("product_id")) is int and info["product_id"] in self.pids
                      and type(info.get("usage_page")) is int and type(info.get("usage")) is int
                      and (info["usage_page"], info["usage"]) == self.collection]
        path = candidates[0].get("path") if len(candidates) == 1 else None
        if (len(candidates) == 1
                and isinstance(path, (bytes, str)) and bool(path)
                and (b"\0" if isinstance(path, bytes) else "\0") not in path
                and _constant_output_proven(candidates[0])):
            return candidates[0]
        return super()._pick(candidates)

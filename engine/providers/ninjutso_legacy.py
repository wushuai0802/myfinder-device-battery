"""Sora V2 / Sora V2 8K battery via read-only feature requests.

- 1K receiver and cable (1915:AE1C/AE11, #2904): one 32-byte report 5 status query.
- Other wired USB (1915:AE12..AE16):
  - Legacy 704B firmware (product "Ninjutso Sora V2"):
    Report 5 profile read (32B) + Report 4 settings read (704B, sum[:701] == u16le[702:704]).
  - 8K 74B firmware (e.g. #4178 1915:AE15, product "Ninjutso Sora V2 8K"):
    Report 5 profile read (32B) + Report 4 compact settings read (74B, sum[:71] == u16le[72:74]).
- 8K receiver (1915:AE8A / 1915:AE8C, product "Ninjutso Sora V2 8K", #2143):
  Report 5 profile read (32B) + Report 4 compact settings read (74B, sum[:71] == u16le[72:74]).
Report-6 battery commands belong to the newer 093A protocol and are never used here.
"""
import re
import time

from battery_hid import BatteryHidProvider

VID = 0x1915
PIDS = {
    0xAE1C: "Ninjutso Sora V2",
    0xAE8A: "Ninjutso Sora V2 8K",
    0xAE8C: "Ninjutso Sora V2 8K",
    0xAE11: "Ninjutso Sora V2",
    0xAE12: "Ninjutso Sora V2",
    0xAE13: "Ninjutso Sora V2",
    0xAE14: "Ninjutso Sora V2",
    0xAE15: "Ninjutso Sora V2",
    0xAE16: "Ninjutso Sora V2",
}
COMPACT_PIDS = frozenset((0xAE8A, 0xAE8C))
RECEIVER_PID = 0xAE1C
CABLE_PID = 0xAE11
WIRED_PIDS = frozenset((0xAE12, 0xAE13, 0xAE14, 0xAE15, 0xAE16))
STATE_QUERY = bytes.fromhex("05 15 00 00 01") + bytes(27)
STATE_QUERY_8K = bytes.fromhex("05 15 00 00 01 00 00 04") + bytes(24)
COMPACT_NAME = "Ninjutso Sora V2 8K"
LEGACY_NAME = "Ninjutso Sora V2"
COMPACT_REPORT_LEN = 74
FULL_REPORT_LEN = 704


def _state_endpoint(info):
    if not isinstance(info, dict):
        return False
    path = info.get("path")
    pid = info.get("product_id")
    if isinstance(path, bytes):
        path = path.decode("ascii", "replace")
    parent = info.get("physical_id")
    sizes = info.get("feature_report_sizes")
    return (type(pid) is int and type(info.get("vendor_id")) is int
            and isinstance(path, str) and bool(path) and "\0" not in path
            and path.casefold().startswith(rf"\\?\hid#vid_1915&pid_{pid:04x}&mi_01&col04#")
            and isinstance(parent, str)
            and re.fullmatch(rf"pnp:usb\\vid_1915&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?\\[^\\/\s\x00-\x1f]+",
                             parent, re.I | re.ASCII) is not None
            and type(info.get("interface_number")) is int and info["interface_number"] == 1
            and all(type(info.get(d)) is int and info[d] == 0
                    for d in ("input_report_length", "output_report_length"))
            and not info.get("report_descriptor_error")
            and info.get("feature_report_proof") in ("caps", "descriptor")
            and isinstance(sizes, dict)
            and sizes == {"4": 704, "5": 32}
            and all(type(v) is int for v in sizes.values()))


def _compact_state_endpoint(info):
    if not isinstance(info, dict):
        return False
    path = info.get("path")
    pid = info.get("product_id")
    if isinstance(path, bytes):
        if b"\0" in path:
            return False
        path_str = path.decode("ascii", "replace")
    elif isinstance(path, str):
        if "\0" in path:
            return False
        path_str = path
    else:
        return False
    parent = info.get("physical_id")
    sizes = info.get("feature_report_sizes")
    return (type(pid) is int and pid in COMPACT_PIDS
            and type(info.get("vendor_id")) is int and info["vendor_id"] == VID
            and bool(path_str)
            and re.match(rf"^\\\\\?\\hid#vid_1915&pid_{pid:04x}&mi_01&col0[34]#", path_str, re.I) is not None
            and isinstance(parent, str)
            and re.fullmatch(rf"pnp:usb\\vid_1915&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?\\[^\\/\s\x00-\x1f]+",
                             parent, re.I | re.ASCII) is not None
            and type(info.get("interface_number")) is int and info["interface_number"] == 1
            and all(type(info.get(d)) is int and info[d] == 0
                    for d in ("input_report_length", "output_report_length"))
            and not info.get("report_descriptor_error")
            and info.get("feature_report_proof") in ("caps", "descriptor")
            and isinstance(sizes, dict)
            and sizes.get("4") == COMPACT_REPORT_LEN
            and sizes.get("5") == 32
            and all(isinstance(k, str) and type(v) is int and 2 <= v <= COMPACT_REPORT_LEN
                    for k, v in sizes.items()))


def parse_state(raw, *, cable):
    if (not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != 32
            or any(type(b) is not int or not 0 <= b <= 255 for b in raw)
            or bytes(raw[:2]) != STATE_QUERY[:2] or bytes(raw) in (STATE_QUERY, STATE_QUERY_8K)
            or raw[12] not in (0, 1) or (not cable and raw[12] != 1)):
        return None
    level, charging, full = raw[9:12]
    if level > 100 or charging not in (0, 1) or full not in (0, 1):
        return None
    # Do not turn an online placeholder zero into a full battery.
    if full:
        return (100, False, "") if level in (0, 100) else None
    return (level, bool(charging), "") if level else None


def profile_request():
    return [5, 0x0D, 0, 0, 1, 0, 0, 0x16] + [0] * 24


def settings_request(profile, *, compact=False):
    if type(profile) is not int or not 1 <= profile <= 255:
        raise ValueError("invalid legacy profile")
    total = COMPACT_REPORT_LEN if compact else FULL_REPORT_LEN
    return [4, 0x26, 0, 0, 1, 0, profile] + [0] * (total - 7)


def _valid_frame(reply, expected_len):
    if not isinstance(reply, (bytes, bytearray, list, tuple)) or len(reply) != expected_len:
        return False
    if isinstance(reply, (bytes, bytearray)):
        return True
    return all(type(b) is int and 0 <= b <= 255 for b in reply)


def parse_profile(reply):
    if not _valid_frame(reply, 32) or reply[0] != 5 or not 1 <= reply[9] <= 255:
        return None
    return reply[9]


def parse_reply(reply, *, compact=False):
    expected_len = COMPACT_REPORT_LEN if compact else FULL_REPORT_LEN
    sum_end = 71 if compact else 701
    csum_off = 72 if compact else 702
    if (not _valid_frame(reply, expected_len) or reply[0] != 4 or not 0 <= reply[16] <= 100
            or reply[17] not in (0, 1)):
        return None
    # Match the upstream algorithm exactly: offset 71/701 is excluded, no modulo.
    if sum(reply[:sum_end]) != reply[csum_off] | (reply[csum_off + 1] << 8):
        return None
    return reply[16], reply[17] == 1, ""


def _valid_path(path):
    return (isinstance(path, (bytes, str)) and bool(path)
            and (b"\0" if isinstance(path, bytes) else "\0") not in path)


class NinjutsoLegacyProvider(BatteryHidProvider):
    name = "ninjutso_legacy"
    vid, pids = VID, PIDS
    collection = (0xFFA0, 0x0001)
    kind = "mouse"
    charging_known = True

    def device_name(self, info):
        if isinstance(info, dict) and info.get("_ninjutso_compact"):
            return COMPACT_NAME
        return self.pids[info["product_id"]]

    def _pick(self, infos):
        candidates = [info for info in infos
                      if isinstance(info, dict)
                      and type(info.get("vendor_id")) is int and info["vendor_id"] == VID
                      and type(info.get("product_id")) is int and info["product_id"] in PIDS
                      and type(info.get("usage_page")) is int and type(info.get("usage")) is int
                      and (info["usage_page"], info["usage"]) == self.collection]
        if len(candidates) != 1 or not _valid_path(candidates[0].get("path")):
            self._diag.append("missing or ambiguous eligible collection: nothing sent")
            return None
        info = candidates[0]
        pid = info["product_id"]
        product = info.get("product_string")
        feat_len = info.get("feature_report_length")
        sizes = info.get("feature_report_sizes")
        # Route dynamically by actual feature_report_length (74B Compact vs 704B Full):
        # - 8K receivers (AE8A/AE8C) and 8K-firmware wired USB (e.g. #4178 AE15) use 74B compact.
        # - Legacy wired USB (AE12..AE16) and 1K receiver/cable (AE1C/AE11) use 704B full.
        if (type(feat_len) is int and feat_len == COMPACT_REPORT_LEN
                and isinstance(product, str) and product == COMPACT_NAME
                and (pid in COMPACT_PIDS or pid in WIRED_PIDS)):
            expected_len = COMPACT_REPORT_LEN
            compact = True
        elif (type(feat_len) is int and feat_len == FULL_REPORT_LEN
                and isinstance(product, str) and product == LEGACY_NAME
                and (pid in WIRED_PIDS or pid in (RECEIVER_PID, CABLE_PID))):
            # #2904: the 05/15 status query needs its own endpoint proof. Without it,
            # keep the beta.1 profile/settings read instead of dropping the device.
            if pid in (RECEIVER_PID, CABLE_PID) and not _state_endpoint(info):
                self._diag.append("Sora V2 endpoint or 05/32 proof missing")
            expected_len = FULL_REPORT_LEN
            compact = False
        else:
            self._diag.append("legacy variant/report IDs/lengths unknown or incompatible: nothing sent")
            return None
        if (not isinstance(sizes, dict) or not sizes
                or any(not isinstance(k, str) or type(n) is not int or not 2 <= n <= expected_len
                       for k, n in sizes.items())
                or sizes.get("4") != expected_len or sizes.get("5") != 32):
            self._diag.append("legacy variant/report IDs/lengths unknown or incompatible: nothing sent")
            return None
        state = pid in (RECEIVER_PID, CABLE_PID) and _state_endpoint(info)
        compact_state = compact and _compact_state_endpoint(info)
        return dict(info, _ninjutso_compact=compact, _ninjutso_state=state, _ninjutso_compact_state=compact_state)

    def _query(self, dev, info):
        if info.get("_ninjutso_state"):
            written = dev.send_feature_report(STATE_QUERY)
            if type(written) is not int or written <= 0 or written < len(STATE_QUERY):
                self._diag.append("short/failed status request; using legacy read")
            else:
                time.sleep(0.015)
                reading = parse_state(dev.get_feature_report(5, 32), cable=info["product_id"] == CABLE_PID)
                if reading is not None:
                    return reading
                self._diag.append("no valid Sora V2 status; using legacy read")
        elif info.get("_ninjutso_compact_state"):
            for attempt in range(2):
                written = dev.send_feature_report(STATE_QUERY_8K)
                if type(written) is not int or written <= 0 or written < len(STATE_QUERY_8K):
                    self._diag.append("short/failed Sora V2 8K status request; using legacy read")
                    break
                time.sleep(0.015)
                raw = dev.get_feature_report(5, 32)
                reading = parse_state(raw, cable=False)
                if reading is not None:
                    return reading
                if (attempt == 0 and _valid_frame(raw, 32)
                        and bytes(raw[:2]) == STATE_QUERY_8K[:2]
                        and bytes(raw) != STATE_QUERY_8K and raw[9] == 0):
                    time.sleep(0.015)
                    continue
                self._diag.append("no valid Sora V2 8K status; using legacy read")
                break
        compact = bool(info.get("_ninjutso_compact"))
        report_len = COMPACT_REPORT_LEN if compact else FULL_REPORT_LEN
        profile = None
        for attempt in range(2):
            request = profile_request()
            written = dev.send_feature_report(request)
            if type(written) is not int or written <= 0 or written < len(request):
                self._diag.append("short/failed profile read request; no retry")
                return None
            time.sleep(0.015)
            reply = dev.get_feature_report(5, 32)
            profile = parse_profile(reply)
            if profile is not None:
                break
            # Only a well-sized, ID-5 zero-profile response gets the upstream
            # single retry. Silence/malformed responses never cause more I/O.
            if not (_valid_frame(reply, 32) and reply[0] == 5 and reply[9] == 0) or attempt == 1:
                self._diag.append("no valid legacy profile; connection unknown")
                return None
        request = settings_request(profile, compact=compact)
        written = dev.send_feature_report(request)
        if type(written) is not int or written <= 0 or written < len(request):
            self._diag.append("short/failed settings read request; no retry")
            return None
        time.sleep(0.090)
        reading = parse_reply(dev.get_feature_report(4, report_len), compact=compact)
        if reading is None:
            self._diag.append("no valid legacy battery reply; connection unknown")
        return reading

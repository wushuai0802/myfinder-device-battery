"""Sora V2 / Sora V2 8K battery via two read-only legacy feature requests; no settings writes.

OpenMouse's pinned readLegacySettings path (src/ninjutso/index.ts &
src/drivers/ninjutso/hid.ts) is documented in upstream-protocols:
- 1K receiver (1915:AE1C) and wired USB (1915:AE11..AE16, product "Ninjutso Sora V2"):
  Report 5 profile read (32B) + Report 4 settings read (704B, sum[:701] == u16le[702:704]).
- 8K receiver (1915:AE8A / 1915:AE8C, product "Ninjutso Sora V2 8K", #2143):
  Report 5 profile read (32B) + Report 4 compact settings read (74B, sum[:71] == u16le[72:74]).
Report-6 battery commands belong to the newer 093A protocol and are never used here.
"""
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
LEGACY_1K_PIDS = frozenset((0xAE1C, 0xAE11, 0xAE12, 0xAE13, 0xAE14, 0xAE15, 0xAE16))
COMPACT_NAME = "Ninjutso Sora V2 8K"
LEGACY_NAME = "Ninjutso Sora V2"
COMPACT_REPORT_LEN = 74
FULL_REPORT_LEN = 704


def profile_request():
    return [5, 0x0D, 0, 0, 1, 0, 0, 0x16] + [0] * 24


def settings_request(profile, *, compact=False):
    if type(profile) is not int or not 1 <= profile <= 255:
        raise ValueError("invalid legacy profile")
    total = COMPACT_REPORT_LEN if compact else FULL_REPORT_LEN
    return [4, 0x26, 0, 0, 1, 0, profile] + [0] * (total - 7)


def parse_profile(reply):
    if len(reply) != 32 or reply[0] != 5 or not 1 <= reply[9] <= 255:
        return None
    return reply[9]


def parse_reply(reply, *, compact=False):
    expected_len = COMPACT_REPORT_LEN if compact else FULL_REPORT_LEN
    sum_end = 71 if compact else 701
    csum_off = 72 if compact else 702
    if (len(reply) != expected_len or reply[0] != 4 or not 0 <= reply[16] <= 100
            or reply[17] not in (0, 1)):
        return None
    # Match the upstream algorithm exactly: offset 71/701 is excluded, no modulo.
    if sum(reply[:sum_end]) != reply[csum_off] | (reply[csum_off + 1] << 8):
        return None
    return reply[16], reply[17] == 1, ""


class NinjutsoLegacyProvider(BatteryHidProvider):
    name = "ninjutso_legacy"
    vid, pids = VID, PIDS
    collection = (0xFFA0, 0x0001)
    kind = "mouse"
    charging_known = True

    def _pick(self, infos):
        candidates = [info for info in infos
                      if info.get("vendor_id") == VID and info.get("product_id") in PIDS
                      and (info.get("usage_page"), info.get("usage")) == self.collection]
        if len(candidates) != 1 or not candidates[0].get("path"):
            self._diag.append("missing or ambiguous eligible collection: nothing sent")
            return None
        info = candidates[0]
        pid = info.get("product_id")
        product = info.get("product_string")
        sizes = info.get("feature_report_sizes")
        # OpenMouse selects the 74-byte compact format for "Ninjutso Sora V2 8K" (AE8A/AE8C)
        # and the 704-byte full format for "Ninjutso Sora V2" (AE1C / wired AE11..AE16).
        if pid in COMPACT_PIDS and product == COMPACT_NAME:
            expected_len = COMPACT_REPORT_LEN
            compact = True
        elif pid in LEGACY_1K_PIDS and product == LEGACY_NAME:
            expected_len = FULL_REPORT_LEN
            compact = False
        else:
            self._diag.append("legacy variant/report IDs/lengths unknown or incompatible: nothing sent")
            return None
        if (type(info.get("feature_report_length")) is not int
                or info["feature_report_length"] != expected_len
                or not isinstance(sizes, dict) or not sizes
                or any(type(n) is not int or not 2 <= n <= expected_len for n in sizes.values())
                or sizes.get("4") != expected_len or sizes.get("5") != 32):
            self._diag.append("legacy variant/report IDs/lengths unknown or incompatible: nothing sent")
            return None
        return dict(info, _ninjutso_compact=compact)

    def _query(self, dev, info):
        compact = bool(info.get("_ninjutso_compact"))
        report_len = COMPACT_REPORT_LEN if compact else FULL_REPORT_LEN
        profile = None
        for attempt in range(2):
            request = profile_request()
            if dev.send_feature_report(request) != len(request):
                self._diag.append("short/failed profile read request; no retry")
                return None
            time.sleep(0.015)
            reply = dev.get_feature_report(5, 32)
            profile = parse_profile(reply)
            if profile is not None:
                break
            # Only a well-sized, ID-5 zero-profile response gets the upstream
            # single retry. Silence/malformed responses never cause more I/O.
            if len(reply) != 32 or reply[0] != 5 or reply[9] != 0 or attempt == 1:
                self._diag.append("no valid legacy profile; connection unknown")
                return None
        request = settings_request(profile, compact=compact)
        if dev.send_feature_report(request) != len(request):
            self._diag.append("short/failed settings read request; no retry")
            return None
        time.sleep(0.090)
        reading = parse_reply(dev.get_feature_report(4, report_len), compact=compact)
        if reading is None:
            self._diag.append("no valid legacy battery reply; connection unknown")
        return reading

"""Flydigi GET_INFO battery reader (APEX5, Vader 4/5 Pro, APEX 6).

Protocol sources (read-only GET_INFO only; never ACQUIRE, SET_STATUS, IMU,
rumble, trigger or mode-setting commands):
  * APEX5 (37D7:2501): batch3-protocols F1 (CC0), F2/F3 (MIT); numbered Output
    Report 0x03 (32B) -> Input Report 0x04 (32B), model-80 single-fragment reply.
  * Vader 4/5 Pro (37D7:2401, #1596) & APEX 6 (37D7:2502): SDL_hidapi_flydigi.c,
    padctl vader5.toml via battery-hub@aa5a0840 controllers.js; unnumbered
    0xFFA0:0x0001 Output/Input reports, read-only GET_INFO `00 5A A5 01 02 03`
    (fallback `00 5A A5 01 02 00`), reply byte 11 high nibble (0=battery,
    1=charging, 2=full -> 100%), low nibble (*20 on Vader 4/5 Pro, *10 on APEX 6).
"""
from __future__ import annotations

import math
import time
from typing import Optional, Tuple

from battery_hid import BatteryHidProvider, MAX_READS, report_proof_summary

VID = 0x37D7
PIDS = {
    0x2501: "Flydigi APEX5",
    0x2401: "Flydigi Vader 4/5 Pro",
    0x2414: "Flydigi Direwolf 4",
    0x2502: "Flydigi APEX 6",
    0x2601: "Flydigi Direwolf 4",
}
UNNUMBERED_PIDS = frozenset((0x2401, 0x2414, 0x2502, 0x2601))


def make_request():
    return [0x03, 0x5A, 0xA5, 0x01, 0x02, 0x03] + [0] * 26


def make_unnumbered_requests(output_len: int) -> Tuple[bytes, bytes]:
    if type(output_len) is not int or not 32 <= output_len <= 65:
        raise ValueError("invalid Flydigi unnumbered output report length")
    # padctl's GET_INFO form (0x03), then SDL's form (0x00).
    p1 = bytes((0x00, 0x5A, 0xA5, 0x01, 0x02, 0x03))
    p2 = bytes((0x00, 0x5A, 0xA5, 0x01, 0x02, 0x00))
    return p1 + bytes(output_len - len(p1)), p2 + bytes(output_len - len(p2))


def parse_reply(reply):
    if (len(reply) != 32 or list(reply[:7]) != [4, 0x5A, 0xA5, 1, 1, 0, 0x80]
            or reply[7] not in (1, 2)):
        return None
    tier, charge = reply[12] & 0x0F, reply[12] >> 4
    if charge not in (0, 1):
        return None
    if charge == 1:
        # The vendor represents charging as a sentinel, never 6 * 20 percent.
        return None, True, ""
    if tier > 5:
        return None
    return tier * 20, False, f"about {tier * 20}% ({tier}/5)"


def parse_vader_reply(raw: object, pid: int) -> Optional[Tuple[int, bool, str]]:
    """Parse Vader 4/5 Pro (2401) or APEX 6 (2502) GET_INFO reply."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 12:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    buf = bytes(raw)
    if len(buf) >= 13 and buf[1] == 0x5A and buf[2] == 0xA5:
        buf = buf[1:]
    if len(buf) < 12 or buf[0] != 0x5A or buf[1] != 0xA5 or buf[2] != 0x01:
        return None
    status = buf[11] >> 4
    if status > 2:
        return None
    if status == 2:
        return 100, False, ""
    step = 10 if pid == 0x2502 else 20
    tier = buf[11] & 0x0F
    level = tier * step
    if not 1 <= level <= 100:
        return None
    return level, status == 1, f"about {level}%"


class FlydigiProvider(BatteryHidProvider):
    name = "flydigi"
    vid, pids = VID, PIDS
    collection = (0xFFA0, 1)
    input_id, output_id = 4, 3
    input_bounds = (32, 32)
    output_bytes = 32
    kind = "gamepad"
    charging_known = True
    make_request = staticmethod(make_request)
    parse_reply = staticmethod(parse_reply)

    def _pick(self, infos):
        candidates = [
            info for info in infos
            if info.get("vendor_id") == VID
            and info.get("product_id") in PIDS
            and (info.get("usage_page"), info.get("usage")) == self.collection
        ]
        if len(candidates) == 1 and candidates[0].get("product_id") in UNNUMBERED_PIDS:
            info = candidates[0]
            if not info.get("path"):
                self._diag.append("missing or ambiguous eligible collection: nothing sent")
                return None
            for direction in ("input", "output"):
                maximum = info.get(direction + "_report_length")
                sizes = info.get(direction + "_report_sizes")
                if (type(maximum) is not int or not 32 <= maximum <= 65
                        or not isinstance(sizes, dict) or sizes != {"0": maximum}):
                    self._diag.append(
                        "report IDs/lengths unknown or incompatible: nothing sent"
                        + report_proof_summary(info, direction, include_declared=True)
                    )
                    return None
            return info
        return super()._pick(infos)

    def _query(self, dev, info):
        pid = info.get("product_id")
        if pid not in UNNUMBERED_PIDS:
            return super()._query(dev, info)
        out_len = info["output_report_length"]
        in_len = info["input_report_length"] - 1
        requests = make_unnumbered_requests(out_len)
        for req in requests:
            written = dev.write(req)
            if type(written) is not int or written <= 0 or written < len(req):
                self._diag.append("short/failed battery query write; no retry")
                return None
            deadline = time.monotonic() + 0.5
            for _ in range(MAX_READS):
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                raw = dev.read(in_len, max(1, min(500, math.ceil(remaining * 1000))))
                if not raw:
                    break
                parsed = parse_vader_reply(raw, pid)
                if parsed is not None:
                    return parsed
        self._diag.append("no valid reply within deadline/read limit; connection unknown")
        return None

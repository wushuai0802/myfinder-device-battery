"""AULA SC580SE wireless/wired mouse battery reader (Grade C).

Protocol facts referenced cleanly from ferloom/Wireless-Device-Battery-Monitor
(GPL-3.0, src/drivers/aula_sc580se.rs; no upstream code copied) and user
diagnostics (#1789, #1922):
- Vendor collection FF00:0001 on 248D:5B5F (2.4G receiver) and 248D:5B5E (USB cable),
  exposing a descriptor-proven 33-byte Feature report 0x0C.
- Read-only Feature query: SET_FEATURE `[0x0C, 0x01, 0x20, 0x00, 0x01] + 0x00 * 28`,
  then GET_FEATURE `0x0C` (33 bytes).
- Reply check: `r[0] == 0x0C`, `r[2] == 0x20`, `r[3] == 0x00`, `r[6] != 0`,
  model tag `r[8:12] == b"M057"` (prevents collisions on shared 248D:5B5F IDs),
  `r[18] <= 100` (percent), `r[19] in (0, 1, 2)` (0=battery, 1=charging, 2=full),
  and `r[21] != 0` (online).
No DPI, lighting, macro, pairing or firmware writes exist in this module.
"""
from __future__ import annotations

import time
from typing import Optional, Tuple

from battery_hid import BatteryHidProvider, report_proof_summary

VID = 0x248D
PIDS = {
    0x5B5E: "AULA SC580SE",
    0x5B5F: "AULA SC580SE",
}
COLLECTION = (0xFF00, 0x0001)
REPORT_ID = 0x0C
REPORT_LEN = 33
MODEL_TAG = b"M057"
MODEL_NAMES = {
    b"M057": "AULA SC580SE",
    b"M137": "AULA SC580",
}
READ_ATTEMPTS = 3


def _is_valid_model_tag(tag: bytes) -> bool:
    """Accept 4-byte ASCII XC TECH mouse model tags ('M' + 3 alnum, e.g. M057 / M137)."""
    if len(tag) != 4 or tag[0] != ord("M"):
        return False
    return all((48 <= b <= 57) or (65 <= b <= 90) or (97 <= b <= 122) for b in tag[1:])


def make_request() -> bytes:
    return bytes((REPORT_ID, 0x01, 0x20, 0x00, 0x01)) + bytes(REPORT_LEN - 5)


def parse_reply(raw: object) -> Optional[Tuple[int, bool, str]]:
    """Decode one 33-byte Feature 0x0C reply into (percent, charging, approx) or None."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 22:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    buf = bytes(raw)
    if (buf[0] != REPORT_ID or buf[2] != 0x20 or buf[3] != 0x00
            or buf[6] == 0 or not _is_valid_model_tag(buf[8:12])
            or buf[18] > 100 or buf[19] > 2 or buf[21] == 0):
        return None
    return buf[18], (buf[19] == 1), ""


class AulaSc580seProvider(BatteryHidProvider):
    name = "aula_sc580se"
    vid, pids = VID, PIDS
    collection = COLLECTION
    kind = "mouse"
    charging_known = True
    verification_level = "C"

    def __init__(self):
        super().__init__()
        self._model_tags: dict = {}

    @staticmethod
    def _device_key(info) -> str:
        return str(info.get("physical_id") or repr(info.get("path")))

    def device_name(self, info):
        tag = self._model_tags.get(self._device_key(info))
        if tag in MODEL_NAMES:
            return MODEL_NAMES[tag]
        if tag is not None:
            return "AULA SC580"
        return super().device_name(info)

    def _pick(self, infos):
        candidates = [
            info for info in infos
            if info.get("vendor_id") == VID
            and info.get("product_id") in PIDS
            and (info.get("usage_page"), info.get("usage")) == COLLECTION
        ]
        proven = []
        for info in candidates:
            sizes = info.get("feature_report_sizes")
            if (info.get("feature_report_length") == REPORT_LEN
                    and isinstance(sizes, dict)
                    and sizes.get(str(REPORT_ID)) == REPORT_LEN):
                proven.append(info)
        if len(proven) != 1 or not proven[0].get("path"):
            suffix = report_proof_summary(candidates[0], "feature", include_declared=True) if len(candidates) == 1 else ""
            self._diag.append("feature 0x0C/33B collection not proven: nothing sent" + suffix)
            return None
        return proven[0]

    def _query(self, dev, info):
        request = make_request()
        try:
            sent = dev.send_feature_report(request)
            if type(sent) is int and sent <= 0:
                self._diag.append("feature request refused")
                return None
        except OSError as error:
            self._diag.append(f"feature write failed: {error}")
            return None
        key = self._device_key(info)
        for _ in range(READ_ATTEMPTS):
            time.sleep(0.02)
            try:
                raw = dev.get_feature_report(REPORT_ID, REPORT_LEN)
            except OSError:
                continue
            parsed = parse_reply(raw)
            if parsed is not None:
                self._model_tags[key] = bytes(raw[8:12])
                return parsed
        self._model_tags.pop(key, None)
        self._diag.append("no XC TECH M-series battery reply (mouse asleep or different vendor on shared ID)")
        return None

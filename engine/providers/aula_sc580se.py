"""AULA SC580SE wireless/wired mouse battery reader (Grade C).

Protocol facts referenced cleanly from ferloom/Wireless-Device-Battery-Monitor
(GPL-3.0, src/drivers/aula_sc580se.rs; no upstream code copied) and user
diagnostics (#1789, #1922). Wireless refresh and link checks follow the
public X-Battery samples and ferloom #1124 (see upstream-protocols.md, #2152):
- Vendor collection FF00:0001 on 248D:5B5F (2.4G receiver) and 248D:5B5E (USB cable),
  exposing a descriptor-proven 33-byte Feature report 0x0C.
- Read-only Feature query (wireless rev 0212 increments byte 4 from 1..255):
  SET_FEATURE `[0x0C, 0x01, 0x20, 0x00, 0x01] + 0x00 * 28`,
  then GET_FEATURE `0x0C` (33 bytes).
- Reply check: `r[0] == 0x0C`, `r[2] == 0x20`, `r[3] == 0x00`, `r[6] != 0`,
  SC580SE model tag `r[8:12] == b"M057"` (prevents collisions on shared 248D:5B5F IDs),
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


def make_request(sequence=1) -> bytes:
    if type(sequence) is not int or not 1 <= sequence <= 255:
        raise ValueError("invalid battery sequence")
    return bytes((REPORT_ID, 0x01, 0x20, 0x00, sequence)) + bytes(REPORT_LEN - 5)


def parse_reply(raw: object, *, sequence=None) -> Optional[Tuple[Optional[int], bool, str]]:
    """Decode one 33-byte Feature 0x0C reply into (percent, charging, approx) or None."""
    # beta.1 accepted any reply of at least 22 bytes; only the 0212 sequenced path is exact.
    if sequence is not None and (type(sequence) is not int or not 1 <= sequence <= 255):
        return None
    if (not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 22
            or (sequence is not None and len(raw) != REPORT_LEN)):
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    buf = bytes(raw)
    if (buf[0] != REPORT_ID or buf[2] != 0x20 or buf[3] != 0x00
            or buf[6] == 0 or not _is_valid_model_tag(buf[8:12])
            or buf[18] > 100 or buf[19] > 2 or buf[21] == 0):
        return None
    if sequence is not None:
        # A waking receiver may still serve the previous poll or a cached
        # percentage with a fresh sequence but the link down (#2152).
        if (buf[:8] != bytes((REPORT_ID, 1, 0x20, 0, sequence, 1, 16, 0))
                or buf[21] != 1 or buf[8:12] not in MODEL_NAMES):
            return None
        if buf[8:12] == MODEL_TAG:
            if buf[19] == 1 and buf[18] == 100:
                return None, True, ""  # Observed placeholder while charging.
            if buf[19] == 2 and buf[18] != 100:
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
        self._sequence = 0

    @staticmethod
    def _device_key(info) -> str:
        if not isinstance(info, dict):
            return ""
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
            if isinstance(info, dict)
            and type(info.get("vendor_id")) is int and info["vendor_id"] == VID
            and type(info.get("product_id")) is int and info["product_id"] in PIDS
            and type(info.get("usage_page")) is int and type(info.get("usage")) is int
            and (info["usage_page"], info["usage"]) == COLLECTION
        ]
        proven = []
        for info in candidates:
            sizes = info.get("feature_report_sizes")
            if (type(info.get("feature_report_length")) is int and info["feature_report_length"] == REPORT_LEN
                    and isinstance(sizes, dict)
                    and type(sizes.get(str(REPORT_ID))) is int and sizes[str(REPORT_ID)] == REPORT_LEN):
                proven.append(info)
        path = proven[0].get("path") if len(proven) == 1 else None
        if (len(proven) != 1 or not isinstance(path, (bytes, str)) or not path
                or (b"\0" if isinstance(path, bytes) else "\0") in path):
            suffix = report_proof_summary(candidates[0], "feature", include_declared=True) if len(candidates) == 1 else ""
            self._diag.append("feature 0x0C/33B collection not proven: nothing sent" + suffix)
            return None
        return proven[0]

    def _query(self, dev, info):
        if not isinstance(info, dict):
            return None
        sequence = None
        if (type(info.get("product_id")) is int and info["product_id"] == 0x5B5F
                and type(info.get("release_number")) is int and info["release_number"] == 0x0212):
            self._sequence = self._sequence % 255 + 1
            sequence = self._sequence
        request = make_request(sequence or 1)
        try:
            sent = dev.send_feature_report(request)
            # Windows pads Feature writes and may report the padded length; accept >= len(request).
            if type(sent) is not int or sent <= 0 or sent < len(request):
                self._diag.append("SC580 short or failed battery query")
                return None
        except (OSError, ValueError):
            self._diag.append("SC580 short or failed battery query")
            return None
        key = self._device_key(info)
        for _ in range(READ_ATTEMPTS):
            time.sleep(0.02)
            try:
                raw = dev.get_feature_report(REPORT_ID, REPORT_LEN)
            except (OSError, ValueError):
                continue
            parsed = parse_reply(raw, sequence=sequence)
            if parsed is not None:
                self._model_tags[key] = bytes(raw[8:12])
                return parsed
        self._model_tags.pop(key, None)
        self._diag.append("SC580 no matching online battery reply")
        return None

"""AJAZZ AK980 PRO keyboard battery reader (wired 0C45:8039 / 2.4G 0C45:FEFE).

Grade-C read-only GET_DEVICE_INFO candidate ported from Issue #966 (@NJjojoj,
recovered from official web driver `https://ajazz.driveall.cn/custom-keys`,
`layout-classic-CMxiG14P.js`, and hardware-verified on both wired and 2.4G links):

* Wired ``0C45:8039``: requires exact ``product_string == "AK980 PRO"``,
  ``interface_number == 2`` (``MI_02``), resolved matching USB parent, unique
  ``FF68:0061`` collection, and runtime descriptor proof of single unnumbered
  65-byte input/output reports (`{"0": 65}`). ``MI_03 FF67:0061`` (4105B
  LED/firmware channel) is never opened.
* 2.4G ``0C45:FEFE``: shared VID:PID. Never opens unless every ``FF60:0061``
  collection on the receiver carries ``product_string == "AJAZZ AK980 PRO 2.4G"``.
  Narrows strictly to ``interface_number == 3`` (``MI_03``) before uniqueness
  proof so ``MI_04`` (65B junk frames) is excluded while duplicate ``MI_03``
  collections still fail closed, and accepts equal descriptor-proven unnumbered
  33-byte (real hardware firmware 0136) or 65-byte input/output reports.
* 65-byte links (wired ``0C45:8039`` and 65B 2.4G ``MI_03``) send one single
  GET_DEVICE_INFO query (``00 AA 10 30 00 00 00 01 ...`` padded to 65 bytes)
  with no retries, verify echoed ``0x0C45:0x8039`` hardware fingerprint in
  ``payload[4:8]`` (``raw[12:16]``), check ``workMode`` (0 wired, 2 wireless),
  and extract ``payload[17]`` (``raw[25]``, 1..100%).
* 33-byte 2.4G ``MI_03`` links (real hardware firmware 0136, user-verified 98%
  on 2026-11-30 matching the TFT screen full-battery icon) first send one
  documented Sonix 33-byte battery query (``00 20 01 00...00 21``, additive
  checksum at tail, matching BrimDeck ``SonixQuery.cs`` @ ``f1510d0`` and
  official Sonix driver ``0x435eb0``), validating ``20 01 00 <1..100> ... <sum>``
  and treating ``0`` as asleep/echo without retrying; only if no valid Sonix
  reply arrives (non-Sonix 33B Huafenda firmware) does it fall back once to
  the official 32-byte Huafenda packet 0 (``00 AA 10 18 00 00 00 00 ...`` from
  ``layout-classic-CMxiG14P.js`` ``NX``/``PX``). Charging semantics remain
  unconfirmed (``False``).
"""
from __future__ import annotations

import math
import re
import time

from battery_hid import BatteryHidProvider, report_proof_summary

VID = 0x0C45
WIRED_PID = 0x8039
DONGLE_PID = 0xFEFE
NAME = "AJAZZ AK980 PRO"
WIRED_PIDS = {WIRED_PID: NAME}
PIDS = {
    WIRED_PID: NAME,
    DONGLE_PID: NAME,
}

WIRED_PRODUCT = "AK980 PRO"
DONGLE_PRODUCT = "AJAZZ AK980 PRO 2.4G"
WIRED_COLLECTION = (0xFF68, 0x0061)
DONGLE_COLLECTION = (0xFF60, 0x0061)
WIRED_INTERFACE = 2
DONGLE_INTERFACE = 3

REPORT_BYTES = 65
PAYLOAD_BYTES = 64
SONIX_REPORT_BYTES = 33
SONIX_PAYLOAD_BYTES = 32
DONGLE_REPORT_BYTES = (SONIX_REPORT_BYTES, REPORT_BYTES)
REQUEST_PREFIX = bytes([0x00, 0xAA, 0x10, 0x30, 0x00, 0x00, 0x00, 0x01])
REQUEST = REQUEST_PREFIX + bytes(REPORT_BYTES - len(REQUEST_PREFIX))
HUAFENDA_33B_PREFIX = bytes([0x00, 0xAA, 0x10, 0x18, 0x00, 0x00, 0x00, 0x00])
HUAFENDA_33B_REQUEST = HUAFENDA_33B_PREFIX + bytes(SONIX_REPORT_BYTES - len(HUAFENDA_33B_PREFIX))
SONIX_33B_REQUEST = bytes([0x00, 0x20, 0x01] + [0] * 29 + [0x21])
ECHO_FINGERPRINT = bytes([0x45, 0x0C, 0x39, 0x80])

READ_TIMEOUT_MS = 600


def _valid_parent(physical, pid):
    if not isinstance(physical, str) or not physical or physical.startswith("collection:"):
        return False
    expected = f"{pid:04x}"
    return re.fullmatch(
        r"pnp:usb\\vid_0c45&pid_" + expected + r"(?:&rev_[0-9a-f]{4})?\\[^\\\s]+",
        physical,
        re.I,
    ) is not None


def _valid_path(path, pid, iface):
    if isinstance(path, bytes):
        try:
            text = path.decode("utf-8")
        except UnicodeDecodeError:
            return False
    elif isinstance(path, str):
        text = path
    else:
        return False
    parts = text.split("#")
    hw_re = re.compile(
        rf"vid_0c45&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?&mi_{iface:02x}(?:&col[0-9a-f]{{2}})?",
        re.I,
    )
    return (bool(text)
            and "\0" not in text
            and len(parts) in (3, 4)
            and parts[0].casefold() == "\\\\?\\hid"
            and hw_re.fullmatch(parts[1]) is not None
            and bool(parts[2])
            and (len(parts) == 3 or bool(parts[3])))


def _matches_wired(info):
    return (info.get("vendor_id") == VID
            and info.get("product_id") == WIRED_PID
            and info.get("product_string") == WIRED_PRODUCT
            and (info.get("usage_page"), info.get("usage")) == WIRED_COLLECTION
            and type(info.get("interface_number")) is int
            and info["interface_number"] == WIRED_INTERFACE)


def _matches_dongle(info):
    return (info.get("vendor_id") == VID
            and info.get("product_id") == DONGLE_PID
            and info.get("product_string") == DONGLE_PRODUCT
            and (info.get("usage_page"), info.get("usage")) == DONGLE_COLLECTION
            and type(info.get("interface_number")) is int
            and info["interface_number"] == DONGLE_INTERFACE)


def matches_collection(info):
    """Exact wired MI_02 or 2.4G MI_03 candidate gate."""
    return _matches_wired(info) or _matches_dongle(info)


def is_candidate_info(info):
    """Strict candidate check for server health counts (excludes other 0C45:FEFE devices)."""
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    if vid != VID:
        return False
    if pid == WIRED_PID:
        return info.get("product_string") == WIRED_PRODUCT
    if pid == DONGLE_PID:
        return info.get("product_string") == DONGLE_PRODUCT
    return False


def make_request(report_bytes=REPORT_BYTES):
    if report_bytes == REPORT_BYTES:
        return REQUEST
    if report_bytes == SONIX_REPORT_BYTES:
        return HUAFENDA_33B_REQUEST
    raise ValueError("unsupported AK980 PRO report length")


def make_sonix_request():
    return SONIX_33B_REQUEST


def _valid_sonix_frame(raw):
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != SONIX_PAYLOAD_BYTES:
        return False
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return False
    return (raw[0] == 0x20
            and raw[1] == 0x01
            and raw[2] == 0x00
            and 0 <= raw[3] <= 100
            and raw[31] == (sum(raw[:31]) & 0xFF))


def parse_sonix_reply(reply):
    """Parse 32-byte unnumbered Sonix 20 01 battery reply (0 = asleep/echo -> None).

    Sonix 20 01 carries only percentage; charging=False is a placeholder paired
    with provider charging_known=False (not "confirmed not charging").
    """
    if not _valid_sonix_frame(reply) or reply[3] == 0:
        return None
    return reply[3], False, ""


def _valid_header(raw, pid=None, payload_bytes=None):
    if payload_bytes is not None:
        expected_lengths = (payload_bytes,)
    elif pid == WIRED_PID:
        expected_lengths = (PAYLOAD_BYTES,)
    else:
        expected_lengths = (32, PAYLOAD_BYTES)
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) not in expected_lengths:
        return False
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return False
    if (raw[0] != 0x55 or raw[1] != 0x10 or raw[3] != 0x00 or raw[4] != 0x00
            or bytes(raw[12:16]) != ECHO_FINGERPRINT):
        return False
    expected_modes = (0,) if pid == WIRED_PID else (2,) if pid == DONGLE_PID else (0, 2)
    return raw[24] in expected_modes


def parse_reply(reply, pid=None, payload_bytes=None):
    """Parse 32-byte or 64-byte unnumbered AK980 PRO GET_DEVICE_INFO reply."""
    if not _valid_header(reply, pid, payload_bytes=payload_bytes):
        return None
    level = reply[25]
    if not 1 <= level <= 100:
        return None
    return level, False, ""


class AjazzAk980Provider(BatteryHidProvider):
    name = "ajazz_ak980"
    vid = VID
    pids = PIDS
    kind = "keyboard"
    input_id = 0
    output_id = 0
    input_bounds = (33, REPORT_BYTES)
    output_bytes = REPORT_BYTES
    charging_known = False
    verification_level = "C"
    read_timeout_ms = READ_TIMEOUT_MS
    make_request = staticmethod(make_request)

    def _pick(self, infos):
        physical_set = {i.get("physical_id") for i in infos}
        if len(physical_set) != 1:
            return None
        physical = next(iter(physical_set))

        wired_rows = [
            i for i in infos
            if i.get("vendor_id") == VID and i.get("product_id") == WIRED_PID
            and (i.get("usage_page"), i.get("usage")) == WIRED_COLLECTION
        ]
        dongle_rows = [
            i for i in infos
            if i.get("vendor_id") == VID and i.get("product_id") == DONGLE_PID
            and (i.get("usage_page"), i.get("usage")) == DONGLE_COLLECTION
        ]
        if wired_rows and dongle_rows:
            return None

        if wired_rows:
            if not any(i.get("product_string") == WIRED_PRODUCT for i in wired_rows):
                return None
            if len(wired_rows) != 1 or not _matches_wired(wired_rows[0]):
                self._diag.append("missing or ambiguous eligible collection: nothing sent")
                return None
            info = wired_rows[0]
            expected_iface = WIRED_INTERFACE
            allowed_sizes = (REPORT_BYTES,)
        elif dongle_rows:
            if any(i.get("product_string") != DONGLE_PRODUCT for i in dongle_rows):
                return None
            # Narrow strictly to MI_03 before uniqueness check so MI_04 (65B junk)
            # is excluded while duplicate MI_03 collections still fail closed.
            mi03 = [i for i in dongle_rows if type(i.get("interface_number")) is int and i["interface_number"] == DONGLE_INTERFACE]
            if len(mi03) != 1 or not _matches_dongle(mi03[0]):
                self._diag.append("missing or ambiguous eligible collection: nothing sent")
                return None
            info = mi03[0]
            expected_iface = DONGLE_INTERFACE
            allowed_sizes = DONGLE_REPORT_BYTES
        else:
            return None

        pid = info["product_id"]
        if not info.get("path") or not _valid_parent(physical, pid) or not _valid_path(info.get("path"), pid, expected_iface):
            self._diag.append("AK980 PRO USB parent or path unproven: nothing sent")
            return None
        in_len = info.get("input_report_length")
        out_len = info.get("output_report_length")
        if (type(in_len) is not int or type(out_len) is not int
                or in_len != out_len or in_len not in allowed_sizes):
            self._diag.append("report IDs/lengths unknown or incompatible: nothing sent"
                              + report_proof_summary(info, "input", include_declared=True))
            return None
        for direction in ("input", "output"):
            sizes = info.get(direction + "_report_sizes")
            if not isinstance(sizes, dict) or sizes != {"0": in_len}:
                self._diag.append("report IDs/lengths unknown or incompatible: nothing sent"
                                  + report_proof_summary(info, direction, include_declared=True))
                return None
        return info

    def _query_huafenda(self, dev, pid, report_bytes):
        payload_bytes = report_bytes - 1
        request = make_request(report_bytes)
        written = dev.write(request)
        if type(written) is not int or written <= 0 or written < len(request):
            self._diag.append("short/failed battery query write; no retry")
            return None
        deadline = time.monotonic() + self.read_timeout_ms / 1000
        for _ in range(16):
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                break
            raw = dev.read(payload_bytes, max(1, min(self.read_timeout_ms, math.ceil(remaining * 1000))))
            if not raw:
                break
            if len(raw) != payload_bytes:
                self._diag.append("rejected input report length")
                continue
            if _valid_header(raw, pid, payload_bytes=payload_bytes):
                if raw[25] == 0:
                    self._diag.append("device asleep/offline; no new reading; connection unknown")
                    return None
                parsed = parse_reply(raw, pid, payload_bytes=payload_bytes)
                if parsed is not None:
                    return parsed
            self._diag.append("rejected battery reply")
        self._diag.append("no valid reply within deadline/read limit; connection unknown")
        return None

    def _query_sonix_33b(self, dev):
        """Query 33-byte Sonix 20 01 battery channel.

        Returns ("ok", reading), ("asleep", None), ("write_error", None), or ("miss", None).
        """
        request = make_sonix_request()
        written = dev.write(request)
        if type(written) is not int or written <= 0 or written < len(request):
            self._diag.append("short/failed battery query write; no retry")
            return "write_error", None
        deadline = time.monotonic() + self.read_timeout_ms / 1000
        for _ in range(16):
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                break
            raw = dev.read(SONIX_PAYLOAD_BYTES, max(1, min(self.read_timeout_ms, math.ceil(remaining * 1000))))
            if not raw:
                break
            if len(raw) != SONIX_PAYLOAD_BYTES:
                self._diag.append("rejected input report length")
                continue
            if _valid_sonix_frame(raw):
                if raw[3] == 0:
                    self._diag.append("device asleep/offline; no new reading; connection unknown")
                    return "asleep", None
                parsed = parse_sonix_reply(raw)
                if parsed is not None:
                    return "ok", parsed
            self._diag.append("rejected battery reply")
        return "miss", None

    def _query(self, dev, info):
        report_bytes = info["output_report_length"]
        pid = info["product_id"]
        if pid == DONGLE_PID and report_bytes == SONIX_REPORT_BYTES:
            outcome, reading = self._query_sonix_33b(dev)
            if outcome == "ok":
                return reading
            if outcome in ("asleep", "write_error"):
                return None
            return self._query_huafenda(dev, pid, report_bytes)
        return self._query_huafenda(dev, pid, report_bytes)

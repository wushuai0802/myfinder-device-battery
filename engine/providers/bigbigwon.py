"""BIGBIG WON gamepad battery reader (413D:2104, Grade C).

Protocol facts referenced cleanly from padtune (docs/PROTOCOL.md) and
ferloom/Wireless-Device-Battery-Monitor (GPL-3.0, src/drivers/bigbigwon.rs;
no upstream code copied), corroborated by user diagnostics (#1930):
- Target: 413D:2104 (connected over 2.4G dongle or USB cable), vendor collection
  FF7A:0001 with unnumbered 64-byte payload (Windows HidP length 65B including
  Report ID 0x00). Idle unpaired dongles (413D:2106) are strictly excluded.
- Frame format: `A5 <len> <cmd> <payload...> <sum>` where `<sum>` is the low 8
  bits of the sum of all preceding bytes in the frame.
- Read-only queries:
  * `04 GetDevicePowerInfo`: `A5 04 04 AD` -> `A5 06 04 <level 0..100> <state> <sum>`
    (`state == 1` while charging).
  * `E2 GetMode` (optional display name): `A5 04 E2 8B` -> ASCII model name.
No config, mapping, vibration, reset or firmware commands exist in this module.
"""
from __future__ import annotations

import math
import time
from typing import Optional, Tuple

from battery_hid import BatteryHidProvider, MAX_READS, report_proof_summary

VID = 0x413D
PIDS = {
    0x2104: "BIGBIG WON Controller",
}
COLLECTION = (0xFF7A, 0x0001)
CMD_POWER = 0x04
CMD_MODEL = 0xE2
FRAME_HEADER = 0xA5
MIN_REPORT_LEN = 64
MAX_REPORT_LEN = 65


def _checksum(data: bytes) -> int:
    return sum(data) & 0xFF


def make_frame(cmd: int, out_length: int) -> bytes:
    if cmd not in (CMD_POWER, CMD_MODEL):
        raise ValueError("unexpected BIGBIG WON command")
    if type(out_length) is not int or out_length not in (MIN_REPORT_LEN, MAX_REPORT_LEN):
        raise ValueError("unproven BIGBIG WON output report length")
    header = bytes((FRAME_HEADER, 0x04, cmd))
    frame = header + bytes((_checksum(header),))
    if out_length == MAX_REPORT_LEN:
        return bytes((0x00,)) + frame + bytes(out_length - 1 - len(frame))
    return frame + bytes(out_length - len(frame))


def _strip_report_zero(raw: object) -> Optional[bytes]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 6:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    buf = bytes(raw)
    if buf[0] == 0x00 and len(buf) >= 7 and buf[1] == FRAME_HEADER:
        return buf[1:]
    return buf


def parse_power_reply(raw: object) -> Optional[Tuple[int, bool, str]]:
    """Decode `A5 06 04 <level> <state> <sum>` into (percent, charging, approx) or None."""
    buf = _strip_report_zero(raw)
    if buf is None or len(buf) < 6:
        return None
    if buf[0] != FRAME_HEADER or buf[1] != 0x06 or buf[2] != CMD_POWER:
        return None
    if _checksum(buf[:5]) != buf[5]:
        return None
    level, state = buf[3], buf[4]
    if level > 100 or state > 2:
        return None
    return level, (state == 1), ""


def parse_model_reply(raw: object) -> Optional[str]:
    """Decode `A5 <len> E2 <ascii...> <sum>` model name if valid."""
    buf = _strip_report_zero(raw)
    if buf is None or len(buf) < 6:
        return None
    length = buf[1]
    if buf[0] != FRAME_HEADER or buf[2] != CMD_MODEL or not 5 <= length <= len(buf):
        return None
    if _checksum(buf[:length - 1]) != buf[length - 1]:
        return None
    text = buf[3:length - 1].split(b"\x00", 1)[0].decode("ascii", errors="ignore").strip()
    if not text or not text.isprintable() or len(text) > 48:
        return None
    return text


class BigBigWonProvider(BatteryHidProvider):
    name = "bigbigwon"
    vid, pids = VID, PIDS
    collection = COLLECTION
    kind = "gamepad"
    charging_known = True
    verification_level = "C"
    read_timeout_ms = 600

    def __init__(self):
        super().__init__()
        self._model_names: dict = {}

    def device_name(self, info):
        key = info.get("physical_id") or info.get("path")
        if key in self._model_names:
            return self._model_names[key]
        return PIDS.get(info.get("product_id"), "BIGBIG WON Controller")

    def _pick(self, infos):
        candidates = [
            info for info in infos
            if info.get("vendor_id") == VID
            and info.get("product_id") in PIDS
            and (info.get("usage_page"), info.get("usage")) == COLLECTION
        ]
        proven = []
        for info in candidates:
            in_len = info.get("input_report_length")
            out_len = info.get("output_report_length")
            in_sizes = info.get("input_report_sizes")
            out_sizes = info.get("output_report_sizes")
            if (in_len in (MIN_REPORT_LEN, MAX_REPORT_LEN)
                    and out_len in (MIN_REPORT_LEN, MAX_REPORT_LEN)
                    and isinstance(in_sizes, dict) and in_sizes.get("0") == in_len
                    and isinstance(out_sizes, dict) and out_sizes.get("0") == out_len):
                proven.append(info)
        if len(proven) != 1 or not proven[0].get("path"):
            suffix = report_proof_summary(candidates[0], "output", include_declared=True) if len(candidates) == 1 else ""
            self._diag.append("FF7A:0001 unnumbered 64/65B collection not proven: nothing sent" + suffix)
            return None
        return proven[0]

    def _query(self, dev, info):
        in_len = info["input_report_length"]
        out_len = info["output_report_length"]
        # Drain stale buffered frames
        for _ in range(4):
            if not dev.read(in_len, 1):
                break
        key = info.get("physical_id") or info.get("path")
        if key not in self._model_names:
            try:
                dev.write(make_frame(CMD_MODEL, out_len))
                deadline = time.monotonic() + 0.25
                for _ in range(4):
                    rem = deadline - time.monotonic()
                    if rem <= 0:
                        break
                    raw = dev.read(in_len, max(1, min(250, math.ceil(rem * 1000))))
                    if not raw:
                        break
                    name = parse_model_reply(raw)
                    if name:
                        self._model_names[key] = f"BIGBIG WON {name}"
                        break
            except OSError:
                pass
        req = make_frame(CMD_POWER, out_len)
        written = dev.write(req)
        if type(written) is int and written != len(req):
            self._diag.append(f"short write ({written}/{len(req)})")
            return None
        deadline = time.monotonic() + self.read_timeout_ms / 1000
        for _ in range(MAX_READS):
            rem = deadline - time.monotonic()
            if rem <= 0:
                break
            raw = dev.read(in_len, max(1, min(self.read_timeout_ms, math.ceil(rem * 1000))))
            if not raw:
                break
            parsed = parse_power_reply(raw)
            if parsed is not None:
                return parsed
        self._diag.append("no valid BIGBIG WON power reply")
        return None

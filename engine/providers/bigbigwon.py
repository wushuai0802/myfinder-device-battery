"""BIGBIG WON / MOJHON gamepad battery reader (413D:2104 & E2B7:122C, Grade C).

Protocol facts referenced cleanly from:
- deddroid/padtune (`docs/PROTOCOL.md`) & ferloom/Wireless-Device-Battery-Monitor
  (GPL-3.0, commit 63125a93b0ac75d86aec8aa9a1a9c984d0817744, `src/drivers/bigbigwon.rs`
  & `src/drivers/mojhon.rs`; clean-room facts only, no upstream code copied)
- evren-oct/vigil-watt (MIT, commit c97adc389b60b0e945a62cddacbaaace39887723,
  `docs/hardware/brands/mojhon.md` & `captures/mojhon-vendor-frames.jsonl`)
- Corroborated by user diagnostics (#1930 for 413D:2104, #2461 for E2B7:122C):
  * 413D:2104 (BIGBIG WON Controller, 2.4G dongle or wired): vendor collection
    FF7A:0001 with unnumbered 64-byte payload (Windows HidP length 65B including
    leading 0x00). Idle unpaired dongles (413D:2106) are strictly excluded.
  * E2B7:122C (MOJHON Storm 2 / GALE2, 2.4G dongle or wired): MI_02 vendor
    collection FFAB:0001 with unnumbered 64-byte payload (Windows HidP length 65B
    including leading 0x00). Write-only FFB1:0001 (o:08=13B) and XInput
    0001:0005 are strictly skipped; unverified 122D is excluded.
- Frame format: `A5 <len> <cmd> <payload...> <sum>` where `<sum>` is the low 8
  bits of the sum of all preceding bytes in the frame.
- Read-only queries (device emits zero unsolicited frames):
  * `04 GetDevicePowerInfo`: `A5 04 04 AD` -> `A5 <len>=5|6 04 <level 0..100> [<state>] <sum>`
    (`state == 1` while charging when `len >= 6`).
  * `E2 GetMode` (optional display name): `A5 04 E2 8B` -> ASCII model name or
    `58 52 00 <mark>` (`C4_SERVER` / `C4_DONGLE` -> `MOJHON GALE2`).
No config, mapping, vibration, reset or firmware commands exist in this module.
"""
from __future__ import annotations

import math
import time
from typing import Dict, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import BatteryHidProvider, MAX_READS, clamp_timeout_ms, report_proof_summary
from hid_guard import HidWriteBlockedError, open_device as open_hid_device
from . import hidlist
from .base import DeviceStatus

VID = 0x413D
MOJHON_VENDOR_ID = 0xE2B7
VIDS: Tuple[int, ...] = (VID, MOJHON_VENDOR_ID)

PIDS: Dict[int, str] = {
    0x2104: "BIGBIG WON Controller",
}
COLLECTION = (0xFF7A, 0x0001)
MOJHON_COLLECTION = (0xFFAB, 0x0001)

IDENTITIES: Dict[Tuple[int, int], str] = {
    (0x413D, 0x2104): "BIGBIG WON Controller",
    (0xE2B7, 0x122C): "MOJHON GALE2",
}
COLLECTIONS: Dict[Tuple[int, int], Tuple[int, int]] = {
    (0x413D, 0x2104): COLLECTION,
    (0xE2B7, 0x122C): MOJHON_COLLECTION,
}
BRANDS: Dict[int, str] = {
    0x413D: "BIGBIG WON",
    0xE2B7: "MOJHON",
}
MODEL_MARKS: Dict[str, str] = {
    "C4_SERVER": "GALE2",
    "C4_DONGLE": "GALE2",
}

CMD_POWER = 0x04
CMD_MODEL = 0xE2
FRAME_HEADER = 0xA5
MIN_REPORT_LEN = 64
MAX_REPORT_LEN = 65
MODEL_TIMEOUT_MS = 250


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
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 5:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    buf = bytes(raw)
    if buf[0] == 0x00 and len(buf) >= 6 and buf[1] == FRAME_HEADER:
        return buf[1:]
    return buf


def parse_power_reply_detail(raw: object) -> Optional[Tuple[int, bool, str, bool]]:
    """Decode `A5 <len>=5|6 04 <level> [<state>] <sum>` into (percent, charging, approx, charging_known)."""
    buf = _strip_report_zero(raw)
    if buf is None or len(buf) < 5:
        return None
    length = buf[1]
    if buf[0] != FRAME_HEADER or not 5 <= length <= len(buf) or buf[2] != CMD_POWER:
        return None
    if _checksum(buf[:length - 1]) != buf[length - 1]:
        return None
    level = buf[3]
    if level > 100:
        return None
    if length > 5:
        state = buf[4]
        if state > 2:
            return None
        return level, (state == 1), "", True
    return level, False, "", False


def parse_power_reply(raw: object) -> Optional[Tuple[int, bool, str]]:
    """Decode `A5 06 04 <level> <state> <sum>` into (percent, charging, approx) or None."""
    detail = parse_power_reply_detail(raw)
    return detail[:3] if detail is not None else None


def parse_model_reply(raw: object) -> Optional[str]:
    """Decode `A5 <len> E2 <ascii...> <sum>` or `A5 <len> E2 <2-3B prefix> 00 <mark> <sum>`."""
    buf = _strip_report_zero(raw)
    if buf is None or len(buf) < 5:
        return None
    length = buf[1]
    if buf[0] != FRAME_HEADER or buf[2] != CMD_MODEL or not 5 <= length <= len(buf):
        return None
    if _checksum(buf[:length - 1]) != buf[length - 1]:
        return None
    payload = buf[3:length - 1]
    if b"\x00" in payload:
        head, tail = payload.split(b"\x00", 1)
        tail_seg = tail.split(b"\x00", 1)[0]
        raw_text = tail_seg if len(head) in (2, 3) and tail_seg else head
    else:
        raw_text = payload
    if not raw_text or any(not 0x20 <= b <= 0x7E for b in raw_text):
        return None
    text = raw_text.decode("ascii").strip()
    if not text or len(text) > 48:
        return None
    return text


def _valid_path(path: object):
    if isinstance(path, (bytes, bytearray)):
        raw = bytes(path)
        return raw if raw and b"\x00" not in raw else None
    if isinstance(path, str):
        return path if path and "\x00" not in path else None
    return None


def _identity_pair(info: object) -> Optional[Tuple[int, int]]:
    if not isinstance(info, dict):
        return None
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    if type(vid) is int and type(pid) is int:
        return (vid, pid)
    return None


def matches_collection(info: object) -> bool:
    identity = _identity_pair(info)
    if identity is None:
        return False
    expected = COLLECTIONS.get(identity)
    if expected is None:
        return False
    upage = info.get("usage_page")
    usage = info.get("usage")
    return type(upage) is int and type(usage) is int and (upage, usage) == expected


def _reports_proven(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    in_len = info.get("input_report_length")
    out_len = info.get("output_report_length")
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    in_zero = in_sizes.get("0") if isinstance(in_sizes, dict) else None
    out_zero = out_sizes.get("0") if isinstance(out_sizes, dict) else None
    return bool(
        type(in_len) is int and in_len in (MIN_REPORT_LEN, MAX_REPORT_LEN)
        and type(out_len) is int and out_len in (MIN_REPORT_LEN, MAX_REPORT_LEN)
        and isinstance(in_sizes, dict) and set(in_sizes) == {"0"} and type(in_zero) is int and in_zero == in_len
        and isinstance(out_sizes, dict) and set(out_sizes) == {"0"} and type(out_zero) is int and out_zero == out_len
        and _valid_path(info.get("path")) is not None
    )


def _model_cache_key(info: dict):
    physical = info.get("physical_id")
    if isinstance(physical, str) and physical:
        return physical.casefold()
    return _valid_path(info.get("path"))


class BigBigWonProvider(BatteryHidProvider):
    name = "bigbigwon"
    vid, pids = VID, PIDS
    collection = COLLECTION
    vids = VIDS
    identities = IDENTITIES
    collections = COLLECTIONS
    kind = "gamepad"
    charging_known = True
    verification_level = "C"
    read_timeout_ms = 600

    def __init__(self):
        super().__init__()
        self._model_names: Dict[object, str] = {}

    def device_name(self, info):
        key = _model_cache_key(info)
        if key in self._model_names:
            return self._model_names[key]
        identity = _identity_pair(info)
        return IDENTITIES.get(identity, "BIGBIG WON Controller")

    def _pick(self, infos):
        candidates = [info for info in infos if matches_collection(info)]
        if not candidates:
            target = next(
                (
                    COLLECTIONS[pair]
                    for info in infos
                    for pair in (_identity_pair(info),)
                    if pair is not None and pair in IDENTITIES
                ),
                None,
            )
            if target is not None:
                self._diag.append(
                    f"{target[0]:04X}:{target[1]:04X} unnumbered 64/65B collection missing: nothing sent"
                )
            return None
        if len(candidates) != 1:
            self._diag.append("ambiguous target collection: nothing sent")
            return None
        info = candidates[0]
        if not _reports_proven(info):
            col = COLLECTIONS[(info["vendor_id"], info["product_id"])]
            suffix = report_proof_summary(info, "output", include_declared=True)
            self._diag.append(
                f"{col[0]:04X}:{col[1]:04X} unnumbered 64/65B collection not proven: nothing sent"
                + suffix
            )
            return None
        return info

    def _query_detail(self, dev, info) -> Optional[Tuple[int, bool, str, bool]]:
        in_len = info["input_report_length"]
        out_len = info["output_report_length"]
        # Drain stale buffered frames
        for _ in range(4):
            if not dev.read(in_len, 1):
                break
        key = _model_cache_key(info)
        if key not in self._model_names:
            model_req = make_frame(CMD_MODEL, out_len)
            written_model = dev.write(model_req)
            model_start = time.monotonic()
            model_ok = type(written_model) is int and written_model > 0 and written_model >= len(model_req)
            if not model_ok:
                self._diag.append(f"short model write ({written_model!r}/{len(model_req)}); name skipped")
            deadline = model_start + MODEL_TIMEOUT_MS / 1000.0
            for _ in range(4 if model_ok and math.isfinite(model_start) else 0):
                now = time.monotonic()
                if not math.isfinite(now):
                    break
                rem = deadline - now
                if rem <= 0:
                    break
                raw = dev.read(in_len, clamp_timeout_ms(rem, MODEL_TIMEOUT_MS))
                if not raw:
                    break
                name = parse_model_reply(raw)
                if name:
                    vid = info.get("vendor_id")
                    brand = BRANDS.get(vid, "BIGBIG WON")
                    mapped = MODEL_MARKS.get(name, name) if vid == MOJHON_VENDOR_ID else name
                    if len(self._model_names) >= 64:
                        self._model_names.clear()
                    self._model_names[key] = f"{brand} {mapped}"
                    break
        req = make_frame(CMD_POWER, out_len)
        written = dev.write(req)
        if type(written) is not int or written <= 0 or written < len(req):
            self._diag.append(f"short write ({written!r}/{len(req)})")
            return None
        start = time.monotonic()
        if not math.isfinite(start):
            return None
        deadline = start + self.read_timeout_ms / 1000.0
        for _ in range(MAX_READS):
            now = time.monotonic()
            if not math.isfinite(now):
                break
            rem = deadline - now
            if rem <= 0:
                break
            raw = dev.read(in_len, clamp_timeout_ms(rem, self.read_timeout_ms))
            if not raw:
                break
            parsed = parse_power_reply_detail(raw)
            if parsed is not None:
                return parsed
        self._diag.append("no valid BIGBIG WON power reply")
        return None

    def _query(self, dev, info):
        detail = self._query_detail(dev, info)
        return detail[:3] if detail is not None else None

    def poll(self):
        self._diag = []
        if hid is None:
            return []
        inventory = []
        for vid in self.vids:
            try:
                inventory.extend(hidlist.enumerate(vid) or ())
            except OSError:
                self._diag.append(f"enumeration {vid:04x} failed: nothing sent")
        groups = {}
        for info in inventory:
            if not isinstance(info, dict):
                continue
            physical = info.get("physical_id", "")
            if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
                pair = _identity_pair(info)
                if pair is not None and pair in IDENTITIES:
                    self._diag.append("physical parent unresolved; uniqueness unknown: nothing sent")
                continue
            groups.setdefault(physical.casefold(), []).append(info)
        result = []
        for _phys_key, infos in sorted(groups.items()):
            info = self._pick(infos)
            if info is None:
                continue
            physical = info["physical_id"]
            path = _valid_path(info.get("path"))
            if path is None:
                continue
            dev = None
            try:
                dev = open_hid_device(self.name, allowed_paths=(path,))
                dev.open_path(path)
                reading = self._query_detail(dev, info)
                if reading is not None:
                    level, charging, approx, charging_known = reading
                    result.append(DeviceStatus(
                        f"{self.name}:{physical}",
                        self.device_name(info),
                        level,
                        charging,
                        True,
                        self.name,
                        approx=approx,
                        kind=self.kind,
                        physical_id=physical,
                        connection_known=True,
                        charging_known=charging_known,
                        verification_level=self.verification_level,
                        level_unavailable=level is None,
                        unconfirmed=self.unconfirmed,
                    ))
            except (OSError, ValueError, HidWriteBlockedError):
                self._diag.append("battery I/O failed; connection unknown")
            finally:
                if dev is not None:
                    try:
                        dev.close()
                    except (OSError, ValueError):
                        self._diag.append("HID handle close failed")
        return result

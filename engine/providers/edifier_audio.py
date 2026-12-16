"""Edifier Halo Space (2D99:E048/E049) & HECATE GX03 Ultra TWS (35BB:A217) reader (Grade C).

Protocol facts referenced cleanly from s0ng1v/Octans (GPL-3.0, engine/family_request.c:
VAR_INDEP_EDIFIER_EC and VAR_INDEP_HECATE_TWS; no upstream code copied), corroborated
by user diagnostics (#131, #1004, #1515, #1748, #1894, #1895, #1921, #2565):
1. Edifier Halo Space (2D99:E048) & Halo Space D1 (2D99:E049):
   - Collection FF14:0001, Output report 0x2E (64B) / Input report 0x2F (64B).
   - Request: `[0x2E, 0xAA, 0xEC, cmd, 0x00, 0x00, sum(bytes[1:6]) & 0xFF, 0x00...]`.
   - `cmd = 0x65` (unencrypted) queries payload XOR mode (default `0x10` -> `^ 0xA5`).
   - `cmd = 0xD0` / `0xF2` reads battery percentage & charging status with checksum
     validation (`sum(reply[1 : 6+plen]) & 0xFF == reply[6+plen]`).
2. HECATE GX03 Ultra TWS (35BB:A217):
   - Collection FF02:0002 proving Report ID 0xD0 on both Input and Output (>= 8B/5B).
   - Request: `[0xD0, 0x35, 0xBB, 0x01, 0x00, ...]`.
   - Reply: `[0xD0, 0x35, 0xBB, plen>=3, 0x00|0x01, mask, bud_a, bud_b, ...]`, where
     `mask & 1` / `mask & 2` mark connected left/right buds and each byte encodes
     `percent = b & 0x7F` (0..100) and `charging = bool(b & 0x80)`. Emits
     `kind="earbuds"` and `buds` Contract B.
Strictly read-only battery queries; no EQ, RGB, pairing or firmware writes.
"""
from __future__ import annotations

import math
import time
from typing import Dict, List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import clamp_timeout_ms
from hid_guard import HidWriteBlockedError, open_device as open_hid_device
from topology import physical_groups
from . import hidlist
from .base import DeviceStatus, Provider

EDIFIER_EC_VID = 0x2D99
EDIFIER_EC_PIDS = frozenset((0xE048, 0xE049))
HECATE_VID = 0x35BB
PIDS: Dict[Tuple[int, int], str] = {
    (0x2D99, 0xE048): "花再 Halo Space",
    (0x2D99, 0xE049): "花再 Halo Space D1",
    (0x35BB, 0xA217): "HECATE GX03 Ultra",
}

EC_COLLECTION = (0xFF14, 0x0001)
EC_REPORT_OUT = 0x2E
EC_REPORT_IN = 0x2F
EC_REPORT_LEN = 64

TWS_COLLECTION = (0xFF02, 0x0002)
TWS_REPORT_ID = 0xD0
READ_TIMEOUT_MS = 450
MAX_READS = 8


def _ec_sum(buf: bytes, start: int, end_excl: int) -> int:
    return sum(buf[start:end_excl]) & 0xFF


def make_ec_request(cmd: int, out_len: int = EC_REPORT_LEN) -> bytes:
    if cmd not in (0x65, 0xD0, 0xF2):
        raise ValueError("unexpected Edifier EC command")
    if type(out_len) is not int or not 7 <= out_len <= 512:
        raise ValueError("unproven Edifier EC output length")
    head = bytes((EC_REPORT_OUT, 0xAA, 0xEC, cmd, 0x00, 0x00))
    return head + bytes((_ec_sum(head, 1, 6),)) + bytes(out_len - 7)


def _valid_path(path: object):
    if isinstance(path, (bytes, bytearray)):
        raw = bytes(path)
        return raw if raw and b"\x00" not in raw else None
    if isinstance(path, str):
        return path if path and "\x00" not in path else None
    return None


def parse_ec_enc_mode(raw: object) -> Optional[int]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 9:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    buf = bytes(raw)
    if buf[0] != EC_REPORT_IN or buf[1] != 0xBB or buf[2] != 0xEC or buf[3] != 0x65:
        return None
    plen = (buf[4] << 8) | buf[5]
    if not 2 <= plen <= 57 or 6 + plen >= len(buf):
        return None
    if _ec_sum(buf, 1, 6 + plen) != buf[6 + plen]:
        return None
    return buf[7]


def parse_ec_battery(raw: object, enc_mode: int = 0x10) -> Optional[Tuple[int, bool, bool]]:
    """Decode Edifier EC 0xD0/0xF2 reply into (percent, charging, charging_known)."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 8:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    buf = bytes(raw)
    if buf[0] != EC_REPORT_IN or buf[1] != 0xBB or buf[2] != 0xEC:
        return None
    cmd = buf[3]
    if cmd not in (0xD0, 0xF2):
        return None
    plen = (buf[4] << 8) | buf[5]
    if not 1 <= plen <= 57 or 6 + plen >= len(buf):
        return None
    if _ec_sum(buf, 1, 6 + plen) != buf[6 + plen]:
        return None
    payload = buf[6:6 + plen]
    if enc_mode == 0x10:
        dec = bytes(b ^ 0xA5 for b in payload)
    elif enc_mode == 0x30:
        dec = bytes((~b) & 0xFF for b in payload)
    elif enc_mode == 0x00:
        dec = payload
    else:
        return None
    if cmd == 0xD0:
        if dec[0] > 100:
            return None
        return dec[0], False, False
    if plen >= 5 and dec[3] <= 100:
        return dec[3], (dec[4] == 1), (dec[4] in (0, 1, 2))
    return None


def make_tws_request(out_len: int) -> bytes:
    if type(out_len) is not int or not 5 <= out_len <= 512:
        raise ValueError("unproven HECATE TWS output length")
    return bytes((TWS_REPORT_ID, 0x35, 0xBB, 0x01, 0x00)) + bytes(out_len - 5)


def parse_tws_reply(raw: object) -> Optional[Tuple[Optional[int], bool, Optional[dict]]]:
    """Decode HECATE GX03 Ultra TWS 0xD0 reply.

    Returns:
      - (min_pct, any_charging, buds_dict) when at least one bud is connected
      - (None, False, None) when receiver reports both buds offline (mask & 0x03 == 0)
      - None for malformed/unrelated frames
    """
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 8:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    buf = bytes(raw)
    if buf[0] != TWS_REPORT_ID or buf[1] != 0x35 or buf[2] != 0xBB:
        return None
    if buf[3] < 3 or buf[4] not in (0x00, 0x01):
        return None
    mask = buf[5]
    bud_a_on = bool(mask & 0x01)
    bud_b_on = bool(mask & 0x02)
    if not bud_a_on and not bud_b_on:
        return None, False, None
    buds: dict = {}
    pcts: List[int] = []
    chgs: List[bool] = []
    if bud_a_on:
        p = buf[6] & 0x7F
        if p <= 100:
            c = bool(buf[6] & 0x80)
            buds["left"] = p
            buds["leftCharging"] = c
            pcts.append(p)
            chgs.append(c)
    if bud_b_on:
        p = buf[7] & 0x7F
        if p <= 100:
            c = bool(buf[7] & 0x80)
            buds["right"] = p
            buds["rightCharging"] = c
            pcts.append(p)
            chgs.append(c)
    if not pcts:
        return None
    return min(pcts), any(chgs), buds


def _proven_ec(info: object) -> Optional[Tuple[int, int]]:
    if not isinstance(info, dict):
        return None
    upage = info.get("usage_page")
    usage = info.get("usage")
    if type(upage) is not int or type(usage) is not int or (upage, usage) != EC_COLLECTION:
        return None
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    if not isinstance(in_sizes, dict) or not isinstance(out_sizes, dict):
        return None
    in_len = in_sizes.get(str(EC_REPORT_IN))
    out_len = out_sizes.get(str(EC_REPORT_OUT))
    if type(in_len) is int and type(out_len) is int and 64 <= in_len <= 512 and 64 <= out_len <= 512:
        return in_len, out_len
    return None


def _proven_tws(info: object) -> Optional[Tuple[int, int]]:
    if not isinstance(info, dict):
        return None
    upage = info.get("usage_page")
    usage = info.get("usage")
    if type(upage) is not int or type(usage) is not int or (upage, usage) != TWS_COLLECTION:
        return None
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    if not isinstance(in_sizes, dict) or not isinstance(out_sizes, dict):
        return None
    in_len = in_sizes.get(str(TWS_REPORT_ID))
    out_len = out_sizes.get(str(TWS_REPORT_ID))
    if type(in_len) is int and type(out_len) is int and 8 <= in_len <= 512 and 5 <= out_len <= 512:
        return in_len, out_len
    return None


class EdifierAudioProvider(Provider):
    name = "edifier_audio"

    def __init__(self):
        self._diag: List[str] = []

    def _poll_ec(self, physical: str, pid: int, info: dict, in_len: int, out_len: int) -> Optional[DeviceStatus]:
        path = _valid_path(info.get("path"))
        if path is None:
            return None
        dev = None
        try:
            dev = open_hid_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            for _ in range(4):
                if not dev.read(in_len, 1):
                    break
            enc_mode = 0x10
            # Optional enc-mode probe (0x65)
            enc_req = make_ec_request(0x65, out_len)
            written_enc = dev.write(enc_req)
            if type(written_enc) is not int or written_enc <= 0 or written_enc < len(enc_req):
                self._diag.append("edifier ec short/failed 0x65 write; reading with default enc mode")
            raw = dev.read(in_len, 150)
            if raw:
                detected = parse_ec_enc_mode(raw)
                if detected in (0x00, 0x10, 0x30):
                    enc_mode = detected
            for cmd in (0xF2, 0xD0):
                req = make_ec_request(cmd, out_len)
                written = dev.write(req)
                if type(written) is not int or written <= 0 or written < len(req):
                    if type(written) is int:
                        self._diag.append(f"edifier ec short/failed 0x{cmd:02X} write; trying next")
                        continue
                    self._diag.append(f"edifier ec unknown 0x{cmd:02X} write result; reading anyway")
                start = time.monotonic()
                if not math.isfinite(start):
                    return None
                deadline = start + READ_TIMEOUT_MS / 1000
                for _ in range(MAX_READS):
                    now = time.monotonic()
                    if not math.isfinite(now):
                        break
                    rem = deadline - now
                    if rem <= 0:
                        break
                    reply = dev.read(in_len, clamp_timeout_ms(rem, READ_TIMEOUT_MS))
                    if not reply:
                        break
                    parsed = parse_ec_battery(reply, enc_mode=enc_mode)
                    if parsed is not None:
                        level, charging, chg_known = parsed
                        return DeviceStatus(
                            f"edifier_audio:{physical}", PIDS[(EDIFIER_EC_VID, pid)],
                            level, charging, True, self.name, kind="headset",
                            connection_known=True, charging_known=chg_known,
                            physical_id=physical, verification_level="C",
                        )
        except (OSError, ValueError, HidWriteBlockedError) as error:
            self._diag.append(f"edifier ec error: {error}")
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("close failed")
        return None

    def _poll_tws(self, physical: str, info: dict, in_len: int, out_len: int) -> Optional[DeviceStatus]:
        path = _valid_path(info.get("path"))
        if path is None:
            return None
        dev = None
        try:
            dev = open_hid_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            for _ in range(4):
                if not dev.read(in_len, 1):
                    break
            req = make_tws_request(out_len)
            written = dev.write(req)
            if type(written) is not int or written <= 0 or written < len(req):
                self._diag.append("hecate tws short/failed write; no retry")
                return None
            start = time.monotonic()
            if not math.isfinite(start):
                return None
            deadline = start + READ_TIMEOUT_MS / 1000
            for _ in range(MAX_READS):
                now = time.monotonic()
                if not math.isfinite(now):
                    break
                rem = deadline - now
                if rem <= 0:
                    break
                reply = dev.read(in_len, clamp_timeout_ms(rem, READ_TIMEOUT_MS))
                if not reply:
                    break
                parsed = parse_tws_reply(reply)
                if parsed is None:
                    continue
                level, charging, buds = parsed
                if level is None:
                    return DeviceStatus(
                        f"edifier_audio:{physical}", PIDS[(HECATE_VID, 0xA217)],
                        None, False, False, self.name, kind="earbuds",
                        connection_known=True, charging_known=False,
                        physical_id=physical, verification_level="C",
                        level_unavailable=True,
                    )
                return DeviceStatus(
                    f"edifier_audio:{physical}", PIDS[(HECATE_VID, 0xA217)],
                    level, charging, True, self.name, kind="earbuds",
                    connection_known=True, charging_known=True,
                    physical_id=physical, buds=buds, verification_level="C",
                )
        except (OSError, ValueError, HidWriteBlockedError) as error:
            self._diag.append(f"hecate tws error: {error}")
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("close failed")
        return None

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        infos = []
        for vid in (EDIFIER_EC_VID, HECATE_VID):
            try:
                rows = hidlist.enumerate(vid) or []
            except OSError as error:  # pragma: no cover
                self._diag.append(f"enumerate {vid:04x} failed: {error}")
                continue
            for d in rows:
                if not isinstance(d, dict):
                    continue
                v = d.get("vendor_id")
                p = d.get("product_id")
                if type(v) is int and type(p) is int and (v, p) in PIDS:
                    infos.append(d)
        out: List[DeviceStatus] = []
        for physical, group in physical_groups(infos).items():
            pair = (group[0].get("vendor_id"), group[0].get("product_id"))
            if pair[0] == EDIFIER_EC_VID and pair[1] in EDIFIER_EC_PIDS:
                proven = [
                    (d, p) for d in group
                    if _valid_path(d.get("path")) is not None
                    for p in (_proven_ec(d),) if p is not None
                ]
                if len(proven) != 1:
                    self._diag.append(f"2D99:{pair[1]:04X} FF14:0001 2E/2F unproven; nothing sent")
                    continue
                st = self._poll_ec(physical, pair[1], proven[0][0], proven[0][1][0], proven[0][1][1])
                if st is not None:
                    out.append(st)
            elif pair == (HECATE_VID, 0xA217):
                proven = [
                    (d, p) for d in group
                    if _valid_path(d.get("path")) is not None
                    for p in (_proven_tws(d),) if p is not None
                ]
                if len(proven) != 1:
                    self._diag.append("35BB:A217 FF02:0002 0xD0 unproven; nothing sent")
                    continue
                st = self._poll_tws(physical, proven[0][0], proven[0][1][0], proven[0][1][1])
                if st is not None:
                    out.append(st)
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

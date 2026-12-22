"""Machenike ITON NearLink/USB mouse battery reader (369B:0043 / 0044 / 0054), Grade C.

Clean-room protocol facts derived from:
- wch2012asd/BLPowerBattery (MIT, commit 1d682bdb2865471aff2ab037fa3d16d3b9a6d3aa)
- MoFeng2223/BrimDeck Metapanda.cs / Thunderobot.cs (Apache-2.0, commit ab23070250955c2282cf473e4fb6257d8b13561e)
- s0ng1v/Octans family_request.c / prototable.h (GPL-3.0, commit 498c9ba7b75b4e161818599ae7f31ebab4475171)
- MyFinder diagnostics & logs (#852, #1462, #2390, #2558, #2644, #2645, #2646)

Hardware interface:
- VID 0x369B, PIDs 0x0043 / 0x0044 (MACHENIKE L8 Max USB/NearLink pair),
  0x0054 (MACHENIKE L8 Air NearLink).
- Vendor collection usagePage 0xFFA0, usage 0x0002, Input Report 0xA1 (64B)
  and Output Report 0xA0 (64B), proven via runtime descriptor caps/fallback.
- Primary read-only query: 64B Output [0xA0, 0x50, 0x00...] (`report_device_status`).
  Reply [0xA1, 0x50, ws, 0x03, vlen, ...TLV...]:
    * ws == 0x00 or all-zero payload: mouse offline / asleep (stop; no 0x02 fallback).
    * ws == 0x02: USB wired transport (otherwise wireless).
    * TLV entry (tag=0x02, len>=2, payload[0]=0x25, payload[1]=bat):
      1..100 => percentage (charging unknown); 0xBC => charging (level unavailable);
      0xBD => 100% charged (charging=False, charging_known=True); 0xFF => invalid.
- Read-only fallback (only if 0x50 gets no valid 0x50 reply): 64B Output [0xA0, 0x02, 0x00...]
  (`device_info`), accepting A1 02 25 <bat> or A1 02 04 <2..3B> 02 11 <4B> 02 13 <6B> 02 25 <bat>.
"""
from __future__ import annotations

import math
import re
import time
from dataclasses import dataclass
from typing import List, Optional, Set, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import clamp_timeout_ms, report_proof_summary
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x369B
PIDS = {
    0x0043: "机械师 MACHENIKE L8 Max",
    0x0044: "机械师 MACHENIKE L8 Max",
    0x0054: "机械师 MACHENIKE L8 Air",
    0x0304: "黑鲨星闪鼠标",
    0x0184: "IQUNIX Q101",
}
WIRED_PIDS = frozenset({0x0043})
COLLECTION = (0xFFA0, 0x0002)
INPUT_REPORT_ID = 0xA1
OUTPUT_REPORT_ID = 0xA0
REPORT_BYTES = 64
MAX_REPORT_BYTES = 4096

CMD_STATUS = 0x50
CMD_INFO = 0x02
TLV_HEADER_TAG = 0x03
TLV_BATTERY_TYPE = 0x02
TLV_BATTERY_SUBTAG = 0x25
BATTERY_CHARGING = 0xBC
BATTERY_CHARGED = 0xBD

READ_TIMEOUT_MS = 800
MAX_READS = 12

REQUEST_STATUS = bytes((OUTPUT_REPORT_ID, CMD_STATUS)) + bytes(REPORT_BYTES - 2)
REQUEST_INFO = bytes((OUTPUT_REPORT_ID, CMD_INFO)) + bytes(REPORT_BYTES - 2)
_INFO_TAIL_LENGTHS = {
    (0x02, 0x11): 4,
    (0x02, 0x13): 6,
    (0x02, 0x25): 1,
    (0x02, 0x26): 1,
}


@dataclass(frozen=True)
class ItonReply:
    command: int
    online: bool
    level: Optional[int]
    charging: bool
    charging_known: bool
    via: str = ""


def _valid_parent(physical: object, pid: int) -> bool:
    if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    return re.fullmatch(
        rf"pnp:usb\\vid_369b&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?\\[^\\/\s\x00-\x1f]+",
        physical,
        re.I | re.ASCII,
    ) is not None


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path
    if isinstance(path, str):
        return bool(path) and "\x00" not in path
    return False


def matches_collection(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    upage = info.get("usage_page")
    usage = info.get("usage")
    return (
        type(vid) is int
        and vid == VID
        and type(pid) is int
        and pid in PIDS
        and type(upage) is int
        and type(usage) is int
        and (upage, usage) == COLLECTION
    )


def reports_proven(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    inp = info.get("input_report_length")
    out = info.get("output_report_length")
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    return (
        type(inp) is int
        and type(out) is int
        and REPORT_BYTES <= inp <= MAX_REPORT_BYTES
        and REPORT_BYTES <= out <= MAX_REPORT_BYTES
        and isinstance(in_sizes, dict)
        and isinstance(out_sizes, dict)
        and in_sizes.get(str(INPUT_REPORT_ID)) == REPORT_BYTES
        and out_sizes.get(str(OUTPUT_REPORT_ID)) == REPORT_BYTES
    )


def make_request(cmd: int = CMD_STATUS) -> bytes:
    if cmd == CMD_STATUS:
        return REQUEST_STATUS
    if cmd == CMD_INFO:
        return REQUEST_INFO
    raise ValueError(f"unsupported read-only ITON command: 0x{cmd:02X}")


def _to_frame(raw: object) -> Optional[bytes]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != REPORT_BYTES:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    frame = bytes(raw)
    if frame[0] != INPUT_REPORT_ID or frame in (REQUEST_STATUS, REQUEST_INFO):
        return None
    return frame


def _decode_battery_byte(bat: int, *, command: int, via: str) -> Optional[ItonReply]:
    if bat == BATTERY_CHARGING:
        return ItonReply(
            command=command,
            online=True,
            level=None,
            charging=True,
            charging_known=True,
            via=via,
        )
    if bat == BATTERY_CHARGED:
        return ItonReply(
            command=command,
            online=True,
            level=100,
            charging=False,
            charging_known=True,
            via=via,
        )
    if 1 <= bat <= 100:
        return ItonReply(
            command=command,
            online=True,
            level=bat,
            charging=False,
            charging_known=False,
            via=via,
        )
    return None


def _parse_status_frame(frame: bytes) -> Optional[ItonReply]:
    ws = frame[2]
    if ws == 0x00 or not any(frame[2:]):
        return ItonReply(
            command=CMD_STATUS,
            online=False,
            level=None,
            charging=False,
            charging_known=False,
            via="2.4g",
        )
    if frame[3] != TLV_HEADER_TAG:
        return None
    vlen = frame[4]
    if not 4 <= vlen <= REPORT_BYTES - 5:
        return None
    end = 5 + vlen
    at = 5
    bat: Optional[int] = None
    while at + 2 <= end:
        tag = frame[at]
        length = frame[at + 1]
        if at + 2 + length > end:
            return None
        if tag == TLV_BATTERY_TYPE and length >= 2 and frame[at + 2] == TLV_BATTERY_SUBTAG:
            if bat is not None:
                return None
            bat = frame[at + 3]
        at += 2 + length
    if bat is None:
        return None
    via = "usb" if ws == 0x02 else "2.4g"
    return _decode_battery_byte(bat, command=CMD_STATUS, via=via)


def _walk_info_tlvs(frame: bytes, start: int) -> Optional[int]:
    at = start
    bat: Optional[int] = None
    while at < REPORT_BYTES:
        if frame[at] == 0x00:
            if any(frame[at:]):
                return None
            break
        if at + 2 > REPORT_BYTES:
            return None
        tag = (frame[at], frame[at + 1])
        length = _INFO_TAIL_LENGTHS.get(tag)
        if length is None or at + 2 + length > REPORT_BYTES:
            return None
        if tag == (TLV_BATTERY_TYPE, TLV_BATTERY_SUBTAG):
            if bat is not None:
                return None
            bat = frame[at + 2]
        at += 2 + length
    return bat


def _parse_info_frame(frame: bytes) -> Optional[ItonReply]:
    # Direct short form: A1 02 25 <bat> 00...
    if frame[2] == TLV_BATTERY_SUBTAG:
        if any(frame[4:]):
            return None
        return _decode_battery_byte(frame[3], command=CMD_INFO, via="")
    # Tagged device-info form: A1 02 04 <2..3B fw> 02 11 <4B> 02 13 <6B> 02 25 <bat> [02 26 <mode>]
    if frame[2] != 0x04:
        return None
    bat: Optional[int] = None
    for start in (5, 6):
        candidate = _walk_info_tlvs(frame, start)
        if candidate is not None:
            bat = candidate
            break
    if bat is None:
        return None
    return _decode_battery_byte(bat, command=CMD_INFO, via="")


def parse_reply(raw: object) -> Optional[ItonReply]:
    frame = _to_frame(raw)
    if frame is None:
        return None
    if frame[1] == CMD_STATUS:
        return _parse_status_frame(frame)
    if frame[1] == CMD_INFO:
        return _parse_info_frame(frame)
    return None


class MachenikeItonProvider(Provider):
    """Machenike/BlackShark/IQUNIX ITON NearLink/USB mouse (369B:0043/0044/0054/0184/0304) guarded battery reader."""

    name = "machenike_iton"

    def __init__(self):
        self._diag: List[str] = []
        self._prefer_info: Set[str] = set()

    def diagnostics(self) -> List[str]:
        return list(self._diag[-6:])

    def _query_command(self, dev, read_length: int, cmd: int) -> Tuple[Optional[ItonReply], bool]:
        req = make_request(cmd)
        written = dev.write(req)
        if type(written) is not int or written <= 0 or written < REPORT_BYTES:
            self._diag.append(f"ITON 0x{cmd:02X} short/failed battery query write; no retry")
            return None, False
        start = time.monotonic()
        if not math.isfinite(start):
            return None, True
        deadline = start + READ_TIMEOUT_MS / 1000.0
        for _ in range(MAX_READS):
            now = time.monotonic()
            if not math.isfinite(now):
                break
            remaining = deadline - now
            if remaining <= 0:
                break
            raw = dev.read(read_length, clamp_timeout_ms(remaining, READ_TIMEOUT_MS))
            if not raw:
                break
            parsed = parse_reply(raw)
            if parsed is None or parsed.command != cmd:
                continue
            return parsed, True
        return None, True

    def _read(self, path, read_length: int, physical: str) -> Optional[ItonReply]:
        dev = None
        phys_key = physical.casefold()
        cmds = (CMD_INFO, CMD_STATUS) if phys_key in self._prefer_info else (CMD_STATUS, CMD_INFO)
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            for idx, cmd in enumerate(cmds):
                reply, write_ok = self._query_command(dev, read_length, cmd)
                if not write_ok:
                    return None
                if reply is not None:
                    if cmd == CMD_STATUS and phys_key in self._prefer_info:
                        self._prefer_info.discard(phys_key)
                    if not reply.online:
                        self._diag.append("ITON mouse offline or asleep")
                        return reply
                    if cmd == CMD_INFO and idx == 1:
                        self._prefer_info.add(phys_key)
                    return reply
            self._diag.append("ITON no valid battery reply within bounds")
            return None
        except (OSError, ValueError, hid_guard.HidWriteBlockedError):
            self._diag.append("ITON battery I/O failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("ITON enumeration failed: nothing sent")
            return []
        if not inventory:
            return []

        groups = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            pid = info["product_id"]
            physical = info.get("physical_id")
            if not _valid_parent(physical, pid):
                self._diag.append("ITON USB parent unresolved: nothing sent")
                continue
            groups.setdefault((physical.casefold(), pid), []).append(info)

        result: List[DeviceStatus] = []
        for (_phys_key, pid), candidates in sorted(groups.items()):
            if len(candidates) != 1 or not _valid_path(candidates[0].get("path")):
                self._diag.append("ITON FFA0:0002 collection missing or ambiguous: nothing sent")
                continue
            info = candidates[0]
            physical = info["physical_id"]
            if not reports_proven(info):
                self._diag.append(
                    "ITON report A1/A0 64B unproven"
                    + report_proof_summary(info, "input", include_declared=True)
                    + report_proof_summary(info, "output", include_declared=True)
                    + ": nothing sent"
                )
                continue
            reply = self._read(info["path"], info["input_report_length"], physical)
            if reply is None or not reply.online:
                continue
            via = reply.via or ("usb" if pid in WIRED_PIDS else "2.4g")
            result.append(DeviceStatus(
                key=f"{self.name}:{physical}",
                name=PIDS[pid],
                level=reply.level,
                charging=reply.charging,
                online=True,
                source=self.name,
                kind="mouse",
                via=via,
                physical_id=physical,
                connection_known=True,
                charging_known=reply.charging_known,
                level_unavailable=(reply.level is None),
                verification_level="C",
            ))
        return result

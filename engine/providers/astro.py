"""Astro A50 Gen 5 (Logitech 046D:0B1C) and Gen 4 (Astro 9886:002C) over USB/HID.

Protocol sources (read-only battery queries only, no settings written):
  * Gen 5 (046D:0B1C): Sapd/HeadsetControl `logitech_astro_a50.hpp` — vendor collection
    0xFF32:0x0074, 64-byte Report 0x02, `02 0C 03 00 06 0C` -> reply byte 6 percent,
    byte 8 docked.
  * Gen 4 (9886:002C, #1287): Sapd/HeadsetControl `logitech_astro_a50_gen4.hpp` (commands
    from MIT `eh-fifty`, also corroborated by BrimDeck MIT `AstroA50Gen4.cs`) — strictly
    gated on resolved `pnp:usb` parent, unique 0xFF32:0x0074 collection, and runtime
    descriptor proof of bidirectional 64-byte Report 0x02 (`{"2": 64}`). Queries
    read-only `0x54` (status bit 1 = live headset link, avoiding stale base cache when
    headset is off), then read-only `0x7C` (bits 0..6 = 1..100%, bit 7 = charging;
    charging_known stays False pending real-hardware verification).
"""
from __future__ import annotations

import re
import time
from typing import Dict, List, Optional, Tuple

try:
    import hid
except ImportError:              # pragma: no cover
    hid = None

import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider, hexdump, log

ASTRO_VID = 0x046D
ASTRO_PID_A50_GEN5 = 0x0B1C
GEN4_VID = 0x9886
GEN4_PID_A50 = 0x002C
USAGE_PAGE = 0xFF32
USAGE = 0x0074

REPORT_ID = 0x02
MARKER = 0x0C
FRAME_SIZE = 64

CMD_BATTERY = 0x06
HANDLE_BATTERY = 0x0C           # an echo token, not a real transaction id

LEVEL_INDEX = 6
DOCK_INDEX = 8

# Gen 4 constants (9886:002C)
GEN4_STATUS_OK = 0x02
GEN4_CMD_STATUS = 0x54
GEN4_CMD_BATTERY = 0x7C
GEN4_LINKED_BIT = 0x02
GEN4_PAYLOAD_OFFSET = 3
GEN4_TIMEOUT_MS = 1000
GEN4_DRAIN_TIMEOUT_MS = 1
GEN4_MAX_DRAIN = 16

POLL_ATTEMPTS = 8               # same as HeadsetControl: other frames can arrive first
READ_TIMEOUT_MS = 300
FLUSH_TIMEOUT_MS = 30

PIDS = {
    (0x046D, 0x0B1C): "Astro A50 Gen 5",
    (0x9886, 0x002C): "Astro A50 Gen 4",
}


def make_request(cmd: int, handle: int, payload: bytes = b"") -> List[int]:
    frame = [REPORT_ID, MARKER, 3 + len(payload), 0x00, cmd, handle] + list(payload)
    return frame + [0x00] * (FRAME_SIZE - len(frame))


def parse_battery(r) -> Optional[int]:
    """Percent from a Gen 5 battery reply, or None when this is not one."""
    if not r or len(r) <= LEVEL_INDEX:
        return None
    if r[0] != REPORT_ID or r[1] != MARKER or r[4] != CMD_BATTERY:
        return None
    level = r[LEVEL_INDEX]
    return level if 0 <= level <= 100 else None


def parse_dock(r) -> Optional[bool]:
    if not r or len(r) <= DOCK_INDEX:
        return None
    if r[0] != REPORT_ID or r[1] != MARKER or r[4] != CMD_BATTERY:
        return None
    return r[DOCK_INDEX] != 0


def _valid_gen4_parent(physical: object) -> bool:
    if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    return re.fullmatch(
        r"pnp:usb\\vid_9886&pid_002c(?:&rev_[0-9a-f]{4})?(?:&mi_[0-9a-f]{2})?\\[^\\\s]+",
        physical,
        re.I | re.ASCII,
    ) is not None


def _valid_path(path: object):
    if isinstance(path, (bytes, bytearray)):
        raw = bytes(path)
        return raw if raw and b"\x00" not in raw else None
    if isinstance(path, str):
        return path if path and "\x00" not in path else None
    return None


def _fmt_u16(val: object) -> str:
    return f"{val:04x}" if type(val) is int else str(val)


def gen4_matches_collection(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    upage = info.get("usage_page")
    usage = info.get("usage")
    return (
        type(vid) is int
        and vid == GEN4_VID
        and type(pid) is int
        and pid == GEN4_PID_A50
        and type(upage) is int
        and type(usage) is int
        and (upage, usage) == (USAGE_PAGE, USAGE)
    )


def gen4_reports_proven(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    key = str(REPORT_ID)
    in_len = info.get("input_report_length")
    out_len = info.get("output_report_length")
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    in_size = in_sizes.get(key) if isinstance(in_sizes, dict) else None
    out_size = out_sizes.get(key) if isinstance(out_sizes, dict) else None
    return (
        type(in_len) is int
        and in_len == FRAME_SIZE
        and type(out_len) is int
        and out_len == FRAME_SIZE
        and type(in_size) is int
        and in_size == FRAME_SIZE
        and type(out_size) is int
        and out_size == FRAME_SIZE
    )


def make_gen4_request(cmd: int) -> bytes:
    if cmd not in (GEN4_CMD_STATUS, GEN4_CMD_BATTERY):
        raise ValueError("undocumented Astro A50 Gen 4 command forbidden")
    buf = bytearray(FRAME_SIZE)
    buf[0] = REPORT_ID
    buf[1] = cmd
    return bytes(buf)


def parse_gen4_linked(raw) -> Optional[bool]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != FRAME_SIZE:
        return None
    if raw[0] != REPORT_ID or raw[1] != GEN4_STATUS_OK:
        return None
    return bool(raw[GEN4_PAYLOAD_OFFSET] & GEN4_LINKED_BIT)


def parse_gen4_battery(raw) -> Optional[Tuple[int, bool]]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != FRAME_SIZE:
        return None
    if raw[0] != REPORT_ID or raw[1] != GEN4_STATUS_OK:
        return None
    val = raw[GEN4_PAYLOAD_OFFSET]
    if type(val) is not int or not 0 <= val <= 255:
        return None
    level = val & 0x7F
    if not 1 <= level <= 100:
        return None
    return level, bool(val & 0x80)


class AstroProvider(Provider):
    name = "astro"

    def __init__(self):
        self._diag: List[str] = []

    def _pick(self, infos: List[dict]) -> Optional[dict]:
        """The control collection by usage page/usage, falling back to the first
        entry so that a probe still shows what the station offers."""
        valid = [d for d in infos if isinstance(d, dict)]
        for d in valid:
            upage = d.get("usage_page")
            usage = d.get("usage")
            if type(upage) is int and type(usage) is int and (upage, usage) == (USAGE_PAGE, USAGE):
                return d
        self._diag.append(f"  no usage {USAGE_PAGE:04x}:{USAGE:04x} collection; "
                          f"falling back to the first of {len(valid)}")
        return valid[0] if valid else None

    def _query(self, path: bytes, cmd: int, handle: int) -> Optional[List[int]]:
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
        except (OSError, IOError, ValueError, hid_guard.HidWriteBlockedError) as e:
            self._diag.append(f"  open: {e}")
            return None
        try:
            dev.open_path(path)
        except (OSError, IOError, ValueError) as e:
            self._diag.append(f"  open: {e}")
            return None
        try:
            req = make_request(cmd, handle)
            written = dev.write(req)
            if type(written) is not int or written <= 0 or written < len(req):
                self._diag.append(f"  cmd {cmd:02x}: short write ({written!r}/{len(req)}); reading anyway")
            for _ in range(POLL_ATTEMPTS):
                r = dev.read(FRAME_SIZE, READ_TIMEOUT_MS)
                if not r:
                    continue
                self._diag.append(f"  cmd {cmd:02x} frame: {hexdump(r)}")
                reply = list(r)
                if len(reply) > 4 and reply[4] == cmd:
                    return reply
            self._diag.append(f"  cmd {cmd:02x}: no frame matching the command")
            return None
        except (OSError, IOError, ValueError, hid_guard.HidWriteBlockedError) as e:
            self._diag.append(f"  cmd {cmd:02x} error: {e}")
            return None
        finally:
            try:
                dev.close()
            except (OSError, ValueError) as e:
                self._diag.append(f"  close: {e}")

    def _query_gen4(self, path: bytes) -> Optional[Tuple[int, bool]]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            for _ in range(GEN4_MAX_DRAIN):
                if not dev.read(FRAME_SIZE, GEN4_DRAIN_TIMEOUT_MS):
                    break
            req_status = make_gen4_request(GEN4_CMD_STATUS)
            written_status = dev.write(req_status)
            if type(written_status) is not int or written_status <= 0 or written_status < FRAME_SIZE:
                self._diag.append("  gen4 status write failed or short")
                return None
            raw_status = dev.read(FRAME_SIZE, GEN4_TIMEOUT_MS)
            linked = parse_gen4_linked(raw_status)
            if linked is None:
                self._diag.append("  gen4 status reply missing or invalid")
                return None
            if not linked:
                self._diag.append("  gen4 headset not linked to base station")
                return None
            req_bat = make_gen4_request(GEN4_CMD_BATTERY)
            written_bat = dev.write(req_bat)
            if type(written_bat) is not int or written_bat <= 0 or written_bat < FRAME_SIZE:
                self._diag.append("  gen4 battery write failed or short")
                return None
            raw_bat = dev.read(FRAME_SIZE, GEN4_TIMEOUT_MS)
            parsed = parse_gen4_battery(raw_bat)
            if parsed is None:
                self._diag.append("  gen4 battery reply invalid")
            return parsed
        except (OSError, IOError, ValueError, hid_guard.HidWriteBlockedError) as e:
            self._diag.append(f"  gen4 I/O error: {e}")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("  gen4 HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        out: List[DeviceStatus] = []

        # Gen 5 (046D:0B1C)
        try:
            gen5_infos = hidlist.enumerate(ASTRO_VID) or []
        except Exception as e:  # pragma: no cover
            log.warning("hid.enumerate(astro): %s", e)
            gen5_infos = []
        seen = set()
        mine = []
        for d in gen5_infos:
            if not isinstance(d, dict):
                continue
            if type(d.get("product_id")) is not int or d["product_id"] != ASTRO_PID_A50_GEN5:
                continue
            path = _valid_path(d.get("path"))
            if path is None or path in seen:
                continue
            mine.append(d)
        if mine:
            d = self._pick(mine)
            if d is not None:
                path = _valid_path(d.get("path"))
                if path is not None:
                    seen.add(path)
                    name = PIDS[(ASTRO_VID, ASTRO_PID_A50_GEN5)]
                    self._diag.append(f"[Astro] pid={ASTRO_PID_A50_GEN5:04x} '{name}' "
                                      f"iface={d.get('interface_number')} "
                                      f"{_fmt_u16(d.get('usage_page'))}:{_fmt_u16(d.get('usage'))}")
                    reply = self._query(path, CMD_BATTERY, HANDLE_BATTERY)
                    level = parse_battery(reply)
                    if level is not None:
                        charging = parse_dock(reply) or False
                        out.append(DeviceStatus(f"astro:{ASTRO_PID_A50_GEN5:04x}", name, level, charging, True,
                                                "astro", kind="headset", charging_known=True))

        # Gen 4 (9886:002C)
        try:
            gen4_infos = hidlist.enumerate(GEN4_VID) or []
        except OSError:
            self._diag.append("Astro Gen 4 enumeration failed: nothing sent")
            gen4_infos = []
        gen4_groups: Dict[str, List[dict]] = {}
        for d in gen4_infos:
            if not gen4_matches_collection(d):
                continue
            physical = d.get("physical_id")
            if not _valid_gen4_parent(physical):
                self._diag.append("Astro Gen 4 USB parent unresolved: nothing sent")
                continue
            gen4_groups.setdefault(physical.casefold(), []).append(d)
        for _phys_key, candidates in sorted(gen4_groups.items()):
            path = _valid_path(candidates[0].get("path")) if len(candidates) == 1 else None
            if len(candidates) != 1 or path is None:
                self._diag.append("Astro Gen 4 FF32:0074 collection missing or ambiguous: nothing sent")
                continue
            d = candidates[0]
            physical = d["physical_id"]
            if not gen4_reports_proven(d):
                self._diag.append("Astro Gen 4 FF32:0074 report 0x02/64 unproven: nothing sent")
                continue
            name = PIDS[(GEN4_VID, GEN4_PID_A50)]
            self._diag.append(f"[Astro Gen 4] pid={GEN4_PID_A50:04x} '{name}' "
                              f"iface={d.get('interface_number')} {USAGE_PAGE:04x}:{USAGE:04x}")
            reading = self._query_gen4(path)
            if reading is not None:
                level, charging = reading
                out.append(DeviceStatus(
                    f"astro:{physical}", name, level, charging, True, "astro",
                    kind="headset", physical_id=physical,
                    connection_known=True, charging_known=True,
                    verification_level="C",
                ))
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

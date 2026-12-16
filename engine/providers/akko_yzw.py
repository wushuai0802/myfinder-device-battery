"""Akko / DeviceYZW 2.4G wireless keyboard receiver (25A7:2420) reader, Grade C.

Clean-room protocol facts derived from:
- battery-hub/battery-hub (MIT, commit 6f0fc94d4e671562883ad79915ebdd3bf4e06f4d,
  src/main/hid/drivers/table.js lines 314-323 & 1865-1876; referencing official
  web.akkogear.com DeviceYZW 9639/9248 class ZF driver, unconfirmed on hardware).
- MyFinder user diagnostics #2764 (御斧 Y98), #2091 & #1902 (达摩鲨 K7 Pro):
  composite USB receiver 25A7:2420 exposes MI_00 0001:0006 with unnumbered
  Feature Report 0x00 = 65 bytes (`f:00=65/65`), distinct from MI_01 Col03
  0001:0006 (`len:[16,0,0]`, no Feature report).

Hardware & safety gates:
- Requires exact VID:PID `25A7:2420`, `MI_00` (`interface_number == 0`),
  `0001:0006`, resolved native `pnp:usb` parent, valid `mi_00` HID path, and
  runtime proof `feature_report_length == 65` & `feature_report_sizes == {"0": 65}`.
- Read-only two-step Feature Report 0x00 (65B) sequence via `hid_guard`:
  1. Mode check: send `[0x00, 0xFD] + 63*0x00`, poll Feature 0x00; strip leading
     0x00 ID byte if 65B, require `payload[0:2] == [0xAA, 0x55]`. If unanswered,
     stop immediately without sending step 2.
  2. Battery read: send `[0x00, 0xFB] + 63*0x00`, poll Feature 0x00; strip leading
     0x00 ID byte if 65B, require `payload[0] == 0x01`; `payload[2] != 0x00`
     means offline/asleep (stop without reporting a cached level);
     `1 <= payload[1] <= 100` is battery percentage.
- Protocol carries no charging bit (`charging_known=False`). Never issues Output
  writes or non-query commands.
"""
from __future__ import annotations

from datetime import datetime, timezone
import re
import time
from typing import Dict, List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import report_proof_summary
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x25A7
PIDS: Dict[int, str] = {
    0x2420: "Akko / 御斧 Y98 / 达摩鲨 K7 Pro 2.4G 键盘",
}
INTERFACE = 0
COLLECTION = (0x0001, 0x0006)
FEATURE_ID = 0x00
FEATURE_BYTES = 65       # Report ID 0 + 64-byte payload
PAYLOAD_BYTES = 64
CMD_MODE = 0xFD
CMD_BATTERY = 0xFB
READ_ATTEMPTS = 4
READ_WAIT_S = 0.020

MODE_REQUEST = bytes((FEATURE_ID, CMD_MODE)) + bytes(FEATURE_BYTES - 2)
BATTERY_REQUEST = bytes((FEATURE_ID, CMD_BATTERY)) + bytes(FEATURE_BYTES - 2)

_PARENT_RE = re.compile(
    r"pnp:usb\\vid_25a7&pid_2420(?:&rev_[0-9a-f]{4})?\\[^\\/\s\x00-\x1f]+",
    re.I | re.ASCII,
)
_VID_TOKEN_RE = re.compile(r"(?:^|&)vid_25a7(?:&|$)", re.I | re.ASCII)
_PID_TOKEN_RE = re.compile(r"(?:^|&)pid_2420(?:&|$)", re.I | re.ASCII)
_MI00_TOKEN_RE = re.compile(r"(?:^|&)mi_00(?:&|$)", re.I | re.ASCII)


def _valid_parent(physical: object) -> bool:
    if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    return _PARENT_RE.fullmatch(physical) is not None


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        try:
            text = path.decode("utf-8")
        except UnicodeDecodeError:
            return False
    elif isinstance(path, str):
        text = path
    else:
        return False
    if not text or "\0" in text or len(text) > 1024:
        return False
    parts = text.split("#")
    if len(parts) < 3 or parts[0].lower() != r"\\?\hid":
        return False
    hw = parts[1]
    return (
        _VID_TOKEN_RE.search(hw) is not None
        and _PID_TOKEN_RE.search(hw) is not None
        and _MI00_TOKEN_RE.search(hw) is not None
    )


def matches_collection(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    iface = info.get("interface_number")
    page = info.get("usage_page")
    usage = info.get("usage")
    return (
        type(vid) is int
        and vid == VID
        and type(pid) is int
        and pid in PIDS
        and type(iface) is int
        and iface == INTERFACE
        and type(page) is int
        and type(usage) is int
        and (page, usage) == COLLECTION
    )


def reports_proven(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    feat_len = info.get("feature_report_length")
    feat_sizes = info.get("feature_report_sizes")
    key = str(FEATURE_ID)
    return (
        type(feat_len) is int
        and feat_len == FEATURE_BYTES
        and isinstance(feat_sizes, dict)
        and len(feat_sizes) == 1
        and type(feat_sizes.get(key)) is int
        and feat_sizes[key] == FEATURE_BYTES
    )


def make_mode_request() -> bytes:
    """Return the fixed 65-byte read-only mode handshake Feature report."""
    return MODE_REQUEST


def make_battery_request() -> bytes:
    """Return the fixed 65-byte read-only battery query Feature report."""
    return BATTERY_REQUEST


def _extract_payload(raw: object) -> Optional[bytes]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)):
        return None
    if isinstance(raw, (bytes, bytearray)):
        buf = bytes(raw)
    else:
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
        buf = bytes(raw)
    if len(buf) == FEATURE_BYTES:
        if buf[0] != FEATURE_ID:
            return None
        return buf[1:]
    if len(buf) == PAYLOAD_BYTES:
        return buf
    return None


def parse_mode_reply(raw: object) -> bool:
    """Return True iff the 2.4G mode check reply begins with AA 55."""
    payload = _extract_payload(raw)
    if payload is None:
        return False
    return payload[0] == 0xAA and payload[1] == 0x55


def parse_battery_reply(raw: object) -> Optional[Tuple[str, Optional[int]]]:
    """Parse a 0xFB battery Feature reply into ('reading', 1..100) or ('offline', None)."""
    payload = _extract_payload(raw)
    if payload is None or payload[0] != 0x01:
        return None
    if payload[2] != 0x00:
        return "offline", None
    level = payload[1]
    if not 1 <= level <= 100:
        return None
    return "reading", level


class AkkoYzwProvider(Provider):
    """Akko / DeviceYZW 2.4G wireless keyboard receiver (25A7:2420) reader."""

    name = "akko_yzw"
    vid = VID
    pids = PIDS
    kind = "keyboard"

    def __init__(self):
        self._diag: List[str] = []

    def diagnostics(self) -> List[str]:
        return list(self._diag[-6:])

    def _pick(self, infos: List[dict]) -> Optional[dict]:
        candidates = [info for info in infos if matches_collection(info)]
        if len(candidates) != 1:
            self._diag.append("Akko YZW MI_00 0001:0006 collection missing or ambiguous: nothing sent")
            return None
        info = candidates[0]
        if not _valid_parent(info.get("physical_id")) or not _valid_path(info.get("path")):
            self._diag.append("Akko YZW physical parent or HID path unproven: nothing sent")
            return None
        if not reports_proven(info):
            self._diag.append(
                "Akko YZW Feature 0x00 (65B) unproven"
                + report_proof_summary(info, "feature", include_declared=True)
                + ": nothing sent"
            )
            return None
        return info

    def _send_and_poll_feature(self, dev, request: bytes, parser):
        written = dev.send_feature_report(request)
        if type(written) is not int or written <= 0 or written < FEATURE_BYTES:
            self._diag.append("Akko YZW short/failed feature query write; no retry")
            return "write_failed", None
        for _ in range(READ_ATTEMPTS):
            time.sleep(READ_WAIT_S)
            try:
                raw = dev.get_feature_report(FEATURE_ID, FEATURE_BYTES)
            except (OSError, ValueError):
                raw = None
            if not raw:
                continue
            parsed = parser(raw)
            if parsed:
                return "ok", parsed
        return "timeout", None

    def _query(self, info: dict) -> Optional[int]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
            dev.open_path(info["path"])
            status, mode_ok = self._send_and_poll_feature(dev, MODE_REQUEST, parse_mode_reply)
            if status != "ok" or not mode_ok:
                if status == "timeout":
                    self._diag.append("Akko YZW 2.4G mode handshake unanswered; battery query skipped")
                return None
            status, parsed = self._send_and_poll_feature(dev, BATTERY_REQUEST, parse_battery_reply)
            if status != "ok" or parsed is None:
                if status == "timeout":
                    self._diag.append("Akko YZW no valid battery reply; connection unknown")
                return None
            kind, level = parsed
            if kind == "offline":
                self._diag.append("Akko YZW keyboard offline/asleep")
                return None
            return level
        except (OSError, ValueError, hid_guard.HidWriteBlockedError):
            self._diag.append("Akko YZW HID I/O failed")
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
            inventory = hidlist.enumerate(self.vid)
        except OSError:
            self._diag.append("Akko YZW enumeration failed: nothing sent")
            return []
        if not inventory:
            return []

        groups: Dict[Tuple[str, int], List[dict]] = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            physical = info.get("physical_id")
            if not _valid_parent(physical):
                self._diag.append("Akko YZW USB parent unresolved: nothing sent")
                continue
            groups.setdefault((physical.casefold(), info["product_id"]), []).append(info)

        result: List[DeviceStatus] = []
        for (_phys_key, pid), candidates in sorted(groups.items()):
            info = self._pick(candidates)
            if info is None:
                continue
            level = self._query(info)
            if level is None:
                continue
            physical = info["physical_id"]
            stamp = datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")
            result.append(DeviceStatus(
                key=f"{self.name}:{physical}",
                name=PIDS[pid],
                level=level,
                charging=False,
                online=True,
                source=self.name,
                kind=self.kind,
                physical_id=physical,
                connection_known=True,
                charging_known=False,
                verification_level="C",
                unconfirmed=True,
                measured_at_utc=stamp,
                queried_at_utc=stamp,
            ))
        return result

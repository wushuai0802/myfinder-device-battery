"""VGN Siren V2 2.4G wireless headset receiver (391D:0010) battery reader, Grade C.

Clean-room protocol facts derived from:
- s0ng1v/Octans prototable.h & family_request.c (GPL-3.0, commit 498c9ba7b75b4e161818599ae7f31ebab4475171)
- EvanRar/Volti protocols.rs (GPL-3.0-or-later, commit 868a7263947d65d731e73e18355a3aee70c6b6b7)
- MyFinder Issue #1637 live Windows 10 HID descriptor (391D:0010, VGN Siren V2 Mixer)
- ferloom/Wireless-Device-Battery-Monitor Issue #675 hardware descriptor corroboration

Hardware & safety gates:
- Exact VID:PID `391D:0010` (`VGN Siren V2 Mixer`), composite USB parent (`pnp:usb\\...`),
  interface `MI_03` (`interface_number == 3`), collection `008C:0001`.
  Strictly skips `000C:0001` (consumer keys) and `FFAB:0000` (vendor custom).
- Runtime descriptor proof required before opening: Input Report `0x02` = 13 bytes
  and Output Report `0x02` = 65 bytes (`input_report_length == 13`,
  `output_report_length == 65`, `input_report_sizes["2"] == 13`,
  `output_report_sizes["2"] == 65`).
- Read-only battery query: drains stale inputs, sends one 65-byte Output Report
  `0x02` (`02 0B 01` + 62 zero bytes). Never writes config, pairing, or firmware.
- Reply (`13B` Input Report `0x02`, or `12B` payload after stripping Report ID `0x02`):
  payload `[0x0B, 0x01, ..., raw@3]` where `raw == 0xFF` -> `10%` and `0 <= raw <= 9`
  -> `(raw + 1) * 10` (`10%..100%` in 10% steps). Charging state is unknown on the
  2.4G receiver (`charging_known=False`).
"""
from __future__ import annotations

from datetime import datetime, timezone
import math
import re
import time
from typing import Dict, List, Optional

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import clamp_timeout_ms, report_proof_summary
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x391D
PIDS = {
    0x0010: "VGN Siren V2",
    0x0003: "VGN Siren V2",
}
INTERFACE = 3
COLLECTION = (0x008C, 0x0001)
REPORT_ID = 0x02
CMD_BATTERY = 0x0B
SUBCMD_BATTERY = 0x01
INPUT_REPORT_BYTES = 13
INPUT_PAYLOAD_BYTES = 12
OUTPUT_REPORT_BYTES = 65
READ_TIMEOUT_MS = 800
MAX_READS = 16
MAX_DRAIN = 32

BATTERY_REQUEST = bytes((REPORT_ID, CMD_BATTERY, SUBCMD_BATTERY)) + bytes(OUTPUT_REPORT_BYTES - 3)

_USB_PARENT_RE = re.compile(
    r"pnp:usb\\vid_391d&pid_(?:0010|0003)(?:&rev_[0-9a-f]{4})?\\[^\\/\s\x00-\x1f]+",
    re.I | re.ASCII,
)


def _valid_parent(physical: object, pid: Optional[int] = None) -> bool:
    if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    if pid is not None:
        if type(pid) is not int or pid not in PIDS:
            return False
        return re.fullmatch(
            rf"pnp:usb\\vid_391d&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?\\[^\\/\s\x00-\x1f]+",
            physical,
            re.I | re.ASCII,
        ) is not None
    return _USB_PARENT_RE.fullmatch(physical) is not None


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        if not path or b"\x00" in path:
            return False
        return True
    if isinstance(path, str):
        return bool(path) and "\x00" not in path
    return False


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
    inp = info.get("input_report_length")
    out = info.get("output_report_length")
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    key = str(REPORT_ID)
    return (
        type(inp) is int
        and type(out) is int
        and inp == INPUT_REPORT_BYTES
        and out == OUTPUT_REPORT_BYTES
        and isinstance(in_sizes, dict)
        and isinstance(out_sizes, dict)
        and type(in_sizes.get(key)) is int
        and type(out_sizes.get(key)) is int
        and in_sizes[key] == INPUT_REPORT_BYTES
        and out_sizes[key] == OUTPUT_REPORT_BYTES
    )


def make_request() -> bytes:
    return BATTERY_REQUEST


def parse_reply(raw: object) -> Optional[int]:
    """Parse one VGN Siren V2 13B Input Report 0x02 (or 12B payload) into 10..100%."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)):
        return None
    if isinstance(raw, (bytes, bytearray)):
        buf = bytes(raw)
    else:
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
        buf = bytes(raw)
    if buf == BATTERY_REQUEST:
        return None
    if len(buf) == INPUT_REPORT_BYTES:
        if buf[0] != REPORT_ID:
            return None
        payload = buf[1:]
    elif len(buf) == INPUT_PAYLOAD_BYTES:
        payload = buf
    else:
        return None
    if payload[0] != CMD_BATTERY or payload[1] != SUBCMD_BATTERY:
        return None
    raw_level = payload[3]
    if raw_level == 0xFF:
        return 10
    if 0 <= raw_level <= 9:
        return (raw_level + 1) * 10
    return None


class VgnSirenV2Provider(Provider):
    """VGN Siren V2 2.4G wireless headset receiver (391D:0010) guarded battery reader."""

    name = "vgn_siren_v2"
    vid, pids = VID, PIDS
    kind = "headset"

    def __init__(self):
        self._diag: List[str] = []

    def diagnostics(self) -> List[str]:
        return list(self._diag[-6:])

    def _query(self, path) -> Optional[int]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            for _ in range(MAX_DRAIN):
                if not dev.read(INPUT_REPORT_BYTES, 1):
                    break
            written = dev.write(BATTERY_REQUEST)
            if type(written) is not int or written <= 0 or written < OUTPUT_REPORT_BYTES:
                self._diag.append("VGN Siren V2 short/failed battery query write; no retry")
                return None
            start = time.monotonic()
            deadline = start + READ_TIMEOUT_MS / 1000.0 if math.isfinite(start) else None
            for _ in range(MAX_READS):
                if deadline is None:
                    timeout_ms = READ_TIMEOUT_MS
                else:
                    now = time.monotonic()
                    remaining = deadline - now
                    if not math.isfinite(remaining) or remaining <= 0:
                        break
                    timeout_ms = clamp_timeout_ms(remaining, READ_TIMEOUT_MS)
                reply = dev.read(INPUT_REPORT_BYTES, timeout_ms)
                if not reply:
                    break
                level = parse_reply(reply)
                if level is not None:
                    return level
            self._diag.append("VGN Siren V2 no valid battery reply within timeout")
            return None
        except (OSError, ValueError, hid_guard.HidWriteBlockedError):
            self._diag.append("VGN Siren V2 battery I/O failed")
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
            self._diag.append("VGN Siren V2 enumeration failed: nothing sent")
            return []
        if not inventory:
            return []

        groups: Dict[tuple, List[dict]] = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            physical = info.get("physical_id")
            if not _valid_parent(physical, info["product_id"]):
                self._diag.append("VGN Siren V2 USB parent unresolved: nothing sent")
                continue
            groups.setdefault((physical.casefold(), info["product_id"]), []).append(info)

        out: List[DeviceStatus] = []
        for (_phys_key, pid), candidates in sorted(groups.items()):
            if len(candidates) != 1 or not _valid_path(candidates[0].get("path")):
                self._diag.append("VGN Siren V2 008C:0001 collection missing or ambiguous: nothing sent")
                continue
            info = candidates[0]
            if not reports_proven(info):
                self._diag.append(
                    "VGN Siren V2 Report 0x02 (13B/65B) unproven"
                    + report_proof_summary(info, "input", include_declared=False)
                    + report_proof_summary(info, "output", include_declared=True)
                    + "; nothing sent"
                )
                continue
            level = self._query(info["path"])
            if level is None:
                continue
            physical = info["physical_id"]
            now = datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")
            out.append(DeviceStatus(
                key=f"{self.name}:{physical}",
                name=PIDS[pid],
                level=level,
                charging=False,
                online=True,
                source=self.name,
                approx=f"约 {level}%（10% 步进）",
                kind=self.kind,
                physical_id=physical,
                connection_known=True,
                charging_known=False,
                verification_level="C",
                unconfirmed=True,
                measured_at_utc=now,
                queried_at_utc=now,
            ))
        return out

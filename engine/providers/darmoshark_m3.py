"""Darmoshark M3 / M3S / N3 (248A:FF30 Telink 2.4G receiver) battery reader.

Protocol derived from Issue #689 real Windows 11 USBPcap 1.5.4 capture
(`m3-desc.pcap` + standalone hidapi verification against official Darmoshark
Mouse 1.6.5 showing 82% -> 0x52 and 83% -> 0x53; also covers #978 M3S on
248A:FF30):
- Target: VID 0x248A, PID 0xFF30 (`RF Dongle`, manufacturer `Darmoshark`),
  interface MI_01, UsagePage 0x008C / Usage 0x0001.
- Runtime descriptor proof: `input_report_length == 33`, `feature_report_length >= 21`,
  Feature Report ID 0x51 (`"81"`) proven at 21 bytes, and Input Report ID 0x54 (`"84"`)
  proven at 21 or 33 bytes (never opens unproven or ambiguous collections).
- Read-only exchange: drains stale Input reports, sends ONE 21-byte Feature
  Report 0x51 status subscription (`51 0C 02 00*18`, page 0x0C subcommand 0x02),
  then performs bounded Interrupt IN reads (2.0 s deadline for the 0.8-1.1 s
  push window) skipping `54 E4` empty pages until a valid `54 E3` status frame
  arrives with `1 <= frame[5] <= 100`.
- Charging bit is not yet cross-state verified (`charging_known = False`, Grade C).
"""
from __future__ import annotations

import math
import re
import time
from typing import List, Optional

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import clamp_timeout_ms, report_proof_summary
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x248A
PIDS = {0xFF30: "Darmoshark 2.4G Mouse"}
COLLECTION = (0x008C, 0x0001)
INTERFACE = 1
PRODUCT_NAME = "rf dongle"
MANUFACTURER_NAME = "darmoshark"

FEATURE_REPORT_ID = 0x51
FEATURE_REPORT_BYTES = 21
INPUT_REPORT_ID = 0x54
INPUT_REPORT_BYTES = 33
INPUT_VALID_SIZES = (21, 33)
SUBCMD_STATUS = 0xE3
SUBCMD_EMPTY = 0xE4
SUBSCRIBE_REQUEST = bytes((FEATURE_REPORT_ID, 0x0C, 0x02)) + bytes(FEATURE_REPORT_BYTES - 3)

READ_TIMEOUT_MS = 2000
DRAIN_TIMEOUT_MS = 10
MAX_READS = 32
MAX_DRAIN_READS = 32


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path and bool(path.strip())
    if isinstance(path, str):
        return bool(path) and "\x00" not in path and bool(path.strip())
    return False


def _valid_parent(physical: object, pid: int) -> bool:
    if type(pid) is not int or not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    return re.fullmatch(
        rf"pnp:usb\\vid_248a&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?(?:&mi_[0-9a-f]{{2}})?\\[^\\\x00-\x1f\s]{{1,256}}",
        physical,
        re.I | re.ASCII,
    ) is not None


def _identity_allowed(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    raw_product = info.get("product_string")
    product = raw_product.strip().casefold() if isinstance(raw_product, str) else ""
    if product != PRODUCT_NAME:
        return False
    raw_mfr = info.get("manufacturer_string")
    manufacturer = raw_mfr.strip().casefold() if isinstance(raw_mfr, str) else ""
    if manufacturer and manufacturer != MANUFACTURER_NAME:
        return False
    return True


def matches_collection(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    up = info.get("usage_page")
    usage = info.get("usage")
    iface = info.get("interface_number")
    return (
        type(vid) is int and vid == VID
        and type(pid) is int and pid in PIDS
        and type(up) is int and type(usage) is int and (up, usage) == COLLECTION
        and type(iface) is int and iface == INTERFACE
        and _identity_allowed(info)
    )


def is_candidate_info(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    return (
        type(vid) is int and vid == VID
        and type(pid) is int and pid in PIDS
        and _identity_allowed(info)
    )


def reports_proven(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    in_len = info.get("input_report_length")
    feat_len = info.get("feature_report_length")
    if (type(in_len) is not int or in_len != INPUT_REPORT_BYTES
            or type(feat_len) is not int or feat_len < FEATURE_REPORT_BYTES):
        return False
    feat_sizes = info.get("feature_report_sizes")
    in_sizes = info.get("input_report_sizes")
    if not isinstance(feat_sizes, dict) or not isinstance(in_sizes, dict):
        return False
    f81 = feat_sizes.get(str(FEATURE_REPORT_ID))
    i84 = in_sizes.get(str(INPUT_REPORT_ID))
    return (
        type(f81) is int and f81 == FEATURE_REPORT_BYTES
        and type(i84) is int and i84 in INPUT_VALID_SIZES
    )


def _validated_status_level(raw: object) -> Optional[int]:
    """Validate one full-length 0x54 0xE3 status frame and return raw level (0..100)."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)):
        return None
    if not FEATURE_REPORT_BYTES <= len(raw) <= INPUT_REPORT_BYTES:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    frame = bytes(raw)
    if frame[0] != INPUT_REPORT_ID or frame[1] != SUBCMD_STATUS:
        return None
    level = frame[5]
    if not 0 <= level <= 100:
        return None
    return level


def parse_battery_frame(raw: object) -> Optional[int]:
    """Parse one Interrupt IN 0x54 0xE3 status frame into battery percentage (1..100)."""
    level = _validated_status_level(raw)
    if level is None or level == 0:
        return None
    return level


class DarmosharkM3Provider(Provider):
    name = "darmoshark_m3"

    def __init__(self):
        self._diag: List[str] = []

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID) or ()
        except OSError:
            self._diag.append("Darmoshark M3 enumeration failed: nothing sent")
            return []

        groups = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            pid = info["product_id"]
            physical = info.get("physical_id")
            if not _valid_parent(physical, pid):
                self._diag.append("Darmoshark M3 USB parent unresolved: nothing sent")
                continue
            groups.setdefault((physical.casefold(), pid), []).append(info)

        result = []
        for (physical, pid), candidates in sorted(groups.items()):
            if len(candidates) != 1 or not _valid_path(candidates[0].get("path")):
                self._diag.append("Darmoshark M3 008C:0001 collection missing or ambiguous: nothing sent")
                continue
            info = candidates[0]
            if not reports_proven(info):
                self._diag.append(
                    "Darmoshark M3 Feature 0x51(21B) / Input 0x54(21|33B) unproven"
                    + report_proof_summary(info, "feature", include_declared=True)
                    + report_proof_summary(info, "input", include_declared=True)
                    + ": nothing sent"
                )
                continue
            level = self._read_battery(info["path"])
            if level is None:
                continue
            result.append(DeviceStatus(
                f"{self.name}:{physical}",
                PIDS[pid],
                level=level,
                charging=False,
                online=True,
                source=self.name,
                kind="mouse",
                physical_id=physical,
                connection_known=True,
                charging_known=False,
                verification_level="C",
            ))
        return result

    def _read_battery(self, path) -> Optional[int]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            drained = False
            for _ in range(MAX_DRAIN_READS):
                if not dev.read(INPUT_REPORT_BYTES, DRAIN_TIMEOUT_MS):
                    drained = True
                    break
            if not drained:
                self._diag.append("Darmoshark M3 input queue did not drain")
                return None
            written = dev.send_feature_report(SUBSCRIBE_REQUEST)
            if type(written) is not int or written < len(SUBSCRIBE_REQUEST):
                self._diag.append("Darmoshark M3 feature subscribe write failed")
                return None
            start = time.monotonic()
            deadline = start + READ_TIMEOUT_MS / 1000.0 if math.isfinite(start) else None
            for _ in range(MAX_READS):
                if deadline is not None:
                    now = time.monotonic()
                    if not math.isfinite(now):
                        break
                    remaining = deadline - now
                    if remaining <= 0:
                        break
                    timeout_ms = clamp_timeout_ms(remaining, READ_TIMEOUT_MS)
                else:
                    timeout_ms = READ_TIMEOUT_MS
                raw = dev.read(INPUT_REPORT_BYTES, timeout_ms)
                if not raw:
                    break
                status_level = _validated_status_level(raw)
                if status_level == 0:
                    self._diag.append("Darmoshark M3 mouse asleep/offline; no new reading")
                    return None
                if status_level is not None:
                    return status_level
                if deadline is None:
                    break
            self._diag.append("Darmoshark M3 no valid 54 E3 reply within deadline")
            return None
        except (OSError, ValueError, hid_guard.HidWriteBlockedError):
            self._diag.append("Darmoshark M3 battery I/O failed; connection unknown")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("HID handle close failed")

    def diagnostics(self) -> List[str]:
        return list(self._diag)

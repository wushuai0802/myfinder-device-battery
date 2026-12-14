"""Holtek / MOSART stock 2.4G wireless keyboard receiver (1A81:1202, iKBC W200/W210) reader, Grade C.

Clean-room protocol facts referenced from:
- ferloom/Wireless-Device-Battery-Monitor (GPL-3.0-or-later, commit
  63125a93b0ac75d86aec8aa9a1a9c984d0817744, src/drivers/ikbc.rs; measured on an
  iKBC W210; no upstream code copied).
- MyFinder user diagnostics #1427, #1428, #2253, #2554, #2657:
  1A81:1202 ("wireless dongle", MOSART Semi.) exposes MI_01 col06 FF02:0002 with
  len:[0,0,8] and rep:["f:06=8/8(caps_maximum)"].

Hardware & safety gates:
- Exact VID:PID `1A81:1202`, interface `MI_01` (`interface_number == 1`), exact
  collection `(0xFF02, 0x0002)` (unique per physical USB parent), resolved
  `pnp:usb` parent, valid `mi_01` HID path, and strict report proof:
  `input_report_length == 0`, `output_report_length == 0` (no non-empty
  input/output size maps), `feature_report_length == 8`, and
  `feature_report_sizes == {"6": 8}`.
- Pure read-only Feature Report ID `0x06` (8 bytes) query via `hid_guard`:
  issues zero Output or Feature writes (enforced by `PASSIVE_READ_ONLY_PROVIDERS`).
- Reply format (8 bytes): `00 00 00 00 00 00 00 LL` (also tolerates Report ID
  `0x06` preserved in byte[0], while rejecting other Report IDs or non-zero
  bytes[1..6]); byte[7] in `1..127` is valid and capped at `100` (fresh
  batteries can read slightly above 100); `0` or `>127` is ignored.
- Receiver returns its cached value without a live-link or charging indicator
  (`connection_known=False`, `charging_known=False`; battery change requires
  re-plugging the receiver to refresh).
"""
from __future__ import annotations

from datetime import datetime, timezone
import re
from typing import Dict, List, Optional

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import report_proof_summary
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x1A81
PID = 0x1202
PIDS: Dict[int, str] = {
    PID: "iKBC W200 / W210 无线键盘",
}
INTERFACE = 1
COLLECTION = (0xFF02, 0x0002)
REPORT_ID = 0x06
REPORT_BYTES = 8
MAX_VALID_RAW_LEVEL = 127

_PARENT_RE = re.compile(
    r"pnp:usb\\vid_1a81&pid_1202(?:&rev_[0-9a-f]{4})?\\[^\\/\s\x00-\x1f]+",
    re.I | re.ASCII,
)
_VID_TOKEN_RE = re.compile(r"(?:^|&)vid_1a81(?:&|$)", re.I | re.ASCII)
_PID_TOKEN_RE = re.compile(r"(?:^|&)pid_1202(?:&|$)", re.I | re.ASCII)
_MI01_TOKEN_RE = re.compile(r"(?:^|&)mi_01(?:&|$)", re.I | re.ASCII)


def _valid_parent(physical: object) -> bool:
    if not isinstance(physical, str) or not physical:
        return False
    if physical.casefold().startswith("collection:"):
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
        and _MI01_TOKEN_RE.search(hw) is not None
    )


def _is_target_vid_pid(info: object) -> bool:
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    return type(vid) is int and vid == VID and type(pid) is int and pid in PIDS


def _is_target_collection(info: object) -> bool:
    if not _is_target_vid_pid(info):
        return False
    upage = info.get("usage_page")
    usage = info.get("usage")
    return type(upage) is int and type(usage) is int and (upage, usage) == COLLECTION


def matches_collection(info: object) -> bool:
    """Return True when info identifies 1A81:1202 interface 1 FF02:0002."""
    if not _is_target_collection(info):
        return False
    iface = info.get("interface_number")
    return type(iface) is int and iface == INTERFACE


def reports_proven(info: object) -> bool:
    """Require in=0, out=0, and exact 8-byte Feature Report 0x06 proof."""
    if not isinstance(info, dict):
        return False
    in_len = info.get("input_report_length")
    out_len = info.get("output_report_length")
    feat_len = info.get("feature_report_length")
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    feat_sizes = info.get("feature_report_sizes")
    return (
        type(in_len) is int
        and in_len == 0
        and type(out_len) is int
        and out_len == 0
        and (in_sizes is None or (isinstance(in_sizes, dict) and not in_sizes))
        and (out_sizes is None or (isinstance(out_sizes, dict) and not out_sizes))
        and type(feat_len) is int
        and feat_len == REPORT_BYTES
        and isinstance(feat_sizes, dict)
        and feat_sizes == {str(REPORT_ID): REPORT_BYTES}
    )


def parse_reply(raw: object) -> Optional[int]:
    """Decode an 8-byte Feature 0x06 reply into clamped percent (1..100), or None."""
    if (not isinstance(raw, (bytes, bytearray, list, tuple))
            or len(raw) != REPORT_BYTES):
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    if raw[0] not in (0x00, REPORT_ID) or any(raw[1:7]):
        return None
    level = raw[7]
    if not 1 <= level <= MAX_VALID_RAW_LEVEL:
        return None
    return min(level, 100)


class Ikbc1a81Provider(Provider):
    """Read-only Feature 0x06 battery reader for Holtek/MOSART 1A81:1202 receivers."""

    name = "ikbc_1a81"
    vid = VID
    pids = PIDS
    kind = "keyboard"

    def __init__(self) -> None:
        self._diag: List[str] = []

    def _pick(self, infos: List[dict]) -> Optional[dict]:
        # Count every FF02:0002 collection on the physical receiver before checking
        # interface/path/proof so an ambiguous sibling is never silently ignored.
        candidates = [d for d in infos if _is_target_collection(d)]
        if len(candidates) != 1:
            self._diag.append("1A81:1202 FF02:0002 collection missing or ambiguous; nothing sent")
            return None
        info = candidates[0]
        if not matches_collection(info) or not _valid_path(info.get("path")):
            self._diag.append("1A81:1202 MI_01 path/interface unverified; nothing sent")
            return None
        if not reports_proven(info):
            self._diag.append(
                "1A81:1202 Feature 0x06 (8B, in=0, out=0) unproven"
                + report_proof_summary(info, "feature", include_declared=True)
                + "; nothing sent"
            )
            return None
        return info

    def _query(self, info: dict) -> Optional[int]:
        dev = None
        opened = False
        level: Optional[int] = None
        try:
            try:
                dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
                dev.open_path(info["path"])
                opened = True
            except (OSError, ValueError, hid_guard.HidWriteBlockedError):
                self._diag.append("HID open failed; nothing sent")
                return None
            try:
                raw = dev.get_feature_report(REPORT_ID, REPORT_BYTES)
            except (OSError, ValueError, hid_guard.HidWriteBlockedError):
                self._diag.append("battery I/O failed")
                return None
            level = parse_reply(raw)
            if level is None:
                self._diag.append("no valid battery reply; no new reading")
            return level
        finally:
            if opened and dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            self._diag.append("HID backend unavailable")
            return []
        try:
            inventory = hidlist.enumerate(self.vid)
        except (OSError, ValueError):
            self._diag.append("enumeration failed; nothing sent")
            return []
        if not inventory:
            return []

        groups: Dict[tuple[str, int], List[dict]] = {}
        for info in inventory:
            if not _is_target_vid_pid(info):
                continue
            physical = info.get("physical_id")
            if not _valid_parent(physical):
                self._diag.append("physical parent unresolved; nothing sent")
                continue
            groups.setdefault((physical.casefold(), info["product_id"]), []).append(info)

        result: List[DeviceStatus] = []
        for (_phys_key, pid), infos in sorted(groups.items()):
            info = self._pick(infos)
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
                connection_known=False,
                charging_known=False,
                verification_level="C",
                unconfirmed=True,
                measured_at_utc=stamp,
                queried_at_utc=stamp,
            ))
        return result

    def diagnostics(self) -> List[str]:
        return list(self._diag)

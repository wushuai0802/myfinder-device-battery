"""Bloody / A4Tech R72 Pro Duo wireless mouse battery reader (1956:3064 / 1956:3031), Grade C.

Protocol established from USBPcap capture and hardware comparison against the
official Bloody wireless mouse software (80% match) contributed by @unmmx in PR #1994:
  - Write collection: unique FF02:0001 on the same USB physical parent, Feature report 0 (9 bytes):
      CMD_CACHED = 00 80 FF 00 00 00 00 00 80   (tail = 0xFF - sum(bytes[1..8]))
      CMD_DIRECT = 00 8B 00 00 00 00 00 00 74
  - Read collection (primary cached reply): unique FF01:0001 interrupt IN (8+ bytes):
      06 56 <pct> ...                           (pct in 0..100 at byte 2)
  - Fallback direct reply on FF02:0001 interrupt IN:
      8B <pct> ...                              (pct <= 1 means mouse not linked over 2.4G)

Hardened Clean-Room implementation: uses hid_guard.open_device(), hidlist.enumerate(VID),
strict physical parent & unique collection validation, 2-frame Feature allowlist in
engine/hid_guard.py (output write permanently forbidden), bounded reads, and privacy-safe
diagnostics. No configuration, pairing, reset, or firmware commands are ever sent.
"""
from __future__ import annotations

import math
import re
import time
from typing import Dict, List, Optional, Tuple

from battery_hid import clamp_timeout_ms
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x1956
PIDS: Dict[int, str] = {
    0x3064: "血手幽灵 R72 Pro Duo（充电基站）",
    0x3031: "血手幽灵 R72 Pro Duo",
}
WRITE_USAGE = (0xFF02, 0x0001)
READ_USAGE = (0xFF01, 0x0001)

FEATURE_BYTES = 9
MIN_INPUT_BYTES = 8
READ_BUF_BYTES = 65
MAX_DRAIN_READS = 32
MAX_WAIT_READS = 2048
CACHED_WAIT_S = 0.8
DIRECT_WAIT_S = 0.6

CMD_CACHED = bytes((0x00, 0x80, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x80))
CMD_DIRECT = bytes((0x00, 0x8B, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x74))
ALLOWED_FEATURE_FRAMES = frozenset({CMD_CACHED, CMD_DIRECT})

_USB_PARENT_RE = re.compile(
    r"pnp:usb\\vid_1956&pid_(?:3064|3031)(?:&rev_[0-9a-f]{4})?(?:&mi_[0-9a-f]{2})?\\[^\\\s\x00-\x1f]{1,256}",
    re.I | re.ASCII,
)
_HID_PATH_RE = re.compile(
    r"\\\\\?\\hid#vid_1956&pid_(?:3064|3031)(?:&[a-z0-9_]+)*#[^\\\s\x00-\x1f]{1,256}",
    re.I | re.ASCII,
)


def _valid_parent(physical: object) -> bool:
    return (
        isinstance(physical, str)
        and bool(physical)
        and not physical.casefold().startswith("collection:")
        and _USB_PARENT_RE.fullmatch(physical) is not None
    )


def _valid_path(path: object) -> Optional[bytes]:
    if isinstance(path, bytes):
        raw = path
    elif isinstance(path, str):
        raw = path.encode("utf-8", "strict")
    else:
        return None
    text = raw.decode("utf-8", "replace")
    if not text or "\x00" in text or len(text) > 1024 or _HID_PATH_RE.fullmatch(text) is None:
        return None
    return raw


def _usage(info: dict) -> Tuple[object, object]:
    return info.get("usage_page"), info.get("usage")


def parse_cached_reply(raw: object) -> Optional[int]:
    """Parse FF01:0001 cached reply `06 56 <pct> ...` -> 1..100 (0 falls back to direct), else None."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 3:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw[:3]):
            return None
    try:
        buf = bytes(raw[:3])
    except (TypeError, ValueError):
        return None
    if buf[0] != 0x06 or buf[1] != 0x56:
        return None
    level = buf[2]
    return level if 1 <= level <= 100 else None


def parse_direct_reply(raw: object) -> Optional[int]:
    """Parse FF02:0001 direct reply `8B <pct> ...` -> 0..100 (<=1 means unlinked), else None."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 2:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw[:2]):
            return None
    try:
        buf = bytes(raw[:2])
    except (TypeError, ValueError):
        return None
    if buf[0] != 0x8B:
        return None
    level = buf[1]
    return level if 0 <= level <= 100 else None


def _drain_nonblocking(dev) -> None:
    for _ in range(MAX_DRAIN_READS):
        try:
            frame = dev.read(READ_BUF_BYTES, 1)
        except (OSError, IOError, ValueError):
            return
        if not frame:
            return


def _close_quietly(dev, diag: List[str]) -> None:
    if dev is None:
        return
    try:
        dev.close()
    except OSError:
        diag.append("HID handle close failed")


class BloodyR72ProProvider(Provider):
    """Bloody R72 Pro Duo (1956:3064 / 1956:3031) guarded battery reader."""

    name = "bloody_r72pro"

    def __init__(self):
        self._diag: List[str] = []

    def diagnostics(self) -> List[str]:
        return list(self._diag[-6:])

    def _pick_pair(self, infos: List[dict]) -> Tuple[Optional[dict], Optional[dict]]:
        writers = [
            d for d in infos
            if isinstance(d, dict)
            and type(d.get("vendor_id")) is int and d["vendor_id"] == VID
            and type(d.get("product_id")) is int and d["product_id"] in PIDS
            and type(d.get("usage_page")) is int and type(d.get("usage")) is int
            and _usage(d) == WRITE_USAGE
            and _valid_path(d.get("path")) is not None
        ]
        if len(writers) != 1:
            self._diag.append("Bloody R72 FF02:0001 write collection missing or ambiguous: nothing sent")
            return None, None
        writer = writers[0]
        feat_len = writer.get("feature_report_length")
        if type(feat_len) is not int or feat_len != FEATURE_BYTES:
            self._diag.append("Bloody R72 Feature 00/9 length unproven: nothing sent")
            return None, None
        readers = [
            d for d in infos
            if isinstance(d, dict)
            and type(d.get("vendor_id")) is int and d["vendor_id"] == VID
            and type(d.get("product_id")) is int and d["product_id"] == writer["product_id"]
            and type(d.get("usage_page")) is int and type(d.get("usage")) is int
            and _usage(d) == READ_USAGE
            and _valid_path(d.get("path")) is not None
        ]
        if len(readers) > 1:
            self._diag.append("Bloody R72 FF01:0001 read collection ambiguous: nothing sent")
            return None, None
        reader = readers[0] if len(readers) == 1 else None
        if reader is not None:
            in_len = reader.get("input_report_length")
            if in_len is not None and (type(in_len) is not int or in_len < MIN_INPUT_BYTES):
                reader = None
        return writer, reader

    def _query_pair(self, writer: dict, reader: Optional[dict]) -> Tuple[Optional[int], Optional[str]]:
        w_dev = None
        r_dev = None
        w_path = _valid_path(writer["path"])
        if w_path is None:
            return None, None
        r_path = _valid_path(reader["path"]) if reader is not None else None
        try:
            w_dev = hid_guard.open_device(self.name)
            w_dev.open_path(w_path)
            if r_path is not None:
                r_dev = hid_guard.open_device(self.name)
                r_dev.open_path(r_path)
                _drain_nonblocking(r_dev)
                w_dev.send_feature_report(CMD_CACHED)
                start = time.monotonic()
                if math.isfinite(start):
                    deadline = start + CACHED_WAIT_S
                    for _ in range(MAX_WAIT_READS):
                        now = time.monotonic()
                        if not math.isfinite(now):
                            break
                        rem = deadline - now
                        if rem <= 0:
                            break
                        frame = r_dev.read(READ_BUF_BYTES, min(40, clamp_timeout_ms(rem, int(CACHED_WAIT_S * 1000))))
                        if not frame:
                            continue
                        level = parse_cached_reply(frame)
                        if level is not None:
                            return level, "cache"

            _drain_nonblocking(w_dev)
            w_dev.send_feature_report(CMD_DIRECT)
            start = time.monotonic()
            if math.isfinite(start):
                deadline = start + DIRECT_WAIT_S
                for _ in range(MAX_WAIT_READS):
                    now = time.monotonic()
                    if not math.isfinite(now):
                        break
                    rem = deadline - now
                    if rem <= 0:
                        break
                    frame = w_dev.read(READ_BUF_BYTES, min(40, clamp_timeout_ms(rem, int(DIRECT_WAIT_S * 1000))))
                    if not frame:
                        continue
                    level = parse_direct_reply(frame)
                    if level is not None:
                        return level, "direct"
            return None, None
        finally:
            _close_quietly(r_dev, self._diag)
            _close_quietly(w_dev, self._diag)

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        try:
            inventory = hidlist.enumerate(VID)
        except (OSError, ValueError):
            self._diag.append("enumeration failed: nothing sent")
            return []

        groups: Dict[str, List[dict]] = {}
        group_physical: Dict[str, str] = {}
        for info in inventory:
            if (not isinstance(info, dict)
                    or type(info.get("vendor_id")) is not int or info["vendor_id"] != VID
                    or type(info.get("product_id")) is not int or info["product_id"] not in PIDS):
                continue
            physical = info.get("physical_id")
            if not _valid_parent(physical):
                self._diag.append("Bloody R72 USB parent unresolved: nothing sent")
                continue
            key = physical.casefold()
            group_physical.setdefault(key, physical)
            groups.setdefault(key, []).append(info)

        statuses: List[DeviceStatus] = []
        for gkey, infos in groups.items():
            physical = group_physical[gkey]
            writer, reader = self._pick_pair(infos)
            if writer is None:
                continue
            pid = writer["product_id"]
            name = PIDS[pid]
            key = f"{self.name}:{pid:04x}"
            try:
                level, source = self._query_pair(writer, reader)
            except (OSError, IOError, ValueError, hid_guard.HidWriteBlockedError):
                self._diag.append("battery I/O failed; connection unknown")
                continue

            if level is None:
                self._diag.append("no valid battery reply; connection unknown")
                continue

            if source == "direct" and level <= 1:
                self._diag.append("direct reply <= 1; mouse unlinked")
                statuses.append(DeviceStatus(
                    key=key,
                    name=name,
                    level=None,
                    charging=False,
                    online=False,
                    source=self.name,
                    kind="mouse",
                    physical_id=physical,
                    connection_known=True,
                    charging_known=False,
                    level_unavailable=True,
                    source_quality="device_reply",
                    verification_level="C",
                ))
                continue

            statuses.append(DeviceStatus(
                key=key,
                name=name,
                level=level,
                charging=False,
                online=True,
                source=self.name,
                kind="mouse",
                physical_id=physical,
                connection_known=True,
                charging_known=False,
                source_quality="device_reply",
                verification_level="C",
            ))
        return statuses

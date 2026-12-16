"""Machenike L7 Mix (L7 Arctic) wireless mouse battery reader (248A:FF4C / 248A:FF4E), Grade C.

Clean-Room implementation from documented protocol facts (TaskbarVitals GPL-3.0,
`docs/machenike.md`, corroborated by `ferloom/Wireless-Device-Battery-Monitor`
`src/drivers/machenike.rs`; no third-party code copied):
  - Targets Telink VID `248A` strictly gated on product string containing `"l7 mix"`,
    native `pnp:usb` parent, exact interface (`MI_01` for `FF4C` receiver, `MI_02` for
    `FF4E` USB cable), collection `008C:0001`, and descriptor-proven Feature Report `0x51`
    with length in `21..65` bytes.
  - Read-only Feature exchange:
      SetFeature: `51 06 00 ...` (padded to proven `feature_report_length`)
      GetFeature(0x51): `51 06 .. .. 8A 24 4E FF .. .. <lk> <pct> <chg>`
        - `r[4:8] == 8A 24 4E FF` verifies mouse identity
        - `lk & 0x07`: `1` = receiver, `0` = cable; `lk & 0x08`: wireless link bit (receiver)
        - `pct` in `0..100`, `chg` in `0..1`
  - Uses `hid_guard.open_device()` with strict single-command Feature allowlist
    (Output `write()` permanently forbidden). Never sends configuration, DPI, pairing,
    or reset commands.
"""
from __future__ import annotations

import re
import time
from typing import Dict, List, Optional, Tuple

import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x248A
PIDS = {
    0xFF4E: "Machenike L7 Mix (USB)",
    0xFF4C: "Machenike L7 Mix",
}
CABLE_PID = 0xFF4E
RECEIVER_PID = 0xFF4C
IFACE_BY_PID = {
    CABLE_PID: 2,
    RECEIVER_PID: 1,
}
COLLECTION = (0x008C, 0x0001)
REPORT_ID = 0x51
CMD_STATE = 0x06
MIN_FEATURE_LEN = 21
MAX_FEATURE_LEN = 65
MOUSE_ID_BYTES = b"\x8a\x24\x4e\xff"
POLL_ATTEMPTS = 5
POLL_WAIT_S = 0.04

_USB_PARENT_RE = re.compile(
    r"pnp:usb\\vid_248a&pid_(?:ff4c|ff4e)(?:&rev_[0-9a-f]{4})?\\[^\\\s\x00-\x1f]{1,256}",
    re.I | re.ASCII,
)


def make_request(length: int) -> bytes:
    if type(length) is not int or not MIN_FEATURE_LEN <= length <= MAX_FEATURE_LEN:
        raise ValueError("invalid Machenike L7 Mix feature length")
    return bytes((REPORT_ID, CMD_STATE)) + bytes(length - 2)


def parse_reply(raw: object, *, cable: bool) -> Optional[Tuple[Optional[int], bool, bool]]:
    """Return `(level_or_none, charging, online)` for a Feature 0x51 reply, else None."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 13:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw[:13]):
            return None
    try:
        buf = bytes(raw[:13])
    except (TypeError, ValueError):
        return None
    if buf[0] != REPORT_ID or buf[1] != CMD_STATE:
        return None
    if buf[4:8] != MOUSE_ID_BYTES:
        return None
    expected_transport = 0 if cable else 1
    if (buf[10] & 0x07) != expected_transport:
        return None
    if not cable and (buf[10] & 0x08) == 0:
        return None, False, False
    level = buf[11]
    chg = buf[12]
    if not 0 <= level <= 100 or chg not in (0, 1):
        return None
    return level, bool(chg), True


def _valid_parent(physical: object) -> bool:
    return (
        isinstance(physical, str)
        and bool(physical)
        and not physical.casefold().startswith("collection:")
        and _USB_PARENT_RE.fullmatch(physical) is not None
    )


def _proven_feature_len(info: dict) -> Optional[int]:
    if not isinstance(info, dict):
        return None
    feat_len = info.get("feature_report_length")
    sizes = info.get("feature_report_sizes")
    if (
        type(feat_len) is not int
        or not MIN_FEATURE_LEN <= feat_len <= MAX_FEATURE_LEN
        or not isinstance(sizes, dict)
    ):
        return None
    rep_len = sizes.get(str(REPORT_ID))
    if type(rep_len) is not int or not MIN_FEATURE_LEN <= rep_len <= feat_len:
        return None
    return feat_len


def _valid_path(path: object) -> bool:
    return (
        isinstance(path, (bytes, str))
        and bool(path)
        and (b"\0" if isinstance(path, bytes) else "\0") not in path
    )


class MachenikeL7MixProvider(Provider):
    """Machenike L7 Mix (248A:FF4C / FF4E) guarded battery reader."""

    name = "machenike_l7mix"

    def __init__(self):
        self._diag: List[str] = []

    def diagnostics(self) -> List[str]:
        return list(self._diag[-6:])

    def _pick(self, infos: List[dict], pid: int) -> Optional[Tuple[dict, int]]:
        if type(pid) is not int or pid not in IFACE_BY_PID:
            return None
        want_iface = IFACE_BY_PID[pid]
        candidates = [
            d for d in infos
            if isinstance(d, dict)
            and type(d.get("vendor_id")) is int and d["vendor_id"] == VID
            and type(d.get("product_id")) is int and d["product_id"] == pid
            and type(d.get("interface_number")) is int and d["interface_number"] == want_iface
            and type(d.get("usage_page")) is int and type(d.get("usage")) is int
            and (d["usage_page"], d["usage"]) == COLLECTION
            and isinstance(d.get("product_string"), str)
            and "l7 mix" in d["product_string"].casefold()
            and _valid_path(d.get("path"))
            and _valid_parent(d.get("physical_id"))
        ]
        if len(candidates) != 1:
            return None
        info = candidates[0]
        feat_len = _proven_feature_len(info)
        if feat_len is None:
            self._diag.append("L7 Mix Feature 0x51 length unproven: nothing sent")
            return None
        return info, feat_len

    def _query(self, info: dict, feat_len: int, *, cable: bool) -> Optional[Tuple[Optional[int], bool, bool]]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
            dev.open_path(info["path"])
            req = make_request(feat_len)
            written = dev.send_feature_report(req)
            if type(written) is not int or written <= 0 or written < len(req):
                self._diag.append("short/failed Feature 0x51 write; no retry")
                return None
            for _ in range(POLL_ATTEMPTS):
                time.sleep(POLL_WAIT_S)
                raw = dev.get_feature_report(REPORT_ID, feat_len)
                parsed = parse_reply(raw, cable=cable)
                if parsed is not None:
                    return parsed
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        try:
            inventory = hidlist.enumerate(VID)
        except (OSError, ValueError):
            self._diag.append("enumeration failed: nothing sent")
            return []
        if not inventory:
            return []

        # Query USB cable first so one mouse stays one card even while plugged in.
        offline_status: Optional[DeviceStatus] = None
        for pid in (CABLE_PID, RECEIVER_PID):
            picked = self._pick(inventory, pid)
            if picked is None:
                continue
            info, feat_len = picked
            cable = pid == CABLE_PID
            try:
                reading = self._query(info, feat_len, cable=cable)
            except (OSError, IOError, ValueError, hid_guard.HidWriteBlockedError):
                self._diag.append("battery I/O failed; connection unknown")
                continue
            if reading is None:
                self._diag.append("no valid Feature 0x51 reply; connection unknown")
                continue
            level, charging, online = reading
            if online and level is not None:
                return [DeviceStatus(
                    key="machenike_l7mix:l7mix",
                    name="Machenike L7 Mix",
                    level=level,
                    charging=charging,
                    online=True,
                    source=self.name,
                    kind="mouse",
                    via="usb" if cable else "2.4g",
                    physical_id=info.get("physical_id") or "",
                    connection_known=True,
                    charging_known=True,
                    verification_level="C",
                )]
            if offline_status is None:
                offline_status = DeviceStatus(
                    key="machenike_l7mix:l7mix",
                    name="Machenike L7 Mix",
                    level=None,
                    charging=False,
                    online=False,
                    source=self.name,
                    kind="mouse",
                    via="2.4g",
                    physical_id=info.get("physical_id") or "",
                    connection_known=True,
                    charging_known=False,
                    level_unavailable=True,
                    verification_level="C",
                )
        return [offline_status] if offline_status is not None else []

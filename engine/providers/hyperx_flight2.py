"""HyperX Cloud Flight 2 Wireless (03F0:0AC1) passive zero-write battery reader (Grade C).

Protocol facts referenced cleanly from vigil-watt (docs/hardware/brands/hyperx-cf2.md)
and ferloom/Wireless-Device-Battery-Monitor (GPL-3.0, src/drivers/hyperx_flight2.rs;
no upstream code copied), corroborated by user diagnostics (#111, #612, #1421):
- Target: 03F0:0AC1, vendor collection FF90:FF00 (64-byte Input reports).
- Strictly read-only / zero writes: the dongle pushes state frames spontaneously
  and takes NO request. Keeps the HID handle open between polls so Windows queues
  pushed frames, draining them on each poll:
  * `FB 13 00 <LL>` or `51 02 <LL>`: battery percent `0..100`
  * `FB 09 <00|01>`: charging off / on
  * `FB 0A <00|01>`: headset off / on
  * `45 02 ...`: heartbeat frames (ignored)
Never calls write() or send_feature_report().
"""
from __future__ import annotations

from dataclasses import dataclass
from datetime import datetime, timezone
import time
from typing import Dict, List, Optional

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from hid_guard import open_device as open_hid_device
from topology import physical_groups
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x03F0
PIDS = {
    0x0AC1: "HyperX Cloud Flight 2 Wireless",
}
COLLECTION = (0xFF90, 0xFF00)
REPORT_LEN = 64
MAX_DRAIN = 256
FIRST_LISTEN_MS = 120


def _now_utc() -> str:
    return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")


@dataclass
class _HeadsetState:
    level: Optional[int] = None
    charging: bool = False
    charging_known: bool = False
    off: bool = False
    measured_at: Optional[str] = None


def apply_pushed_frame(state: _HeadsetState, raw: object, now_utc: Optional[str] = None) -> bool:
    """Fold one pushed 64-byte HID frame into `state`. Returns True if battery/power updated."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 3:
        return False
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return False
    buf = bytes(raw)
    if buf[0] == 0x45:
        return False
    if len(buf) >= 4 and buf[0] == 0xFB and buf[1] == 0x13 and buf[3] <= 100:
        state.level = buf[3]
        state.off = False
        state.measured_at = now_utc or _now_utc()
        return True
    if buf[0] == 0x51 and buf[1] == 0x02 and buf[2] <= 100:
        state.level = buf[2]
        state.off = False
        state.measured_at = now_utc or _now_utc()
        return True
    if buf[0] == 0xFB and buf[1] == 0x09 and buf[2] in (0, 1):
        state.charging = (buf[2] == 1)
        state.charging_known = True
        return True
    if buf[0] == 0xFB and buf[1] == 0x0A and buf[2] in (0, 1):
        state.off = (buf[2] == 0)
        return True
    return False


class HyperxFlight2Provider(Provider):
    name = "hyperx_flight2"

    def __init__(self):
        self._diag: List[str] = []
        self._handles: Dict[str, object] = {}
        self._paths: Dict[str, object] = {}
        self._states: Dict[str, _HeadsetState] = {}

    def _close_key(self, physical: str):
        dev = self._handles.pop(physical, None)
        self._paths.pop(physical, None)
        if dev is not None:
            try:
                dev.close()
            except OSError:
                self._diag.append("close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            infos = [d for d in hidlist.enumerate(VID) if d.get("product_id") in PIDS]
        except OSError as error:  # pragma: no cover
            self._diag.append(f"enumerate failed: {error}")
            return []
        groups = physical_groups(infos)
        for stale in list(self._handles):
            if stale not in groups:
                self._close_key(stale)
                self._states.pop(stale, None)

        out: List[DeviceStatus] = []
        for physical, group in groups.items():
            candidates = [
                d for d in group
                if (d.get("usage_page"), d.get("usage")) == COLLECTION
                and d.get("input_report_length") == REPORT_LEN
                and d.get("path")
            ]
            if len(candidates) != 1:
                self._diag.append("03F0:0AC1 FF90:FF00 64B collection not uniquely present")
                continue
            path = candidates[0]["path"]
            state = self._states.setdefault(physical, _HeadsetState())
            if self._paths.get(physical) != path:
                self._close_key(physical)
                dev = open_hid_device(self.name, allowed_paths=(path,))
                try:
                    dev.open_path(path)
                    self._handles[physical] = dev
                    self._paths[physical] = path
                except OSError as error:
                    self._diag.append(f"open failed: {error}")
                    continue
                # Brief initial listen on first open
                deadline = time.monotonic() + FIRST_LISTEN_MS / 1000
                for _ in range(16):
                    rem = deadline - time.monotonic()
                    if rem <= 0:
                        break
                    try:
                        raw = dev.read(REPORT_LEN, max(1, int(rem * 1000)))
                    except OSError:
                        self._close_key(physical)
                        break
                    if not raw:
                        break
                    apply_pushed_frame(state, raw)
            else:
                dev = self._handles[physical]
                for _ in range(MAX_DRAIN):
                    try:
                        raw = dev.read(REPORT_LEN, 1)
                    except OSError:
                        self._close_key(physical)
                        break
                    if not raw:
                        break
                    apply_pushed_frame(state, raw)

            if state.off:
                out.append(DeviceStatus(
                    f"hyperx_flight2:{physical}", PIDS[0x0AC1], None, False, False, self.name,
                    kind="headset", connection_known=True, charging_known=False,
                    physical_id=physical, verification_level="C", level_unavailable=True,
                ))
            elif state.level is not None:
                out.append(DeviceStatus(
                    f"hyperx_flight2:{physical}", PIDS[0x0AC1], state.level, state.charging, True,
                    self.name, kind="headset", measured_at_utc=state.measured_at,
                    connection_known=True, charging_known=state.charging_known,
                    physical_id=physical, verification_level="C",
                ))
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

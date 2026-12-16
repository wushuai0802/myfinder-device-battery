"""Sony INZONE Mouse-A (054C:0FAE wired / 054C:0FAF 2.4G dongle) battery reader, Grade C.

Clean-room protocol facts referenced from:
- patyhank/linzone-hub (MIT userspace & docs; GPL-2.0-only kernel DKMS module),
  commit d12fe2376193aecf9caec1a438369c75b1aa173a:
  * docs/INZONE_Hub_Technical_Reference.md (§1.2, §2.1-2.2, §3.1, §3.3, §7.6)
  * internal/protocol/kbm.go
  * kernel/hid-inzone-battery-dkms/hid_inzone_battery.c
- MyFinder Issue #2240 live Windows 10 HID diagnostic:
  * 054C:0FAE "INZONE Mouse-A" exposes FF00:0001 on MI_02
  * 054C:0FAF "INZONE Mouse-A" exposes FF90:FF00 on MI_02

Hardware & safety gates:
- Exact VID 0x054C and exact PIDs 0x0FAE (wired USB) / 0x0FAF (2.4G RF dongle).
  Bootloader PIDs (0x0FB1, 0x0FB2) and unrelated INZONE devices are excluded.
- Interface MI_02 (`interface_number == 2`), exact vendor collection (`FF00:0001` for
  0x0FAE, `FF90:FF00` for 0x0FAF), resolved USB parent (`pnp:usb\\vid_054c&pid_...`),
  and proven unnumbered 65-byte Report 0x00 Input/Output pair (`{"0": 65}`).
- Strictly read-only Sony Protocol A GET queries (`0xA0`) zero-padded to 65 bytes:
  * 0x03A0 (`00 A0 03 00 00...`): wireless RF status on 0x0FAF (`0xCC`=online, `0xDD`=offline)
  * 0x04A0 (`00 A0 04 00 00...`): coarse 4-step battery (`0`->10%, `1`->40%, `2`->70%, `3`->100%)
  * 0x09A0 (`00 A0 09 00 00...`): charge status (`0`=not charging, `1`=charging)
- Never emits Protocol A SET (`0x20`), calibration, or reset commands.
"""
from __future__ import annotations

from datetime import datetime, timezone
import math
import re
import time
from typing import Dict, List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import clamp_timeout_ms, report_proof_summary
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x054C
WIRED_PID = 0x0FAE
DONGLE_PID = 0x0FAF
PIDS = {
    WIRED_PID: "Sony INZONE Mouse-A",
    DONGLE_PID: "Sony INZONE Mouse-A",
}
INTERFACE = 2
COLLECTION_BY_PID = {
    WIRED_PID: (0xFF00, 0x0001),
    DONGLE_PID: (0xFF90, 0xFF00),
}
REPORT_ID = 0x00
REPORT_BYTES = 65
PAYLOAD_BYTES = 64

CMD_GET = 0xA0
INDEX_WIRELESS_STATUS = 0x03
INDEX_BATTERY = 0x04
INDEX_CHARGE_STATUS = 0x09
ALLOWED_GET_INDICES = frozenset({
    INDEX_WIRELESS_STATUS,
    INDEX_BATTERY,
    INDEX_CHARGE_STATUS,
})

RF_CONNECTED = 0xCC
RF_DISCONNECTED = 0xDD
BATTERY_LEVEL_TO_PERCENT = {
    0: 10,
    1: 40,
    2: 70,
    3: 100,
}

READ_TIMEOUT_MS = 800
MAX_READS = 16
MAX_DRAIN = 32


def make_request(index: int) -> bytes:
    """Build a 65-byte unnumbered Report 0x00 read-only Sony Protocol A GET packet."""
    if type(index) is not int or index not in ALLOWED_GET_INDICES:
        raise ValueError(f"unsupported read-only Sony Protocol A GET index: {index!r}")
    return bytes((REPORT_ID, CMD_GET, index, 0x00, 0x00)) + bytes(REPORT_BYTES - 5)


REQUEST_WIRELESS_STATUS = make_request(INDEX_WIRELESS_STATUS)
REQUEST_BATTERY = make_request(INDEX_BATTERY)
REQUEST_CHARGE_STATUS = make_request(INDEX_CHARGE_STATUS)
ALLOWED_REQUESTS = frozenset({
    REQUEST_WIRELESS_STATUS,
    REQUEST_BATTERY,
    REQUEST_CHARGE_STATUS,
})

_USB_PARENT_RE = {
    pid: re.compile(
        rf"pnp:usb\\vid_054c&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?\\[^\\/\s\x00-\x1f]+",
        re.I | re.ASCII,
    )
    for pid in PIDS
}


def _valid_parent(physical: object, pid: int) -> bool:
    pattern = _USB_PARENT_RE.get(pid)
    if pattern is None or not isinstance(physical, str) or not physical:
        return False
    if physical.casefold().startswith("collection:"):
        return False
    return pattern.fullmatch(physical) is not None


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path
    if isinstance(path, str):
        return bool(path) and "\x00" not in path
    return False


def matches_collection(info: object) -> bool:
    """True only for Sony INZONE Mouse-A MI_02 vendor control collections."""
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    if type(vid) is not int or vid != VID or type(pid) is not int:
        return False
    expected_collection = COLLECTION_BY_PID.get(pid)
    if expected_collection is None:
        return False
    iface = info.get("interface_number")
    upage = info.get("usage_page")
    usage = info.get("usage")
    return (
        type(iface) is int
        and iface == INTERFACE
        and type(upage) is int
        and type(usage) is int
        and (upage, usage) == expected_collection
    )


def reports_proven(info: object) -> bool:
    """True only when unnumbered Report 0x00 (65B Input & Output) is proven."""
    if not isinstance(info, dict):
        return False
    inp = info.get("input_report_length")
    out = info.get("output_report_length")
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    expected_sizes = {str(REPORT_ID): REPORT_BYTES}
    return (
        type(inp) is int
        and type(out) is int
        and inp == REPORT_BYTES
        and out == REPORT_BYTES
        and in_sizes == expected_sizes
        and out_sizes == expected_sizes
    )


def _extract_payload(raw: object, expected_index: int) -> Optional[bytes]:
    """Normalize a 64B (ID stripped) or 65B (Report ID 0x00 prefixed) Protocol A GET reply."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)):
        return None
    if isinstance(raw, (bytes, bytearray)):
        buf = bytes(raw)
    else:
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
        buf = bytes(raw)
    if len(buf) == PAYLOAD_BYTES:
        payload = buf
    elif len(buf) == REPORT_BYTES and buf[0] == REPORT_ID:
        payload = buf[1:]
    else:
        return None
    # Payload layout: [cmd=0xA0, index, packet, length>=1, data...]
    # Requiring length >= 1 also rejects echoed GET requests (length == 0).
    if payload[0] != CMD_GET or payload[1] != expected_index:
        return None
    if not 1 <= payload[3] <= PAYLOAD_BYTES - 4:
        return None
    return payload


def parse_wireless_status(raw: object) -> Optional[bool]:
    """Decode GET_WIRELESS_MOUSE_STATUS (0x03A0) -> True (0xCC) / False (0xDD) / None."""
    payload = _extract_payload(raw, INDEX_WIRELESS_STATUS)
    if payload is None:
        return None
    state = payload[4]
    if state == RF_CONNECTED:
        return True
    if state == RF_DISCONNECTED:
        return False
    return None


def parse_battery_level(raw: object) -> Optional[int]:
    """Decode GET_CURRENT_BATTERY_INFO (0x04A0) -> 10 / 40 / 70 / 100 or None."""
    payload = _extract_payload(raw, INDEX_BATTERY)
    if payload is None:
        return None
    return BATTERY_LEVEL_TO_PERCENT.get(payload[4])


def parse_charge_status(raw: object) -> Optional[bool]:
    """Decode GET_CHARGE_STATUS (0x09A0) -> True (1) / False (0) / None."""
    payload = _extract_payload(raw, INDEX_CHARGE_STATUS)
    if payload is None:
        return None
    state = payload[4]
    if state == 0:
        return False
    if state == 1:
        return True
    return None


class SonyInzoneMouseProvider(Provider):
    """Sony INZONE Mouse-A (054C:0FAE / 054C:0FAF) guarded battery reader."""

    name = "sony_inzone_mouse"
    vid = VID
    pids = PIDS
    kind = "mouse"

    def __init__(self):
        self._diag: List[str] = []

    def diagnostics(self) -> List[str]:
        return list(self._diag[-6:])

    def _exchange(self, dev, request: bytes, parser, label: str) -> Tuple[bool, object]:
        written = dev.write(request)
        if type(written) is not int or written <= 0 or written < REPORT_BYTES:
            self._diag.append(f"Sony INZONE Mouse-A short/failed {label} write; no retry")
            return False, None
        start = time.monotonic()
        if not math.isfinite(start):
            return True, None
        deadline = start + READ_TIMEOUT_MS / 1000.0
        for _ in range(MAX_READS):
            now = time.monotonic()
            if not math.isfinite(now):
                break
            remaining = deadline - now
            if remaining <= 0:
                break
            reply = dev.read(REPORT_BYTES, clamp_timeout_ms(remaining, READ_TIMEOUT_MS))
            if not reply:
                break
            parsed = parser(reply)
            if parsed is not None:
                return True, parsed
        return True, None

    def _query(self, path, pid: int) -> Optional[Tuple[bool, Optional[int], bool, bool]]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            for _ in range(MAX_DRAIN):
                if not dev.read(REPORT_BYTES, 1):
                    break

            if pid == DONGLE_PID:
                sent_rf, rf_online = self._exchange(
                    dev, REQUEST_WIRELESS_STATUS, parse_wireless_status, "wireless status query"
                )
                if not sent_rf:
                    return None
                if rf_online is None:
                    self._diag.append("Sony INZONE Mouse-A no valid wireless status reply within timeout")
                    return None
                if rf_online is False:
                    return False, None, False, False

            sent_bat, level = self._exchange(
                dev, REQUEST_BATTERY, parse_battery_level, "battery query"
            )
            if not sent_bat:
                return None
            if level is None:
                self._diag.append("Sony INZONE Mouse-A no valid battery reply within timeout")
                return None

            sent_chg, charging = self._exchange(
                dev, REQUEST_CHARGE_STATUS, parse_charge_status, "charge status query"
            )
            if sent_chg and isinstance(charging, bool):
                return True, level, charging, True
            return True, level, False, False
        except (OSError, ValueError, hid_guard.HidWriteBlockedError):
            self._diag.append("Sony INZONE Mouse-A battery I/O failed")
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
            self._diag.append("Sony INZONE Mouse-A enumeration failed: nothing sent")
            return []
        if not inventory:
            return []

        groups: Dict[Tuple[str, int], List[dict]] = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            pid = info["product_id"]
            physical = info.get("physical_id")
            if not _valid_parent(physical, pid):
                self._diag.append("Sony INZONE Mouse-A USB parent unresolved: nothing sent")
                continue
            groups.setdefault((physical.casefold(), pid), []).append(info)

        out: List[DeviceStatus] = []
        for (_phys_key, pid), candidates in sorted(groups.items()):
            if len(candidates) != 1 or not _valid_path(candidates[0].get("path")):
                self._diag.append("Sony INZONE Mouse-A MI_02 collection missing or ambiguous: nothing sent")
                continue
            info = candidates[0]
            if not reports_proven(info):
                self._diag.append(
                    "Sony INZONE Mouse-A Report 0x00 (65B) unproven"
                    + report_proof_summary(info, "input", include_declared=False)
                    + report_proof_summary(info, "output", include_declared=True)
                    + "; nothing sent"
                )
                continue
            reading = self._query(info["path"], pid)
            if reading is None:
                continue
            online, level, charging, charging_known = reading
            physical = info["physical_id"]
            now = datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")
            if not online:
                out.append(DeviceStatus(
                    key=f"{self.name}:{physical}",
                    name=PIDS[pid],
                    level=None,
                    charging=False,
                    online=False,
                    source=self.name,
                    kind=self.kind,
                    wake_on_input=True,
                    physical_id=physical,
                    connection_known=True,
                    charging_known=False,
                    verification_level="C",
                    level_unavailable=True,
                    unconfirmed=True,
                    queried_at_utc=now,
                ))
                continue
            out.append(DeviceStatus(
                key=f"{self.name}:{physical}",
                name=PIDS[pid],
                level=level,
                charging=charging,
                online=True,
                source=self.name,
                approx=f"约 {level}%（4 档估算）",
                kind=self.kind,
                wake_on_input=(pid == DONGLE_PID),
                physical_id=physical,
                connection_known=True,
                charging_known=charging_known,
                verification_level="C",
                unconfirmed=True,
                measured_at_utc=now,
                queried_at_utc=now,
            ))
        return out

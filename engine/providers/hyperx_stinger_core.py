"""Grade-C HyperX Cloud Stinger Core Wireless DTS battery reader over FF00:0001.

Protocol derived from MIT-licensed davidsantanaalves/HyperBatteryMonitor
@ 999d40bc1502d6e932c5c3df4e6a32d5f00c7158 (Devices/CloudStingerCoreWirelessDevice.cs):
- Kingston original 0951:170B
- HP revision 03F0:0A93 (HyperBatteryMonitor PR #6)
- HP revision 03F0:0A8E (HyperBatteryMonitor PR #16; also observed in MyFinder user report)

Only opens the proven FF00:0001 vendor collection with Feature report 0xFF (255)
in [32..128] bytes (never opens FFC0:0001 mic/mute or 000C:0001 consumer control).
Sends only the read-only connection check and battery voltage Feature queries.
"""
from __future__ import annotations

import math
import re
import time
from typing import List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import report_proof_summary
from rate_gate import ReceiverRateGate
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

HP_VID = 0x03F0
KINGSTON_VID = 0x0951
PIDS = {
    (HP_VID, 0x0A8E): "HyperX Cloud Stinger Core Wireless DTS",
    (HP_VID, 0x0A93): "HyperX Cloud Stinger Core Wireless DTS",
    (HP_VID, 0x0B93): "HyperX Cloud Stinger Core Wireless",
    (KINGSTON_VID, 0x170B): "HyperX Cloud Stinger Core Wireless DTS",
    (KINGSTON_VID, 0x1713): "HyperX Cloud Stinger Core Wireless",
    (KINGSTON_VID, 0x173F): "HyperX Cloud Core Wireless",
    (KINGSTON_VID, 0x1740): "HyperX Cloud Core Wireless",
}
CLOUD_CORE_PIDS = frozenset({0x173F, 0x1740})
# PlayStation / HP Stinger Core receivers can hand back stale Feature 0xFF
# reports and require the retrying FF 12 05 read (HyperBatteryMonitor / ferloom).
PS_RETRY_PIDS = frozenset({0x0A8E, 0x0A93, 0x0B93, 0x1713})
COLLECTION = (0xFF00, 0x0001)
REPORT_ID = 0xFF
MIN_FEATURE_LEN = 32
MAX_FEATURE_LEN = 128

POLL_WAIT_S = 0.02
CLOUD_CORE_WAIT_S = 0.015
CLOUD_CORE_MAX_READS = 4
HP_MAX_READS = 10
KINGSTON_MAX_READS = 6

MIN_VALID_MV = 2500
MAX_VALID_MV = 5000

CONNECTION_PREFIX = bytes((
    0xFF, 0x07, 0x00, 0xFD, 0x04, 0x00, 0x00, 0x02,
    0x82, 0x03, 0x05, 0x29, 0x0F, 0x00, 0x00, 0x03,
    0x68, 0x10, 0x00, 0x00,
))
BATTERY_PREFIX = bytes((
    0xFF, 0x07, 0x00, 0xFD, 0x04, 0x0C, 0xF1, 0x02,
    0x01, 0x04, 0xF0, 0x0C,
))

# Piecewise-linear 10%-knot mV curves from HyperBatteryMonitor (MIT).
CHARGING_MV = (
    3400.0, 3830.9, 3870.7, 3916.2, 3929.9, 3945.6,
    3967.4, 4000.0, 4049.7, 4090.0, 4130.0,
)
DISCHARGING_MV = (
    3517.4, 3650.8, 3699.8, 3738.1, 3763.3, 3784.7,
    3838.1, 3905.2, 3954.2, 4042.3, 4120.5,
)


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path
    if isinstance(path, str):
        return bool(path.strip()) and "\x00" not in path
    return False


def _valid_parent(physical: object, vid: object, pid: object) -> bool:
    if (type(vid) is not int or type(pid) is not int
            or not isinstance(physical, str) or not physical
            or physical.casefold().startswith("collection:")):
        return False
    return re.fullmatch(
        rf"pnp:usb\\vid_{vid:04x}&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?\\[^\\\s\x00-\x1f]{{1,256}}",
        physical,
        re.I | re.ASCII,
    ) is not None


def _valid_bytes(raw: object, expected_length: int) -> bool:
    if (not isinstance(raw, (bytes, bytearray, list, tuple))
            or len(raw) != expected_length):
        return False
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return False
    return True


def make_request(prefix: bytes, report_length: int) -> bytes:
    if (type(report_length) is not int
            or not MIN_FEATURE_LEN <= report_length <= MAX_FEATURE_LEN
            or len(prefix) > report_length):
        raise ValueError("invalid Stinger Core feature report length")
    return bytes(prefix) + bytes(report_length - len(prefix))


def voltage_to_percent(millivolts: int, table: Tuple[float, ...]) -> int:
    if millivolts <= table[0]:
        return 0
    if millivolts >= table[-1]:
        return 100
    for idx in range(len(table) - 1):
        low, high = table[idx], table[idx + 1]
        if low <= millivolts <= high:
            span = high - low
            frac = 0.0 if span <= 0 else (millivolts - low) / span
            pct = int(math.floor(idx * 10 + frac * 10.0))
            return max(0, min(100, pct))
    return 100


def is_stale_hp_connection_reply(raw: object, expected_length: int) -> bool:
    return (
        _valid_bytes(raw, expected_length)
        and raw[0] == REPORT_ID
        and raw[1] == 0x01
        and raw[2] == 0x00
    )


def parse_connection_reply(raw: object, expected_length: int) -> Optional[bool]:
    if not _valid_bytes(raw, expected_length):
        return None
    if raw[0] != REPORT_ID or not any(raw[1:]):
        return None
    if bytes(raw[:len(CONNECTION_PREFIX)]) == CONNECTION_PREFIX:
        return None
    # Reject stale HP frames and battery-shaped replies that cannot answer connection state.
    if (raw[1] == 0x01 and raw[2] == 0x00) or (raw[1] == 0x12 and raw[2] == 0x05):
        return None
    if raw[11] == 0x01:
        return True
    if raw[11] == 0x00:
        return False
    return None


def parse_battery_reply(
    raw: object,
    expected_length: int,
    *,
    require_hp_header: bool = False,
) -> Optional[Tuple[int, bool, str]]:
    if not _valid_bytes(raw, expected_length):
        return None
    if raw[0] != REPORT_ID or not any(raw[1:]):
        return None
    if bytes(raw[:len(BATTERY_PREFIX)]) == BATTERY_PREFIX:
        return None
    if require_hp_header and (raw[1] != 0x12 or raw[2] != 0x05):
        return None
    state_code = raw[9]
    if state_code == 0x06:
        return 100, False, ""
    if state_code not in (0x03, 0x05):
        return None
    mv = int.from_bytes(bytes((raw[11], raw[12])), "little", signed=True)
    if not MIN_VALID_MV <= mv <= MAX_VALID_MV:
        return None
    charging = state_code == 0x05
    level = voltage_to_percent(mv, CHARGING_MV if charging else DISCHARGING_MV)
    return level, charging, f"about {level}%"


def parse_cloud_core_reply(
    raw: object,
    expected_length: int,
) -> Optional[Tuple[Optional[int], bool, str]]:
    """Parse Kingston Cloud Core Wireless (0951:173F/1740) Avnera voltage reply.

    Returns (level, False, approx), or (None, False, "offline") on mv==0, or None if not a reply.
    """
    if not _valid_bytes(raw, expected_length):
        return None
    if raw[0] != REPORT_ID or raw[1] != 0x12 or raw[3] != 0xFE:
        return None
    if bytes(raw[:len(BATTERY_PREFIX)]) == BATTERY_PREFIX:
        return None
    mv = int.from_bytes(bytes((raw[11], raw[12])), "little")
    if mv == 0:
        return None, False, "offline"
    if not MIN_VALID_MV <= mv <= MAX_VALID_MV:
        return None
    level = voltage_to_percent(mv, DISCHARGING_MV)
    return level, False, f"about {level}%"


class HyperXStingerCoreProvider(Provider):
    name = "hyperx_stinger_core"
    collection = COLLECTION

    def __init__(self, *, rate_gate: Optional[ReceiverRateGate] = None):
        self._diag: List[str] = []
        self._gate = rate_gate if rate_gate is not None else ReceiverRateGate()

    def _pick(self, physical: str, vid: int, pid: int, infos: List[dict]) -> Optional[dict]:
        candidates = [
            d for d in infos
            if isinstance(d, dict)
            and type(d.get("vendor_id")) is int and type(d.get("product_id")) is int
            and (d["vendor_id"], d["product_id"]) == (vid, pid)
            and type(d.get("usage_page")) is int and type(d.get("usage")) is int
            and (d["usage_page"], d["usage"]) == self.collection
        ]
        if len(candidates) != 1 or not _valid_path(candidates[0].get("path")):
            self._diag.append("Stinger Core FF00:0001 collection missing or ambiguous: nothing sent")
            return None
        info = candidates[0]
        if not _valid_parent(physical, vid, pid):
            self._diag.append("Stinger Core USB parent unproven: nothing sent")
            return None
        feat_len = info.get("feature_report_length")
        feat_sizes = info.get("feature_report_sizes")
        feat_id_len = feat_sizes.get(str(REPORT_ID)) if isinstance(feat_sizes, dict) else None
        if (type(feat_len) is not int
                or not MIN_FEATURE_LEN <= feat_len <= MAX_FEATURE_LEN
                or not isinstance(feat_sizes, dict)
                or type(feat_id_len) is not int
                or feat_id_len != feat_len):
            self._diag.append(
                "Stinger Core feature report FF length unproven"
                + report_proof_summary(info, "feature", include_declared=True)
                + ": nothing sent"
            )
            return None
        return info

    def _query(self, dev, info: dict) -> Optional[Tuple[int, bool, str]]:
        vid = info["vendor_id"]
        pid = info["product_id"]
        feat_len = info["feature_report_length"]
        if vid == KINGSTON_VID and pid in CLOUD_CORE_PIDS:
            batt_req = make_request(BATTERY_PREFIX, feat_len)
            wrote = dev.send_feature_report(batt_req)
            if type(wrote) is not int or wrote <= 0 or wrote < len(batt_req):
                self._diag.append("Stinger Core battery query write short/failed; no retry")
                return None
            saw_offline = False
            for _ in range(CLOUD_CORE_MAX_READS):
                time.sleep(CLOUD_CORE_WAIT_S)
                raw = dev.get_feature_report(REPORT_ID, feat_len)
                parsed = parse_cloud_core_reply(raw, feat_len)
                if parsed is not None:
                    if parsed[0] is None:
                        saw_offline = True
                        continue
                    return parsed
            if saw_offline:
                self._diag.append("Stinger Core headset disconnected/off; no battery query sent")
            else:
                self._diag.append("Stinger Core no valid battery reply within read budget")
            return None

        is_hp = vid == HP_VID or pid in PS_RETRY_PIDS
        max_reads = HP_MAX_READS if is_hp else KINGSTON_MAX_READS

        conn_req = make_request(CONNECTION_PREFIX, feat_len)
        wrote_conn = dev.send_feature_report(conn_req)
        if type(wrote_conn) is not int or wrote_conn <= 0 or wrote_conn < len(conn_req):
            self._diag.append("Stinger Core connection query write short/failed; no retry")
            return None

        conn_raw = None
        for _ in range(max_reads):
            time.sleep(POLL_WAIT_S)
            raw = dev.get_feature_report(REPORT_ID, feat_len)
            if not _valid_bytes(raw, feat_len):
                continue
            # Skip echoed requests and stale `FF 01 00` frames rejected by parse_connection_reply()
            # on both HP and Kingston firmware revisions within the read budget.
            if bytes(raw[:len(CONNECTION_PREFIX)]) == CONNECTION_PREFIX or is_stale_hp_connection_reply(raw, feat_len):
                continue
            conn_raw = raw
            break

        connected = parse_connection_reply(conn_raw, feat_len)
        if connected is None:
            self._diag.append("Stinger Core connection reply invalid or timed out")
            return None
        if not connected:
            self._diag.append("Stinger Core headset disconnected/off; no battery query sent")
            return None

        batt_req = make_request(BATTERY_PREFIX, feat_len)
        wrote_batt = dev.send_feature_report(batt_req)
        if type(wrote_batt) is not int or wrote_batt <= 0 or wrote_batt < len(batt_req):
            self._diag.append("Stinger Core battery query write short/failed; no retry")
            return None

        for _ in range(max_reads):
            time.sleep(POLL_WAIT_S)
            raw = dev.get_feature_report(REPORT_ID, feat_len)
            parsed = parse_battery_reply(raw, feat_len, require_hp_header=is_hp)
            if parsed is not None:
                return parsed

        self._diag.append("Stinger Core no valid battery reply within read budget")
        return None

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        inventory = []
        for vid in (HP_VID, KINGSTON_VID):
            try:
                inventory.extend(hidlist.enumerate(vid) or ())
            except OSError:
                self._diag.append("Stinger Core enumeration failed: nothing sent")
                return []

        groups = {}
        for info in inventory:
            if not isinstance(info, dict):
                continue
            vid_val = info.get("vendor_id")
            pid_val = info.get("product_id")
            if type(vid_val) is not int or type(pid_val) is not int:
                continue
            pair = (vid_val, pid_val)
            if pair not in PIDS:
                continue
            physical = info.get("physical_id", "")
            if not _valid_parent(physical, pair[0], pair[1]):
                self._diag.append("Stinger Core USB parent unproven: nothing sent")
                continue
            groups.setdefault((physical.casefold(), pair[0], pair[1]), []).append(info)

        result = []
        for (phys_key, vid, pid), infos in groups.items():
            physical = infos[0]["physical_id"]
            info = self._pick(physical, vid, pid, infos)
            if info is None:
                continue
            allowed, cached = self._gate.should_query(phys_key)
            if not allowed:
                self._diag.append("Stinger Core rate-gated; reusing cached state")
                if cached is not None:
                    result.append(cached)
                continue
            dev = None
            fresh = None
            try:
                dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
                dev.open_path(info["path"])
                reading = self._query(dev, info)
                if reading is not None:
                    level, charging, approx = reading
                    fresh = DeviceStatus(
                        f"{self.name}:{physical}",
                        PIDS[(vid, pid)],
                        level,
                        charging,
                        True,
                        self.name,
                        approx=approx,
                        kind="headset",
                        physical_id=physical,
                        connection_known=True,
                        charging_known=not (vid == KINGSTON_VID and pid in CLOUD_CORE_PIDS),
                        verification_level="C",
                    )
            except (OSError, ValueError, hid_guard.HidWriteBlockedError):
                self._diag.append("Stinger Core battery I/O failed; connection unknown")
            finally:
                if dev is not None:
                    try:
                        dev.close()
                    except (OSError, ValueError):
                        self._diag.append("HID handle close failed")
            off = (
                DeviceStatus(
                    f"{self.name}:{physical}",
                    PIDS[(vid, pid)],
                    None,
                    False,
                    False,
                    self.name,
                    kind="headset",
                    physical_id=physical,
                    connection_known=True,
                    charging_known=False,
                    level_unavailable=True,
                    verification_level="C",
                )
                if self._gate.has_good_reading(phys_key)
                else None
            )
            shown = self._gate.record_result(phys_key, fresh, off=off)
            if shown is not None:
                result.append(shown)
        return result

    def diagnostics(self) -> List[str]:
        return list(self._diag)

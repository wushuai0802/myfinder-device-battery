"""Passive zero-write Black Shark JoyBuds Plus (Jieli 3654:4255) BLE battery reader.

When the 2.4G receiver (USB VID 0x3654, PID 0x4255) is connected, the HID custom
collection does not expose battery percentages. Instead, the earbuds broadcast a
passive BLE manufacturer-data advertisement (Company ID 0x05D6):

    00 01 00 00 19 20 | <6-byte identity> | 02 | <L> <R> <C> | ...

Hardware evidence reported in Issue #3493 (Grade C pending broader validation):
- Older firmware reported plain percentages (e.g. 5C 5E 4D = 92/94/77%).
- Newer firmware sets bit 7 on charging units (e.g. E4 E4 2C = 100/100/44% with
  both buds charging in case).
- Masks each byte with 0x7F; rejects frames where any masked value > 100; treats
  0 as unknown (None) for that slot and discards frames where all three are unknown.
- Reuses airpods_ble's in-process WinRT passive COM watcher (zero subprocess/EXE).
- Zero writes, zero pairing, zero hardcoded personal device identity.
"""
from __future__ import annotations

from dataclasses import dataclass
from datetime import datetime, timezone
import math
import threading
import time
from typing import Callable, Dict, List, Optional, Tuple

from topology import physical_groups
from . import airpods_ble, hidlist
from .base import DeviceStatus, Provider

VID = 0x3654
PIDS: Dict[int, str] = {
    0x4255: "Black Shark JoyBuds Plus",
}
COMPANY_ID = 0x05D6
HEADER_PREFIX = b"\x00\x01\x00\x00\x19\x20"
RECORD_TYPE = 0x02
MIN_PAYLOAD_LEN = 16
MAX_PAYLOAD_LEN = 64

SCAN_DURATION_SECONDS = 1.8
SCAN_MIN_INTERVAL_SECONDS = 15.0
FRESH_SECONDS = 90.0
DROP_SECONDS = 300.0
MIN_RSSI = -75
RSSI_SPREAD = 15
SCAN_FAILURE_BACKOFF_SECONDS = 60.0
MAX_IDENTITIES = 32


@dataclass(frozen=True)
class JoyBudsAdvert:
    identity: bytes
    left: Optional[int]
    right: Optional[int]
    case: Optional[int]
    left_charging: bool
    right_charging: bool
    case_charging: bool
    rssi: int = -127
    observed_at: float = 0.0
    observed_utc: Optional[str] = None


def _utc_iso(ts: Optional[float] = None) -> Optional[str]:
    if ts is None:
        return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")
    if not isinstance(ts, (int, float)) or isinstance(ts, bool) or not math.isfinite(ts):
        return None
    try:
        return datetime.fromtimestamp(ts, tz=timezone.utc).isoformat().replace("+00:00", "Z")
    except (OSError, OverflowError, ValueError):
        return None


def _decode_slot(raw: int) -> Tuple[Optional[int], bool, bool]:
    """Decode one battery byte -> (level_or_none, charging, valid)."""
    if type(raw) is not int or not 0 <= raw <= 255:
        return None, False, False
    val = raw & 0x7F
    if val > 100:
        return None, False, False
    if val == 0:
        return None, False, True
    return val, bool(raw & 0x80), True


def parse_joybuds_advert(
    data: bytes,
    *,
    rssi: int = -127,
    observed_at: float = 0.0,
    observed_utc: Optional[str] = None,
) -> Optional[JoyBudsAdvert]:
    """Parse one passive 0x05D6 manufacturer-data payload for JoyBuds Plus."""
    if not isinstance(data, (bytes, bytearray)) or len(data) < MIN_PAYLOAD_LEN:
        return None
    payload = bytes(data)
    if payload[:6] != HEADER_PREFIX or payload[12] != RECORD_TYPE:
        return None
    left, left_chg, left_ok = _decode_slot(payload[13])
    right, right_chg, right_ok = _decode_slot(payload[14])
    case, case_chg, case_ok = _decode_slot(payload[15])
    if not (left_ok and right_ok and case_ok):
        return None
    if left is None and right is None and case is None:
        return None
    return JoyBudsAdvert(
        identity=payload[6:12],
        left=left,
        right=right,
        case=case,
        left_charging=left_chg,
        right_charging=right_chg,
        case_charging=case_chg,
        rssi=rssi,
        observed_at=observed_at,
        observed_utc=observed_utc,
    )


def summarize_joybuds_top_level(advert: JoyBudsAdvert) -> Tuple[Optional[int], bool, dict]:
    """Compute Contract B buds payload and backward-compatible top-level percent/charging."""
    buds = {
        "left": advert.left,
        "right": advert.right,
        "case": advert.case,
        "leftCharging": bool(advert.left_charging and advert.left is not None),
        "rightCharging": bool(advert.right_charging and advert.right is not None),
        "caseCharging": bool(advert.case_charging and advert.case is not None),
        "leftInCase": False,
        "rightInCase": False,
    }
    bud_levels: List[Tuple[int, bool]] = []
    if advert.left is not None:
        bud_levels.append((advert.left, buds["leftCharging"]))
    if advert.right is not None:
        bud_levels.append((advert.right, buds["rightCharging"]))
    if bud_levels:
        level, charging = min(bud_levels, key=lambda pair: pair[0])
        return level, charging, buds
    if advert.case is not None:
        return advert.case, buds["caseCharging"], buds
    return None, False, buds


def _default_advert_scanner() -> List[Tuple[int, int, bytes]]:
    return airpods_ble.scan_manufacturer_ble_adverts_windows(
        COMPANY_ID,
        MIN_PAYLOAD_LEN,
        MAX_PAYLOAD_LEN,
        timeout_s=5.0,
        duration_s=SCAN_DURATION_SECONDS,
    )


class BlackSharkJoyBudsBleProvider(Provider):
    """Pure passive BLE advertisement battery reader for Black Shark JoyBuds Plus."""

    name = "blackshark_joybuds_ble"

    def __init__(
        self,
        *,
        hid_probe: Optional[Callable[[int], List[dict]]] = None,
        advert_scanner: Optional[Callable[[], List[Tuple[int, int, bytes]]]] = None,
        clock: Callable[[], float] = time.monotonic,
        wall_clock: Callable[[], float] = time.time,
    ):
        self._hid_probe = hid_probe or hidlist.enumerate
        self._advert_scanner = advert_scanner or _default_advert_scanner
        self._clock = clock
        self._wall_clock = wall_clock
        self._lock = threading.Lock()
        self._cache: Dict[bytes, JoyBudsAdvert] = {}
        self._last_scan_mono: Optional[float] = None
        self._scan_backoff_until: float = 0.0
        self._diag: List[str] = []

    def diagnostics(self) -> List[str]:
        return list(self._diag)

    def on_advert(self, addr: int, rssi: int, data: bytes) -> Optional[JoyBudsAdvert]:
        if type(addr) is not int or type(rssi) is not int:
            return None
        now_mono = self._clock()
        if not isinstance(now_mono, (int, float)) or isinstance(now_mono, bool) or not math.isfinite(now_mono):
            return None
        parsed = parse_joybuds_advert(
            data,
            rssi=rssi,
            observed_at=now_mono,
            observed_utc=_utc_iso(self._wall_clock()),
        )
        if parsed is None:
            return None
        with self._lock:
            self._cache[parsed.identity] = parsed
            cutoff = now_mono - DROP_SECONDS
            stale = [k for k, v in self._cache.items() if v.observed_at < cutoff]
            for k in stale:
                del self._cache[k]
            while len(self._cache) > MAX_IDENTITIES:
                oldest = min(self._cache.items(), key=lambda item: item[1].observed_at)[0]
                del self._cache[oldest]
        return parsed

    def _pick_best(self, now_mono: float) -> Optional[JoyBudsAdvert]:
        with self._lock:
            cutoff = now_mono - DROP_SECONDS
            stale = [k for k, v in self._cache.items() if not math.isfinite(v.observed_at) or v.observed_at < cutoff]
            for k in stale:
                del self._cache[k]
            eligible = [v for v in self._cache.values() if v.rssi >= MIN_RSSI]
        if not eligible:
            return None
        strongest = max(v.rssi for v in eligible)
        near = [v for v in eligible if v.rssi >= strongest - RSSI_SPREAD]
        return max(near, key=lambda v: v.observed_at)

    def _find_dongles(self) -> List[str]:
        try:
            rows = self._hid_probe(VID) or []
        except (OSError, ValueError, RuntimeError):
            self._diag.append("joybuds_ble: HID enumeration failed")
            return []
        matched = [
            info for info in rows
            if isinstance(info, dict)
            and info.get("vendor_id") == VID
            and info.get("product_id") in PIDS
        ]
        if not matched:
            return []
        groups = physical_groups(matched)
        return sorted(groups.keys())

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        physical_ids = self._find_dongles()
        if not physical_ids:
            self._diag = ["joybuds_ble: no 3654:4255 receiver present"]
            return []

        now_mono = self._clock()
        if not isinstance(now_mono, (int, float)) or isinstance(now_mono, bool) or not math.isfinite(now_mono):
            self._diag.append("joybuds_ble: monotonic clock invalid")
            return []

        can_scan = (
            now_mono >= self._scan_backoff_until
            and (self._last_scan_mono is None or (now_mono - self._last_scan_mono) >= SCAN_MIN_INTERVAL_SECONDS)
        )
        if can_scan:
            self._last_scan_mono = now_mono
            try:
                packets = list(self._advert_scanner())
            except (OSError, ValueError, RuntimeError):
                packets = []
                self._scan_backoff_until = now_mono + SCAN_FAILURE_BACKOFF_SECONDS
                self._diag.append("joybuds_ble: BLE passive scan unavailable; backing off")
            for item in packets:
                if isinstance(item, (tuple, list)) and len(item) == 3:
                    self.on_advert(item[0], item[1], item[2])
        elif now_mono < self._scan_backoff_until:
            self._diag.append("joybuds_ble: BLE scan in backoff; using recent cache")

        now_mono = self._clock()
        if not isinstance(now_mono, (int, float)) or isinstance(now_mono, bool) or not math.isfinite(now_mono):
            self._diag.append("joybuds_ble: monotonic clock invalid")
            return []

        adv = self._pick_best(now_mono)
        if adv is None:
            self._diag.append("joybuds_ble: waiting for passive 0x05D6 advertisement")
            return []

        age = max(0.0, now_mono - adv.observed_at)
        if age > DROP_SECONDS:
            self._diag.append("joybuds_ble: cached advertisement expired")
            return []

        top_level, top_charging, buds = summarize_joybuds_top_level(adv)
        if top_level is None:
            self._diag.append("joybuds_ble: advertisement contains no valid level")
            return []

        cached = age > FRESH_SECONDS
        physical_id = physical_ids[0]
        return [DeviceStatus(
            key=f"{self.name}:{physical_id}",
            name=PIDS[0x4255],
            level=top_level,
            charging=top_charging,
            online=not cached,
            cached=cached,
            source=self.name,
            kind="earbuds",
            via="bluetooth",
            source_quality="device_reply",
            measured_at_utc=adv.observed_utc,
            connection_known=False,
            charging_known=True,
            physical_id=physical_id,
            verification_level="C",
            model_reference="issue-3493",
            buds=buds,
        )]

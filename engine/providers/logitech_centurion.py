"""Logitech Centurion headsets (G PRO X 2 046D:0AF7, G522 046D:0B18, PRO X 3 046D:0B45).

These headsets do not use HID++ on the receiver's ff43 collection (logitech.py). Sources,
which agree on everything below except where noted:
  * pwr-Solaar/Solaar at e7304c4: lib/logitech_receiver/base.py (framing),
    device.py (centurion_bridge_request), centurion.py (battery), and
    docs/devices/PRO X 2 LIGHTSPEED 0AF7.text, a dump of a real headset: receiver
    features 0 Root, 1 FeatureSet, 2 0x0100, 3 CentPP bridge, 4 0x010A; headset
    feature 4 = 0x0104 battery.
  * Sapd/HeadsetControl: lib/devices/logitech_gpro_x2_lightspeed.hpp,
    lib/devices/logitech_g522_lightspeed.hpp,
    lib/devices/logitech_gpro_x3_lightspeed.hpp (commit 1d2ccd14, rev 1.02 / 78%),
    and lib/devices/protocols/logitech_centurion_protocol.hpp ("Centurion").

  * G PRO X 2 LIGHTSPEED (046D:0AF7): vendor collection 0xFFA0:0x0001, 64-byte output and
    input reports with 1-byte prefix [0x51] (`51 <len> <flags> <payload...>`).
  * G522 LIGHTSPEED (046D:0B18, #1285/#1286) & PRO X 3 LIGHTSPEED (046D:0B45, #1603):
    vendor collection 0xFFA0:0x0001 (interface 3 for PRO X 3), strictly gated on
    resolved USB parent, unique FFA0:0001 collection, and runtime descriptor proof of
    bidirectional 64-byte report ID 0x50 (`{"80": 64}`); uses 2-byte prefix [0x50, 0x23]
    (`50 23 <len> <flags> <payload...>`) and direct Root.getFeature lookups
    (0x0003 bridge, 0x0104 CenturionBatterySoc) plus bridge disconnect event detection.

Every request reads: discovery lists/looks up features and the battery request reads the
level. No function that changes a setting is sent. A level above 100 is refused.
"""
from __future__ import annotations

import re
import time
from typing import Dict, List, Optional, Sequence, Tuple

try:
    import hid
except ImportError:              # pragma: no cover
    hid = None

import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider, hexdump, log

LOGITECH_VID = 0x046D
G522_PID = 0x0B18
PRO_X3_PID = 0x0B45
CENTURION_50_PIDS = frozenset((G522_PID, PRO_X3_PID))
PIDS = {
    0x0AF7: "Logitech G PRO X 2 LIGHTSPEED",
    G522_PID: "Logitech G522 LIGHTSPEED",
    PRO_X3_PID: "Logitech PRO X 3 LIGHTSPEED",
}
USAGE_PAGE, USAGE = 0xFFA0, 0x0001

REPORT_ID = 0x51
G522_REPORT_ID = 0x50
DEFAULT_PREFIX = (REPORT_ID,)
G522_PREFIX = (G522_REPORT_ID, 0x23)
FRAME_SIZE = 64
SOFTWARE_ID = 0x01
BRIDGE_SEND = 0x10               # function of a bridge send and of its message event

FEATURE_ROOT = 0x0000
FEATURE_SET = 0x0001
FEATURE_BRIDGE = 0x0003
FEATURE_BATTERY = 0x0104

LEGACY_REQUEST = [0x51, 0x08, 0x00, 0x03, 0x1A, 0x00, 0x03, 0x00, 0x04, 0x0A]
LEGACY_READS = 4

WINDOW = 1.5                     # s to wait for one answer (HeadsetControl allows 5 s per read)
READ_TIMEOUT_MS = 100


class Offline(Exception):
    """The headset is off or out of range: the receiver answers, the headset does not."""


def _monotonic_now() -> float:
    mono = getattr(time, "monotonic", None)
    return mono() if callable(mono) else time.time()


def _valid_centurion50_parent(physical: object, pid: int = G522_PID) -> bool:
    if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    return re.fullmatch(
        rf"pnp:usb\\vid_046d&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?(?:&mi_[0-9a-f]{{2}})?\\[^\\\s]+",
        physical,
        re.I | re.ASCII,
    ) is not None


def _valid_g522_parent(physical: object) -> bool:
    return _valid_centurion50_parent(physical, G522_PID)


def centurion50_matches_collection(info: dict) -> bool:
    if not isinstance(info, dict):
        return False
    pid = info.get("product_id")
    if (info.get("vendor_id") != LOGITECH_VID
            or pid not in CENTURION_50_PIDS
            or (info.get("usage_page"), info.get("usage")) != (USAGE_PAGE, USAGE)):
        return False
    if pid == PRO_X3_PID and info.get("interface_number") != 3:
        return False
    return True


def g522_matches_collection(info: dict) -> bool:
    if not isinstance(info, dict):
        return False
    return (
        info.get("vendor_id") == LOGITECH_VID
        and info.get("product_id") == G522_PID
        and (info.get("usage_page"), info.get("usage")) == (USAGE_PAGE, USAGE)
    )


def g522_reports_proven(info: dict) -> bool:
    if not isinstance(info, dict):
        return False
    key = str(G522_REPORT_ID)
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    return (
        info.get("input_report_length") == FRAME_SIZE
        and info.get("output_report_length") == FRAME_SIZE
        and isinstance(in_sizes, dict) and in_sizes.get(key) == FRAME_SIZE
        and isinstance(out_sizes, dict) and out_sizes.get(key) == FRAME_SIZE
    )


centurion50_reports_proven = g522_reports_proven


def frame(payload: List[int], flags: int = 0, prefix: Sequence[int] = DEFAULT_PREFIX) -> List[int]:
    header = len(prefix)
    out = [0] * FRAME_SIZE
    for i, b in enumerate(prefix):
        out[i] = b
    out[header] = len(payload) + 1
    out[header + 1] = flags
    for i, b in enumerate(payload[:FRAME_SIZE - header - 2]):
        out[header + 2 + i] = b
    return out


def direct_frame(
    feature_index: int,
    function: int,
    params=(),
    prefix: Sequence[int] = DEFAULT_PREFIX,
) -> List[int]:
    return frame([feature_index, (function & 0xF0) | SOFTWARE_ID] + list(params), prefix=prefix)


def bridge_frame(
    bridge_index: int,
    sub_index: int,
    function: int,
    params=(),
    prefix: Sequence[int] = DEFAULT_PREFIX,
) -> List[int]:
    sub = [0x00, sub_index, (function & 0xF0) | SOFTWARE_ID] + list(params)
    return frame(
        [bridge_index, BRIDGE_SEND | SOFTWARE_ID, (len(sub) >> 8) & 0x0F, len(sub) & 0xFF] + sub,
        prefix=prefix,
    )


def payload_of(r, prefix: Sequence[int] = DEFAULT_PREFIX) -> Optional[List[int]]:
    header = len(prefix)
    if not r or len(r) < header + 3 or tuple(r[:header]) != tuple(prefix):
        return None
    n = r[header]
    if n <= 1 or n + header + 1 > len(r):
        return None
    return list(r[header + 2:header + 1 + n])


def parse_battery(data) -> Optional[Tuple[int, bool]]:
    if not data or data[0] > 100:
        return None
    return data[0], len(data) >= 3 and data[2] in (1, 2, 3)


def parse_pro_x3_battery(data) -> Optional[Tuple[int, bool, bool]]:
    """Return (level, charging, charging_known) for PRO X 3 (HeadsetControl states 0/1/2)."""
    if not data or data[0] > 100:
        return None
    if len(data) >= 3 and data[2] in (0, 1, 2):
        return data[0], data[2] in (1, 2), True
    return data[0], False, False


def parse_legacy(r) -> Optional[Tuple[int, bool]]:
    if len(r) >= 13 and r[0] == REPORT_ID and r[1] == 0x0B and r[8] == 0x04 and r[10] <= 100:
        return r[10], r[12] == 0x02
    return None


class LogitechCenturionProvider(Provider):
    name = "logitech_centurion"

    def __init__(self):
        self._diag: List[str] = []
        # path -> (bridge index, {headset feature id: index}) once discovery succeeded
        self._features: Dict[bytes, Tuple[int, Dict[int, int]]] = {}

    # ---- transport ---------------------------------------------------------
    def _write(self, dev, data: List[int]) -> None:
        written = dev.write(data)
        if type(written) is not int or written <= 0 or written < len(data):
            raise OSError(f"short/failed write ({written})")

    def _replies(self, dev):
        """Frames that arrive within the window."""
        end = _monotonic_now() + WINDOW
        while _monotonic_now() < end:
            r = list(dev.read(FRAME_SIZE, READ_TIMEOUT_MS) or [])
            if r:
                yield r

    def _direct(
        self,
        dev,
        feature_index: int,
        function: int,
        params=(),
        *,
        prefix: Sequence[int] = DEFAULT_PREFIX,
        detect_disconnect: bool = False,
        bridge_index: Optional[int] = None,
    ) -> List[int]:
        fn_sw = (function & 0xF0) | SOFTWARE_ID
        self._write(dev, direct_frame(feature_index, function, params, prefix=prefix))
        for r in self._replies(dev):
            p = payload_of(r, prefix=prefix)
            if not p or len(p) < 2:
                continue
            if (detect_disconnect and bridge_index is not None and len(p) >= 4
                    and p[0] == bridge_index and p[1] == 0x00 and p[2] == 0x00):
                if p[3] == 0x00:
                    raise Offline("bridge reported headset disconnected")
                continue
            if p[0] == 0xFF and len(p) >= 3 and p[1] == feature_index and p[2] == fn_sw:
                raise ValueError(f"receiver feature {feature_index:#04x}: error "
                                 f"{p[3] if len(p) > 3 else 0:#04x}")
            if p[0] == feature_index and p[1] == fn_sw:
                return p[2:]
        raise TimeoutError(f"no reply from receiver feature {feature_index:#04x}")

    def _bridge(
        self,
        dev,
        bridge: int,
        sub_index: int,
        function: int,
        params=(),
        *,
        prefix: Sequence[int] = DEFAULT_PREFIX,
        detect_disconnect: bool = False,
    ) -> List[int]:
        fn_sw = (function & 0xF0) | SOFTWARE_ID
        self._write(dev, bridge_frame(bridge, sub_index, function, params, prefix=prefix))
        acked = False
        for r in self._replies(dev):
            p = payload_of(r, prefix=prefix)
            if not p or len(p) < 2 or p[0] != bridge:
                continue
            if detect_disconnect and len(p) >= 4 and p[1] == 0x00 and p[2] == 0x00:
                if p[3] == 0x00:
                    raise Offline("bridge reported headset disconnected")
                continue
            if (p[1] >> 4) != (BRIDGE_SEND >> 4):
                continue
            if (p[1] & 0x0F) == SOFTWARE_ID:
                acked = True                  # the receiver took the message
                continue
            if (p[1] & 0x0F) != 0 or len(p) < 7 or p[4] != 0x00:
                continue
            if p[5] == 0xFF and p[6] == sub_index:
                raise ValueError(f"headset rejected feature {sub_index:#04x}")
            if p[5] == sub_index and p[6] == fn_sw:
                return p[7:]
        if acked:
            raise Offline("the receiver acknowledged, the headset did not answer")
        raise TimeoutError("no acknowledgement from the receiver")

    # ---- discovery -----------------------------------------------------------
    def _discover(self, dev) -> Tuple[int, Dict[int, int]]:
        ids = [FEATURE_SET >> 8, FEATURE_SET & 0xFF]
        fs = self._direct(dev, FEATURE_ROOT, 0x00, ids)
        if not fs or fs[0] == 0:
            raise ValueError("receiver: no FeatureSet")
        count = self._direct(dev, fs[0], 0x00)[0]
        bridge = None
        for n in range(count):
            d = self._direct(dev, fs[0], 0x10, [n])
            if len(d) >= 3 and (d[1] << 8 | d[2]) == FEATURE_BRIDGE:
                bridge = n
                break
        if bridge is None:
            raise ValueError("receiver: no Centurion bridge")
        sfs = self._bridge(dev, bridge, FEATURE_ROOT, 0x00, ids)
        if not sfs or sfs[0] == 0:
            raise ValueError("headset: no FeatureSet")
        sub_count = self._bridge(dev, bridge, sfs[0], 0x00)[0]
        features: Dict[int, int] = {}
        for n in range(sub_count):
            d = self._bridge(dev, bridge, sfs[0], 0x10, [n])
            if len(d) >= 3:
                features[d[1] << 8 | d[2]] = n
        self._diag.append(f"  bridge index {bridge}, headset features: "
                          + ", ".join(f"{f:04x}@{i}" for f, i in sorted(features.items())))
        return bridge, features

    def _discover_by_id(self, dev, prefix: Sequence[int]) -> Tuple[int, Dict[int, int]]:
        bridge_ids = [FEATURE_BRIDGE >> 8, FEATURE_BRIDGE & 0xFF]
        res = self._direct(dev, FEATURE_ROOT, 0x00, bridge_ids, prefix=prefix)
        if not res or res[0] == 0:
            raise ValueError("receiver: no Centurion bridge")
        bridge = res[0]
        bat_ids = [FEATURE_BATTERY >> 8, FEATURE_BATTERY & 0xFF]
        bat = self._bridge(
            dev, bridge, FEATURE_ROOT, 0x00, bat_ids,
            prefix=prefix, detect_disconnect=True,
        )
        if not bat or bat[0] == 0:
            raise ValueError("headset: no Centurion battery feature 0104")
        features = {FEATURE_BATTERY: bat[0]}
        self._diag.append(f"  bridge index {bridge}, battery 0104@{bat[0]}")
        return bridge, features

    def _legacy(self, dev) -> Optional[Tuple[int, bool]]:
        self._write(dev, LEGACY_REQUEST + [0] * (FRAME_SIZE - len(LEGACY_REQUEST)))
        seen = 0
        for r in self._replies(dev):
            if r[0] != REPORT_ID:
                continue
            seen += 1
            if len(r) >= 7 and r[1] == 0x05 and r[6] == 0x00:
                raise Offline("power report: headset off")
            res = parse_legacy(r)
            if res is not None:
                return res
            if seen >= LEGACY_READS:
                break
        return None

    def _read(self, path: bytes, pid: int = 0x0AF7) -> Optional[Tuple[int, ...]]:
        is_c50 = pid in CENTURION_50_PIDS
        prefix = G522_PREFIX if is_c50 else DEFAULT_PREFIX
        dev = hid_guard.open_device(self.name, allowed_paths=(path,))
        try:
            dev.open_path(path)
        except (OSError, IOError) as e:
            self._diag.append(f"  open: {e}")
            return None
        try:
            if is_c50:
                for _ in range(16):
                    if not dev.read(FRAME_SIZE, 1):
                        break
            known = self._features.get(path)
            if known is None:
                known = self._discover_by_id(dev, prefix) if is_c50 else self._discover(dev)
                self._features[path] = known
            bridge, features = known
            index = features.get(FEATURE_BATTERY)
            if index is None:
                if is_c50:
                    return None
                self._diag.append("  no battery feature 0104: the fixed legacy request")
                return self._legacy(dev)
            data = self._bridge(
                dev, bridge, index, 0x00,
                prefix=prefix, detect_disconnect=is_c50,
            )
            self._diag.append(f"  battery 0104@{index}: {hexdump(data, 4)}")
            if pid == PRO_X3_PID:
                return parse_pro_x3_battery(data)
            return parse_battery(data)
        finally:
            try:
                dev.close()
            except (OSError, ValueError):
                self._diag.append("  HID handle close failed")

    # ---- poll ------------------------------------------------------------------
    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            infos = hidlist.enumerate(LOGITECH_VID)
        except Exception as e:  # pragma: no cover
            log.warning("hid.enumerate(logitech centurion): %s", e)
            return []
        out: List[DeviceStatus] = []
        c50_groups: Dict[Tuple[int, str], List[dict]] = {}
        for d in (infos or ()):
            if not isinstance(d, dict):
                continue
            pid = d.get("product_id")
            name = PIDS.get(pid) if type(pid) is int else None
            if name is None or (d.get("usage_page"), d.get("usage")) != (USAGE_PAGE, USAGE):
                continue
            if pid in CENTURION_50_PIDS:
                label = "G522" if pid == G522_PID else "PRO X 3"
                if pid == PRO_X3_PID and d.get("interface_number") != 3:
                    continue
                physical = d.get("physical_id")
                if not _valid_centurion50_parent(physical, pid):
                    self._diag.append(f"{label} USB parent unresolved: nothing sent")
                    continue
                c50_groups.setdefault((pid, physical), []).append(d)
                continue
            path = d.get("path")
            if not isinstance(path, (bytes, str)) or not path:
                continue
            key = f"logitech-centurion:{pid:04x}"
            self._diag.append(f"[Logitech] pid={pid:04x} '{name}' "
                              f"iface={d.get('interface_number')} {USAGE_PAGE:04x}:{USAGE:04x}")
            try:
                res = self._read(path, pid)
            except Offline as e:
                self._diag.append(f"  {e}")
                res = None
            except (TimeoutError, ValueError, OSError, IOError, IndexError) as e:
                self._diag.append(f"  {e}")
                self._features.pop(path, None)       # discover again next time
                res = None
            # a switched-off headset leaves the tray (README: The icon)
            if res is not None:
                level, charging = res[0], res[1]
                out.append(DeviceStatus(key, name, level, charging, True, "logitech",
                                        kind="headset"))

        for (pid, physical), candidates in sorted(c50_groups.items()):
            label = "G522" if pid == G522_PID else "PRO X 3"
            path = candidates[0].get("path") if len(candidates) == 1 else None
            if len(candidates) != 1 or not isinstance(path, (bytes, str)) or not path:
                self._diag.append(f"{label} FFA0:0001 collection missing or ambiguous: nothing sent")
                continue
            d = candidates[0]
            if not centurion50_reports_proven(d):
                self._diag.append(f"{label} FFA0:0001 report 0x50/64 unproven: nothing sent")
                continue
            key = f"logitech-centurion:{physical}"
            name = PIDS[pid]
            self._diag.append(f"[Logitech] pid={pid:04x} '{name}' "
                              f"iface={d.get('interface_number')} {USAGE_PAGE:04x}:{USAGE:04x}")
            try:
                res = self._read(d["path"], pid)
            except Offline as e:
                self._diag.append(f"  {e}")
                res = None
            except (TimeoutError, ValueError, OSError, IOError, IndexError) as e:
                self._diag.append(f"  {e}")
                self._features.pop(d["path"], None)
                res = None
            if res is not None:
                if len(res) == 3:
                    level, charging, charging_known = res
                else:
                    level, charging, charging_known = res[0], res[1], True
                out.append(DeviceStatus(
                    key, name, level, charging, True, "logitech",
                    kind="headset", physical_id=physical,
                    connection_known=True, charging_known=charging_known,
                    verification_level="C",
                ))
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

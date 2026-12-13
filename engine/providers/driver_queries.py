"""C-grade, exact-identity battery queries from the 2026-12 driver survey.

See upstream-protocols.md for the pinned sources. No vendor-wide matching,
fallback commands or configurable requests. Each transaction is bound to one
proven USB collection; the HID guard independently enforces the frame sequence.
"""
from __future__ import annotations

import json
import re
import time
from datetime import datetime, timezone
from typing import NamedTuple

import hid_guard
from . import aula_keyboard, hidlist, vgn_v4_keyboard
from .base import DeviceStatus, Provider


# Literal metadata. Shared IDs are filtered by known_ids.SHARED_UNINDEXED.
IDENTITIES = {
    (0x046A, 0x00EC): ("CHERRY MX 8.2 TKL Wireless", "keyboard", "cherry"),
    (0x046A, 0x01E8): ("CHERRY PIXIU98", "keyboard", "cherry"),
    (0x05AC, 0x024F): ("AULA F98Pro V3", "keyboard", "sonix"),
    (0x0738, 0xA0AF): ("AULA V5Pro", "mouse", "v5"),
    (0x0B05, 0x1DB0): ("ROG Gladius IV Ace USB", "mouse", "p729"),
    (0x0D8C, 0x035B): ("TAIDU THS326", "headset", "taidu"),
    (0x0E8D, 0x0101): ("Angry Miao 充电盒", "headset", "am_case"),
    (0x248A, 0x60AB): ("MicLink AiMouse", "mouse", "miclink"),
    (0x258A, 0x02D7): ("LEOBOG Hi87 Pro / EWEADN X98 Pro", "keyboard", "bykb"),
    (0x2B0D, 0x0168): ("Lomz Clear W", "headset", "lomz"),
    (0x3554, 0xFB35): ("Ulu Games Reload", "mouse", "reload"),
    (0x3837, 0x2020): ("MCHOSE K99 V3 有线", "keyboard", "k99_usb"),
    (0x391D, 0x1A2E): ("VGN Dragonfly F1 V2 SE+", "mouse", "uni21"),
    (0x391D, 0x1A37): ("VGN Dragonfly F1 V2 Pro+", "mouse", "uni64"),
    (0x391D, 0x2A06): ("VGN V87Pro V2", "keyboard", "bykb"),
    (0x395A, 0x0004): ("Scyrox V12L", "mouse", "v12"),
    (0x395A, 0x000A): ("Scyrox V12M Ultra", "mouse", "v12"),
    (0x41E4, 0x2201): ("MCHOSE G87 有线", "keyboard", "g87"),
    (0x997C, 0x7003): ("AJAZZ 8K", "mouse", "ajazz"),
}
VENDORS = tuple(sorted({vid for vid, _ in IDENTITIES}))
BYKB_NAMES = {"LB Hi87 Pro": "LEOBOG Hi87 Pro", "X98 Wireless 8K Dongle": "EWEADN X98 Pro"}


class Gate(NamedTuple):
    collection: tuple
    interface: int | None = None
    products: tuple = ()


GATES = {
    (0x046A, 0x00EC): Gate((0xFF1C, 0x92), 0),
    (0x046A, 0x01E8): Gate((0xFF1C, 0x92), 1),
    (0x05AC, 0x024F): Gate((0xFF60, 0x61), 3, ("F98Pro V3 Dongle",)),
    (0x0738, 0xA0AF): Gate((0xFF00, 0xFF00), 2, ("AULA-V5Pro",)),
    (0x0B05, 0x1DB0): Gate((0xFF01, 1), None, ("ROG GLADIUS IV ACE",)),
    (0x0D8C, 0x035B): Gate((0xFF02, 2)),
    (0x0E8D, 0x0101): Gate((0xFFA0, 1)),
    (0x248A, 0x60AB): Gate((0xFF91, 0), 2, ("AiMouse",)),
    (0x258A, 0x02D7): Gate((0xFF60, 0x61), 3, tuple(BYKB_NAMES)),
    # C-Media selects by report 55, not MI. Only consider the three vendor
    # pages actually seen on this model and require a unique proven endpoint.
    (0x2B0D, 0x0168): Gate((), None, ("Lomz Clear W",)),
    # Redragon G53 Ultra shares this PID but reports a different product.
    (0x3554, 0xFB35): Gate((0xFF02, 2), 1, ("Reload",)),
    (0x3837, 0x2020): Gate((1, 0), None, ("MCHOSE K99 V3",)),
    (0x391D, 0x1A2E): Gate((0xFF04, 1), 1),
    (0x391D, 0x1A37): Gate((0xFF04, 1), 1),
    (0x391D, 0x2A06): Gate((0xFF60, 0x61), 3, ("VGN V87Pro V2 2.4G Dongle",)),
    (0x395A, 0x0004): Gate((0xFF00, 2), None, ("V12L RECEIVER",)),
    (0x395A, 0x000A): Gate((0xFF00, 2), None, ("V12M Ultra RECEIVER",)),
    (0x41E4, 0x2201): Gate((0xFF00, 1), 1, ("MCHOSE G87",)),
    (0x997C, 0x7003): Gate((0xFF10, 0x10), 2),
}


def _frame(prefix, length=64):
    return bytes.fromhex(prefix).ljust(length, b"\0")


_CMEDIA = (_frame("55 65 01"),)
# Output except for the G87, which only uses Feature. No command is taken
# from a reply, model pack, user setting or external driver at runtime.
QUERIES = {
    "cherry": (_frame("04 AA 00 AA"), _frame("04 20 00 1A 06")),
    "sonix": (bytes(aula_keyboard.make_f108_request()),),
    "v5": (_frame("00 0A AA FF DD", 32) + b"\x6f",),
    "p729": (_frame("00 12 07", 65),),
    "p729_03": (_frame("03 12 07"),),
    "reload": (_frame("08 04", 16) + b"\x49",),
    # GLW getFuncConfig, first 56 bytes of profile 0. Never query 03 (firmware).
    "k99_usb": (_frame("00 55 05 00 38 38", 65),),
    "taidu": _CMEDIA,
    "lomz": _CMEDIA,
    "am_case": (b'\x02\xee\xee\x00\x02{"FACT-CMD":3\x00\xef\xef',
                b'\x02\xee\xee\x01\x02}' + bytes(13) + b'\xef\xef',
                _frame("02 BB BB 00 01", 19) + b'\xbf\xbf'),
    "miclink": (_frame("0C 4D 04 61 4C", 33), _frame("0C 4D 04 69 4C", 33)),
    "bykb": (bytes(vgn_v4_keyboard.make_request(9)),),
    "uni21": (_frame("08 02 00 00 00 F5", 21),),
    "uni64": (_frame("08 FD 00 FA"), _frame("08 02 00 00 00 F5")),
    "v12": (_frame("08 2E", 63) + b"\x36",),
    "g87": (_frame("06 87 00 00 01 00 02", 520),),
    "ajazz": (_frame("20 11 64 29 01 00 01 00 08", 65),),
}


def identity(info):
    return info.get("vendor_id"), info.get("product_id")


def matches_collection(info):
    gate = GATES.get(identity(info))
    return bool(gate and (not gate.products or info.get("product_string") in gate.products)
                and _matches_endpoint(info, gate))


def _matches_endpoint(info, gate):
    key = identity(info)
    mi = info.get("interface_number")
    if gate.interface is not None and (type(mi) is not int or mi != gate.interface):
        return False
    page, usage = info.get("usage_page"), info.get("usage")
    if type(page) is not int or type(usage) is not int:
        return False
    path = info.get("path")
    if not isinstance(path, (str, bytes)) or not path:
        return False
    path = path.decode("utf-8", "replace") if isinstance(path, bytes) else path
    if "\0" in path:
        return False
    if key == (0x2B0D, 0x0168):
        return page in (0xFF22, 0xFF82, 0xFF90) and 0 <= usage <= 0xFFFF
    if key == (0x391D, 0x1A37) and (page, usage) == (0xFF00, 1):
        # VHUB desktop 4.0.11 selects this alternate only by MI_01&Col01.
        return bool(re.search(r"&mi_01&col01(?:#|$)", path, re.I))
    if key == (0x41E4, 0x2201) and not re.search(r"&mi_01&col06(?:#|$)", path, re.I):
        return False
    return (page, usage) == gate.collection


def directions(info):
    return ("feature",) if identity(info) == (0x41E4, 0x2201) else ("input", "output")


def protocol_for(info):
    # GearLink uses the control collection's own output ID and byte count.
    # Select once, before opening; never probe for a different framing.
    protocol = IDENTITIES[identity(info)][2]
    if protocol == "p729" and info.get("output_report_sizes") == {"3": 64}:
        return "p729_03"
    return protocol


def reports_proven(info):
    if not matches_collection(info):
        return False
    protocol = protocol_for(info)
    query = QUERIES[protocol][0]
    for direction in directions(info):
        sizes = info.get(direction + "_report_sizes")
        if protocol in ("p729", "p729_03", "reload", "k99_usb") and (
                type(info.get(direction + "_report_length")) is not int
                or not isinstance(sizes, dict) or len(sizes) != 1
                or type(sizes.get(str(query[0]))) is not int):
            return False
        if (info.get(direction + "_report_length") != len(query)
                or not isinstance(sizes, dict) or sizes.get(str(query[0])) != len(query)
                or info.get(direction + "_report_proof") not in ("caps", "descriptor")):
            return False
    return True


def valid_parent(info):
    vid, pid = identity(info)
    parent = info.get("physical_id")
    pattern = rf"pnp:usb\\vid_{vid:04x}&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?\\[^\\/\s\x00-\x1f]+"
    return isinstance(parent, str) and bool(re.fullmatch(pattern, parent, re.I | re.ASCII))


def _reading(level, charging=None):
    if type(level) is int and 1 <= level <= 100:
        return level, charging
    return None


# Reload WebDriver 5% voltage breakpoints. Never substitute the UI's
# placeholder percentage or voltage when the receiver supplies neither.
_RELOAD_MV = (3050, 3420, 3480, 3540, 3600, 3660, 3720, 3760, 3800, 3840, 3880,
              3920, 3940, 3960, 3980, 4000, 4020, 4040, 4060, 4080, 4110)


def _reload_status(raw):
    if (raw[1:3] != b"\x04\0" or raw[7] not in (0, 1) or sum(raw) & 255 != 0x55):
        return None
    charging = raw[7] == 1
    mv = int.from_bytes(raw[8:10], "big")
    if not mv:
        return _reading(raw[6], charging)
    if not _RELOAD_MV[0] <= mv <= 4350:
        return None
    for i, high in enumerate(_RELOAD_MV[1:]):
        if mv < high:
            low = _RELOAD_MV[i]
            level = i * 5 + int((mv - low) * 5 / (high - low) + 0.5)
            return _reading(max(1, level), charging)
    return _reading(99 if charging else 100, charging)


def parse(protocol, raw):
    """Single-frame status only. Never infer charging from a wired path."""
    query = QUERIES[protocol][-1]
    if query[0] == 0 and len(raw) == len(query) - 1:
        raw = b"\0" + raw
    if len(raw) != len(query) or raw[0] != query[0] or raw in QUERIES[protocol]:
        return None
    if protocol == "cherry":
        if raw[3:7] == b"\x1a\x06\0\0" and raw[7] not in (254, 255):
            return _reading(raw[8])
    elif protocol == "sonix":
        result = aula_keyboard.parse_f108_reply(raw[1:])
        return _reading(result[0]) if result else None
    elif protocol == "v5":
        if raw[:5] == query[:5]:
            return _reading(raw[5])
    elif protocol in ("taidu", "lomz"):
        if raw[1] == 0x65:
            if protocol == "lomz":
                return _reading(raw[2])
            if raw[3] in (2, 3, 4):
                return _reading(raw[2], raw[3] == 3)
    elif protocol == "miclink":
        if raw[1] == 0x4D and raw[3:5] == b"\x69\0":
            return _reading(raw[5])
    elif protocol == "bykb":
        if sum(raw) & 255 == 255:
            return vgn_v4_keyboard.parse_reply(raw, 9)
    elif protocol in ("uni21", "uni64"):
        if (raw[1:3] == b"\x02\0" and not raw[3] & 0x10 and raw[4] == 4
                and raw[6] == 1 and sum(raw[:10]) & 255 == 255):
            return _reading(raw[7] & 127, bool(raw[7] & 128))
    elif protocol == "reload":
        return _reload_status(raw)
    elif protocol == "k99_usb":
        # 8-byte GLW header, then config[32]. The cable is not a charge flag.
        if (raw[1:4] == b"\xaa\x05\0" and raw[5:9] == b"\x38\0\0\0"
                and raw[4] == sum(raw[5:]) & 255):
            return _reading(raw[41] & 127, bool(raw[41] & 128))
    elif protocol in ("p729", "p729_03"):
        if raw[1:5] == b"\x12\x07\0\0" and raw[10] in (0, 1):
            return _reading(raw[5], raw[10] == 1)
    elif protocol == "v12":
        if (raw[1] == 0x2E and raw[5] in (0, 1) and raw[6] == 1
                and raw[62] == 0 and sum(raw[:-1]) & 255 == raw[-1]):
            return _reading(raw[4], raw[5] == 1)
    elif protocol == "g87":
        if raw[1] == 0x87:
            return _reading(raw[8], raw[9] >> 4 == 1 and raw[8] < 100)
    elif protocol == "ajazz":
        if raw[8] == 8:
            return _reading(raw[17])
        if raw[8] == 0xF0 and raw[9] not in (0x10, 0x20, 0x40):
            return _reading(raw[18], raw[17] == 1)
    return None


def _ready(protocol, raw):
    first = QUERIES[protocol][0]
    if len(raw) != len(first) or raw[0] != first[0] or raw == first:
        return False
    if protocol == "cherry":
        return raw[3] == 0xAA and raw[7] not in (254, 255) and raw[8] == 255
    if protocol == "miclink":
        return raw[1] == 0x4D and raw[3] == 0x61
    if protocol == "uni64":
        return raw[:3] == first[:3] and sum(raw[:14]) & 255 == 255
    return False


def _drain(dev, size):
    for _ in range(16):
        if not dev.read(size, 1):
            return True
    return False


def _case_status(dev):
    # AM Master MusicSetting.refush: FACT-CMD 3 returns *case* level, not
    # earbud levels. No resends on busy, foreign replies or broken fragments.
    a, b, trigger = QUERIES["am_case"]
    for n, request in enumerate((a, b)):
        if dev.write(request) != len(request):
            return None
        ack = bytes(dev.read(21, 100))
        if ack and (len(ack) != 21 or ack[:3] != b"\x02UU" or ack[3] != n or ack[-2:] != b"__"):
            return None
    if not _drain(dev, 21):
        return None
    time.sleep(1.0)
    if dev.write(trigger) != len(trigger):
        return None
    parts = []
    total = None
    for idx in range(16):
        chunk = bytes(dev.read(21, 100 if idx == 0 else 15))
        if (len(chunk) != 21 or chunk[:3] != b"\x02\xee\xee" or chunk[-3:] != b"\0\xef\xef"
                or chunk[3] != idx or not 1 <= chunk[4] <= 16 or (total is not None and chunk[4] != total)):
            return None
        total = chunk[4]
        parts.append(chunk[5:18])
        if len(parts) == total:
            encoded = b"".join(parts).rstrip(b"\0").decode("ascii")
            encoded = re.sub(r":(on|off)(?=[,}])", r':"\1"', encoded)
            if encoded.count('"UPDATE-BAT-CHA"') != 1:
                return None
            data = json.loads(encoded)
            return _reading(data.get("UPDATE-BAT-CHA")) if isinstance(data, dict) else None
    return None


def _query(dev, protocol):
    requests = QUERIES[protocol]
    query = requests[-1]
    if protocol == "g87":
        if dev.send_feature_report(query) != len(query):
            return None
        return parse(protocol, bytes(dev.get_feature_report(6, 520)))
    if not _drain(dev, len(query)):
        return None
    if protocol == "am_case":
        return _case_status(dev)
    if len(requests) == 2:
        first = requests[0]
        if dev.write(first) != len(first) or not _ready(protocol, bytes(dev.read(len(first), 300))):
            return None
    if dev.write(query) != len(query):
        return None
    # A stale notification, busy reply or an offline flag must not lead to
    # a retry or a second command. Defer to the next scheduled poll.
    return parse(protocol, bytes(dev.read(len(query), 350)))


class DriverQueriesProvider(Provider):
    name = "driver_queries"

    def __init__(self):
        self._diag = []

    def diagnostics(self):
        return list(self._diag)

    def poll(self):
        self._diag = []
        groups = {}
        for vid in VENDORS:
            for info in hidlist.enumerate(vid):
                gate = GATES.get(identity(info))
                # Count sibling endpoints before filtering by product. A missing
                # or conflicting string must not make a duplicate appear unique.
                if gate and _matches_endpoint(info, gate) and valid_parent(info):
                    groups.setdefault(info["physical_id"].casefold(), []).append(info)
        out = []
        for candidates in groups.values():
            if not any(matches_collection(item) for item in candidates):
                continue
            usable = [item for item in candidates if reports_proven(item)]
            if len(usable) != 1 or (len(candidates) != 1 and identity(usable[0]) != (0x2B0D, 0x0168)):
                self._diag.append("Battery collection missing, unproven or ambiguous: nothing sent")
                continue
            info = usable[0]
            name, kind, _ = IDENTITIES[identity(info)]
            protocol = protocol_for(info)
            if identity(info) == (0x258A, 0x02D7):
                name = BYKB_NAMES[info["product_string"]]
            path = info["path"]
            try:
                dev = hid_guard.open_device(self.name, allowed_paths=[path])
                try:
                    dev.bind_driver_queries(info)
                    dev.open_path(path)
                    reading = _query(dev, protocol)
                finally:
                    dev.close()
            except (OSError, ValueError, TypeError, hid_guard.HidWriteBlockedError):
                self._diag.append("Battery query failed")
                continue
            if reading is None:
                self._diag.append("No valid battery response")
                continue
            level, charging = reading
            physical = info["physical_id"]
            now = datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")
            out.append(DeviceStatus(
                key=f"{self.name}:{physical}", name=name, level=level, kind=kind,
                source=self.name, physical_id=physical, connection_known=True,
                charging=bool(charging), charging_known=charging is not None,
                approx="~" if protocol == "reload" else "",
                verification_level="C", unconfirmed=True, measured_at_utc=now, queried_at_utc=now))
        return out

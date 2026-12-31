"""C-grade, exact-identity battery queries from the 2026-12 driver survey.

See upstream-protocols.md for the pinned sources. No vendor-wide matching,
fallback commands or configurable requests. Each transaction is bound to one
proven USB collection; the HID guard independently enforces the frame sequence.
"""
from __future__ import annotations

import json
import os
import re
import time
from datetime import datetime, timezone
from typing import NamedTuple

import hid_guard
from . import aula_keyboard, hecate_g5max, hidlist, vgn_v4_keyboard
from .base import DeviceStatus, Provider


# Literal metadata. Shared IDs are filtered by known_ids.SHARED_UNINDEXED.
IDENTITIES = {
    (0x046A, 0x00EC): ("CHERRY MX 8.2 TKL Wireless", "keyboard", "cherry"),
    (0x046A, 0x01E8): ("CHERRY PIXIU98", "keyboard", "cherry"),
    (0x05AC, 0x024F): ("AULA F98Pro V3", "keyboard", "sonix"),
    (0x0738, 0xA0AF): ("AULA V5Pro", "mouse", "v5"),
    (0x0B05, 0x1DB0): ("ROG Gladius IV Ace USB", "mouse", "p729"),
    (0x0D8C, 0x0334): ("iKF-V11 Max (report 55)", "headset", "ikf55"),
    (0x0D8C, 0x035B): ("TAIDU THS326", "headset", "taidu"),
    (0x0E8D, 0x0101): ("Angry Miao 充电盒", "headset", "am_case"),
    (0x0ECB, 0x20D9): ("AKG N9 Hybrid", "headset", "akg_n9"),
    (0x248A, 0x60AB): ("MicLink AiMouse", "mouse", "miclink"),
    (0x258A, 0x02D7): ("LEOBOG Hi87 Pro / EWEADN X98 Pro", "keyboard", "bykb"),
    (0x2B0D, 0x0168): ("Lomz Clear W", "headset", "lomz"),
    (0x342D, 0xE554): ("NUT108 2.4G (SignalRGB)", "keyboard", "nut108"),
    (0x3554, 0xFB35): ("Ulu Games Reload", "mouse", "reload"),
    (0x35BB, 0xA239): ("HECATE G2 MAX 无线版", "headset", "g2_max"),
    (0x3654, 0x4255): ("DaiLing G4", "headset", "g4"),
    (0x36EB, 0x1074): ("SAVAGE TR50", "headset", "tr50"),
    (0x372E, 0x10AD): ("VGN Dragonfly King", "mouse", "vgn_king"),
    (0x3837, 0x200E): ("MCHOSE K87S 有线", "keyboard", "k99_usb"),
    (0x3837, 0x2020): ("MCHOSE K99 V3 有线", "keyboard", "k99_usb"),
    (0x3837, 0x3016): ("MCHOSE G75 V2 有线", "keyboard", "g75_usb"),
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
COMPX_8K = "2.4G Wireless 8K Receiver"


class Gate(NamedTuple):
    collection: tuple
    interface: int | None = None
    products: tuple = ()
    col: int | None = None


GATES = {
    (0x046A, 0x00EC): Gate((0xFF1C, 0x92), 0),
    (0x046A, 0x01E8): Gate((0xFF1C, 0x92), 1),
    (0x05AC, 0x024F): Gate((0xFF60, 0x61), 3, ("F98Pro V3 Dongle",)),
    (0x0738, 0xA0AF): Gate((0xFF00, 0xFF00), 2, ("AULA-V5Pro",)),
    (0x0B05, 0x1DB0): Gate((0xFF01, 1), None, ("ROG GLADIUS IV ACE",)),
    (0x0D8C, 0x0334): Gate((0xFF02, 2), 3, ("iKF-V11 Max",)),
    (0x0D8C, 0x035B): Gate((0xFF02, 2)),
    (0x0E8D, 0x0101): Gate((0xFFA0, 1)),
    (0x0ECB, 0x20D9): Gate((0xFF13, 1), 3, ("AKG N9 Hybrid",), 2),
    (0x248A, 0x60AB): Gate((0xFF91, 0), 2, ("AiMouse",)),
    (0x258A, 0x02D7): Gate((0xFF60, 0x61), 3, tuple(BYKB_NAMES)),
    # C-Media selects by report 55, not MI. Only consider the three vendor
    # pages actually seen on this model and require a unique proven endpoint.
    (0x2B0D, 0x0168): Gate((), None, ("Lomz Clear W",)),
    (0x342D, 0xE554): Gate((0xFF60, 0x61), 2, ("NUT108 2.4G WIRELESS",)),
    # Different products and transactions. The generic string never selects Reload.
    (0x3554, 0xFB35): Gate((0xFF02, 2), 1, ("Reload", COMPX_8K)),
    (0x35BB, 0xA239): Gate((0xFF02, 2), 3, ("HECATE G2 MAX无线版",), 2),
    (0x3654, 0x4255): Gate((0xFF02, 2), 3, ("DaiLingG4",)),
    (0x36EB, 0x1074): Gate((0x008C, 1), 3, ("SAVAGE TR50",)),
    (0x372E, 0x10AD): Gate((0xFF10, 0x10), 2, ("VGN Dragonfly King",), 4),
    (0x3837, 0x200E): Gate((1, 0), 1, ("MCHOSE K87S",)),
    (0x3837, 0x2020): Gate((1, 0), None, ("MCHOSE K99 V3",)),
    (0x3837, 0x3016): Gate((0xFF00, 1), None, ("MCHOSE G75 V2",)),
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
_KEYBOARD_FEATURE = (_frame("06 87 00 00 01 00 02", 520),)
FEATURE_PROTOCOLS = frozenset(("g87", "g75_usb"))
# Output except for the two MCHOSE Feature readers. No command is taken
# from a reply, model pack, user setting or external driver at runtime.
QUERIES = {
    "cherry": (_frame("04 AA 00 AA"), _frame("04 20 00 1A 06")),
    "sonix": (bytes(aula_keyboard.make_f108_request()),),
    "v5": (_frame("00 0A AA FF DD", 32) + b"\x6f",),
    "p729": (_frame("00 12 07", 65),),
    "p729_03": (_frame("03 12 07"),),
    "reload": (_frame("08 04", 16) + b"\x49",),
    # For the shared 8K receiver these two reads are sandwiched between
    # independently generated, read-only paired-model queries (see transaction).
    "compx8k": (_frame("08 03", 16) + b"\x4a", _frame("08 04", 16) + b"\x49"),
    "ikf55": _CMEDIA,
    "akg_n9": (_frame("06 07 80 05 5A 03 00 D6 0C 00", 62),),
    "g2_max": (bytes(hecate_g5max.make_request(0xD0, 64)),),
    "vgn_king": (_frame("20 11 00 28 01 00 01 00 08"),),
    "g4": (_frame("00 55 65 01", 65),),
    # SignalRGB firmware-type GET gates status. Never use 21 (stock vendor config).
    "nut108": (_frame("00 28", 33), _frame("00 2E", 33)),
    # SAVAGE Audio 1.6-261103, RVA 193CD0. CRC over the first 62 bytes.
    "tr50": (_frame("02 12 01", 62) + b"\x71\x12",),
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
    "g87": _KEYBOARD_FEATURE,
    "g75_usb": _KEYBOARD_FEATURE,
    "ajazz": (_frame("20 11 64 29 01 00 01 00 08", 65),),
}


def identity(info):
    if not isinstance(info, dict):
        return None, None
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
    if gate.col is not None:
        vid, pid = key
        if type(vid) is not int or type(pid) is not int:
            return False
        prefix = rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_{mi:02x}&col{gate.col:02x}#"
        if not path.casefold().startswith(prefix):
            return False
    if key == (0x2B0D, 0x0168):
        return page in (0xFF22, 0xFF82, 0xFF90) and 0 <= usage <= 0xFFFF
    if key == (0x391D, 0x1A37) and (page, usage) == (0xFF00, 1):
        # VHUB desktop 4.0.11 selects this alternate only by MI_01&Col01.
        return bool(re.search(r"&mi_01&col01(?:#|$)", path, re.I))
    if key == (0x41E4, 0x2201) and not re.search(r"&mi_01&col06(?:#|$)", path, re.I):
        return False
    if key == (0x3837, 0x3016):
        # #380 lists three FF00 siblings. Only the 8-in, zero-out Feature
        # interface is eligible. Do not select by collection order.
        in_len = info.get("input_report_length")
        out_len = info.get("output_report_length")
        feat_len = info.get("feature_report_length")
        if (type(in_len) is not int or in_len != 8
                or type(out_len) is not int or out_len != 0
                or ("feature_report_length" in info and (type(feat_len) is not int or feat_len != 520))):
            return False
    return (page, usage) == gate.collection


def directions(info):
    return ("feature",) if IDENTITIES[identity(info)][2] in FEATURE_PROTOCOLS else ("input", "output")


def protocol_for(info):
    # GearLink uses the control collection's own output ID and byte count.
    # Select once, before opening; never probe for a different framing.
    protocol = IDENTITIES[identity(info)][2]
    if protocol == "reload" and info.get("product_string") == COMPX_8K:
        return "compx8k"
    if protocol == "p729" and info.get("output_report_sizes") == {"3": 64}:
        return "p729_03"
    return protocol


def reports_proven(info):
    if not matches_collection(info):
        return False
    protocol = protocol_for(info)
    strict_io = GATES[identity(info)].col is not None
    if strict_io and (type(info.get("feature_report_length")) is not int
                      or info["feature_report_length"] != 0 or info.get("report_descriptor_error")):
        return False
    if protocol in ("tr50", "g4"):
        mfr = "GTAI" if protocol == "tr50" else "Jieli Technology"
        rel = info.get("release_number")
        feat_len = info.get("feature_report_length")
        if (type(rel) is not int or rel != 0x0100 or info.get("manufacturer_string") != mfr
                or type(feat_len) is not int or feat_len != 0):
            return False
    if protocol == "nut108":
        rel = info.get("release_number")
        feat_len = info.get("feature_report_length")
        if (info.get("manufacturer_string") != "LEKU"
                or type(rel) is not int or rel != 0x2004
                or type(feat_len) is not int or feat_len != 0):
            return False
    if protocol in ("tr50", "g4", "ikf55", "compx8k", "g75_usb", "nut108"):
        path = info["path"]
        if isinstance(path, bytes):
            path = path.decode("ascii", "replace")
        vid, pid = identity(info)
        mi = info.get("interface_number")
        if type(mi) is not int or not 0 <= mi <= 255:
            return False
        col = {"tr50": "&col02", "g4": "", "nut108": ""}.get(protocol, r"(?:&col[0-9a-f]{2})?")
        if not re.match(rf"^\\\\\?\\hid#vid_{vid:04x}&pid_{pid:04x}&mi_{mi:02x}{col}#", path, re.I):
            return False
    query = QUERIES[protocol][0]
    for direction in directions(info):
        sizes = info.get(direction + "_report_sizes")
        rid = 7 if protocol == "akg_n9" and direction == "input" else query[0]
        if strict_io or protocol in ("p729", "p729_03", "reload", "k99_usb", "tr50", "g4",
                                     "ikf55", "compx8k", "g75_usb", "nut108"):
            if (type(info.get(direction + "_report_length")) is not int
                    or not isinstance(sizes, dict) or len(sizes) != 1
                    or type(sizes.get(str(rid))) is not int):
                return False
        if (info.get(direction + "_report_length") != len(query)
                or not isinstance(sizes, dict) or sizes.get(str(rid)) != len(query)
                or info.get(direction + "_report_proof") not in ("caps", "descriptor")):
            return False
    return True


def valid_parent(info):
    vid, pid = identity(info)
    if type(vid) is not int or type(pid) is not int:
        return False
    parent = info.get("physical_id")
    pattern = rf"pnp:usb\\vid_{vid:04x}&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?\\[^\\/\s\x00-\x1f]+"
    return isinstance(parent, str) and bool(re.fullmatch(pattern, parent, re.I | re.ASCII))


def peers_proven(info, peers):
    """The normal TR50, G4 and shared 8K layouts must exist on this parent."""
    protocol = protocol_for(info)
    if protocol not in ("g4", "tr50", "compx8k"):
        return True
    same = [p for p in (peers or ()) if isinstance(p, dict) and identity(p) == identity(info) and valid_parent(p)
            and p["physical_id"].casefold() == info["physical_id"].casefold()]
    paths = [p.get("path") for p in same]
    if not all(isinstance(path, (str, bytes)) and path for path in paths):
        return False
    paths = [(path.decode("utf-8", "replace") if isinstance(path, bytes) else path).casefold()
             for path in paths]
    if (info not in same or any(p.get("product_string") != info["product_string"] for p in same)
            or len(set(paths)) != len(same)):
        return False

    def unique(page, usage, mi, lengths=None):
        rows = [p for p in same if (p.get("usage_page"), p.get("usage"), p.get("interface_number"))
                == (page, usage, mi)]
        if len(rows) != 1 or not rows[0].get("path") or rows[0]["path"] == info["path"]:
            return False
        p = rows[0]
        return lengths is None or (
            p.get("manufacturer_string") == info["manufacturer_string"]
            and p.get("release_number") == 0x0100
            and (p.get("input_report_length"), p.get("output_report_length")) == lengths)
    if protocol == "tr50":
        # Controllers 2 and 5 share this query. Boot identities reuse the PID;
        # require the normal consumer-control sibling seen in #2893.
        return (len(same) == 2 and unique(0x0C, 1, 3, (3, 0))
                and any(path.startswith(r"\\?\hid#vid_36eb&pid_1074&mi_03&col01#") for path in paths))
    if protocol == "g4":
        # The MI_04 report 02 is only corroboration and is NEVER opened.
        return unique(0xFF02, 2, 4, (64, 64))
    return unique(0xFF03, 0, 1) and unique(0xFF04, 2, 1)


def _paired_id_query():
    prefix = b"\x08\x01\0\0\0\x08" + os.urandom(4) + bytes(6)
    return prefix + bytes([(0x55 - sum(prefix)) & 255])


def transaction(protocol):
    reads = QUERIES[protocol]
    if protocol == "compx8k":
        return (_paired_id_query(), *reads, _paired_id_query())
    return reads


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


CONFIRMED_PROTOCOLS = frozenset({"g2_max"})


def parse(protocol, raw):
    """Single-frame status only. Never infer charging from a wired path."""
    query = QUERIES[protocol][-1]
    if protocol == "g4" and len(raw) == 65 and raw[:2] == b"\x55\x65" and raw[-1] == 0:
        raw = raw[:-1]  # ID already stripped, one trailing pad byte (MouseDock).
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
    elif protocol == "tr50":
        # The vendor consumes byte 4 as a percentage, not a band. BC means
        # charging with no level; FF is unavailable. Neither yields a card.
        if raw[:4] == b"\x02\x12\x01\0":
            return _reading(raw[4], False)
    elif protocol == "g4":
        if raw[:3] == b"\0\x55\x65" and raw[4] in (2, 3, 4):
            return _reading(raw[3], raw[4] == 3)
    elif protocol == "g2_max":
        if raw[3] in (3, 4, 10) and (raw[3] == 3 or raw[7] in (0, 1, 2)):
            status = hecate_g5max.parse_reply(raw, 0xD0, 64)
            if status:
                level, charging, known = status
                return _reading(level, charging if known else None)
    elif protocol == "vgn_king":
        if raw[8] == 0x08:
            # VHUB calls bit 1 of raw[16] the link mode, not a charging flag.
            return _reading(raw[17])
    elif protocol == "nut108":
        # The wireless module starts with a cached 100 even when absent.
        # Require 2.4G, wireless transport and connected; 100 also needs the full pin.
        level, flags = raw[3], raw[7]
        if (raw[1:3] == b"\x2e\0" and raw[4:7] == b"\x06\x02\x02"
                and not flags & 0xC0 and not any(raw[8:]) and (level < 100 or flags & 2)):
            return _reading(level, bool(flags & 1))
    elif protocol in ("taidu", "lomz", "ikf55"):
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
    elif protocol == "g75_usb":
        if raw[:8] == query[:8]:
            return _reading(raw[8], True if raw[9] == 0x10 else None)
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
    if protocol == "nut108":
        return raw in (_frame("28 02", 32), _frame("00 28 02", 33))
    if len(raw) != len(first) or raw[0] != first[0] or raw == first:
        return False
    if protocol == "cherry":
        return raw[3] == 0xAA and raw[7] not in (254, 255) and raw[8] == 255
    if protocol == "miclink":
        return raw[1] == 0x4D and raw[3] == 0x61
    if protocol == "uni64":
        return raw[:3] == first[:3] and sum(raw[:14]) & 255 == 255
    return False


def _as_bytes(raw) -> bytes:
    return bytes(raw) if raw else b""


def _drain(dev, size):
    for _ in range(16):
        if not dev.read(size, 1):
            return True
    return False


def _write_ok(written, expected):
    return type(written) is int and written > 0 and written >= expected


def _case_status(dev):
    # AM Master MusicSetting.refush: FACT-CMD 3 returns *case* level, not
    # earbud levels. No resends on busy, foreign replies or broken fragments.
    a, b, trigger = QUERIES["am_case"]
    for n, request in enumerate((a, b)):
        if not _write_ok(dev.write(request), len(request)):
            return None
        ack = _as_bytes(dev.read(21, 100))
        if ack and (len(ack) != 21 or ack[:3] != b"\x02UU" or ack[3] != n or ack[-2:] != b"__"):
            return None
    if not _drain(dev, 21):
        return None
    time.sleep(1.0)
    if not _write_ok(dev.write(trigger), len(trigger)):
        return None
    parts = []
    total = None
    for idx in range(16):
        chunk = _as_bytes(dev.read(21, 100 if idx == 0 else 15))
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


def _compx8k_status(dev, requests):
    paired = reading = None
    for request in requests:
        if not _write_ok(dev.write(request), 17):
            return None
        reply = _as_bytes(dev.read(17, 250))
        if (len(reply) != 17 or reply[:3] != request[:3] or reply == request
                or sum(reply) & 255 != 0x55 or not 1 <= reply[5] <= 10):
            return None
        if request[1] == 1:
            model = reply[10:13]
            if (reply[5] < 7 or model[0] != 41 or model[1] not in (13, 19, 20, 23)
                    or model[2] != 5 or (paired is not None and model != paired)):
                return None
            paired = model
        elif request[1] == 3:
            if reply[6] != 1:
                return None
        elif request[1] == 4:
            if reply[5] < 2 or reply[7] not in (0, 1):
                return None
            reading = _reading(reply[6], reply[7] == 1)
            if reading is None:
                return None
    return reading


# Read windows follow the hardware-verified upstream loop (vigil-watt akg.md section 2-3): a
# first claim needed 14 control reads before the receiver reported len=0, and empty or
# other-ID reads are retried inside the window instead of ending the round (#2578).
AKG_IDLE_READS = 20       # ~1 s before the single query
AKG_RESULT_READS = 60     # ~3 s after it, 50 ms apart
AKG_MALFORMED = object()


def _akg_fragment(dev):
    raw = _as_bytes(dev.get_input_report(7, 62))
    if len(raw) != 62 or raw[0] != 7:
        return None  # empty or other report: retry inside the window
    if raw[1] > 59 or (raw[1] and raw[2] != 0x80):
        return AKG_MALFORMED
    return raw[3:3 + raw[1]]  # The remaining bytes may contain old readings.


def _akg_status(dev, query):
    # Only the control input carries RACE messages on the N9. Require an
    # idle snapshot before the one request and a fresh ACK before any result.
    for _ in range(AKG_IDLE_READS):
        fragment = _akg_fragment(dev)
        if fragment is AKG_MALFORMED:
            return None
        if fragment is not None and not fragment:
            break
        time.sleep(0.05)
    else:
        return None
    if not _write_ok(dev.write(query), 62):
        return None
    pending = bytearray()
    prior = None
    acknowledged = False
    for _ in range(AKG_RESULT_READS):
        time.sleep(0.05)
        fragment = _akg_fragment(dev)
        if fragment is AKG_MALFORMED:
            return None
        if fragment is None:
            continue
        if not fragment:
            prior = None  # an idle snapshot resets the duplicate-fragment comparison
            continue
        if fragment == prior:
            continue
        prior = fragment
        pending.extend(fragment)
        level = None
        while len(pending) >= 4:
            size = 4 + int.from_bytes(pending[2:4], "little")
            if pending[0] != 5 or pending[1] not in (0x5B, 0x5C, 0x5D) or not 6 <= size <= 1024:
                return None
            if len(pending) < size:
                break
            message = pending[:size]
            del pending[:size]
            if message[4:6] != b"\xd6\x0c":
                continue
            if message[1] == 0x5B:
                if message[6:] != b"\0":
                    return None
                acknowledged, level = True, None
            elif message[1] == 0x5D and acknowledged:
                if size != 9 or message[6:8] != b"\0\0" or not 1 <= message[8] <= 100:
                    return None
                level = message[8]
        if level is not None and not pending:
            return _reading(level)
    return None


def _query(dev, protocol, requests):
    query = requests[-1]
    if protocol == "akg_n9":
        return _akg_status(dev, query)
    if protocol in FEATURE_PROTOCOLS:
        if not _write_ok(dev.send_feature_report(query), len(query)):
            return None
        return parse(protocol, _as_bytes(dev.get_feature_report(6, 520)))
    if not _drain(dev, len(query)):
        return None
    if protocol == "compx8k":
        return _compx8k_status(dev, requests)
    if protocol == "am_case":
        return _case_status(dev)
    if len(requests) == 2:
        first = requests[0]
        if not _write_ok(dev.write(first), len(first)) or not _ready(protocol, _as_bytes(dev.read(len(first), 300))):
            return None
    if not _write_ok(dev.write(query), len(query)):
        return None
    if protocol == "g2_max":
        return _g2_max_status(dev, len(query))
    if protocol == "g4":
        return _g4_status(dev, query)
    # A stale notification, busy reply or an offline flag must not lead to
    # a retry or a second command. Defer to the next scheduled poll.
    return parse(protocol, _as_bytes(dev.read(len(query), 350)))


def _g4_status(dev, query):
    # MouseDock ExpansionWire.Exchange/Wait (HeadsetExpansion.Dailing.cs, budget 2000 ms): after the
    # single 00 55 65 01 query, keep reading 50 ms reports and skip empty, echoed or non-55 65 frames
    # until the first power frame; that frame alone decides (#3132/#3004).
    deadline = time.monotonic() + 2.0
    for _ in range(128):
        if time.monotonic() >= deadline:
            break
        raw = _as_bytes(dev.read(len(query), 50))
        body = raw[1:] if raw[:1] == b"\0" else raw
        if not raw or query in (raw, b"\0" + raw) or body[:2] != b"\x55\x65":
            continue  # empty, the request read back (with or without its ID byte) or unrelated
        return parse("g4", raw)
    return None


def _g2_max_status(dev, size):
    # Octans (family_request.c L9701-9731) reads up to six 220 ms input reports after the
    # single D0 query and skips frames that are not a D0 35 BB status reply, like the
    # existing hecate_g5max reader (#3105). The first status reply decides; no resend.
    for _ in range(6):
        raw = _as_bytes(dev.read(size, 220))
        if len(raw) != size or raw[:3] != b"\xd0\x35\xbb" or raw[4] != 0 or raw[3] < 3:
            continue  # not a status reply; the request read back has length byte 01
        return parse("g2_max", raw)
    return None


class DriverQueriesProvider(Provider):
    name = "driver_queries"

    def __init__(self):
        self._diag = []

    def diagnostics(self):
        return list(self._diag)

    def poll(self):
        self._diag = []
        groups = {}
        peers = {}
        for vid in VENDORS:
            try:
                entries = hidlist.enumerate(vid)
            except OSError:
                self._diag.append(f"Enumeration {vid:04x} failed: nothing sent")
                continue
            for info in (entries or ()):
                if not isinstance(info, dict):
                    continue
                gate = GATES.get(identity(info))
                # Count sibling endpoints before filtering by product. A missing
                # or conflicting string must not make a duplicate appear unique.
                if gate and valid_parent(info):
                    parent = info["physical_id"].casefold()
                    peers.setdefault(parent, []).append(info)
                    if _matches_endpoint(info, gate):
                        groups.setdefault(parent, []).append(info)
        out = []
        for parent, candidates in groups.items():
            if not any(matches_collection(item) for item in candidates):
                continue
            usable = [item for item in candidates if reports_proven(item)]
            if len(usable) != 1 or (len(candidates) != 1 and identity(usable[0]) != (0x2B0D, 0x0168)):
                self._diag.append("Battery collection missing, unproven or ambiguous: nothing sent")
                continue
            info = usable[0]
            if not peers_proven(info, peers[parent]):
                self._diag.append("Receiver layout missing or ambiguous: nothing sent")
                continue
            name, kind, _ = IDENTITIES[identity(info)]
            protocol = protocol_for(info)
            if protocol == "compx8k":
                name = COMPX_8K  # No evidence for a specific retail model.
            if identity(info) == (0x258A, 0x02D7):
                name = BYKB_NAMES[info["product_string"]]
            path = info["path"]
            try:
                dev = hid_guard.open_device(self.name, allowed_paths=[path])
                try:
                    requests = dev.bind_driver_queries(info, peers=peers[parent])
                    dev.open_path(path)
                    reading = _query(dev, protocol, requests)
                finally:
                    try:
                        dev.close()
                    except (OSError, ValueError):
                        self._diag.append("Device close failed")
            except (OSError, ValueError, TypeError, hid_guard.HidWriteBlockedError):
                self._diag.append("Battery query failed")
                continue
            if reading is None:
                self._diag.append("Headset: no valid battery response" if kind == "headset" else "No valid battery response")
                continue
            level, charging = reading
            physical = info["physical_id"]
            now = datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")
            out.append(DeviceStatus(
                key=f"{self.name}:{physical}", name=name, level=level, kind=kind,
                source=self.name, physical_id=physical, connection_known=True,
                charging=bool(charging), charging_known=charging is not None,
                approx="~" if protocol == "reload" else "",
                verification_level="C", unconfirmed=(protocol not in CONFIRMED_PROTOCOLS),
                measured_at_utc=now, queried_at_utc=now))
        return out

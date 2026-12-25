"""Registry of declarative device families (architecture v2).

Families ship as JSON in ``engine/families/builtin/`` (and, later, in the
signed device pack). This module loads and validates them, answers the
offline questions the rest of the engine asks (which IDs, which collections
need report proof) and selects the one collection a family may read on a
physical device. Importing it never opens a device.

Probe families (whole-vendor identity) stay inert unless ``set_probe_enabled``
was called, which the host does only for users who opted in to beta probing.
"""
from __future__ import annotations

import json
import re
import threading
from pathlib import Path
from typing import Dict, List, Optional, Tuple

from .spec import Family, SpecError, parse_family

BUILTIN = Path(__file__).with_name("builtin")
MAX_FAMILY_BYTES = 256 * 1024
_registry_lock = threading.RLock()
_families: Optional[Dict[str, Family]] = None   # merged view: builtin + pack
_builtin: Optional[Dict[str, Family]] = None
_pack: Tuple[Family, ...] = ()
_probe_enabled = False
_RECEIVER_PARENTS = {
    ("durgod_k330w_passive", 0x2F68, 0x8041),
    ("xiberia", 0x36F9, 0xF001),
    ("xiberia_k03s_c001", 0x36F9, 0xC001),
    ("xiberia_actions_4801", 0x36F9, 0xF039),
    ("xiberia_actions_4801", 0x36F9, 0xC009),
    ("xiberia_actions_4801", 0x36F9, 0xF009),  # CROCIRIS T7 GT (#3626)
    ("xiberia_actions_4801", 0x10D6, 0x4801),  # K03S only (productString gate), #2864
    ("machenike_l7_air", 0x320F, 0x226F),
    ("razer_blackshark_v3_pro_rx", 0x1532, 0x0577),
    ("razer_blackshark_v3_pro_xbox_rx", 0x1532, 0x0A55),
    ("razer_blackshark_v3_pro_xbox_rx", 0x1532, 0x0A58),
    ("razer_blackshark_v3", 0x1532, 0x101B),
    ("dareu_jm_24g", 0x260D, 0x1114),
    ("dareu_jm_24g", 0x260D, 0x1156),
    ("dareu_jm_24g", 0x260D, 0x1175),
    ("dareu_jm_24g", 0x260D, 0x1257),
    ("dareu_jm_24g", 0x260D, 0x1261),
    ("misiom_aries_pro", 0x39A5, 0x3D21),
}
_XIBERIA_FF90_ONLY_TARGETS = frozenset({(0x36F9, 0xF002)})
_XIBERIA_CONSTANT_OUTPUT_FAMILIES = frozenset({
    "xiberia",
    "xiberia_k03s_c001",
    "xiberia_actions_4801",
    "aula_headset_38a6",
    "misiom_aries_pro",
})


def _is_link_or_junction(path: Path) -> bool:
    if path.is_symlink():
        return True
    is_junction = getattr(path, "is_junction", None)
    return bool(is_junction and is_junction())


def _unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"duplicate JSON key: {key}")
        result[key] = value
    return result


def _reject_constant(value):
    raise ValueError(f"invalid JSON constant: {value}")


def _read_family_json(path: Path):
    if _is_link_or_junction(path):
        raise ValueError("linked family file is not allowed")
    with path.open("rb") as stream:
        raw = stream.read(MAX_FAMILY_BYTES + 1)
    if len(raw) > MAX_FAMILY_BYTES:
        raise ValueError("family file exceeds size limit")
    return json.loads(
        raw.decode("utf-8"),
        object_pairs_hook=_unique_object,
        parse_constant=_reject_constant,
    )


def load(directory: Path = BUILTIN) -> Dict[str, Family]:
    directory = Path(directory)
    if _is_link_or_junction(directory):
        raise SpecError(f"{directory.name}: linked family directory is not allowed")
    result = {}
    for path in sorted(directory.glob("*.json")):
        try:
            family = parse_family(_read_family_json(path))
        except (OSError, UnicodeError, ValueError, SpecError) as error:
            raise SpecError(f"{path.name}: {error}") from None
        if path.stem != family.id:
            raise SpecError(f"{path.name}: file name must equal the family id")
        if family.id in result:
            raise SpecError(f"duplicate family {family.id}")
        result[family.id] = family
    owned = {}
    for family in result.values():
        for device in family.devices:
            norm_product = device.product_string.casefold() if device.product_string is not None else None
            key = (device.vendor_id, device.product_id, norm_product)
            if key in owned:
                raise SpecError(f"{family.id}: device also claimed by {owned[key]}")
            owned[key] = family.id
    return result


def builtin_families() -> Dict[str, Family]:
    global _builtin
    with _registry_lock:
        if _builtin is None:
            _builtin = load()
        return dict(_builtin)


def families() -> Dict[str, Family]:
    global _families
    with _registry_lock:
        if _families is None:
            merged = builtin_families()
            for family in _pack:
                merged.setdefault(family.id, family)   # a pack never overrides a builtin
            _families = merged
        return dict(_families)


def set_pack_families(pack_families) -> None:
    """Install the families of the current signed device pack (already validated
    by device_pack.parse_pack); an empty tuple removes them again."""
    global _pack, _families
    with _registry_lock:
        _pack = tuple(pack_families or ())
        _families = None


def builtin_listed_ids():
    return sorted((d.vendor_id, d.product_id, d.name, d.kind or f.kind, f.id)
                  for f in builtin_families().values() for d in f.devices)


def memory_key(physical: str) -> str:
    """Stable per-device key for read memory; never the raw (private) device path."""
    import hashlib
    return "unit-" + hashlib.sha256(str(physical).encode("utf-8")).hexdigest()[:24]


def set_probe_enabled(enabled: bool):
    global _probe_enabled
    with _registry_lock:
        _probe_enabled = bool(enabled)


def probe_enabled() -> bool:
    with _registry_lock:
        return _probe_enabled


def active() -> List[Family]:
    with _registry_lock:
        probe_on = _probe_enabled
        current = families()
    return [f for f in current.values() if not f.probe or probe_on]


def vendor_ids() -> Tuple[int, ...]:
    """Every vendor any family could read; the dispatcher's prefilter."""
    return tuple(sorted({vid for f in families().values() for vid in f.vendor_ids}))


def listed_ids():
    """(vid, pid, name, kind, family id) rows for exact listed devices; offline index."""
    return sorted((d.vendor_id, d.product_id, d.name, d.kind or f.kind, f.id)
                  for f in families().values() for d in f.devices)


def wants_caps(vendor_id: int, product_id: int, usage_page: int, usage: int) -> bool:
    """Whether topology should compute per-report byte sizes for this collection."""
    if (type(vendor_id) is not int or type(product_id) is not int
            or type(usage_page) is not int or type(usage) is not int):
        return False
    for family in active():
        if (usage_page, usage) not in family.collections:
            continue
        if any((d.vendor_id, d.product_id) == (vendor_id, product_id) for d in family.devices):
            return True
        if family.probe and vendor_id in family.probe_vendor_ids:
            return True
    return False


def listed_fallback_directions(vendor_id: int, product_id: int, usage_page: int, usage: int) -> Tuple[str, ...]:
    """Report directions required by explicitly listed (non-probe) families for this exact collection."""
    if (type(vendor_id) is not int or type(product_id) is not int
            or type(usage_page) is not int or type(usage) is not int):
        return ()
    dirs = set()
    for family in active():
        if (usage_page, usage) not in family.collections:
            continue
        if not any((d.vendor_id, d.product_id) == (vendor_id, product_id) for d in family.devices):
            continue
        if family.input_report is not None:
            dirs.add("input")
        if family.output_report is not None:
            dirs.add("output")
        if family.feature_report is not None:
            dirs.add("feature")
    return tuple(d for d in ("input", "output", "feature") if d in dirs)


def _proves(info: dict, direction: str, report) -> bool:
    if report is None:
        return True
    if not isinstance(info, dict):
        return False
    maximum = info.get(direction + "_report_length")
    sizes = info.get(direction + "_report_sizes")
    if type(maximum) is not int or maximum != report.length or not isinstance(sizes, dict):
        return False
    if sizes.get(str(report.report_id)) != report.length:
        return False
    return report.report_id != 0 or set(sizes) == {"0"}


def _xiberia_constant_output_proven(family: Family, info: dict) -> bool:
    """Allow C-Media 36F9 FF90:0001 constant-only 0x55/64 output reports (#1035/#1070).

    Windows HidP exposes Input 0x55 = 64B and OutputReportByteLength = 64 with zero
    output value/button caps when firmware marks Output 0x55 as Constant, whereas
    FF82:0001 exposes report 0x41 = 64B. Restricted strictly to listed xiberia FF90:0001.
    """
    if (family.id not in _XIBERIA_CONSTANT_OUTPUT_FAMILIES
            or (info.get("usage_page"), info.get("usage")) != (0xFF90, 0x0001)
            or family.input_report is None or family.output_report is None
            or (family.input_report.report_id, family.input_report.length) != (0x55, 64)
            or (family.output_report.report_id, family.output_report.length) != (0x55, 64)):
        return False
    in_sizes = info.get("input_report_sizes")
    return (_proves(info, "input", family.input_report)
            and isinstance(in_sizes, dict) and set(in_sizes) == {"85"}
            and info.get("output_report_sizes") is None
            and info.get("output_constant_only") is True
            and type(info.get("output_report_length")) is int
            and info.get("output_report_length") == 64
            and _proves(info, "feature", family.feature_report))


def _ajazz_aj200_input_0a_proven(family: Family, info: dict) -> bool:
    """Allow 363C FFA0:0002 receivers exposing Input 0x0A=64B + Output 0x0B=64B (#2204/#2257).

    Some 8K dongles (e.g. AUSDOM G04 Pro 8K 363C:FF9B, #2257) also declare a 256B OTA
    output report (0xA2) in the same FFA0:0002 collection, raising output_report_length
    to 256 while Report 0x0B remains 64B in output_report_sizes.
    """
    if (family.id != "ajazz_aj200"
            or (info.get("usage_page"), info.get("usage")) != (0xFFA0, 0x0002)
            or family.input_report is None or family.output_report is None
            or (family.input_report.report_id, family.input_report.length) != (0x0B, 64)
            or (family.output_report.report_id, family.output_report.length) != (0x0B, 64)):
        return False
    in_len = info.get("input_report_length")
    in_sizes = info.get("input_report_sizes")
    out_len = info.get("output_report_length")
    out_sizes = info.get("output_report_sizes")
    out_ok = _proves(info, "output", family.output_report) or (
        type(out_len) is int and out_len in (64, 128, 256)
        and isinstance(out_sizes, dict) and bool(out_sizes)
        and all(type(n) is int and 2 <= n <= out_len for n in out_sizes.values())
        and max(out_sizes.values()) == out_len
        and out_sizes.get(str(family.output_report.report_id)) == family.output_report.length
    )
    return (type(in_len) is int and in_len == 64
            and isinstance(in_sizes, dict) and in_sizes.get("10") == 64
            and out_ok
            and _proves(info, "feature", family.feature_report))


def proven(family: Family, info: dict) -> bool:
    if not isinstance(info, dict):
        return False
    return ((_proves(info, "input", family.input_report)
             and _proves(info, "output", family.output_report)
             and _proves(info, "feature", family.feature_report))
            or _xiberia_constant_output_proven(family, info)
            or _ajazz_aj200_input_0a_proven(family, info))


def _valid_hid_path(value) -> bool:
    if isinstance(value, bytes):
        return bool(value) and b"\x00" not in value
    if isinstance(value, str):
        return bool(value.strip()) and "\x00" not in value
    return False


def _int_tuple(info: dict, *keys: str):
    vals = []
    for key in keys:
        val = info.get(key)
        if type(val) is not int:
            return None
        vals.append(val)
    return tuple(vals)


def select(infos: List[dict]):
    """Per physical device: [(family, device row, collection info)] that may be read.

    A family gets a collection only if exactly one collection on this physical
    device matches its identity and shape and proves its reports; ambiguity
    sends nothing. Returns also human-readable reasons for diagnostics.
    """
    if not infos:
        return [], []
    rows = [row for row in infos if isinstance(row, dict)]
    if not rows:
        return [], []
    chosen, notes = [], []
    ff90_by_pid = {}
    for family in active():
        matches = []
        for info in rows:
            col = _int_tuple(info, "usage_page", "usage")
            if col is None or col not in family.collections:
                continue
            if hasattr(family, "port_matches") and not family.port_matches(info):
                continue
            if family.interface is not None:
                iface = info.get("interface_number")
                if type(iface) is not int or iface != family.interface:
                    continue
            device = family.device_for(info.get("vendor_id"), info.get("product_id"), info.get("product_string"))
            if device is None:
                continue
            if (family.id, device.vendor_id, device.product_id) in _RECEIVER_PARENTS:
                parent = info.get("physical_id")
                expected = rf"pnp:usb\\vid_{device.vendor_id:04x}&pid_{device.product_id:04x}(?:&rev_[0-9a-f]{{4}})?\\[^\\/\s\x00-\x1f]+"
                if not isinstance(parent, str) or not re.fullmatch(expected, parent, re.I | re.ASCII):
                    continue
            if family.id == "xiberia" and (device.vendor_id, device.product_id) in _XIBERIA_FF90_ONLY_TARGETS:
                # #846 (K06S F002), #1035 (K03S C001) and #2053/#2074 (10D6:4801) identify FF90 as the
                # battery interface. Count all FF90 rows on this receiver, even without name/caps.
                vid, pid = device.vendor_id, device.product_id
                target_key = (vid, pid)
                if target_key not in ff90_by_pid:
                    ff90_by_pid[target_key] = [
                        row for row in rows
                        if _int_tuple(row, "vendor_id", "product_id", "usage_page", "usage") == (vid, pid, 0xFF90, 1)
                    ]
                    if len(ff90_by_pid[target_key]) != 1:
                        notes.append(f"xiberia: {len(ff90_by_pid[target_key])} {pid:04X} FF90 collections, expected one")
                if len(ff90_by_pid[target_key]) != 1 or info is not ff90_by_pid[target_key][0]:
                    continue
            matches.append((device, info))
        if not matches:
            continue
        if family.id == "durgod_k330w_passive":
            # The USB identity is the hub, not a paired keyboard (#1840).
            endpoints = [i for i in rows if _int_tuple(i, "vendor_id", "product_id", "usage_page", "usage") == (0x2F68, 0x8041, 0xFFC2, 2)]
            if (len(endpoints) != 1 or endpoints[0].get("manufacturer_string") != "Hoksi Technology"
                    or type(endpoints[0].get("release_number")) is not int
                    or endpoints[0].get("release_number") != 0x0111):
                continue
        proved = [(d, i) for d, i in matches if proven(family, i) and _valid_hid_path(i.get("path"))]
        if (len(proved) == 1 and family.id in _XIBERIA_CONSTANT_OUTPUT_FAMILIES
                and _xiberia_constant_output_proven(family, proved[0][1])):
            vid, pid = proved[0][0].vendor_id, proved[0][0].product_id
            ff90_rows = [row for row in rows
                         if _int_tuple(row, "vendor_id", "product_id", "usage_page", "usage") == (vid, pid, 0xFF90, 1)]
            if len(ff90_rows) != 1:
                notes.append(f"xiberia: {len(ff90_rows)} {pid:04X} FF90 collections, expected one")
                continue
        if len(proved) != 1:
            notes.append(f"{family.id}: {len(matches)} candidate collection(s), {len(proved)} with report proof; nothing sent")
            continue
        chosen.append((family, proved[0][0], proved[0][1]))
    return chosen, notes

"""Strict, immutable device-pack snapshot; signature verification is host-owned.

The bundled schema is the authoritative structural contract. This deliberately
small validator implements exactly its keywords without a runtime dependency.
All validation precedes semantic row selection, so a malformed rejected row
cannot hide a whole-pack error. No pack ever changes protocol parameters of an
existing reader; loader 2 may add declarative families (architecture v2), each
validated by the same parser and safety rules as the builtin family files.
"""
from __future__ import annotations

from collections import Counter
from dataclasses import dataclass, replace
from datetime import datetime
from functools import lru_cache
import json
import os
from pathlib import Path
import re
import stat

from providers.profiles import builtin_ids, profiles

MAX_BYTES = 256 * 1024
MAX_ENTRIES = 2000
MAX_FAMILIES = 128
BRAND_PROVIDERS = frozenset((
    "families",
    "atk_headset", "atk_n9_serial", "atk_hechi", "atk_hfd_keyboard", "atk_axe_gamepad", "atk_holtek",
    "vaxee", "nuphy_io", "logitech_f2", "nintendo_switch", "eightbitdo",
    "dareu_hs", "dareu_headset", "eweadn_x98_8k", "incott",
    "aula_sc580se", "bigbigwon", "gamesir", "zowie", "hyperx_flight2", "edifier_audio", "sony_inzone_h9",
    "razer_kraken_v3pro", "vgn_f1_compx",
    "razer", "audeze", "wlmouse", "mchose", "mchose_headset", "hyperx_alpha2", "hyperx_cloud3",
    "mchose_qhw_keyboard", "mchose_glw_keyboard",
    "mchose_by_keyboard",
    "moondrop",
    "misiom_scorpio",
    "sony_inzone", "sony_gamepad", "ikf_headset", "pmo_keyboard", "darmoshark_m3", "darkrim_headset", "barracuda_x", "mchose_k99v3", "mchose_v9pro2",
    "zhuaudio",
    "cherry", "cherry_mw5500",
    "aula_mouse", "aula_keyboard", "aula_f87v2c", "weikav_nut75", "veekos_shine60",
    "lingbao",
    "g3m", "mchose_g3v2", "eweadn", "eweadn_s9pro", "valkyrie", "eweadn_x23", "eweadn_x87", "flydigi", "betop", "betop_t9",
    "vgn_keyboard", "vgn_keyboard_wired", "vgn_beiying", "vgn_v4_keyboard",
    "vgn_dragonfly3", "ninjutso_legacy",
    "dareu", "delux", "vgn_ry_ms", "vgn_kc2", "ajazz_aj179_nlp", "ajazz_ak980", "am_infinity_97",
    "inphic",
    "fa6x_passive",
    "rainyrt",
    "hyperx", "hyperx_cloud_flight", "hyperx_flight_s", "hyperx_stinger_core", "hecate_g5max", "langtu_m8led", "leobog_gm3", "aula_sc360se", "keychron", "pulsar", "rapoo", "rapoo_mt560", "rapoo_vt9", "jbl", "logitech", "steelseries", "barracuda",
    "asus", "asus_omni", "asus_azoth", "asus_headset", "gwolves", "lofree", "astro", "corsair", "lamzu", "am_infinity",
    "steelseries_elite", "logitech_centurion", "hyperx_cloud3s", "nzxt", "xiaomi_mouse", "lunafury",
    "atk_mercury", "vgn_zhou", "bloody_r72pro", "acer_okr239", "machenike_l7mix", "atk_nearlink",
    "machenike_iton", "vgn_siren_v2", "sony_inzone_mouse", "akko_yzw", "ikbc_1a81", "leadjoy_zhiwan", "blackshark_joybuds_ble", "saitek_rat9", "driver_queries",
))


@dataclass(frozen=True)
class Match:
    vendor_id: int
    product_id: int
    interface_number: int | None = None
    usage_page: int | None = None
    usage: int | None = None

    def matches(self, info):
        if not isinstance(info, dict):
            return False
        for field, value in (
            ("vendor_id", self.vendor_id), ("product_id", self.product_id),
            ("interface_number", self.interface_number), ("usage_page", self.usage_page),
            ("usage", self.usage),
        ):
            if value is None:
                continue
            actual = info.get(field)
            if type(actual) is not int or actual != value:
                return False
        return True


@dataclass(frozen=True)
class Entry:
    provider: str
    profile: str
    profile_rev: int
    match: Match
    name: str
    kind: str
    level: str = "C"
    source: str = ""


@dataclass(frozen=True)
class Disabled:
    provider: str
    vendor_id: int
    product_id: int
    reason: str

    def diagnostic(self):
        return {"provider": self.provider, "vendorId": f"{self.vendor_id:04X}",
                "productId": f"{self.product_id:04X}", "reason": self.reason}


@dataclass(frozen=True)
class DevicePack:
    version: int | None = None
    entries: tuple[Entry, ...] = ()
    disabled: tuple[Disabled, ...] = ()
    rejected: tuple[str, ...] = ()
    loaded: bool = False
    # Original validated bytes decoded once. Children receive this snapshot,
    # never a pathname that might change after the manager's ready handshake.
    document: str = ""
    # Loader 2: accepted families.spec.Family objects, never overriding builtins.
    families: tuple = ()
    family_refs: tuple = ()
    loader: int | None = None

    def is_disabled(self, provider, vendor_id, product_id):
        return self.loaded and any((d.provider, d.vendor_id, d.product_id) ==
                                  (provider, vendor_id, product_id) for d in self.disabled)

    def diagnostic(self):
        return {"version": self.version, "entries": len(self.entries),
                "loader": self.loader,
                "accepted": len(self.entries) + len(self.disabled) + len(self.families) + len(self.family_refs),
                "families": [f.id for f in self.families],
                "familyRefs": [{"familyRef": r.family_id, "familyRevision": r.revision,
                                "devices": len(r.devices)} for r in self.family_refs],
                "disabled": [d.diagnostic() for d in self.disabled],
                "rejected": list(self.rejected), "loaded": self.loaded}

    def select_inventory(self, provider, inventory):
        """Exact provider-scoped deny rules plus hard pack match constraints."""
        if not self.loaded:
            return list(inventory)
        entries = {(d.match.vendor_id, d.match.product_id): d for d in self.entries
                   if d.provider == provider}
        selected = []
        for info in inventory:
            if not isinstance(info, dict):
                continue
            vid, pid = info.get("vendor_id"), info.get("product_id")
            if type(vid) is not int or type(pid) is not int:
                selected.append(info)
                continue
            pair = (vid, pid)
            if self.is_disabled(provider, *pair):
                continue
            entry = entries.get(pair)
            if entry is None or entry.match.matches(info):
                selected.append(info)
        return selected


EMPTY_PACK = DevicePack()


def _object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("duplicate_key")
        result[key] = value
    return result


def _constant(_value):
    raise ValueError("non_json_number")


@lru_cache(maxsize=1)
def _schema():
    return json.loads(Path(__file__).with_name("device_pack_schema.json").read_text(encoding="utf-8"))


def _validate(value, rule, root, path="pack"):
    if "$ref" in rule:
        rule = root["$defs"][rule["$ref"].removeprefix("#/$defs/")]
    expected = {"object": dict, "array": list, "string": str, "integer": int}[rule["type"]]
    if type(value) is not expected:
        raise ValueError(path + ": invalid_type")
    if rule.get("x-family-spec"):
        return  # structure is owned by families.spec.parse_family (see _pack_families)
    if "const" in rule and value != rule["const"] or "enum" in rule and value not in rule["enum"]:
        raise ValueError(path + ": unsupported_value")
    if expected is dict:
        props = rule["properties"]
        if set(value) - set(props):
            raise ValueError(path + ": unknown_field")
        if set(rule.get("required", ())) - set(value):
            raise ValueError(path + ": missing_field")
        for key, item in value.items():
            _validate(item, props[key], root, path + "." + key)
    elif expected is list:
        if len(value) > rule["maxItems"]:
            raise ValueError(path + ": too_many_entries")
        for index, item in enumerate(value):
            _validate(item, rule["items"], root, f"{path}[{index}]")
    elif expected is str:
        if not rule.get("minLength", 0) <= len(value) <= rule.get("maxLength", MAX_BYTES):
            raise ValueError(path + ": invalid_length")
        if "pattern" in rule and re.fullmatch(rule["pattern"], value) is None:
            raise ValueError(path + ": invalid_format")
        if rule.get("x-printable") and value and not value.isprintable():
            raise ValueError(path + ": non_printable")
        if rule.get("format") == "date-time":
            try:
                datetime.strptime(value, "%Y-%m-%dT%H:%M:%SZ")
            except ValueError:
                raise ValueError(path + ": invalid_datetime") from None
    elif not rule.get("minimum", 0) <= value <= rule.get("maximum", 10**10):
        raise ValueError(path + ": out_of_range")


def parse_pack(document):
    """Parse bytes/text. Whole-pack errors return an inert fallback, never raise."""
    try:
        if not isinstance(document, (bytes, str)):
            raise ValueError("invalid_document_type")
        raw = document if isinstance(document, bytes) else document.encode("utf-8")
        if len(raw) > MAX_BYTES:
            raise ValueError("file_too_large")
        text = raw.decode("utf-8")
        data = json.loads(text, object_pairs_hook=_object, parse_constant=_constant)
        schema = _schema()
        _validate(data, schema, schema)
        if len(data["entries"]) + len(data["disabled"]) > MAX_ENTRIES:
            raise ValueError("too_many_entries")
        if "families" in data and data["loader"] < 2:
            raise ValueError("families_require_loader_2")
        catalog = profiles()
        # Check revisions/field permissions even on rows later rejected for a
        # duplicate ID. Unknown profiles are row errors; known revisions aren't.
        for index, entry in enumerate(data["entries"]):
            choices = [p for p in catalog if (p.provider, p.name) ==
                       (entry["provider"], entry["profile"])]
            if choices and entry["profileRev"] not in {p.revision for p in choices}:
                raise ValueError(f"entries[{index}]: unsupported_profileRev")
            for profile in choices:
                if profile.revision == entry["profileRev"] and set(entry["match"]) - profile.match_fields:
                    raise ValueError(f"entries[{index}]: disallowed_match_field")
        counts = Counter((int(e["match"]["vendorId"], 16), int(e["match"]["productId"], 16))
                         for e in data["entries"])
        builtins = builtin_ids()
        accepted, disabled, rejected = [], [], []
        for index, entry in enumerate(data["entries"]):
            match = entry["match"]
            vid, pid = int(match["vendorId"], 16), int(match["productId"], 16)
            choices = [p for p in catalog if (p.provider, p.name, p.revision) ==
                       (entry["provider"], entry["profile"], entry["profileRev"])]
            reason = ("native_provider_not_supported" if entry["provider"].startswith("native_") else
                      "builtin_id_conflict" if (vid, pid) in builtins else
                      "duplicate_id_or_multiple_profiles" if counts[vid, pid] > 1 else
                      "unknown_profile" if not choices else
                      "multiple_profiles" if len(choices) != 1 else
                      "profile_vendor_mismatch" if vid not in choices[0].vendor_ids else
                      "profile_kind_mismatch" if entry["kind"] != choices[0].kind else "")
            if reason:
                rejected.append(f"entries[{index}]: {reason}")
                continue
            accepted.append(Entry(entry["provider"], entry["profile"], entry["profileRev"],
                                  Match(vid, pid, match.get("interfaceNumber"),
                                        int(match["usagePage"], 16) if "usagePage" in match else None,
                                        int(match["usage"], 16) if "usage" in match else None),
                                  entry["name"], entry["kind"], entry.get("level", "C"), entry.get("source", "")))
        for index, item in enumerate(data["disabled"]):
            if item["provider"] not in BRAND_PROVIDERS:
                rejected.append(f"disabled[{index}]: unsupported_provider")
                continue
            disabled.append(Disabled(item["provider"], int(item["vendorId"], 16),
                                     int(item["productId"], 16), item["reason"]))
        families, refs = _pack_families(data.get("families", []), accepted, rejected, data["packVersion"])
        return DevicePack(data["packVersion"], tuple(accepted), tuple(disabled), tuple(rejected), True,
                          document=text, families=families, family_refs=refs, loader=data["loader"])
    except (ValueError, TypeError, UnicodeError, RecursionError, OSError) as error:
        # No untrusted names, paths or JSON payloads in diagnostic exceptions.
        reason = str(error) if type(error) is ValueError else type(error).__name__
        return DevicePack(rejected=("pack: " + reason[:160],))


@lru_cache(maxsize=1)
def _claimed_ids():
    """(vid, pid) already read by any builtin reader or builtin family."""
    from known_ids import build_index
    import families as registry
    claimed = {(d["vendorId"], d["productId"]) for d in build_index(include_packs=False)["devices"]}
    claimed |= {(vid, pid) for vid, pid, *_ in registry.builtin_listed_ids()}
    return frozenset(claimed) | builtin_ids()


def _family_ref(row, builtin, version):
    import families as registry
    from families.spec import parse_devices, SpecError
    fid = row["familyRef"]
    if not isinstance(fid, str) or fid not in builtin:
        raise ValueError("unknown_family_ref")
    if set(row) != {"familyRef", "familyRevision", "devices"}:
        raise ValueError("invalid_family_ref_fields")
    revision = registry.family_revision(fid)
    if not revision or row["familyRevision"] != revision:
        raise ValueError("family_revision_mismatch")
    try:
        devices = parse_devices(row["devices"])
    except SpecError:
        raise ValueError("invalid_family_devices") from None
    base = builtin[fid]
    if not devices or any(d.vendor_id not in base.vendor_ids or
                          (d.kind and d.kind != base.kind) for d in devices):
        raise ValueError("family_identity_mismatch")
    return registry.PackRef(fid, revision, devices, version, "family:" + fid)


def _pack_families(rows, entries, rejected, version):
    """Loader 2 accepts identity-only references and legacy read-only family specs."""
    if not rows:
        return (), ()
    import families as registry
    from families.spec import parse_family
    try:
        claimed = _claimed_ids()
        builtin = registry.builtin_families()
    except Exception:
        rejected.extend(f"families[{i}]: claimed_ids_unavailable" for i in range(len(rows)))
        return (), ()
    claimed = claimed | {(e.match.vendor_id, e.match.product_id) for e in entries}
    parsed = []
    for index, row in enumerate(rows):
        if "familyRef" in row:
            try:
                ref = _family_ref(row, builtin, version)
            except ValueError as error:
                rejected.append(f"families[{index}]: {error}")
                continue
            parsed.append((index, ref.family_id, ref, ref.pairs))
        else:
            try:
                family = parse_family(row)
            except (ValueError, TypeError, KeyError):
                rejected.append(f"families[{index}]: invalid_family")
                continue
            if family.id in builtin:
                rejected.append(f"families[{index}]: builtin_family_conflict")
                continue
            # A schema-valid byte string is not evidence that a command is a
            # query. Legacy transmitting specs must reuse an audited protocol.
            if (any(r.transport in ("feature", "output") for r in family.reads) or family.dpi) and not any(
                    family.reads == base.reads and family.dpi == base.dpi
                    and family.input_report == base.input_report and family.output_report == base.output_report
                    and family.feature_report == base.feature_report for base in builtin.values()):
                rejected.append(f"families[{index}]: unreviewed_query")
                continue
            parsed.append((index, family.id, family, family.listed_pairs()))
    ids = Counter(fid for _, fid, _, _ in parsed)
    owners = Counter(p for _, _, _, pairs in parsed for p in pairs)
    excluded = {(vid, pid) for f in builtin.values() for vid in f.vendor_ids for pid in f.exclude_product_ids}
    accepted, refs = [], []
    for index, fid, family, pairs in parsed:
        reason = ("duplicate_family_id" if ids[fid] > 1 else
                  "builtin_id_conflict" if pairs & claimed else
                  "excluded_product_id" if pairs & excluded else
                  "duplicate_id" if any(owners[p] > 1 for p in pairs) else "")
        if reason:
            rejected.append(f"families[{index}]: {reason}")
        elif isinstance(family, registry.PackRef):
            refs.append(family)
        else:
            reserved = frozenset(p for p in claimed if p[0] in family.probe_vendor_ids)
            accepted.append(replace(family, probe_exclude_pairs=reserved))
    return tuple(accepted), tuple(refs)


def _is_link_or_reparse(path: Path) -> bool:
    if path.is_symlink():
        return True
    is_junction = getattr(path, "is_junction", None)
    if is_junction is not None and is_junction():
        return True
    try:
        st = os.lstat(path)
    except OSError:
        return False
    if stat.S_ISLNK(st.st_mode):
        return True
    reparse_flag = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x0400)
    return bool(getattr(st, "st_file_attributes", 0) & reparse_flag)


def _reject_links(path: Path) -> None:
    for current in (path, *path.parents):
        if _is_link_or_reparse(current):
            raise ValueError("linked_path")


def load_pack(path=None):
    if path is None:
        return EMPTY_PACK
    try:
        target = Path(path)
        _reject_links(target)
        lstat_info = os.lstat(target)
        if not stat.S_ISREG(lstat_info.st_mode):
            return DevicePack(rejected=("pack: file_unreadable",))
        flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_NOFOLLOW", 0)
        fd = os.open(target, flags)
        try:
            if not stat.S_ISREG(os.fstat(fd).st_mode):
                raise ValueError("not_regular_file")
            stream = os.fdopen(fd, "rb")
        except BaseException:
            os.close(fd)
            raise
        with stream:
            return parse_pack(stream.read(MAX_BYTES + 1))
    except (OSError, ValueError):
        return DevicePack(rejected=("pack: file_unreadable",))

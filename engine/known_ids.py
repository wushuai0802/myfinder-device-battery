"""Offline triage index. Use protocol data; never import/run a HID reader.

IDs in the JSON are integers; source is 'builtin' or 'pack'. Migrated providers
use the offline profile registry; legacy providers are parsed statically.
Optional devices/pack/*.json files use the engine's device-pack validator.
--engine-root reads another snapshot's engine directory strictly as data and
does not use the current checkout's builtin profile IDs.
Rejected packs/rows and unrecognised modules are reported in unparsed.
For provider sources, unparsed lists modules with no indexed IDs; partial maps
modules with indexed IDs but incomplete coverage to an explanatory reason.
Device rows with a model-identification or product-name gate include
requiresModelMatch: true; absence means false (the legacy row shape is kept).
"""
from __future__ import annotations

import argparse
import ast
import json
from pathlib import Path
import sys


# Isolated Python (-I) omits the script directory on ordinary Python installs.
ENGINE = Path(__file__).resolve().parent
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

from device_pack import load_pack
from providers.profiles import profiles, registered_ids


# Explicit table meanings prevent protocol opcodes/model numbers becoming PIDs.
# Only the name (first tuple item) is needed; parser function references are inert.
TABLES = {
    "atk_headset": ("PIDS",),
    "atk_n9_serial": ("PIDS",),
    "atk_hechi": ("PIDS",),
    "atk_hfd_keyboard": ("PIDS",),
    "atk_axe_gamepad": ("IDENTITIES",),
    "ajazz_aj179_nlp": ("PIDS",),
    "ajazz_ak980": ("WIRED_PIDS",),
    "am_infinity_97": ("PIDS",),
    "inphic": ("PIDS",),
    "betop": ("PIDS",),
    "astro": ("PIDS",), "asus": ("KNOWN",), "asus_omni": ("PIDS",), "asus_headset": ("PIDS",), "audeze": ("KNOWN",),
    "corsair": ("PIDS", "BRAGI_PIDS"), "gwolves": ("WIRED", "MODELS"),
    "hyperx": ("PIDS",), "hyperx_cloud3": ("PIDS",),
    "hyperx_cloud_flight": ("PIDS",),
    "hyperx_cloud3s": ("PIDS",), "jbl": ("PIDS",),
    "keychron": ("PIDS",), "lamzu": ("IDENTITIES",), "lofree": ("DONGLES",),
    "logitech": ("HEADSETS",), "logitech_centurion": ("PIDS",),
    "mchose": ("A5_PIDS",), "mchose_headset": ("PIDS",), "nzxt": ("PIDS",), "pulsar": ("PIDS", "NANO_PIDS"),
    "mchose_qhw_keyboard": ("PIDS",), "mchose_glw_keyboard": ("PIDS",), "mchose_k99v3": ("PIDS",),
    "mchose_v9pro2": ("PIDS",),
    "mchose_by_keyboard": ("PIDS",),
    "moondrop": ("PIDS",),
    "misiom_scorpio": ("PIDS",),
    "sony_inzone": ("PIDS",),
    "sony_gamepad": ("PIDS",),
    "ikf_headset": ("PIDS",),
    "pmo_keyboard": ("PIDS",),
    "darmoshark_m3": ("PIDS",),
    "darkrim_headset": ("PIDS",),
    "barracuda": ("PIDS",),
    "barracuda_x": ("PIDS",),
    "zhuaudio": ("PIDS",),
    "g3m": ("PIDS",), "eweadn": ("PIDS",), "flydigi": ("PIDS",),
    "eweadn_s9pro": ("PIDS",),
    "valkyrie": ("PIDS",),
    "vgn_keyboard": ("PIDS",), "vgn_keyboard_wired": ("PIDS",),
    "cherry": ("PIDS",), "cherry_mw5500": ("PIDS",),
    "hyperx_flight_s": ("PIDS",),
    "hyperx_stinger_core": ("PIDS",),
    "hecate_g5max": ("PIDS",),
    "langtu_m8led": ("PIDS",),
    "leobog_gm3": ("PIDS",),
    "aula_sc360se": ("PIDS",),
    "asus_azoth": ("PIDS",), "mchose_g3v2": ("PIDS",),
    "eweadn_x23": ("PIDS",), "eweadn_x87": ("PIDS",), "eweadn_x98_8k": ("PIDS",),
    "weikav_nut75": ("PIDS",), "veekos_shine60": ("PIDS",),
    "aula_mouse": ("PIDS",), "aula_keyboard": ("PIDS",), "aula_f87v2c": ("PIDS",),
    "lingbao": ("PIDS",),
    "vgn_beiying": ("PIDS",),
    "vgn_v4_keyboard": ("PIDS", "ATK_PIDS", "GRAVASTAR_PIDS"),
    "rapoo": ("PIDS", "KEYBOARD_PIDS"),
    "rapoo_mt560": ("PIDS",),
    "rapoo_vt9": ("PIDS",),
    "fa6x_passive": ("PIDS",),
    "rainyrt": ("PIDS",),
    "dareu": ("PIDS",), "dareu_hs": ("PIDS",), "dareu_headset": ("PIDS",), "delux": ("PIDS",), "vgn_ry_ms": ("PIDS",), "vgn_kc2": ("PIDS",),
    "vgn_dragonfly3": ("PIDS",), "ninjutso_legacy": ("PIDS",),
    "steelseries": ("MODELS", "MOUSE_MODELS", "CLASSIC_MODELS"),
    "steelseries_elite": ("PIDS",), "wlmouse": ("KNOWN",), "razer": ("KNOWN",),
    "xiaomi_mouse": ("PIDS",),
    "lunafury": ("PIDS",),
    "vaxee": ("PIDS",),
    "nuphy_io": ("PIDS",),
    "atk_holtek": ("PIDS",),
    "logitech_f2": ("PIDS",),
    "nintendo_switch": ("PIDS",),
    "eightbitdo": ("PIDS",),
    "atk_mercury": ("PIDS",),
    "vgn_zhou": ("PIDS",),
    "incott": ("PIDS",),
    "aula_sc580se": ("PIDS",),
    "bigbigwon": ("IDENTITIES",),
    "gamesir": ("PIDS",),
    "zowie": ("PIDS",),
    "hyperx_flight2": ("PIDS",),
    "edifier_audio": ("PIDS",),
    "sony_inzone_h9": ("PIDS",),
    "bloody_r72pro": ("PIDS",),
    "acer_okr239": ("PIDS",),
    "machenike_l7mix": ("PIDS",),
    "atk_nearlink": ("PIDS",),
    "razer_kraken_v3pro": ("PIDS",),
    "vgn_f1_compx": ("PIDS",),
    "betop_t9": ("PIDS",),
    "machenike_iton": ("PIDS",),
    "vgn_siren_v2": ("PIDS",),
    "sony_inzone_mouse": ("PIDS",),
    "akko_yzw": ("PIDS",),
    "ikbc_1a81": ("PIDS",),
    "leadjoy_zhiwan": ("PIDS",),
    "blackshark_joybuds_ble": ("PIDS",),
    "saitek_rat9": ("PIDS",),
    "driver_queries": ("IDENTITIES",),
}
SINGLE = {"am_infinity", "hyperx_alpha2"}
# Receiver IDs shared by unrelated device models.
SHARED_UNINDEXED = frozenset({(0x05AC, 0x024F), (0x093A, 0x522C), (0x36B0, 0x3002),
                              (0x36B0, 0x2003),  # Shared RDMCTMZT 2.4G dongle (Moon75 product-string gated).
                              (0x2F68, 0x8041),  # Infinite Link: paired PID is only known from a frame.
                              (0x342D, 0xE554),  # NUT108 stock firmware has no SignalRGB battery extension.
                              (0x3554, 0xFB35), (0x3654, 0x4255),  # shared receivers, G3 vs G4
                              (0x0D8C, 0x0334)})  # The observed V11 Max report 02 is NOT supported.
HELPERS = {"__init__", "base", "hidlist", "blackshark", "blackshark2020", "blackshark_hyperspeed",
           "profiles", "razer_v4",
           "aula_f99max"}


class StaticSource:
    def __init__(self, path):
        self.tree = ast.parse(path.read_text(encoding="utf-8-sig"))
        self.values = {}
        for node in self.tree.body:
            targets = node.targets if isinstance(node, ast.Assign) else (
                [node.target] if isinstance(node, ast.AnnAssign) else [])
            for target in targets:
                self._bind(target, node.value)

    def _bind(self, target, value):
        if isinstance(target, ast.Name):
            self.values[target.id] = value
        elif isinstance(target, (ast.Tuple, ast.List)) and isinstance(value, (ast.Tuple, ast.List)):
            for child, item in zip(target.elts, value.elts):
                self._bind(child, item)

    def resolve(self, node, seen=frozenset()):
        if isinstance(node, ast.Name):
            if node.id in seen or node.id not in self.values:
                raise ValueError("not a static constant")
            return self.resolve(self.values[node.id], seen | {node.id})
        if node is None:
            raise ValueError("missing constant")
        return node

    def literal(self, node):
        node = self.resolve(node)
        if isinstance(node, (ast.List, ast.Tuple, ast.Set)):
            return [self.literal(item) for item in node.elts]
        return ast.literal_eval(node)

    def get(self, key):
        return self.literal(self.values[key])

    def table(self, key):
        node = self.resolve(self.values[key])
        if not isinstance(node, ast.Dict) or any(k is None for k in node.keys):
            raise ValueError("not a literal table")
        return zip(node.keys, node.values)

    def name(self, node):
        node = self.resolve(node)
        if isinstance(node, (ast.Tuple, ast.List)):
            node = node.elts[0]
        value = self.literal(node)
        if not isinstance(value, str) or not value.strip():
            raise ValueError("missing model name")
        return value


def word(value):
    result = int(value, 16) if isinstance(value, str) else value
    if type(result) is not int or not 0 <= result <= 0xFFFF:
        raise ValueError("ID must be an unsigned 16-bit integer")
    return result


def build_index(root=None, *, engine_root=None, include_packs=True):
    # An external snapshot must never inherit the running checkout's registry or
    # import its own Python modules. Only the local, audited helpers run here.
    external = engine_root is not None
    root = Path(engine_root).resolve().parent if external else (
        Path(root) if root else ENGINE.parent)
    engine = Path(engine_root).resolve() if external else root / "engine"
    catalog = json.loads((engine / "compatibility.json").read_text(encoding="utf-8-sig"))
    readers = {item["provider"]: item for item in catalog["readers"]}
    devices, vendors, unparsed, partial = set(), {}, set(), {}
    registered = [] if external else registered_ids()
    profiled = {}
    for profile in (() if external else profiles()):
        profiled.setdefault(profile.provider, set()).update(profile.vendor_ids)

    def add(provider, vid, pid, name, kind, source="builtin"):
        vid, pid = word(vid), word(pid)
        if not all(isinstance(s, str) and s.strip() for s in (provider, name, kind)):
            raise ValueError("missing device metadata")
        vendors.setdefault(provider, set()).add(vid)
        if (vid, pid) in SHARED_UNINDEXED:
            return
        devices.add((provider, vid, pid, name, kind, source))

    for path in sorted((engine / "providers").glob("*.py")):
        module = path.stem
        if module in HELPERS or module.endswith("_profiles"):
            continue  # Helpers and protocol data are represented by their owner.
        if module == "families":
            # Architecture v2: listed devices come from the family JSON data of
            # this snapshot, parsed by the local audited parser (never imported).
            vendors[module] = set()
            try:
                from families import load as load_families
                for family in load_families(engine / "families" / "builtin").values():
                    vendors[module].update(family.vendor_ids)
                    for device in family.devices:
                        # Shared receiver IDs stay out of the generic triage index
                        # (as for F99 MAX): a product-string gate is not visible there.
                        if (device.vendor_id, device.product_id) in SHARED_UNINDEXED:
                            continue
                        add(module, device.vendor_id, device.product_id, device.name, device.kind or family.kind)
            except (OSError, ValueError):
                unparsed.add(module)
            continue
        if module in profiled:
            vendors[module] = set(profiled[module])
            for row in registered:
                if row[0] == module:
                    add(*row)
            continue
        vendors[module] = set()
        try:
            source = StaticSource(path)
            if external and module == "razer" and "KNOWN" not in source.values:
                # Newer snapshots moved these literal tables into a data module.
                # Parse that snapshot's tables too, without importing the module.
                profile_path = path.with_name("razer_profiles.py")
                if profile_path.is_file():
                    source = StaticSource(profile_path)
            for key in source.values:
                if key == "VID" or key.endswith(("_VID", "_VIDS")):
                    value = source.get(key)
                    vendors[module].update(word(v) for v in (value if isinstance(value, list) else [value]))
            kinds = readers.get(module, {}).get("kinds", [])
            default_kind = kinds[0] if len(kinds) == 1 else None
            keyboard_ids = ({word(source.literal(key)) for key, _ in source.table("KEYBOARD_INTERFACE")}
                            if module == "razer" and "KEYBOARD_INTERFACE" in source.values else set())
            if module == "razer" and "EXTRA_KEYBOARD_INTERFACE" in source.values:
                keyboard_ids.update(word(source.literal(key)) for key, _ in source.table("EXTRA_KEYBOARD_INTERFACE"))
            for table in TABLES.get(module, ()):
                if module == "pulsar" and table == "NANO_PIDS" and table not in source.values:
                    continue  # Older external snapshots predate the BITMOUSE reader.
                if module == "vgn_v4_keyboard" and table in ("ATK_PIDS", "GRAVASTAR_PIDS") and table not in source.values:
                    continue  # Older external snapshots predate 20B ATK BYKB / GravaStar entries.
                if module == "rapoo" and table == "KEYBOARD_PIDS" and table not in source.values:
                    continue  # Older external snapshots predate Rapoo keyboard entries.
                if module == "lamzu" and table == "IDENTITIES" and table not in source.values:
                    table = "PIDS"  # Older snapshots only define LAMZU_VID + PIDS.
                if module == "bigbigwon" and table == "IDENTITIES" and table not in source.values:
                    table = "PIDS"  # Older snapshots only define VID + PIDS.
                if module == "driver_queries":
                    for key, value in source.table(table):
                        name, kind, _protocol = source.literal(value)
                        add(module, *source.literal(key), name, kind)
                    continue
                # Each table has an explicit VID relation, not a cross product.
                if module in ("astro", "lamzu", "mchose_headset", "mchose_by_keyboard", "vgn_beiying", "vgn_v4_keyboard", "betop", "hyperx_stinger_core", "hyperx_cloud_flight", "aula_sc360se", "logitech_f2", "edifier_audio", "atk_axe_gamepad", "misiom_scorpio", "bigbigwon"):
                    for key, value in source.table(table):
                        identity = source.literal(key)
                        # Older snapshots used one VID and integer PID keys.
                        if isinstance(identity, list):
                            vid, pid = identity
                            item_name = source.name(value)
                        else:
                            if module == "lamzu":
                                vid = source.get("LAMZU_VID")
                                item_name = source.get("NAME")
                            else:
                                vid = source.get("ASTRO_VID") if "ASTRO_VID" in source.values else source.get("VID")
                                item_name = source.name(value)
                            pid = identity
                        add(module, vid, pid, item_name, default_kind)
                    continue
                if module == "mchose":
                    vid = source.get("A5_VID")
                elif module != "pulsar":
                    if module == "aula_keyboard":
                        vid = source.get("VID")
                    elif len(vendors[module]) != 1:
                        raise ValueError("ambiguous vendor")
                    else:
                        vid = next(iter(vendors[module]))
                for key, value in source.table(table):
                    if module == "pulsar":
                        vid = word(source.literal(key))
                        vendors[module].add(vid)
                        value = source.resolve(value)
                        if not isinstance(value, ast.Dict):
                            raise ValueError("invalid nested device table")
                        for pid, name in zip(value.keys, value.values):
                            add(module, vid, source.literal(pid), source.name(name), "mouse")
                        continue
                    pid, name = word(source.literal(key)), source.name(value)
                    kind = default_kind
                    if module == "lamzu":
                        name = source.get("NAME")  # PIDS values describe transport.
                    elif module == "dareu_hs":
                        kind = "keyboard" if pid in (0x0037, 0x0042, 0x0046, 0x0211) else "mouse"
                    elif module == "rapoo":
                        kind = "keyboard" if table == "KEYBOARD_PIDS" else "mouse"
                    elif module == "acer_okr239":
                        kind = "keyboard" if pid == 0x3351 else "mouse"
                    elif module == "steelseries":
                        kind = "mouse" if table == "MOUSE_MODELS" else "headset"
                    elif module == "corsair":
                        kind = "mouse" if table == "BRAGI_PIDS" and pid == 0x1B7F else "headset"
                    elif module == "logitech":
                        kind = "headset"
                    elif module == "razer":
                        kind = ("keyboard" if pid in keyboard_ids or pid in (0x025A, 0x025C)
                                else "headset" if pid in (0x0528, 0x0555, 0x0556, 0x0557) else "mouse")
                    add(module, vid, pid, name, kind)
            # F99 MAX is a runtime product-name and firmware-identity gated
            # branch of aula_keyboard. Its shared 05AC:024F identity stays out
            # of the generic triage index so other keyboards with that PID are
            # never presented as supported by static enumeration.
            if module == "aula_keyboard":
                if "RK_SONIX_VID" in source.values and "RK_SONIX_PID" in source.values:
                    rk_vid = source.get("RK_SONIX_VID")
                    vendors[module].add(rk_vid)
                    add(module, rk_vid, source.get("RK_SONIX_PID"), source.get("RK_SONIX_NAME"), "keyboard")
            elif module == "aula_f87v2c":
                # Older snapshots used VID=0x38A6 and did not list 0x0C45:0xFEFC in PIDS.
                if not any(row[0] == "aula_f87v2c" and row[1] == 0x0C45 and row[2] == 0xFEFC for row in devices):
                    vendors[module].add(0x0C45)
                    add(module, 0x0C45, 0xFEFC, "AULA F87 Pro V2 C / LANGTU T87 Ultra 2.4G 接收器", "keyboard")
            elif module in SINGLE:
                vid = next(iter(vendors[module]))
                name = (readers[module]["name"] if module == "barracuda" else source.get("NAME"))
                add(module, vid, source.get("PID"), name, default_kind)
            elif module == "gwolves":
                add(module, source.get("GWOLVES_VID"), source.get("RECEIVER"), source.get("DEFAULT_NAME"), "mouse")
            elif module == "logitech":
                for pid in source.get("RECEIVERS"):
                    add(module, source.get("LOGITECH_VID"), pid, "Logitech HID++ 接收器", "device")
                # Paired model names/kinds and other HID++ identities are dynamic.
                partial[module] = "已收录耳机和接收器固定 ID，其他 HID++ 设备及配对型号依赖运行时识别。"
            elif module == "mchose":
                add(module, source.get("G7_VID"), source.get("G7_PID"), "MCHOSE mouse", "mouse")
                if "A5V2_VID" in source.values and "A5V2_PID" in source.values:
                    add(module, source.get("A5V2_VID"), source.get("A5V2_PID"),
                        source.get("A5V2_NAME"), "mouse")
                if "A5V2_41E4_VID" in source.values and "A5V2_41E4_PID" in source.values:
                    add(module, source.get("A5V2_41E4_VID"), source.get("A5V2_41E4_PID"),
                        source.get("A5V2_NAME"), "mouse")
                if "K7_ULTRA_VID" in source.values and "K7_ULTRA_PID" in source.values:
                    add(module, source.get("K7_ULTRA_VID"), source.get("K7_ULTRA_PID"),
                        source.get("K7_ULTRA_NAME"), "mouse")
                if "A5_ULTRA_VID" in source.values and "A5_ULTRA_PID" in source.values:
                    add(module, source.get("A5_ULTRA_VID"), source.get("A5_ULTRA_PID"),
                        source.get("A5_ULTRA_NAME"), "mouse")
                if "V3_VID" in source.values and "V3_PIDS" in source.values:
                    for pid, name in source.table("V3_PIDS"):
                        add(module, source.get("V3_VID"), source.literal(pid), source.name(name), "mouse")
                elif "V3_VID" in source.values and "V3_PID" in source.values:
                    add(module, source.get("V3_VID"), source.get("V3_PID"),
                        "MCHOSE A7 V3 Pro (V3 8K 接收器)", "mouse")
                # MODEL_NAMES uses reply model codes, NOT USB product IDs.
                partial[module] = "已收录固定 ID，其他系列按厂商与 HID 集合动态识别，回复型号代码不是 USB 产品 ID。"
            elif module not in TABLES:
                unparsed.add(module)  # Includes runtime-only Bluetooth identities.
        except (KeyError, ValueError, TypeError, SyntaxError):
            if any(row[0] == module for row in devices):
                partial[module] = "已收录部分固定 ID，但其余定义无法静态解析。"
            else:
                unparsed.add(module)

    # This exact receiver is owned by a dedicated control transport outside
    # the ordinary Razer pack profiles. Read the selected snapshot in both modes.
    headset_path = engine / "providers" / "razer_profiles.py"
    if headset_path.is_file():
        try:
            headset = StaticSource(headset_path)
            if "HYPERSPEED_RX_PID" in headset.values:
                add("razer", headset.get("RAZER_VID"), headset.get("HYPERSPEED_RX_PID"),
                    headset.get("HYPERSPEED_RX_NAME"), "headset")
            if "NARI_ESSENTIAL_PID" in headset.values:
                add("razer", headset.get("RAZER_VID"), headset.get("NARI_ESSENTIAL_PID"),
                    headset.get("NARI_ESSENTIAL_NAME"), "headset")
        except (KeyError, ValueError, TypeError, SyntaxError):
            unparsed.add("blackshark_hyperspeed")

    for profile in catalog["nativeProfiles"]:
        add(profile["provider"], profile["match"]["vendorId"], profile["match"]["productId"],
            profile["name"], profile["kind"])
    disabled = set()
    # source.json is the human-maintained publication input, not a signed
    # complete pack and must not enter the triage index.
    for path in sorted((root / "devices/pack").glob("*.json")) if include_packs else ():
        if path.name == "source.json":
            continue
        pack = load_pack(path)
        if pack.rejected:
            unparsed.add(path.relative_to(root).as_posix())
        for entry in pack.entries:
            # Already validated by the engine, including profile compatibility.
            devices.add((entry.provider, entry.match.vendor_id, entry.match.product_id,
                         entry.name, entry.kind, "pack"))
            vendors.setdefault(entry.provider, set()).add(entry.match.vendor_id)
        disabled.update((entry.provider, entry.vendor_id, entry.product_id) for entry in pack.disabled)
    # Disables win over every source, including legacy tables and other files.
    devices = {row for row in devices if row[:3] not in disabled}
    fields = ("provider", "vendorId", "productId", "name", "kind", "source")
    indexed = []
    for row in sorted(devices):
        entry = dict(zip(fields, row))
        # These are explicit identity limits in existing provider/catalog data,
        # not generic mentions of model lists or descriptor/collection gates.
        scope = readers.get(entry["provider"], {}).get("matchScope", "")
        if (entry["name"].casefold().endswith("(model identification required)")
                or "产品全名" in scope or "产品名" in scope
                or entry["provider"] in ("fa6x_passive", "asus_omni")
                or (entry["provider"] == "asus_azoth" and entry["productId"] == 0x1ACE)):
            entry["requiresModelMatch"] = True
        indexed.append(entry)
    return {"vendors": {key: sorted(value) for key, value in sorted(vendors.items())},
            "devices": indexed,
            "unparsed": sorted(unparsed), "partial": dict(sorted(partial.items()))}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--json", action="store_true", help="print the stable JSON index")
    parser.add_argument("--engine-root", type=Path,
                        help="statically read another snapshot's engine directory; never import it")
    args = parser.parse_args()
    # ASCII escapes also make redirected Windows output independent of its codepage.
    print(json.dumps(build_index(engine_root=args.engine_root), ensure_ascii=True, sort_keys=True, indent=2))


if __name__ == "__main__":
    main()

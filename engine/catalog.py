"""Offline, machine-readable verification evidence; no hardware/network IO."""
from __future__ import annotations

import argparse
import contextlib
from functools import lru_cache
import json
import os
from pathlib import Path
import re
import sys
import tempfile

START = "<!-- BEGIN GENERATED COMPATIBILITY CATALOG -->"
END = "<!-- END GENERATED COMPATIBILITY CATALOG -->"
MAX_CATALOG_BYTES = 2 * 1024 * 1024
MAX_DOCS_BYTES = 4 * 1024 * 1024


OPENMOUSE = ("https://control.openmouse.app/", "OpenMouse")
KEYCHRON_LAUNCHER = ("https://launcher.keychron.com/", "Keychron Launcher")
# Web configurators a user may be pointed to: vendor id -> [(product ids, portal)].
# Only products the portal's own source lists: OpenMouse mouse-protocol da38edb5 device tables,
# and Launcher's product list as recorded in src/keychron/index.ts at the same commit.
WEB_DRIVER_MAP = {
    0x1532: [((0x00A4, 0x00A5, 0x00A6, 0x00A7, 0x00A8, 0x00B4, 0x00B6, 0x00B7, 0x00B8,
               0x00C0, 0x00C1, 0x00E2, 0x00E3, 0x00E5, 0x00E6), OPENMOUSE)],
    0x24AE: [((0x1205, 0x4405, 0x1422, 0x4622), OPENMOUSE)],
    0x3770: [((0x0100, 0x0200), OPENMOUSE)],
    0x3434: [((0x0440, 0xD028, 0xD029, 0xD048, 0xD060), KEYCHRON_LAUNCHER)],
}


def web_driver_for(vendor_id, product_id):
    """(https URL, label) of a verified web configurator, or None. Pure data; opens nothing."""
    for product_ids, portal in WEB_DRIVER_MAP.get(vendor_id, ()):
        if product_id in product_ids:
            return portal
    return None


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


def _read_bounded_text(path: Path, limit: int) -> str:
    if _is_link_or_junction(path):
        raise ValueError(f"linked path is not allowed: {path.name}")
    with path.open("rb") as stream:
        raw = stream.read(limit + 1)
    if len(raw) > limit:
        raise ValueError(f"file exceeds size limit: {path.name}")
    return raw.decode("utf-8")


def docs_path():
    return Path(__file__).parent.parent / "docs" / "compatibility.md"


def catalog_path():
    return Path(__file__).with_name("compatibility.json")


def builtin_families_dir():
    return Path(__file__).parent / "families" / "builtin"


def _md_safe(text: str) -> str:
    cleaned = " ".join(str(text).replace("\r", " ").replace("\n", " ").split())
    return cleaned.replace("|", "/")


def _format_family_reports(family) -> dict[str, str]:
    reports: dict[str, str] = {}
    for key, rep in (
        ("input", family.input_report),
        ("output", family.output_report),
        ("feature", family.feature_report),
    ):
        if rep is not None:
            reports[key] = f"{rep.report_id:02X}/{rep.length}B"
    return reports


def _family_file_metadata(path: Path) -> tuple[str, list[str]]:
    import hashlib
    from families import _read_family_json

    document = _read_family_json(path)
    canonical = json.dumps(document, sort_keys=True, separators=(",", ":"), ensure_ascii=True)
    rev = hashlib.sha256(canonical.encode("ascii")).hexdigest()[:12]
    evidence = ""
    source = document.get("source")
    if isinstance(source, dict) and isinstance(source.get("evidence"), str):
        evidence = source["evidence"]
    verified = re.findall(r"用户实机验证，#\d+", evidence)
    return rev, list(dict.fromkeys(verified))


def build_builtin_families_summary(families_dir: Path | None = None) -> tuple[list[dict], list[str], str]:
    """Deterministically build (structured_families, sorted_kinds, match_scope) from builtin/*.json."""
    from families import load as load_families

    target_dir = Path(families_dir) if families_dir is not None else builtin_families_dir()
    loaded = load_families(target_dir)
    ordered = [loaded[fid] for fid in sorted(loaded)]

    kinds_set: set[str] = set()
    structured: list[dict] = []
    scope_items: list[str] = []

    for fam in ordered:
        kinds_set.add(fam.kind)
        for dev in fam.devices:
            if dev.kind:
                kinds_set.add(dev.kind)

        collections = [f"{page:04X}:{usage:04X}" for page, usage in fam.collections]
        reports = _format_family_reports(fam)
        transports = list(dict.fromkeys(r.transport for r in fam.reads))
        devices_json = []
        dev_tokens = []
        for dev in fam.devices:
            vp = f"{dev.vendor_id:04X}:{dev.product_id:04X}"
            row = {
                "vendorId": f"{dev.vendor_id:04X}",
                "productId": f"{dev.product_id:04X}",
                "name": dev.name,
            }
            if dev.product_string is not None:
                row["productString"] = dev.product_string
            if dev.kind is not None:
                row["kind"] = dev.kind
            devices_json.append(row)

            label = f"{vp} {_md_safe(dev.name)}"
            if dev.product_string is not None and dev.product_string.casefold() != dev.name.casefold():
                label += f' ("{_md_safe(dev.product_string)}")'
            elif dev.product_string is not None:
                label += " [精确产品串]"
            dev_tokens.append(label)

        rev, verified_notes = _family_file_metadata(target_dir / f"{fam.id}.json")
        entry = {
            "id": fam.id,
            "name": fam.name,
            "kind": fam.kind,
            "verificationLevel": fam.level,
            "revision": rev,
            "collections": collections,
            "reports": reports,
            "transports": transports,
            "devices": devices_json,
        }
        if fam.interface is not None:
            entry["interface"] = fam.interface
        if fam.probe_vendor_ids:
            entry["probeVendorIds"] = [f"{vid:04X}" for vid in fam.probe_vendor_ids]
        if fam.exclude_product_ids:
            entry["excludeProductIds"] = [f"{pid:04X}" for pid in fam.exclude_product_ids]
        if fam.stand_aside_for:
            entry["standAsideFor"] = list(fam.stand_aside_for)
        structured.append(entry)

        gates = []
        if dev_tokens:
            gates.append("、".join(dev_tokens))
        if fam.probe_vendor_ids:
            gates.append("泛探VID " + "/".join(f"{v:04X}" for v in fam.probe_vendor_ids))
        if fam.exclude_product_ids:
            gates.append("排除PID " + "/".join(f"{p:04X}" for p in fam.exclude_product_ids))
        if fam.interface is not None:
            gates.append(f"MI_{fam.interface:02d}")
        gates.append("/".join(collections))
        rep_short = []
        for k_short, k_full in (("i", "input"), ("o", "output"), ("f", "feature")):
            if k_full in reports:
                rep_short.append(f"{k_short}:{reports[k_full]}")
        if rep_short:
            gates.append(" ".join(rep_short))
        gates.append("+".join(transports))
        if verified_notes:
            gates.extend(verified_notes)
        scope_items.append(f"{_md_safe(fam.name)}（{fam.id}：{'; '.join(gates)}）")

    prefix = (
        "仅 engine/families/builtin 中逐项列出的 VID/PID（有产品名的须产品名一致，有接口号的须接口一致），"
        "且候选厂商集合在同一物理设备上唯一、按 Windows 报告能力证明了规格书声明的报告 ID 与长度后才发送；"
        "只发送规格书中的只读请求（可带只读前置在线查询），按字节、校验和与布局规则校验回复。"
        f"已同步全部 {len(structured)} 个内置方案族："
    )
    suffix = "。均保持 C 级。整品牌试读族默认关闭。"
    match_scope = prefix + "；".join(scope_items) + suffix
    return structured, sorted(kinds_set), match_scope


@lru_cache(maxsize=1)
def load_catalog():
    text = _read_bounded_text(catalog_path(), MAX_CATALOG_BYTES)
    data = json.loads(text, object_pairs_hook=_unique_object, parse_constant=_reject_constant)
    if type(data) is not dict or type(data.get("schema")) is not int or data.get("schema") != 1:
        raise ValueError("unsupported compatibility schema")
    return data


# Single-device readers promoted to Grade A after project hardware verification (#4175)
# while compatibility.json["readers"] preserves its conservative upstream-claim contract.
VERIFIED_READER_LEVELS = {
    "vgn_zhou": "A",  # #4175: 372E:10BB user hardware verification matches V HUB 80%
}


def verification_for(provider):
    data = load_catalog()
    if provider in VERIFIED_READER_LEVELS:
        level = VERIFIED_READER_LEVELS[provider]
        return level, data["levels"][level]
    for entry in data["readers"] + data["nativeProfiles"]:
        if entry["provider"] == provider:
            level = entry["verificationLevel"]
            return level, data["levels"][level]
    return "E", data["levels"]["E"]


def validate_catalog():
    from server import PROVIDERS, NATIVE
    data = load_catalog()
    names = [entry["provider"] for entry in data["readers"]]
    expected = {name for name, _ in PROVIDERS} | {"standard_hid"}
    if len(names) != len(set(names)) or set(names) != expected:
        raise ValueError("catalog and selected readers differ")
    if {(int(p["match"]["vendorId"], 16), int(p["match"]["productId"], 16)) for p in data["nativeProfiles"]} != NATIVE:
        raise ValueError("native exclusion profiles differ")
    for entry in data["nativeProfiles"] + data["readers"] + data["observedUnsupported"]:
        if entry["verificationLevel"] not in data["levels"]:
            raise ValueError("invalid verification level")
    if any(entry.get("compatible") for entry in data["observedUnsupported"]):
        raise ValueError("observed-only device incorrectly declared compatible")
    fam_dir = builtin_families_dir()
    fam_readers = [entry for entry in data["readers"] if entry.get("provider") == "families"]
    if fam_dir.is_dir() and fam_readers:
        expected_families, expected_kinds, expected_scope = build_builtin_families_summary(fam_dir)
        fam_reader = fam_readers[0]
        if fam_reader.get("kinds") != expected_kinds or fam_reader.get("matchScope") != expected_scope:
            raise ValueError("builtin families matchScope differs; run tools/sync_compatibility.py")
        if data.get("builtinFamilies") != expected_families:
            raise ValueError("builtinFamilies catalog differs; run tools/sync_compatibility.py")
    target = docs_path()
    if _is_link_or_junction(target):
        raise ValueError("linked compatibility documentation is not allowed")
    if target.is_file():
        text = _read_bounded_text(target, MAX_DOCS_BYTES)
        if START in text or END in text:
            if text.count(START) != 1 or text.count(END) != 1 or text.index(END) < text.index(START):
                raise ValueError("invalid generated compatibility markers")
            section = text[text.index(START):text.index(END) + len(END)].replace("\r\n", "\n")
            if section != markdown():
                raise ValueError("generated compatibility section differs; run --sync-docs")
    return {"schema": 1, "readerCount": len(names), "nativeProfileCount": len(data["nativeProfiles"]),
            "builtinFamilyCount": len(data.get("builtinFamilies", [])),
            "observedUnsupportedCount": len(data["observedUnsupported"]), "errors": []}


def markdown():
    data = load_catalog()
    lines = [START,
             "来源：`engine/compatibility.json`；由 `python engine/catalog.py --markdown` 离线生成。", "",
             "等级是证据范围，不是当前在线状态，也不是市场覆盖率。A为历史实机记录；本轮读数另行复验。", "",
             "| 项目 | 类型 | 等级 | 边界 |", "| --- | --- | --- | --- |"]
    for entry in data["nativeProfiles"]:
        match = entry["match"]
        boundary = "`" + match["vendorId"] + ":" + match["productId"] + "` / `" + match["usagePage"] + ":" + match["usage"] + "` / " + str(match["inputBytes"]) + "字节；固件版本未记录"
        lines.append("| " + entry["name"] + " | " + entry["kind"] + " | A | " + boundary + " |")
    for entry in data["readers"]:
        level = VERIFIED_READER_LEVELS.get(entry["provider"], entry["verificationLevel"])
        lines.append("| " + entry["name"] + " | " + ", ".join(entry["kinds"]) + " | " + level + " | " + data["levels"][level] + "；" + entry.get("matchScope", "限代码内既有匹配表") + " |")
    for entry in data["observedUnsupported"]:
        lines.append("| " + entry["name"] + " | " + entry["kind"] + " | " + entry["verificationLevel"] + " | 已发现但未取得电量，不列为兼容 |")
    lines += ["", "通用读取器基础来源为 HaloBattery `" + data["upstream"]["commit"] + "`；标准HID字段及 MCHOSE V9 PRO / V9 Turbo+、G98 V3、G87 V2、G3M PRO、EWEADN S9、Flydigi APEX5 读取为本项目实现，协议来源与许可证见 engine/upstream-protocols.md。",
              END]
    return "\n".join(lines)


def sync_catalog():
    """Deterministically sync builtin declarative families into engine/compatibility.json."""
    target = catalog_path()
    if _is_link_or_junction(target):
        raise ValueError("linked compatibility catalog is not allowed")
    raw_text = _read_bounded_text(target, MAX_CATALOG_BYTES)
    newline = "\r\n" if "\r\n" in raw_text else "\n"
    data = json.loads(raw_text, object_pairs_hook=_unique_object, parse_constant=_reject_constant)
    if type(data) is not dict or type(data.get("schema")) is not int or data.get("schema") != 1:
        raise ValueError("unsupported compatibility schema")

    structured, kinds, match_scope = build_builtin_families_summary()
    found_families_reader = False
    for entry in data.get("readers", []):
        if entry.get("provider") == "families":
            entry["kinds"] = kinds
            entry["matchScope"] = match_scope
            found_families_reader = True
            break
    if not found_families_reader:
        raise ValueError("families provider entry missing from engine/compatibility.json")
    data["builtinFamilies"] = structured

    serialized = json.dumps(data, ensure_ascii=False, indent=2).replace("\n", newline) + newline
    if serialized == raw_text:
        load_catalog.cache_clear()
        return False

    tmp_path = None
    try:
        with tempfile.NamedTemporaryFile(
            mode="w",
            encoding="utf-8",
            newline="",
            dir=target.parent,
            prefix=".compatibility.json.",
            suffix=".tmp",
            delete=False,
        ) as stream:
            tmp_path = Path(stream.name)
            stream.write(serialized)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(tmp_path, target)
    except BaseException:
        if tmp_path is not None:
            with contextlib.suppress(OSError):
                tmp_path.unlink(missing_ok=True)
        raise
    load_catalog.cache_clear()
    return True


def sync_docs():
    """Mechanical generation limited to our marked section; retain manual text."""
    target = docs_path()
    if _is_link_or_junction(target):
        raise ValueError("linked compatibility documentation is not allowed")
    text = _read_bounded_text(target, MAX_DOCS_BYTES)
    newline = "\r\n" if "\r\n" in text else "\n"
    generated = markdown().replace("\n", newline)
    if START in text or END in text:
        if text.count(START) != 1 or text.count(END) != 1 or text.index(END) < text.index(START):
            raise ValueError("refusing ambiguous generated documentation markers")
        text = text[:text.index(START)] + generated + text[text.index(END) + len(END):]
    else:
        text += ("" if text.endswith(newline) else newline) + newline + generated + newline
    tmp_path = None
    try:
        with tempfile.NamedTemporaryFile(
            mode="w",
            encoding="utf-8",
            newline="",
            dir=target.parent,
            prefix=".compatibility.",
            suffix=".tmp",
            delete=False,
        ) as stream:
            tmp_path = Path(stream.name)
            stream.write(text)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(tmp_path, target)
    except BaseException:
        if tmp_path is not None:
            with contextlib.suppress(OSError):
                tmp_path.unlink(missing_ok=True)
        raise


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description="Validate/print offline compatibility evidence")
    parser.add_argument("--validate", action="store_true")
    parser.add_argument("--markdown", action="store_true")
    parser.add_argument("--sync-families", action="store_true")
    parser.add_argument("--sync-docs", action="store_true")
    args = parser.parse_args()
    if args.sync_families:
        sync_catalog()
    if args.sync_docs:
        sync_docs()
    result = validate_catalog()
    print(markdown() if args.markdown else json.dumps(result, ensure_ascii=True))


if __name__ == "__main__":
    main()

"""Offline, machine-readable verification evidence; no hardware/network IO."""
from __future__ import annotations

import argparse
import contextlib
from functools import lru_cache
import json
import os
from pathlib import Path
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


@lru_cache(maxsize=1)
def load_catalog():
    text = _read_bounded_text(Path(__file__).with_name("compatibility.json"), MAX_CATALOG_BYTES)
    data = json.loads(text, object_pairs_hook=_unique_object, parse_constant=_reject_constant)
    if type(data) is not dict or type(data.get("schema")) is not int or data.get("schema") != 1:
        raise ValueError("unsupported compatibility schema")
    return data


def verification_for(provider):
    data = load_catalog()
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
        level = entry["verificationLevel"]
        lines.append("| " + entry["name"] + " | " + ", ".join(entry["kinds"]) + " | " + level + " | " + data["levels"][level] + "；" + entry.get("matchScope", "限代码内既有匹配表") + " |")
    for entry in data["observedUnsupported"]:
        lines.append("| " + entry["name"] + " | " + entry["kind"] + " | " + entry["verificationLevel"] + " | 已发现但未取得电量，不列为兼容 |")
    lines += ["", "通用读取器基础来源为 HaloBattery `" + data["upstream"]["commit"] + "`；标准HID字段及 MCHOSE V9 PRO / V9 Turbo+、G98 V3、G87 V2、G3M PRO、EWEADN S9、Flydigi APEX5 读取为本项目实现，协议来源与许可证见 engine/upstream-protocols.md。",
              END]
    return "\n".join(lines)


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
    parser.add_argument("--sync-docs", action="store_true")
    args = parser.parse_args()
    if args.sync_docs:
        sync_docs()
    result = validate_catalog()
    print(markdown() if args.markdown else json.dumps(result, ensure_ascii=True))


if __name__ == "__main__":
    main()

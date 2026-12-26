"""Generate scripts/src/Core/Localization.Generated.cs from lang/zh-CN.lang + lang/en-US.lang.

The .lang files are the single source of UI text. The generated C# keeps the same text
compiled into the executable, so a lone AtkMouseBattery.exe still works without lang/.

Usage:
    python -X utf8 -I -B tools/generate_localization.py           # rewrite only when content changed
    python -X utf8 -I -B tools/generate_localization.py --check   # never writes; exit 1 on drift
"""
from __future__ import annotations

import argparse
import re
import sys
import unicodedata
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
ZH_PATH = ROOT / "lang" / "zh-CN.lang"
EN_PATH = ROOT / "lang" / "en-US.lang"
OUTPUT_PATH = ROOT / "scripts" / "src" / "Core" / "Localization.Generated.cs"

# Keep in sync with Localization.MaxPackBytes / MaxPackEntries / MaxEntryValueLength / ParseContent.
MAX_PACK_BYTES = 512 * 1024
MAX_PACK_ENTRIES = 2000
MAX_KEY_LENGTH = 128
MAX_VALUE_LENGTH = 2048

KEY_RE = re.compile(r"[A-Za-z0-9_.\-]+")
PLACEHOLDER_RE = re.compile(r"\{(\d+)[^}]*\}")
UNESCAPE_RE = re.compile(r"\\([nt\\])")
UNESCAPE_MAP = {"n": "\n", "t": "\t", "\\": "\\"}
CS_ESCAPES = {"\\": "\\\\", '"': '\\"', "\n": "\\n", "\t": "\\t"}
# Characters Localization.SanitizeText drops at runtime; a source value must not rely on them.
BIDI_OR_SEPARATOR_RE = re.compile("[\u061c\u200e\u200f\u2028\u2029\u202a-\u202e\u2066-\u2069]")


def _utf16_length(text: str) -> int:
    return len(text.encode("utf-16-le", "surrogatepass")) // 2


def parse_lang(path: Path, errors: list[str]) -> dict[str, str]:
    """Parse one pack with the same rules as Localization.ParseContent, but report instead of skipping."""
    label = f"lang/{path.name}"
    try:
        data = path.read_bytes()
        text = data.decode("utf-8-sig")
    except (OSError, UnicodeDecodeError) as exc:
        errors.append(f"{label}: unreadable as UTF-8 ({type(exc).__name__})")
        return {}
    if len(data) > MAX_PACK_BYTES:
        errors.append(f"{label}: {len(data)} bytes exceeds the runtime limit {MAX_PACK_BYTES}")
    entries: dict[str, str] = {}
    for lineno, raw in enumerate(re.split(r"\r\n|\r|\n", text), 1):
        line = raw.strip()
        if not line or line[0] in "#;":
            continue
        key, separator, value = line.partition("=")
        key, value = key.strip(), value.strip()
        if not separator or not KEY_RE.fullmatch(key) or len(key) > MAX_KEY_LENGTH:
            errors.append(f"{label}:{lineno}: malformed entry (expected key = value)")
            continue
        value = UNESCAPE_RE.sub(lambda m: UNESCAPE_MAP[m.group(1)], value)
        if key in entries:
            errors.append(f"{label}:{lineno}: duplicate key '{key}'")
        elif not value:
            errors.append(f"{label}:{lineno}: empty value for '{key}'")
        elif _utf16_length(value) > MAX_VALUE_LENGTH:
            errors.append(f"{label}:{lineno}: value for '{key}' exceeds {MAX_VALUE_LENGTH} characters")
        elif BIDI_OR_SEPARATOR_RE.search(value) or any(
            unicodedata.category(ch) == "Cc" and ch not in "\n\t" for ch in value
        ):
            errors.append(f"{label}:{lineno}: control or bidi character in '{key}'")
        entries[key] = value
    if len(entries) > MAX_PACK_ENTRIES:
        errors.append(f"{label}: {len(entries)} entries exceeds the runtime limit {MAX_PACK_ENTRIES}")
    return entries


def load_catalogs(errors: list[str]) -> tuple[dict[str, str], dict[str, str]]:
    """Load both packs and validate 1:1 key and placeholder parity."""
    zh = parse_lang(ZH_PATH, errors)
    en = parse_lang(EN_PATH, errors)
    for name, own, other in (("zh-CN", zh, en), ("en-US", en, zh)):
        missing = [key for key in other if key not in own]
        if missing:
            preview = ", ".join(missing[:8]) + (" ..." if len(missing) > 8 else "")
            errors.append(f"lang/{name}.lang: missing {len(missing)} localization key(s): {preview}")
    for key in zh:
        if key in en and sorted(PLACEHOLDER_RE.findall(zh[key])) != sorted(PLACEHOLDER_RE.findall(en[key])):
            errors.append(f"lang: placeholder mismatch for '{key}' between zh-CN and en-US")
    return zh, en


def cs_literal(value: str) -> str:
    out = []
    for ch in value:
        if ch in CS_ESCAPES:
            out.append(CS_ESCAPES[ch])
        elif ch != " " and ord(ch) <= 0xFFFF and unicodedata.category(ch) in ("Cc", "Cf", "Zs", "Zl", "Zp"):
            out.append(f"\\u{ord(ch):04X}")  # keep invisible characters reviewable
        else:
            out.append(ch)
    return '"' + "".join(out) + '"'


def _render_method(name: str, entries: dict[str, str], order: list[str]) -> list[str]:
    lines = [
        f"        static Dictionary<string, string> {name}() {{",
        "            return new Dictionary<string, string>(StringComparer.Ordinal) {",
    ]
    lines += [f"                {{ {cs_literal(key)}, {cs_literal(entries[key])} }}," for key in order]
    return lines + ["            };", "        }"]


def render(zh: dict[str, str], en: dict[str, str]) -> str:
    order = list(zh)
    lines = [
        "// <auto-generated>",
        "// Generated by tools/generate_localization.py from lang/zh-CN.lang and lang/en-US.lang.",
        "// Do not edit by hand: change the .lang files, then run the generator (Build.ps1 also runs it).",
        "// </auto-generated>",
        "using System;",
        "using System.Collections.Generic;",
        "",
        "namespace AtkBatteryTray {",
        "    internal static partial class Localization {",
        *_render_method("BuildBuiltinZhCn", zh, order),
        "",
        *_render_method("BuildBuiltinEnUs", en, order),
        "    }",
        "}",
        "",
    ]
    return "\r\n".join(lines)  # .gitattributes: *.cs eol=crlf


def _is_current(expected: str) -> bool:
    if not OUTPUT_PATH.is_file():
        return False
    # Line endings depend on checkout settings, so they are not drift.
    return OUTPUT_PATH.read_bytes().replace(b"\r\n", b"\n") == expected.encode("utf-8").replace(b"\r\n", b"\n")


def check(errors: list[str]) -> int:
    """Validate the packs and the committed generated file without writing. Returns the key count."""
    before = len(errors)
    zh, en = load_catalogs(errors)
    if len(errors) == before and not _is_current(render(zh, en)):
        errors.append(
            "scripts/src/Core/Localization.Generated.cs is out of date with lang/*.lang; "
            "run python -X utf8 -I -B tools/generate_localization.py"
        )
    return len(zh)


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Generate built-in localization dictionaries from lang/*.lang.")
    parser.add_argument("--check", action="store_true", help="report drift without modifying files")
    args = parser.parse_args(argv)

    errors: list[str] = []
    if args.check:
        count = check(errors)
        status = "up to date"
    else:
        zh, en = load_catalogs(errors)
        count, status = len(zh), "up to date"
        if not errors:
            content = render(zh, en)
            if not _is_current(content):
                OUTPUT_PATH.write_bytes(content.encode("utf-8"))
                status = "regenerated"
    if errors:
        for item in errors:
            print(f"LOCALIZATION FAIL: {item}", file=sys.stderr)
        return 1
    print(f"LOCALIZATION OK: {count} keys, scripts/src/Core/Localization.Generated.cs {status}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

"""Lightweight static hygiene gate for CI (zero-regression baselines & version sync)."""
from __future__ import annotations

import ast
import importlib.util
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]

# Zero-regression ceilings captured on 2026-11-28 / 2026-12-03 (lower over time as debt is retired).
MAX_CS_EMPTY_CATCH = 0
MAX_PY_BROAD_EXCEPT_SILENT = 0
MAX_PROVIDER_RAW_HID_DEVICE = 0
REQUIRED_THIRD_PARTY_ATTRIBUTIONS = (
    "HaloBattery",
    "HeadsetControl",
    "BrimDeck",
    "g-helper",
    "battery-hub",
)
CATALOG_START = "<!-- BEGIN GENERATED COMPATIBILITY CATALOG -->"
CATALOG_END = "<!-- END GENERATED COMPATIBILITY CATALOG -->"

# WP-04/WP-08 gates (2026-12-25).
# CardImagePackMatcher brand coverage floor locked to actual measured counts (>= 120); never lower these numbers.
MIN_CARD_MATCHER_BRAND_TOKENS = 168
MIN_CARD_MATCHER_BRAND_ALIASES = 149
# Ratchet ceiling for user-visible hardcoded CJK string literals in scripts/src/**/*.cs (lower over time).
# Excluded: Localization.T/Format fallbacks, diagnostics/logs/exceptions, search aliases/keywords,
# string comparisons/regex/protocol markers and lines tagged with `hygiene:allow-cjk`.
MAX_UI_CJK_LITERALS = 2912
CJK_ALLOW_MARKER = "hygiene:allow-cjk"
CS_UI_LITERAL_EXCLUDED_FILES = frozenset({"Localization.cs", "Localization.Generated.cs", "Probe.cs", "Tests.cs", "AssemblyInfo.cs"})
SKIN_SCHEMA_FILE = "skin.schema.json"
VERTICAL_CS_MODULES = frozenset({
    "Core", "Devices", "Audio", "Visuals", "Tray",
    "ControlCenter", "Overlays", "Supporter", "Feedback", "Updates",
    "Shared",
})

# CI ratchet (2026-12-27, v2.3.0-rc3): every background `_PollFloor` channel (write-capable provider
# whose poll lane has no reviewed frame allowlist), frozen exactly. Removing an entry (a reviewed
# allowlist landed) is allowed and should shrink this map; adding a provider or a channel fails CI.
# Regenerate the current register with: python -B tools/check_code_hygiene.py --list-poll-floor
# Baseline: 59 policies / 62 channels. TIER_2 explicit-control lanes are never floor channels.
FROZEN_POLL_FLOOR_DEBT: dict[str, tuple[str, ...]] = {
    "ajazz_aj179_nlp": ('output',),
    "ajazz_ak980": ('output',),
    "am_infinity": ('feature',),
    "am_infinity_97": ('output',),
    "astro": ('output',),
    "asus_azoth": ('output',),
    "asus_headset": ('output',),
    "atk_headset": ('output',),
    "atk_hechi": ('output',),
    "atk_hfd_keyboard": ('output',),
    "audeze": ('output',),
    "aula_keyboard": ('output',),
    "aula_mouse": ('output',),
    "barracuda": ('output',),
    "barracuda_x": ('output',),
    "betop": ('output',),
    "cherry": ('output',),
    "cherry_mw5500": ('feature',),
    "dareu": ('feature',),
    "darkrim_headset": ('output',),
    "darmoshark_m3": ('feature',),
    "delux": ('output',),
    "edifier_audio": ('output',),
    "eweadn": ('output',),
    "eweadn_s9pro": ('feature',),
    "eweadn_x87": ('output',),
    "g3m": ('output',),
    "gamesir": ('output',),
    "hyperx": ('output',),
    "hyperx_alpha2": ('output',),
    "hyperx_cloud3": ('output', 'feature'),
    "hyperx_cloud3s": ('output',),
    "hyperx_cloud_flight": ('output',),
    "hyperx_stinger_core": ('feature',),
    "ikf_headset": ('output',),
    "keychron": ('output', 'feature'),
    "lofree": ('output',),
    "logitech_centurion": ('output',),
    "lunafury": ('feature',),
    "mchose_by_keyboard": ('output',),
    "mchose_g3v2": ('output',),
    "mchose_glw_keyboard": ('output',),
    "mchose_headset": ('output', 'feature'),
    "mchose_k99v3": ('output',),
    "mchose_qhw_keyboard": ('output',),
    "mchose_v9pro2": ('output',),
    "moondrop": ('output',),
    "nzxt": ('output',),
    "pmo_keyboard": ('output',),
    "sony_inzone": ('output',),
    "vgn_beiying": ('output',),
    "vgn_dragonfly3": ('output',),
    "vgn_kc2": ('output',),
    "vgn_keyboard": ('output',),
    "vgn_keyboard_wired": ('output',),
    "vgn_ry_ms": ('feature',),
    "vgn_v4_keyboard": ('output',),
    "xiaomi_mouse": ('output',),
    "zhuaudio": ('output',),
}
FROZEN_POLL_FLOOR_POLICIES = 59
FROZEN_POLL_FLOOR_CHANNELS = 62

# Non-HID writer modules and delegated helper sub-modules registered under another capability key.
NON_HID_WRITERS = frozenset({"atk_n9_serial", "sony_inzone_h9", "saitek_rat9", "misiom_scorpio", "razer_kraken_v3pro"})
HELPER_MODULE_STEMS = frozenset({
    "__init__", "base", "hidlist", "profiles", "razer_profiles", "families",
    "aula_f99max", "blackshark", "blackshark2020", "razer_v4",
})


def _extract_string_frozenset(node: ast.AST) -> frozenset[str]:
    if isinstance(node, ast.Call) and node.args and isinstance(node.args[0], (ast.Set, ast.Tuple, ast.List)):
        return frozenset(
            elt.value
            for elt in node.args[0].elts
            if isinstance(elt, ast.Constant) and isinstance(elt.value, str)
        )
    return frozenset()


def load_hid_guard_contracts(
    errors: list[str] | None = None,
) -> tuple[frozenset[str], frozenset[str], frozenset[str]]:
    """Derive write-capable, passive-only, and system-non-HID sets directly from engine/hid_guard.py."""
    guard_path = ROOT / "engine" / "hid_guard.py"
    tree = ast.parse(guard_path.read_text(encoding="utf-8", errors="replace"), filename=str(guard_path))
    write_capable: set[str] = set()
    passive: frozenset[str] = frozenset()
    system_non_hid: frozenset[str] = frozenset()

    for node in ast.walk(tree):
        if isinstance(node, ast.AnnAssign) and isinstance(node.target, ast.Name):
            if node.target.id == "PASSIVE_READ_ONLY_PROVIDERS" and node.value is not None:
                passive = _extract_string_frozenset(node.value)
        elif isinstance(node, ast.Assign):
            for target in node.targets:
                if not isinstance(target, ast.Name):
                    continue
                if target.id == "PROVIDER_WRITE_CAPABILITIES":
                    value = node.value
                    if isinstance(value, ast.Call) and value.args and isinstance(value.args[0], ast.Dict):
                        for key in value.args[0].keys:
                            if isinstance(key, ast.Constant) and isinstance(key.value, str):
                                write_capable.add(key.value)
                elif target.id == "PASSIVE_READ_ONLY_PROVIDERS":
                    passive = _extract_string_frozenset(node.value)
                elif target.id == "SYSTEM_NON_HID_PROVIDERS":
                    system_non_hid = _extract_string_frozenset(node.value)

    if errors is not None:
        if not write_capable:
            errors.append("tools/check_code_hygiene.py: failed to derive PROVIDER_WRITE_CAPABILITIES from engine/hid_guard.py")
        if not passive:
            errors.append("tools/check_code_hygiene.py: failed to derive PASSIVE_READ_ONLY_PROVIDERS from engine/hid_guard.py")
    return frozenset(write_capable), passive, system_non_hid


WRITE_CAPABLE_PROVIDERS, PASSIVE_READ_ONLY_PROVIDERS, SYSTEM_NON_HID_PROVIDERS = load_hid_guard_contracts()

CS_EMPTY_CATCH_RE = re.compile(r"catch\s*(?:\([^)]*\))?\s*\{\s*\}")
PY_BROAD_EXCEPT_RE = re.compile(
    r"except\s+Exception\b[^\n:]*:\s*(?:pass|return\s+None|return\s+\[\])"
)
PY_PRINT_RE = re.compile(r"(?<!\w)print\s*\(")


def check_release_version(errors: list[str]) -> None:
    release_path = ROOT / "release.json"
    data = json.loads(release_path.read_text(encoding="utf-8"))
    version = str(data.get("version", ""))
    assembly = str(data.get("assemblyVersion", ""))
    base = version.split("-", 1)[0]
    expected_assembly = f"{base}.0"
    if not re.fullmatch(r"\d+\.\d+\.\d+", base):
        errors.append(f"release.json: invalid version '{version}'")
        return
    if assembly != expected_assembly:
        errors.append(
            f"release.json: assemblyVersion '{assembly}' does not match version base '{expected_assembly}'"
        )


def _iter_cs_sources() -> list[Path]:
    src_root = ROOT / "scripts" / "src"
    if src_root.is_dir():
        return sorted(src_root.rglob("*.cs"))
    return sorted((ROOT / "scripts").glob("*.cs"))


def check_vertical_module_layout(errors: list[str]) -> int:
    """Enforce vertical module layout under scripts/src/<Module>/ with no stray root scripts/*.cs."""
    stray = sorted(p.name for p in (ROOT / "scripts").glob("*.cs"))
    if stray:
        errors.append(f"scripts/ root contains stray .cs files (move into scripts/src/<Module>/): {', '.join(stray[:10])}")
    src_root = ROOT / "scripts" / "src"
    if not src_root.is_dir():
        errors.append("scripts/src directory is missing")
        return 0
    root_files = sorted(p.name for p in src_root.iterdir() if p.is_file())
    if root_files:
        errors.append(f"scripts/src/ must contain only module folders, found files: {', '.join(root_files[:10])}")
    modules = sorted(p.name for p in src_root.iterdir() if p.is_dir())
    unexpected = [m for m in modules if m not in VERTICAL_CS_MODULES]
    if unexpected:
        errors.append(f"scripts/src/ contains unexpected module folder(s): {', '.join(unexpected)}")
    return len(modules)


def check_exception_baselines(errors: list[str]) -> tuple[int, int]:
    cs_count = 0
    for path in _iter_cs_sources():
        text = path.read_text(encoding="utf-8", errors="replace")
        cs_count += len(CS_EMPTY_CATCH_RE.findall(text))
    if cs_count > MAX_CS_EMPTY_CATCH:
        errors.append(
            f"C# empty catch count regressed: {cs_count} > baseline {MAX_CS_EMPTY_CATCH}"
        )

    py_count = 0
    for path in sorted((ROOT / "engine").rglob("*.py")):
        if "tests" in path.parts:
            continue
        text = path.read_text(encoding="utf-8", errors="replace")
        py_count += len(PY_BROAD_EXCEPT_RE.findall(text))
    if py_count > MAX_PY_BROAD_EXCEPT_SILENT:
        errors.append(
            f"Python silent broad except count regressed: {py_count} > baseline {MAX_PY_BROAD_EXCEPT_SILENT}"
        )
    return cs_count, py_count


def _is_zero_int(node: ast.AST) -> bool:
    return isinstance(node, ast.Constant) and type(node.value) is int and node.value == 0


def check_provider_zero_timeout_reads(source: str, rel_path: Path, errors: list[str]) -> None:
    """Backward-compatible helper checking .read(..., 0) / .read(..., timeout_ms=0)."""
    tree = ast.parse(source, filename=str(rel_path))
    for node in ast.walk(tree):
        if isinstance(node, ast.Call) and isinstance(node.func, ast.Attribute) and node.func.attr == "read":
            has_zero_timeout = (len(node.args) >= 2 and _is_zero_int(node.args[1])) or any(
                kw.arg in ("timeout", "timeout_ms") and _is_zero_int(kw.value)
                for kw in node.keywords
            )
            if has_zero_timeout:
                errors.append(
                    f"{rel_path}:{node.lineno}: .read(..., 0) blocks indefinitely in cython-hidapi; use timeout_ms>=1 or set_nonblocking(True)"
                )


def _is_hid_attr(node: ast.Attribute, name: str, hid_names: set[str]) -> bool:
    if node.attr != name:
        return False
    val = node.value
    return (
        (isinstance(val, ast.Name) and val.id in hid_names)
        or (isinstance(val, ast.Attribute) and val.attr in hid_names)
    )


def _is_hid_module_str(node: ast.AST) -> bool:
    return (
        isinstance(node, ast.Constant)
        and isinstance(node.value, str)
        and (node.value == "hid" or node.value.startswith("hid."))
    )


def check_provider_ast_guards(
    source: str,
    rel_path: Path,
    stem: str,
    errors: list[str],
    write_capable: frozenset[str] = WRITE_CAPABLE_PROVIDERS,
) -> int:
    """AST security gates for engine/providers/*.py (P0-3 & P2-5):
    1. Ban .read(..., 0) / .read(..., timeout_ms=0) blocking reads.
    2. Ban `from hid import ...`, dynamic `import_module("hid")` / `__import__("hid")`,
       any `hid.Device` reference, non-call `hid.device` reference capture (including
       `import hid as <alias>`), and `._inner` guard unwrap access.
    3. Ban any `.write` / `.send_feature_report` attribute access in passive read-only providers
       derived from engine/hid_guard.py PASSIVE_READ_ONLY_PROVIDERS / PROVIDER_WRITE_CAPABILITIES.
    4. Ban raw `.open(vid, pid)` (2+ positional args, vid/pid kwargs, or handle.open) bypassing open_path().
    5. Ban dynamic `getattr(..., "open")` and passive `getattr(..., "write" | "send_feature_report")`.
    6. Count raw `hid.device()` calls against zero-regression ceiling (new code must use hid_guard.open_device()).
    """
    tree = ast.parse(source, filename=str(rel_path))
    raw_hid_device_count = 0
    is_passive = (
        stem in PASSIVE_READ_ONLY_PROVIDERS
        or (
            stem not in write_capable
            and stem not in SYSTEM_NON_HID_PROVIDERS
            and stem not in NON_HID_WRITERS
            and stem not in HELPER_MODULE_STEMS
        )
    )

    hid_names: set[str] = {"hid"}
    for node in ast.walk(tree):
        if isinstance(node, ast.Import):
            for alias in node.names:
                if alias.name == "hid":
                    hid_names.add(alias.asname or "hid")

    call_func_ids = {id(node.func) for node in ast.walk(tree) if isinstance(node, ast.Call)}

    for node in ast.walk(tree):
        # 1. Ban `from hid import ...` (bypasses hid.device monkeypatch)
        if isinstance(node, ast.ImportFrom) and (node.module == "hid" or (node.module or "").startswith("hid.")):
            errors.append(
                f"{rel_path}:{node.lineno}: 'from hid import ...' bypasses hid_guard; use hid_guard.open_device()"
            )
            continue

        # 2. Attribute-level guards (catches pre-capture, aliasing, and guard unwrap)
        if isinstance(node, ast.Attribute):
            if node.attr == "_inner":
                errors.append(
                    f"{rel_path}:{node.lineno}: accessing ._inner bypasses GuardedHidDevice"
                )
            if is_passive and node.attr in ("write", "send_feature_report"):
                errors.append(
                    f"{rel_path}:{node.lineno}: passive read-only provider must never reference .{node.attr}"
                )
            if _is_hid_attr(node, "Device", hid_names):
                errors.append(
                    f"{rel_path}:{node.lineno}: hid.Device bypasses open_path() / hid_guard; use hid_guard.open_device()"
                )
            elif _is_hid_attr(node, "device", hid_names) and id(node) not in call_func_ids:
                errors.append(
                    f"{rel_path}:{node.lineno}: capturing hid.device reference bypasses hid_guard; call hid_guard.open_device()"
                )

        if not isinstance(node, ast.Call):
            continue

        # 3. Ban dynamic __import__("hid") / importlib.import_module("hid")
        if isinstance(node.func, ast.Name) and node.func.id == "__import__" and node.args and _is_hid_module_str(node.args[0]):
            errors.append(
                f"{rel_path}:{node.lineno}: __import__('hid') bypasses static HID guard"
            )
        elif isinstance(node.func, ast.Attribute) and node.func.attr == "import_module" and node.args and _is_hid_module_str(node.args[0]):
            errors.append(
                f"{rel_path}:{node.lineno}: import_module('hid') bypasses static HID guard"
            )

        # 4. Ban dynamic getattr(..., "write" | "send_feature_report" | "open")
        if isinstance(node.func, ast.Name) and node.func.id == "getattr" and len(node.args) >= 2:
            attr_arg = node.args[1]
            if isinstance(attr_arg, ast.Constant) and isinstance(attr_arg.value, str):
                target = attr_arg.value
                if target == "open" or (is_passive and target in ("write", "send_feature_report")):
                    errors.append(
                        f"{rel_path}:{node.lineno}: getattr(..., {target!r}) bypasses static HID guard"
                    )

        if not isinstance(node.func, ast.Attribute):
            continue

        attr = node.func.attr
        if attr == "read":
            has_zero_timeout = (len(node.args) >= 2 and _is_zero_int(node.args[1])) or any(
                kw.arg in ("timeout", "timeout_ms") and _is_zero_int(kw.value)
                for kw in node.keywords
            )
            if has_zero_timeout:
                errors.append(
                    f"{rel_path}:{node.lineno}: .read(..., 0) blocks indefinitely in cython-hidapi; use timeout_ms>=1 or set_nonblocking(True)"
                )
        elif _is_hid_attr(node.func, "device", hid_names):
            raw_hid_device_count += 1
        elif attr == "open":
            has_vid_pid_args = len(node.args) >= 2 or any(
                kw.arg in ("vendor_id", "product_id", "vid", "pid") for kw in node.keywords
            )
            is_handle_var = isinstance(node.func.value, ast.Name) and node.func.value.id in (
                "dev",
                "device",
                "h",
                "handle",
            )
            if has_vid_pid_args or is_handle_var:
                errors.append(
                    f"{rel_path}:{node.lineno}: raw .open() bypasses proven open_path() collection gate"
                )
    return raw_hid_device_count


def check_provider_stdout_clean(errors: list[str]) -> int:
    write_capable, _, _ = load_hid_guard_contracts(errors)
    providers_dir = ROOT / "engine" / "providers"
    raw_hid_total = 0
    for path in sorted(providers_dir.glob("*.py")):
        source = path.read_text(encoding="utf-8", errors="replace")
        for lineno, line in enumerate(source.splitlines(), 1):
            stripped = line.lstrip()
            if stripped.startswith("#"):
                continue
            if PY_PRINT_RE.search(line):
                errors.append(f"{path.relative_to(ROOT)}:{lineno}: print() forbidden in engine/providers (pollutes IPC stdout)")
        raw_hid_total += check_provider_ast_guards(source, path.relative_to(ROOT), path.stem, errors, write_capable)
    if raw_hid_total > MAX_PROVIDER_RAW_HID_DEVICE:
        errors.append(
            f"Raw hid.device() count in engine/providers regressed: {raw_hid_total} > ceiling {MAX_PROVIDER_RAW_HID_DEVICE} "
            "(use hid_guard.open_device() for new readers)"
        )
    return raw_hid_total


def check_third_party_notices(errors: list[str]) -> int:
    notices_path = ROOT / "THIRD_PARTY_NOTICES.md"
    if not notices_path.is_file():
        errors.append("THIRD_PARTY_NOTICES.md is missing")
        return 0
    text = notices_path.read_text(encoding="utf-8", errors="replace")
    present = 0
    for name in REQUIRED_THIRD_PARTY_ATTRIBUTIONS:
        if name in text:
            present += 1
        else:
            errors.append(f"THIRD_PARTY_NOTICES.md: missing required upstream attribution '{name}'")
    return present


def check_compatibility_catalog_sync(errors: list[str]) -> int:
    compat_path = ROOT / "engine" / "compatibility.json"
    docs_path = ROOT / "docs" / "compatibility.md"
    if not compat_path.is_file():
        errors.append("engine/compatibility.json is missing")
        return 0
    if not docs_path.is_file():
        errors.append("docs/compatibility.md is missing")
        return 0
    data = json.loads(compat_path.read_text(encoding="utf-8"))
    native_profiles = data.get("nativeProfiles", [])
    readers = data.get("readers", [])
    observed_unsupported = data.get("observedUnsupported", [])
    expected_entries = native_profiles + readers + observed_unsupported

    docs_text = docs_path.read_text(encoding="utf-8", errors="replace")
    if docs_text.count(CATALOG_START) != 1 or docs_text.count(CATALOG_END) != 1:
        errors.append("docs/compatibility.md: missing or duplicate generated catalog markers")
        return len(readers)
    start_idx = docs_text.index(CATALOG_START)
    end_idx = docs_text.index(CATALOG_END)
    if end_idx <= start_idx:
        errors.append("docs/compatibility.md: invalid generated catalog marker order")
        return len(readers)

    section = docs_text[start_idx + len(CATALOG_START) : end_idx]
    table_rows: list[str] = []
    for raw_line in section.splitlines():
        line = raw_line.strip()
        if not line.startswith("|"):
            continue
        if line.startswith("| 项目 |") or line.startswith("| --- |"):
            continue
        table_rows.append(line)

    if len(table_rows) != len(expected_entries):
        errors.append(
            f"docs/compatibility.md catalog row count ({len(table_rows)}) does not match "
            f"engine/compatibility.json ({len(expected_entries)}: "
            f"nativeProfiles={len(native_profiles)}, readers={len(readers)}, "
            f"observedUnsupported={len(observed_unsupported)}); run python engine/catalog.py --sync-docs"
        )
        return len(readers)

    for idx, (entry, row) in enumerate(zip(expected_entries, table_rows), 1):
        cells = [cell.strip() for cell in row.strip("|").split("|")]
        row_name = cells[0] if cells else ""
        expected_name = str(entry.get("name", "")).strip()
        if row_name != expected_name:
            errors.append(
                f"docs/compatibility.md row {idx} name '{row_name}' differs from "
                f"engine/compatibility.json '{expected_name}'; run python engine/catalog.py --sync-docs"
            )
            break
    return len(readers)


def _read_text(path: Path) -> str:
    return path.read_text(encoding="utf-8-sig", errors="replace")


def _release_version() -> str:
    data = json.loads((ROOT / "release.json").read_text(encoding="utf-8"))
    return str(data.get("version", ""))


def count_builtin_skins() -> int:
    skins_dir = ROOT / "plugins" / "transparent-skin-widget" / "skins"
    return sum(1 for p in skins_dir.glob("*.json") if p.name != SKIN_SCHEMA_FILE)


README_VERSION_PATTERNS = (
    re.compile(r"正式版 `v(\d+\.\d+\.\d+(?:-beta\.\d+)?)`"),
    re.compile(r"目标版本 `v(\d+\.\d+\.\d+(?:-beta\.\d+)?)`"),
    re.compile(r"releases/tag/v(\d+\.\d+\.\d+(?:-beta\.\d+)?)"),
    re.compile(r"myfinder-device-battery-v(\d+\.\d+\.\d+(?:-beta\.\d+)?)-windows-x64"),
    re.compile(r"当前源码版本 \*\*(\d+\.\d+\.\d+(?:-beta\.\d+)?)"),
)
CHANGELOG_RELEASE_HEADING = re.compile(r"^## v?(\d+\.\d+\.\d+(?:-beta\.\d+)?)\b", re.MULTILINE)
SKIN_COUNT_PATTERN = re.compile(r"(\d+) 套内置")
FAMILY_COUNT_PATTERN = re.compile(r"(\d+) 个声明式方案族")


def count_builtin_families() -> int:
    families_dir = ROOT / "engine" / "families" / "builtin"
    return sum(1 for p in families_dir.glob("*.json") if p.is_file())


def check_docs_version_alignment(errors: list[str]) -> tuple[str, int]:
    """Gate 1: release.json == README download/version refs == CHANGELOG top release; skin counts match disk."""
    version = _release_version()
    readme = _read_text(ROOT / "README.md")
    hits = 0
    for pattern in README_VERSION_PATTERNS:
        for match in pattern.finditer(readme):
            hits += 1
            if match.group(1) != version:
                errors.append(
                    f"README.md: stale version reference '{match.group(0)}' (release.json version is {version})"
                )
    if hits == 0 or f"v{version}" not in readme:
        errors.append(f"README.md: missing current release reference v{version}")

    changelog = _read_text(ROOT / "CHANGELOG.md")
    top = CHANGELOG_RELEASE_HEADING.search(changelog)
    if top is None:
        errors.append("CHANGELOG.md: no released version heading found")
    elif top.group(1) != version:
        errors.append(
            f"CHANGELOG.md: top released entry {top.group(1)} does not match release.json version {version}"
        )

    skins = count_builtin_skins()
    for rel in (Path("README.md"), Path("plugins") / "transparent-skin-widget" / "README.md"):
        text = _read_text(ROOT / rel)
        counts = [int(m.group(1)) for m in SKIN_COUNT_PATTERN.finditer(text)]
        if not counts:
            errors.append(f"{rel.as_posix()}: missing built-in skin count statement ('N 套内置')")
        for value in counts:
            if value != skins:
                errors.append(
                    f"{rel.as_posix()}: built-in skin count {value} does not match {skins} skins on disk "
                    f"(plugins/transparent-skin-widget/skins/*.json excluding {SKIN_SCHEMA_FILE})"
                )

    families = count_builtin_families()
    readme_family_counts = [int(m.group(1)) for m in FAMILY_COUNT_PATTERN.finditer(readme)]
    if not readme_family_counts:
        errors.append("README.md: missing built-in family count statement ('N 个声明式方案族')")
    for value in readme_family_counts:
        if value != families:
            errors.append(
                f"README.md: built-in family count {value} does not match {families} files in engine/families/builtin"
            )
    if top is not None:
        next_heading = CHANGELOG_RELEASE_HEADING.search(changelog, top.end())
        top_section = changelog[top.start() : next_heading.start() if next_heading else len(changelog)]
        for match in FAMILY_COUNT_PATTERN.finditer(top_section):
            value = int(match.group(1))
            if value != families:
                errors.append(
                    f"CHANGELOG.md: top release family count {value} does not match {families} files in engine/families/builtin"
                )
    return version, skins


def _cs_array_block(source: str, declaration: str) -> str:
    start = source.find(declaration)
    if start < 0:
        return ""
    open_idx = source.find("{", start)
    if open_idx < 0:
        return ""
    depth = 0
    for idx in range(open_idx, len(source)):
        ch = source[idx]
        if ch == "{":
            depth += 1
        elif ch == "}":
            depth -= 1
            if depth == 0:
                return source[open_idx + 1 : idx]
    return ""


def measure_card_matcher_brands() -> tuple[int, int]:
    source = _read_text(ROOT / "scripts" / "src" / "Devices" / "CardImagePackMatcher.cs")
    tokens = {t.lower() for t in re.findall(r'"([^"\\]+)"', _cs_array_block(source, "string[] BrandTokens"))}
    aliases: set[str] = set()
    for pair in re.finditer(r'new\s*\[\]\s*\{\s*"([^"\\]+)"\s*,\s*"([^"\\]+)"\s*\}', _cs_array_block(source, "string[][] AliasMap")):
        if pair.group(2).lower() in tokens:
            aliases.add(pair.group(1).lower())
    return len(tokens), len(aliases)


def check_card_matcher_brand_floor(errors: list[str]) -> tuple[int, int]:
    """Gate 2: CardImagePackMatcher brand coverage must never regress below the locked floor."""
    tokens, aliases = measure_card_matcher_brands()
    if tokens < MIN_CARD_MATCHER_BRAND_TOKENS:
        errors.append(
            f"CardImagePackMatcher brand tokens regressed: {tokens} < floor {MIN_CARD_MATCHER_BRAND_TOKENS}"
        )
    if aliases < MIN_CARD_MATCHER_BRAND_ALIASES:
        errors.append(
            f"CardImagePackMatcher brand aliases regressed: {aliases} < floor {MIN_CARD_MATCHER_BRAND_ALIASES}"
        )
    return tokens, aliases


def _load_localization_generator():
    path = Path(__file__).resolve().parent / "generate_localization.py"
    spec = importlib.util.spec_from_file_location("generate_localization", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def check_localization_parity(errors: list[str]) -> int:
    """Gate 3: zh-CN/en-US key + placeholder parity, and no drift in the generated built-in catalogs."""
    return _load_localization_generator().check(errors)


CJK_RE = re.compile(r"[\u3400-\u4dbf\u4e00-\u9fff\uf900-\ufaff]")
LOCALIZED_FALLBACK_PREFIX = re.compile(r'Localization\.(?:T|Format)\(\s*"[^"]*"\s*,\s*$')
NON_DISPLAY_PREFIX = re.compile(
    r"(?:\b(?:Contains|IndexOf|LastIndexOf|StartsWith|EndsWith|Equals|Replace|Split|Trim|TrimStart|TrimEnd|IsMatch|Match|Matches)\(\s*(?:[^()]*,\s*)?"
    r"|[=!]=\s*|\bcase\s+|\bKeywords\s*=\s*)$"
)
NON_DISPLAY_LINE = re.compile(
    r"SafeDiagnostic\.|\bTransition\(|Exception\(|\bDebug\.|\bTrace\.|\bConsole\.|\bRegex\b|\bLog\w*\("
)
ALIAS_BLOCK_START = re.compile(r"(?i)\b\w*(?:alias|synonym)\w*\s*=\s*(?:new\b[^{;]*)?\{")


def iter_cs_string_literals(source: str):
    """Yield (line_number, column, value) for every C# string literal (regular, verbatim, interpolated)."""
    i, n, line = 0, len(source), 1
    line_start = 0
    while i < n:
        ch = source[i]
        if ch == "\n":
            line += 1
            line_start = i + 1
            i += 1
            continue
        if source.startswith("//", i):
            end = source.find("\n", i)
            i = n if end < 0 else end
            continue
        if source.startswith("/*", i):
            end = source.find("*/", i + 2)
            chunk_end = n if end < 0 else end + 2
            line += source.count("\n", i, chunk_end)
            last_nl = source.rfind("\n", i, chunk_end)
            if last_nl >= 0:
                line_start = last_nl + 1
            i = chunk_end
            continue
        if ch == "'":
            j = i + 1
            while j < n and source[j] != "'" and source[j] != "\n":
                j += 2 if source[j] == "\\" else 1
            i = j + 1
            continue
        prefix_len = 0
        verbatim = False
        for pre in ('$@"', '@$"', '@"', '$"', '"'):
            if source.startswith(pre, i):
                prefix_len = len(pre)
                verbatim = "@" in pre
                break
        if not prefix_len:
            i += 1
            continue
        start_line, column = line, i - line_start
        j = i + prefix_len
        buf: list[str] = []
        while j < n:
            c = source[j]
            if verbatim:
                if c == '"':
                    if j + 1 < n and source[j + 1] == '"':
                        buf.append('"')
                        j += 2
                        continue
                    break
                if c == "\n":
                    line += 1
                    line_start = j + 1
                buf.append(c)
                j += 1
            else:
                if c == "\\" and j + 1 < n:
                    buf.append(source[j : j + 2])
                    j += 2
                    continue
                if c == '"' or c == "\n":
                    break
                buf.append(c)
                j += 1
        yield start_line, column, "".join(buf)
        i = j + 1


def _alias_block_lines(lines: list[str]) -> set[int]:
    """1-based line numbers inside `...Alias... = { ... }` initializer blocks (search alias tables)."""
    inside: set[int] = set()
    depth = 0
    for lineno, text in enumerate(lines, 1):
        if depth == 0 and ALIAS_BLOCK_START.search(text):
            depth = text.count("{") - text.count("}")
            inside.add(lineno)
            continue
        if depth > 0:
            inside.add(lineno)
            depth += text.count("{") - text.count("}")
            if depth <= 0:
                depth = 0
    return inside


def collect_ui_cjk_literals() -> list[tuple[str, int, str]]:
    found: list[tuple[str, int, str]] = []
    for path in _iter_cs_sources():
        if path.name in CS_UI_LITERAL_EXCLUDED_FILES:
            continue
        source = _read_text(path)
        lines = source.split("\n")
        alias_lines = _alias_block_lines(lines)
        rel_name = path.relative_to(ROOT).as_posix()
        for lineno, column, value in iter_cs_string_literals(source):
            if not CJK_RE.search(value) or lineno in alias_lines:
                continue
            text = lines[lineno - 1] if lineno - 1 < len(lines) else ""
            prev = lines[lineno - 2] if lineno >= 2 else ""
            if CJK_ALLOW_MARKER in text or CJK_ALLOW_MARKER in prev or NON_DISPLAY_LINE.search(text):
                continue
            prefix = text[:column]
            if LOCALIZED_FALLBACK_PREFIX.search(prefix) or NON_DISPLAY_PREFIX.search(prefix):
                continue
            found.append((rel_name, lineno, value))
    return found


def check_ui_cjk_literals(errors: list[str]) -> int:
    """Gate 4: ratchet against newly added user-visible hardcoded Chinese strings (use Localization.T)."""
    count = len(collect_ui_cjk_literals())
    if count > MAX_UI_CJK_LITERALS:
        errors.append(
            f"user-visible hardcoded CJK literals regressed: {count} > ceiling {MAX_UI_CJK_LITERALS}; "
            "wrap new UI text with Localization.T(key, fallback) (+ lang/*.lang parity) or tag protocol "
            f"strings with '{CJK_ALLOW_MARKER}' (list: python tools/check_code_hygiene.py --list-cjk)"
        )
    return count


def load_poll_floor_register() -> tuple[tuple[str, tuple[str, ...]], ...]:
    """Import engine/hid_guard.py read-only (no bytecode written) and return its gap register."""
    engine_dir = str(ROOT / "engine")
    added = engine_dir not in sys.path
    if added:
        sys.path.insert(0, engine_dir)
    previous = sys.dont_write_bytecode
    sys.dont_write_bytecode = True
    try:
        import hid_guard  # noqa: PLC0415 - engine path is only valid here
        return tuple(hid_guard.poll_floor_gap_register())
    finally:
        sys.dont_write_bytecode = previous
        if added:
            sys.path.remove(engine_dir)


def check_poll_floor_ratchet(errors: list[str]) -> tuple[int, int]:
    """Gate 5: no new `_PollFloor` gap (provider or channel) beyond FROZEN_POLL_FLOOR_DEBT."""
    frozen_channels = sum(len(c) for c in FROZEN_POLL_FLOOR_DEBT.values())
    if len(FROZEN_POLL_FLOOR_DEBT) > FROZEN_POLL_FLOOR_POLICIES or frozen_channels > FROZEN_POLL_FLOOR_CHANNELS:
        errors.append("FROZEN_POLL_FLOOR_DEBT grew beyond its frozen 59/62 baseline; the ratchet only moves down")
    try:
        register = load_poll_floor_register()
    except Exception as exc:  # report import failures as a gate failure, never silently
        errors.append(f"poll floor ratchet: engine/hid_guard.py import failed ({type(exc).__name__})")
        return 0, 0
    for name, channels in register:
        allowed = FROZEN_POLL_FLOOR_DEBT.get(name)
        if allowed is None:
            errors.append(
                f"poll floor ratchet: new floor-only provider '{name}' ({'+'.join(channels)}); "
                "add a reviewed _POLL_CHECKS / capability allowlist instead of relying on _PollFloor"
            )
            continue
        extra = [c for c in channels if c not in allowed]
        if extra:
            errors.append(f"poll floor ratchet: '{name}' gained floor-only channel(s) {'+'.join(extra)}")
    return len(register), sum(len(c) for _, c in register)


def main() -> int:
    if "--list-poll-floor" in sys.argv[1:]:
        for name, channels in load_poll_floor_register():
            print(f"{name}\t{'+'.join(channels)}")
        register = load_poll_floor_register()
        print(f"total\tpolicies={len(register)} channels={sum(len(c) for _, c in register)}")
        return 0
    if "--list-cjk" in sys.argv[1:]:
        for rel_name, lineno, value in collect_ui_cjk_literals():
            print(f"{rel_name}:{lineno}: {value}")
        return 0
    errors: list[str] = []
    check_release_version(errors)
    module_count = check_vertical_module_layout(errors)
    cs_count, py_count = check_exception_baselines(errors)
    raw_hid_count = check_provider_stdout_clean(errors)
    notices_ok = check_third_party_notices(errors)
    catalog_readers = check_compatibility_catalog_sync(errors)
    version, skins = check_docs_version_alignment(errors)
    brand_tokens, brand_aliases = check_card_matcher_brand_floor(errors)
    lang_keys = check_localization_parity(errors)
    ui_cjk = check_ui_cjk_literals(errors)
    floor_policies, floor_channels = check_poll_floor_ratchet(errors)
    if errors:
        for item in errors:
            print(f"HYGIENE FAIL: {item}", file=sys.stderr)
        return 1
    print(
        f"HYGIENE OK: release.json aligned, cs_empty_catch={cs_count}/{MAX_CS_EMPTY_CATCH}, "
        f"py_silent_except={py_count}/{MAX_PY_BROAD_EXCEPT_SILENT}, "
        f"raw_hid_device={raw_hid_count}/{MAX_PROVIDER_RAW_HID_DEVICE}, provider_prints=0, "
        f"third_party_notices={notices_ok}/{len(REQUIRED_THIRD_PARTY_ATTRIBUTIONS)}, "
        f"catalog_readers={catalog_readers}, docs_version={version}, builtin_skins={skins}, "
        f"card_brands={brand_tokens}/{MIN_CARD_MATCHER_BRAND_TOKENS}+aliases={brand_aliases}/{MIN_CARD_MATCHER_BRAND_ALIASES}, "
        f"lang_keys={lang_keys}, ui_cjk_literals={ui_cjk}/{MAX_UI_CJK_LITERALS}, cs_modules={module_count}, "
        f"poll_floor_debt={floor_policies}/{FROZEN_POLL_FLOOR_POLICIES} policies "
        f"{floor_channels}/{FROZEN_POLL_FLOOR_CHANNELS} channels"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

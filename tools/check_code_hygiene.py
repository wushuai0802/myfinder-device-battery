"""Lightweight static hygiene gate for CI (zero-regression baselines & version sync)."""
from __future__ import annotations

import ast
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]

# Zero-regression ceilings captured on 2026-11-28 / 2026-12-03 (lower over time as debt is retired).
MAX_CS_EMPTY_CATCH = 151
MAX_PY_BROAD_EXCEPT_SILENT = 21
MAX_PROVIDER_RAW_HID_DEVICE = 91
REQUIRED_THIRD_PARTY_ATTRIBUTIONS = (
    "HaloBattery",
    "HeadsetControl",
    "BrimDeck",
    "g-helper",
    "battery-hub",
)
CATALOG_START = "<!-- BEGIN GENERATED COMPATIBILITY CATALOG -->"
CATALOG_END = "<!-- END GENERATED COMPATIBILITY CATALOG -->"

PASSIVE_READ_ONLY_PROVIDERS = frozenset({
    "rapoo",
    "rapoo_mt560",
    "rapoo_vt9",
    "fa6x_passive",
    "rainyrt",
    "inphic",
    "jbl",
    "eweadn_x23",
    "sony_gamepad",
    "incott",
    "hyperx_flight2",
    "airpods_ble",
    "phone_link",
})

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


def check_exception_baselines(errors: list[str]) -> tuple[int, int]:
    cs_count = 0
    for path in sorted((ROOT / "scripts").glob("*.cs")):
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


def check_provider_ast_guards(source: str, rel_path: Path, stem: str, errors: list[str]) -> int:
    """AST security gates for engine/providers/*.py (P0-3):
    1. Ban .read(..., 0) / .read(..., timeout_ms=0) blocking reads.
    2. Ban `from hid import ...`, dynamic `import_module("hid")` / `__import__("hid")`,
       any `hid.Device` reference, non-call `hid.device` reference capture (including
       `import hid as <alias>`), and `._inner` guard unwrap access.
    3. Ban any `.write` / `.send_feature_report` attribute access in passive read-only providers.
    4. Ban raw `.open(vid, pid)` (2+ positional args, vid/pid kwargs, or handle.open) bypassing open_path().
    5. Ban dynamic `getattr(..., "open")` and passive `getattr(..., "write" | "send_feature_report")`.
    6. Count raw `hid.device()` calls against zero-regression ceiling (new code must use hid_guard.open_device()).
    """
    tree = ast.parse(source, filename=str(rel_path))
    raw_hid_device_count = 0
    is_passive = stem in PASSIVE_READ_ONLY_PROVIDERS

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
        raw_hid_total += check_provider_ast_guards(source, path.relative_to(ROOT), path.stem, errors)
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


def main() -> int:
    errors: list[str] = []
    check_release_version(errors)
    cs_count, py_count = check_exception_baselines(errors)
    raw_hid_count = check_provider_stdout_clean(errors)
    notices_ok = check_third_party_notices(errors)
    catalog_readers = check_compatibility_catalog_sync(errors)
    if errors:
        for item in errors:
            print(f"HYGIENE FAIL: {item}", file=sys.stderr)
        return 1
    print(
        f"HYGIENE OK: release.json aligned, cs_empty_catch={cs_count}/{MAX_CS_EMPTY_CATCH}, "
        f"py_silent_except={py_count}/{MAX_PY_BROAD_EXCEPT_SILENT}, "
        f"raw_hid_device={raw_hid_count}/{MAX_PROVIDER_RAW_HID_DEVICE}, provider_prints=0, "
        f"third_party_notices={notices_ok}/{len(REQUIRED_THIRD_PARTY_ATTRIBUTIONS)}, "
        f"catalog_readers={catalog_readers}"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

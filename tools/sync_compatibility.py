"""Deterministic compatibility catalog synchronizer for engine/compatibility.json and docs/compatibility.md.

Reads all built-in declarative families under engine/families/builtin/*.json via engine/catalog.py,
updates the structured `builtinFamilies` index and `families` reader `matchScope`/`kinds` in
engine/compatibility.json, and regenerates the marked catalog table in docs/compatibility.md while
strictly preserving all handwritten header/prose sections outside the generated markers.

Usage:
    python -B tools/sync_compatibility.py           # sync compatibility.json + docs/compatibility.md
    python -B tools/sync_compatibility.py --check   # verify zero drift without writing files
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
ENGINE_DIR = (ROOT / "engine").resolve()
sys.path = [str(ENGINE_DIR)] + [p for p in sys.path if Path(p).resolve() != ENGINE_DIR]

import catalog  # noqa: E402
import families  # noqa: E402

if Path(catalog.__file__).resolve() != ENGINE_DIR / "catalog.py":
    raise RuntimeError(f"catalog loaded from wrong engine path: {catalog.__file__}")
if Path(families.__file__).resolve().parent != ENGINE_DIR / "families":
    raise RuntimeError(f"families loaded from wrong engine path: {families.__file__}")


def check_only() -> int:
    catalog.load_catalog.cache_clear()
    try:
        summary = catalog.validate_catalog()
    except ValueError as exc:
        print(f"COMPATIBILITY DRIFT: {exc}", file=sys.stderr)
        return 1
    print(
        f"COMPATIBILITY OK: builtinFamilies={summary['builtinFamilyCount']}, "
        f"readers={summary['readerCount']}, nativeProfiles={summary['nativeProfileCount']}, "
        f"observedUnsupported={summary['observedUnsupportedCount']}"
    )
    return 0


def sync_all() -> int:
    catalog_changed = catalog.sync_catalog()
    docs_before = catalog._read_bounded_text(catalog.docs_path(), catalog.MAX_DOCS_BYTES)
    catalog.sync_docs()
    docs_after = catalog._read_bounded_text(catalog.docs_path(), catalog.MAX_DOCS_BYTES)
    docs_changed = docs_before != docs_after
    summary = catalog.validate_catalog()
    print(
        json.dumps(
            {
                **summary,
                "catalogUpdated": catalog_changed,
                "docsUpdated": docs_changed,
            },
            ensure_ascii=True,
        )
    )
    return 0


def main(argv: list[str] | None = None) -> int:
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--check", action="store_true", help="verify zero drift without modifying files")
    args = parser.parse_args(argv)
    return check_only() if args.check else sync_all()


if __name__ == "__main__":
    raise SystemExit(main())

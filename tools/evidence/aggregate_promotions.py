#!/usr/bin/env python3
"""Read-only CLI for per-capability C -> B evidence promotion candidates (R-06-C).

Never mutates compatibility.json or engine/families/builtin/*.json.
"""
from __future__ import annotations

import argparse
import json
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "engine"))
import evidence_promotion as ep  # noqa: E402


def _load_records(path: Path) -> list[dict]:
    text = path.read_text(encoding="utf-8-sig")
    if path.suffix.lower() == ".jsonl":
        records = []
        for lineno, line in enumerate(text.splitlines(), 1):
            clean = line.strip()
            if not clean:
                continue
            obj = json.loads(clean)
            if not isinstance(obj, dict):
                raise ValueError(f"Line {lineno}: expected JSON object")
            records.append(obj)
        return records
    payload = json.loads(text)
    if isinstance(payload, list):
        return payload
    if isinstance(payload, dict) and isinstance(payload.get("records"), list):
        return payload["records"]
    raise ValueError("Input JSON must be a list of records or an object with a 'records' array")


def main(argv: list[str] | None = None) -> int:
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            try:
                stream.reconfigure(encoding="utf-8", errors="replace")
            except Exception:
                pass
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input", type=Path, required=True, help="Sanitized evidence .json or .jsonl file")
    parser.add_argument("--out-json", type=Path, default=None, help="Optional output path for JSON candidate report")
    parser.add_argument("--out-md", type=Path, default=None, help="Optional output path for Markdown review report")
    parser.add_argument("--min-samples", type=int, default=ep.DEFAULT_MIN_INDEPENDENT_SAMPLES, help="Minimum independent confirming reporters (default: 2)")
    args = parser.parse_args(argv)

    records = _load_records(args.input)
    result = ep.evaluate_promotions(records, min_samples=args.min_samples)
    if args.out_json is not None:
        args.out_json.parent.mkdir(parents=True, exist_ok=True)
        args.out_json.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    if args.out_md is not None:
        args.out_md.parent.mkdir(parents=True, exist_ok=True)
        args.out_md.write_text(ep.render_markdown_report(result), encoding="utf-8")
    print(json.dumps(result["summary"], ensure_ascii=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

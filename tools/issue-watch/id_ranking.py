"""Rank unsupported device IDs across open issues using read-only GitHub access.

Run: python -I -B tools/issue-watch/id_ranking.py [--dir OUTPUT] [--min 2]
     [--seed-counts] [--repo owner/name]
"""
from __future__ import annotations

import argparse
import datetime as dt
import importlib.util
import json
import os
from pathlib import Path
import re
import stat
import uuid


REPO_PATTERN = re.compile(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+")
BIDI_CONTROL = re.compile(r"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f-\x9f\u061c\u200e\u200f\u2028\u2029\u202a-\u202e\u2066-\u2069]")
MAX_COUNTS_BYTES = 8 * 1024 * 1024


_spec = importlib.util.spec_from_file_location(
    "_id_ranking_issue_digest", Path(__file__).with_name("issue_digest.py"))
if _spec is None or _spec.loader is None:
    raise ImportError("Cannot load issue_digest.py")
_digest = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(_digest)

gh = _digest.gh
known_ids = _digest.known_ids
parse_body = _digest.parse_body
annotate_unknown = _digest.annotate_unknown
BUILTIN_VENDORS = _digest.BUILTIN_VENDORS
BUILTIN_NAME = _digest.BUILTIN_NAME
HOT_THRESHOLD = _digest.HOT_THRESHOLD
REPO = _digest.REPO


def _reject_json_constant(value):
    raise ValueError(f"Unsupported JSON constant: {value}")


def validate_repo(repo):
    if not isinstance(repo, str) or not REPO_PATTERN.fullmatch(repo):
        raise ValueError("repo: expected owner/name")
    owner, name = repo.split("/", 1)
    if owner in (".", "..") or name in (".", ".."):
        raise ValueError("repo: expected owner/name")
    return repo


def _is_link(path):
    return path.is_symlink() or (hasattr(path, "is_junction") and path.is_junction())


def _reject_links(path):
    candidate = Path(path)
    for current in (candidate, *candidate.parents):
        if _is_link(current):
            raise ValueError(f"Refusing symlink/junction path: {current}")


def _write_atomic(path, text):
    target = Path(path)
    _reject_links(target)
    if target.exists() and not stat.S_ISREG(os.lstat(target).st_mode):
        raise ValueError(f"Expected regular file output: {target}")
    tmp = target.with_name(f".{target.name}.{uuid.uuid4().hex}.tmp")
    try:
        with tmp.open("x", encoding="utf-8", newline="\n") as stream:
            stream.write(text)
        _reject_links(target)
        os.replace(tmp, target)
    except BaseException:
        if tmp.exists():
            try:
                tmp.unlink()
            except OSError:
                pass
        raise


def _load_counts_file(counts_path, limit=None):
    if limit is None:
        limit = MAX_COUNTS_BYTES
    _reject_links(counts_path)
    try:
        st = os.lstat(counts_path)
    except FileNotFoundError:
        return {}
    if not stat.S_ISREG(st.st_mode):
        raise ValueError(f"Expected a regular file: {counts_path}")
    with counts_path.open("rb") as stream:
        raw = stream.read(limit + 1)
    if len(raw) > limit:
        raise ValueError(f"Counts file exceeds {limit} byte limit: {counts_path}")
    try:
        return json.loads(raw.decode("utf-8"), parse_constant=_reject_json_constant)
    except (UnicodeDecodeError, ValueError):
        return {}


def rank(issues, known):
    """Aggregate eligible IDs, counting each issue once per ID."""
    grouped = {}
    for issue in issues or []:
        if not isinstance(issue, dict) or "pull_request" in issue:
            continue
        number = issue.get("number")
        if type(number) is not int or number <= 0:
            continue
        body = issue.get("body")
        unknown = parse_body(body if isinstance(body, str) else "")["unknown"]
        annotate_unknown(unknown, known)
        for device in unknown:
            if (device["knownInMain"] or not device["vendor"]
                    or device["id"][:4] in BUILTIN_VENDORS
                    or BUILTIN_NAME.search(device["name"])):
                continue
            entry = grouped.setdefault(device["id"], {
                "id": device["id"], "names": [], "vendor": set(), "issues": set()})
            entry["issues"].add(number)
            entry["vendor"].update(device["vendor"])
            if device["name"] not in entry["names"] and len(entry["names"]) < 3:
                entry["names"].append(device["name"])

    rows = [{**entry, "vendor": sorted(entry["vendor"]), "issues": sorted(entry["issues"])}
            for entry in grouped.values()]
    return sorted(rows, key=lambda row: (-len(row["issues"]), row["id"]))


def _md_cell(value):
    text = value if isinstance(value, str) else ("" if value is None else str(value))
    text = text.replace("\r", " ").replace("\n", " ")
    text = BIDI_CONTROL.sub("", text)
    return (text.replace("\\", "\\\\")
                .replace("|", "\\|")
                .replace("`", "\\`")
                .replace("<", "&lt;")
                .replace(">", "&gt;"))


def render_md(rows, generated_at, total, minimum):
    """Render the filtered table without truncating the underlying ranking."""
    if type(minimum) is not int or minimum < 0:
        raise ValueError("minimum: expected integer >= 0")
    safe_time = _md_cell(generated_at)
    lines = ["# 未支持设备 ID 需求排行", "", f"生成时间（UTC）：{safe_time}", "",
             f"统计的 open issue 数：{total}", "",
             "| 排名 | ID | 设备名 | 集合 | issue 数 | issue 编号 |",
             "| ---: | --- | --- | --- | ---: | --- |"]
    listed = [row for row in rows if len(row["issues"]) >= minimum]
    for position, row in enumerate(listed, 1):
        numbers = "、".join(f"#{number}" for number in row["issues"][:12])
        if len(row["issues"]) > 12:
            numbers += f" 等 {len(row['issues'])} 条"
        device_id = _md_cell(row["id"])
        names = _md_cell("、".join(row["names"]))
        vendor = _md_cell("、".join(row["vendor"]))
        lines.append(f"| {position} | {device_id} | {names} | {vendor} | "
                     f"{len(row['issues'])} | {numbers} |")
    return "\n".join(lines) + "\n"


def merge_counts(counts, rows, threshold):
    """Merge issue sets without mutating inputs; malformed counts start empty."""
    if type(threshold) is not int or threshold < 0:
        raise ValueError("threshold: expected integer >= 0")
    if not isinstance(counts, dict) or any(
            not isinstance(device_id, str)
            or not isinstance(entry, dict)
            or not isinstance(entry.get("issues"), list)
            or any(type(number) is not int or number <= 0 for number in entry["issues"])
            or not isinstance(entry.get("flagged"), bool)
            or not isinstance(entry.get("name"), str)
            for device_id, entry in counts.items()):
        counts = {}
    merged = {device_id: {"issues": sorted(set(entry["issues"])),
                          "flagged": entry["flagged"], "name": entry["name"]}
              for device_id, entry in counts.items()}
    for row in rows or []:
        if not isinstance(row, dict) or not isinstance(row.get("id"), str):
            continue
        raw_names = row.get("names")
        name = raw_names[0] if isinstance(raw_names, list) and raw_names and isinstance(raw_names[0], str) else ""
        row_issues = [n for n in (row.get("issues") or []) if type(n) is int and n > 0]
        entry = merged.setdefault(row["id"], {"issues": [], "flagged": False, "name": name})
        entry["issues"] = sorted(set(entry["issues"]) | set(row_issues))
        if not entry["name"]:
            entry["name"] = name
    for entry in merged.values():
        entry["flagged"] = entry["flagged"] or len(entry["issues"]) >= threshold
    return merged


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--dir", default=r"E:\AIArchive\issue-digest")
    parser.add_argument("--repo", default=REPO)
    parser.add_argument("--min", type=int, default=2)
    parser.add_argument("--seed-counts", action="store_true")
    args = parser.parse_args(argv)
    try:
        repo = validate_repo(args.repo)
    except ValueError as error:
        parser.error(str(error))
    if args.min < 0:
        parser.error("--min must be >= 0")

    output = Path(args.dir)
    _reject_links(output)
    issues = gh(f"repos/{repo}/issues?state=open&per_page=100", paginate=True)
    total = sum(isinstance(issue, dict) and "pull_request" not in issue for issue in (issues or []))
    rows = rank(issues, known_ids())
    generated_at = dt.datetime.now(dt.timezone.utc).replace(microsecond=0).isoformat().replace("+00:00", "Z")
    output.mkdir(parents=True, exist_ok=True)
    _write_atomic(output / "id-ranking.md", render_md(rows, generated_at, total, args.min))
    _write_atomic(output / "id-ranking.json", json.dumps(
        {"generatedAt": generated_at, "totalIssues": total, "rows": rows},
        ensure_ascii=False, indent=2) + "\n")

    if args.seed_counts:
        counts_path = output / "id-counts.json"
        counts = _load_counts_file(counts_path)
        _write_atomic(counts_path, json.dumps(
            merge_counts(counts, rows, HOT_THRESHOLD), ensure_ascii=False, indent=2) + "\n")

    listed = sum(len(row["issues"]) >= args.min for row in rows)
    print(f"ranking: {total} issues, {len(rows)} ids, {listed} listed -> {args.dir}")


if __name__ == "__main__":
    main()

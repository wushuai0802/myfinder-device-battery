"""Create local upgrade-notice drafts from an existing T00 issue snapshot."""

from __future__ import annotations

import argparse
import csv
from html import escape
import io
import json
import os
from pathlib import Path
import re
import runpy
import tempfile


MAX_INPUT_BYTES = 16 * 1024 * 1024
_BIDI_OR_CONTROL = re.compile(r"[\x00-\x1f\x7f-\x9f\u061c\u200e\u200f\u2028\u2029\u202a-\u202e\u2066-\u2069]")


def _is_link(path):
    return path.is_symlink() or (hasattr(path, "is_junction") and path.is_junction())


def _reject_links(path):
    candidate = Path(path)
    for current in (candidate, *candidate.parents):
        if _is_link(current):
            raise ValueError(f"Refusing symlink/junction path: {current}")


def _invalid_json_constant(token):
    raise ValueError(f"Unsupported JSON constant: {token}")


def _read_text_bounded(path, encoding="utf-8", max_bytes=MAX_INPUT_BYTES):
    target = Path(path)
    _reject_links(target)
    with target.open("rb") as stream:
        raw_bytes = stream.read(max_bytes + 1)
    if len(raw_bytes) > max_bytes:
        raise ValueError(f"Input file exceeds {max_bytes} bytes: {target}")
    return raw_bytes.decode(encoding)


def _read_json_bounded(path, max_bytes=MAX_INPUT_BYTES):
    return json.loads(_read_text_bounded(path, encoding="utf-8", max_bytes=max_bytes),
                      parse_constant=_invalid_json_constant)


def _write_atomic(path, text):
    target = Path(path)
    _reject_links(target)
    fd, tmp_name = tempfile.mkstemp(prefix=f".{target.name}.", suffix=".tmp", dir=str(target.parent))
    tmp_path = Path(tmp_name)
    try:
        with os.fdopen(fd, "w", encoding="utf-8", newline="\n") as stream:
            stream.write(text)
        _reject_links(target)
        os.replace(tmp_path, target)
    except BaseException:
        tmp_path.unlink(missing_ok=True)
        raise


def _parse_issue_number(value):
    text = str(value).strip() if value is not None else ""
    if not text or not text.isascii() or not text.isdecimal():
        raise ValueError(f"快照 CSV 含无效编号: {value!r}")
    number = int(text)
    if number <= 0:
        raise ValueError(f"快照 CSV 含无效编号: {value!r}")
    return number


CUTOFF = (1, 3, 10)
NUMBER = r"(?:0|[1-9][0-9]*)"
IDENTIFIER = r"[0-9A-Za-z-]+"
VERSION = re.compile(
    rf"v?({NUMBER}\.{NUMBER}\.{NUMBER})"
    rf"(?:-({IDENTIFIER}(?:\.{IDENTIFIER})*))?"
    rf"(?:\+{IDENTIFIER}(?:\.{IDENTIFIER})*)?"
)
MEMBER_SECTION = re.compile(
    r"^##[ \t]+涉及的反馈(?=[ \t（(]|$)[^\n]*\n(.*?)(?=^#{1,2}[ \t]|\Z)",
    re.MULTILINE | re.DOTALL,
)
MEMBER_LINE = re.compile(r"^[ \t]*(?:[-*+]|\d+[.)])[ \t]+#([0-9]+)\b", re.MULTILINE)
COLUMNS = ("编号", "标题", "版本", "目标ID")
TEMPLATE = (
    "这条反馈来自 {版本}，之后已经新增了不少设备。"
    "请先升级到最新版再看看；如果还是读不到，"
    "回复这里并附上新的诊断信息即可。"
)
comment_kind = runpy.run_path(str(Path(__file__).with_name("snapshot.py")))["comment_kind"]


def older_than_supported(version):
    if not isinstance(version, str):
        return False
    match = VERSION.fullmatch(version.strip())
    if not match:
        return False
    core = tuple(map(int, match[1].split(".")))
    prerelease = match[2]
    if prerelease and any(part.isdigit() and len(part) > 1 and part.startswith("0")
                          for part in prerelease.split(".")):
        return False
    return core < CUTOFF or (core == CUTOFF and prerelease is not None)


def rollup_members(issues):
    if not isinstance(issues, list):
        raise ValueError("issues-raw.json 必须是 JSON 数组。")
    numbers = set()
    for issue in issues:
        if not isinstance(issue, dict):
            continue
        labels = issue.get("labels") or []
        if not isinstance(labels, list) or not any(isinstance(label, dict) and label.get("name") == "device-rollup" for label in labels):
            continue
        number = issue.get("number")
        if type(number) is not int or number <= 0:
            continue
        numbers.add(number)
        raw_body = issue.get("body")
        body = (raw_body if isinstance(raw_body, str) else "").replace("\r\n", "\n")
        found = MEMBER_SECTION.search(body)
        if found is None:
            raise ValueError(f"汇总帖 #{number} 缺少明确的涉及反馈清单。")
        numbers.update(map(int, MEMBER_LINE.findall(found[1])))
    return numbers


def _comment_sort_key(comment):
    created = comment.get("created_at")
    comment_id = comment.get("id")
    return (created if isinstance(created, str) else "", comment_id if type(comment_id) is int else 0)


def latest_comments(comments):
    if not isinstance(comments, list):
        raise ValueError("comments-raw.json 必须是 JSON 数组。")
    latest = {}
    for comment in comments:
        if not isinstance(comment, dict):
            continue
        raw_number = str(comment.get("issue_url") or "").rstrip("/").rsplit("/", 1)[-1]
        if not raw_number.isascii() or not raw_number.isdecimal():
            continue
        number = int(raw_number)
        if number <= 0:
            continue
        key = _comment_sort_key(comment)
        previous = latest.get(number)
        if previous is None or key > _comment_sort_key(previous):
            latest[number] = comment
    return latest


def build_plan(snapshot_dir):
    snapshot_dir = Path(snapshot_dir)
    _reject_links(snapshot_dir)
    csv_text = _read_text_bounded(snapshot_dir / "issues.csv", encoding="utf-8-sig")
    reader = csv.DictReader(io.StringIO(csv_text, newline=""))
    if not set((*COLUMNS, "分组")).issubset(reader.fieldnames or ()):
        raise ValueError("快照 CSV 缺少所需列。")
    rows = list(reader)
    issues = _read_json_bounded(snapshot_dir / "issues-raw.json")
    comments = _read_json_bounded(snapshot_dir / "comments-raw.json")

    excluded = rollup_members(issues)
    latest = latest_comments(comments)
    numbered_rows = [(_parse_issue_number(entry.get("编号")), entry) for entry in rows]
    notices, manual = [], []
    for number, row in sorted(numbered_rows, key=lambda pair: pair[0]):
        if row.get("分组") != "C" or number in excluded or not older_than_supported(row.get("版本")):
            continue
        entry = (number, row.get("标题") or "", row.get("版本") or "", row.get("目标ID") or "")
        speaker = comment_kind(latest[number]) if number in latest else "用户"
        (notices if speaker in {"维护者", "机器人"} else manual).append(entry)
    return notices, manual


def _md_cell(value):
    text = " ".join(str(value or "").splitlines())
    cleaned = _BIDI_OR_CONTROL.sub("", text)
    return escape(cleaned, quote=False).replace("\\", r"\\").replace("|", r"\|")


def table(rows):
    lines = ["| 编号 | 标题 | 版本 | 目标 ID |", "| ---: | --- | --- | --- |"]
    for number, title, version, ids in rows:
        lines.append(f"| #{number} | {_md_cell(title)} | {_md_cell(version)} | {_md_cell(ids)} |")
    return lines


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--snapshot-dir", type=Path, default=Path("tmp/issue-snapshot"))
    args = parser.parse_args(argv)
    notices, manual = build_plan(args.snapshot_dir)
    out = args.snapshot_dir / "old-version"
    _reject_links(out)
    out.mkdir(parents=True, exist_ok=True)
    path = out / "notices.md"
    lines = [
        "# 旧版本反馈升级提示清单", "",
        f"候选 {len(notices)} 条。转人工 {len(manual)} 条。", "",
        "## 待升级提示", "", *table(notices), "",
        "## 转人工", "", *table(manual), "",
        "## 评论模板", "", f"> {TEMPLATE}", "",
    ]
    _write_atomic(path, "\n".join(lines))
    print(f"候选 {len(notices)} 条，转人工 {len(manual)} 条。清单 {path}")


if __name__ == "__main__":
    main()

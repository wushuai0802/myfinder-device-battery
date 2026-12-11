"""Prepare local confirmation notices without writing to GitHub."""
from __future__ import annotations

import argparse
import csv
import io
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import uuid


ROOT = Path(__file__).resolve().parents[2]
BIDI_CONTROL = re.compile(r"[\x00-\x08\x0b\x0c\x0e-\x1f\x7f-\x9f\u061c\u200e\u200f\u2028\u2029\u202a-\u202e\u2066-\u2069]")
MAX_CSV_BYTES = 16 * 1024 * 1024
KNOWN_IDS_TIMEOUT_SECONDS = 30


def _reject_json_constant(value):
    raise ValueError(f"Unsupported JSON constant: {value}")


def _is_link(path):
    return path.is_symlink() or (hasattr(path, "is_junction") and path.is_junction())


def _reject_links(path):
    candidate = Path(path)
    for current in (candidate, *candidate.parents):
        if _is_link(current):
            raise ValueError(f"Refusing symlink/junction path: {current}")


def _read_bounded_text(path, limit=None):
    if limit is None:
        limit = MAX_CSV_BYTES
    target = Path(path)
    _reject_links(target)
    st = os.lstat(target)
    if not stat.S_ISREG(st.st_mode):
        raise ValueError(f"Expected regular file: {target}")
    with target.open("rb") as stream:
        raw = stream.read(limit + 1)
    if len(raw) > limit:
        raise ValueError(f"File exceeds {limit} byte limit: {target}")
    return raw.decode("utf-8-sig")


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


def _md_cell(value):
    text = value if isinstance(value, str) else ("" if value is None else str(value))
    text = text.replace("\r", " ").replace("\n", " ")
    text = BIDI_CONTROL.sub("", text)
    return (text.replace("\\", "\\\\")
                .replace("|", "\\|")
                .replace("`", "\\`")
                .replace("<", "&lt;")
                .replace(">", "&gt;"))


def known_names():
    raw = subprocess.check_output(
        [sys.executable, "-I", "-B", str(ROOT / "engine" / "known_ids.py"), "--json"],
        text=True,
        encoding="utf-8",
        timeout=KNOWN_IDS_TIMEOUT_SECONDS,
    )
    data = json.loads(raw, parse_constant=_reject_json_constant)
    devices = data.get("devices") if isinstance(data, dict) else None
    names = {}
    for item in (devices if isinstance(devices, list) else []):
        if not isinstance(item, dict):
            continue
        vid, pid = item.get("vendorId"), item.get("productId")
        if type(vid) is not int or type(pid) is not int:
            continue
        name = item.get("name")
        names.setdefault(f"{vid:04X}:{pid:04X}", name if isinstance(name, str) else "")
    return names


def classify(rows):
    notify, model_check, manual = [], [], []
    for row in rows or []:
        if not isinstance(row, dict):
            continue
        group = row.get("分组") or ""
        gated = row.get("含型号门禁ID") or "否"
        speaker = row.get("最后发言") or ""
        if gated == "是" and group in {"A", "B"}:
            model_check.append(row)
        elif group == "A" and speaker == "用户":
            manual.append(row)
        elif group == "A" and speaker in {"维护者", "机器人"}:
            notify.append(row)
    return notify, model_check, manual


def table(rows, names):
    names_map = names if isinstance(names, dict) else {}
    lines = ["| 编号 | 标题 | 目标 ID | 对应读取器名称 | 最后发言时间 |",
             "| ---: | --- | --- | --- | --- |"]
    for row in rows or []:
        if not isinstance(row, dict):
            continue
        raw_ids = row.get("目标ID")
        ids_text = raw_ids if isinstance(raw_ids, str) else ""
        ids = [item.strip() for item in ids_text.split(";") if item.strip()]
        readers = "、".join(dict.fromkeys(names_map.get(item, "") for item in ids if names_map.get(item, "")))
        lines.append(
            f"| {_md_cell(row.get('编号'))} | {_md_cell(row.get('标题'))} | "
            f"{_md_cell(ids_text)} | {_md_cell(readers)} | {_md_cell(row.get('最后发言时间'))} |"
        )
    return "\n".join(lines) + "\n"


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--snapshot", type=Path, default=Path("tmp/issue-snapshot"))
    parser.add_argument("--out", type=Path, default=Path("tmp/issue-snapshot/confirm"))
    args = parser.parse_args(argv)
    csv_text = _read_bounded_text(args.snapshot / "issues.csv")
    rows = list(csv.DictReader(io.StringIO(csv_text, newline="")))
    names = known_names()
    notify, model_check, manual = classify(rows)
    _reject_links(args.out)
    args.out.mkdir(parents=True, exist_ok=True)
    template = ("感谢反馈！你提到的设备（{型号}）在 1.3.10 正式版已经可以读取电量。"
                "请升级到最新版后看看是否正常显示；如果还是读不到，直接在这里回复即可。"
                "14 天内没有新回复的话，这条反馈会先自动关闭，之后回复仍可重新打开。")
    _write_atomic(args.out / "notify.md", table(notify, names) + "\n将要发送的评论模板：\n\n" + template + "\n")
    _write_atomic(args.out / "model-check.md", table(model_check, names))
    _write_atomic(args.out / "manual.md", table(manual, names))
    print(f"notify={len(notify)} model-check={len(model_check)} manual={len(manual)} total={len(notify)+len(model_check)+len(manual)}")


if __name__ == "__main__":
    main()

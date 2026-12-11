"""Build local device rollup drafts from a T00 snapshot. Does not contact GitHub."""
from __future__ import annotations

import argparse
import csv
import io
import json
import os
import re
import runpy
import tempfile
from collections import defaultdict
from pathlib import Path


WATCH = Path(__file__).resolve().parent
ROOT = WATCH.parents[1]
MAX_INPUT_BYTES = 16 * 1024 * 1024
_BIDI_OR_CONTROL = re.compile(r"[\x00-\x1f\x7f-\x9f\u061c\u200e\u200f\u2028\u2029\u202a-\u202e\u2066-\u2069]")
_MENTION = re.compile(r"@(?=[\w-])")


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


TARGETS = {
    "05AC:024F": "共享键盘接收器（按产品串区分）",
    "320F:5055": "VGN V98 Pro / ATK V75X 等键盘",
    "10D6:4801": "西伯利亚 K03S / K02BS 等耳机",
    "25A7:FA70": "前行者 MT108 等键盘",
    "1A2C:7FFF": "SEMICO K98 等键盘",
}
PAIR_LINE = re.compile(r'^\s*([0-9a-f]{4}:[0-9a-f]{4})\s+"([^"\r\n]+)"([^\r\n]*)', re.I | re.M)
USAGE = re.compile(r"\b[0-9A-Fa-f]{4}:[0-9A-Fa-f]{4}\b")
F99 = re.compile(r"\bF99[\s_-]*MAX(?:\s+Dongle)?\b", re.I)
MAINTAINERS = {"OWNER", "MEMBER", "COLLABORATOR"}
MISSING_NAME = "尚无可归属此 ID 的产品串"
MISSING = "完整接口导出、官方软件名称和版本、官方软件显示的电量对照。"
# Use the same accessory list as the digest. The extra ID is the V9 Turbo+ lighting interface.
_STATUS_DOC = _read_json_bounded(ROOT / ".github/triage/device-status.json")
if not isinstance(_STATUS_DOC, dict) or not isinstance(_STATUS_DOC.get("devices"), dict):
    raise ValueError("device-status.json must contain a 'devices' object")
STATUS = _STATUS_DOC["devices"]
IGNORED_IDS = (runpy.run_path(str(WATCH / "issue_digest.py"))["NO_BATTERY_IDS"] | {"3837:6008"} |
               {identity.upper() for identity, item in STATUS.items()
                if isinstance(item, dict) and item.get("status") == "not-a-device"})


def _has_rollup_label(issue):
    labels = issue.get("labels")
    if not isinstance(labels, list):
        return False
    return any(isinstance(label, dict) and label.get("name") == "device-rollup" for label in labels)


def _clean_inline(value):
    text = " ".join(str(value or "").splitlines())
    return _BIDI_OR_CONTROL.sub("", text).strip()


def _safe_inline_md(value):
    text = _clean_inline(value).replace("<", "&lt;").replace(">", "&gt;")
    return _MENTION.sub("&#64;", text)


def load(snapshot):
    snapshot = Path(snapshot)
    _reject_links(snapshot)
    csv_text = _read_text_bounded(snapshot / "issues.csv", encoding="utf-8-sig")
    rows = list(csv.DictReader(io.StringIO(csv_text, newline="")))
    issues = _read_json_bounded(snapshot / "issues-raw.json")
    if not isinstance(issues, list):
        raise ValueError("issues-raw.json must be a JSON array")
    raw = {
        str(issue["number"]): issue
        for issue in issues
        if isinstance(issue, dict) and "pull_request" not in issue
        and type(issue.get("number")) is int and issue["number"] > 0
    }
    raw_comments = _read_json_bounded(snapshot / "comments-raw.json")
    if not isinstance(raw_comments, list):
        raise ValueError("comments-raw.json must be a JSON array")
    comments = defaultdict(list)
    for comment in raw_comments:
        if not isinstance(comment, dict):
            continue
        number = str(comment.get("issue_url") or "").rstrip("/").rsplit("/", 1)[-1]
        if number in raw:
            comments[number].append(comment)
    for thread in comments.values():
        thread.sort(
            key=lambda comment: (
                comment.get("created_at") if isinstance(comment.get("created_at"), str) else "",
                comment.get("id") if type(comment.get("id")) is int else 0,
            )
        )
    return rows, raw, comments


def role(comment):
    body = (comment.get("body") or "").lstrip()
    if (comment.get("user") or {}).get("type") == "Bot" or body.startswith("<!-- myfinder-triage"):
        return "bot"
    if body.startswith("<!-- myfinder-supplement"):
        return "user"
    return "maintainer" if comment.get("author_association") in MAINTAINERS else "user"


def device_ids(row):
    return {v.strip().upper() for v in (row.get("目标ID") or "").split(";") if v.strip()} - IGNORED_IDS


def describes_multiple_devices(row, issue):
    # A second problem may be mentioned in ordinary prose without a second USB ID.
    body = (issue.get("body") or "").replace("\r", "")
    description = re.search(r"\*\*描述\*\*\s*\n\x60{3}[^\n]*\n(.*?)\n\x60{3}", body, re.S)
    prose = description[1] if description else body.partition("### 反馈报告")[0].partition("<details>")[0]
    text = (row.get("标题") or "") + "\n" + prose.split("未取得电量的设备")[0]
    return sum(word in text for word in ("鼠标", "键盘", "耳机")) >= 2


def is_rollup(issue):
    return (issue.get("title") or "").startswith("[设备汇总]") or _has_rollup_label(issue)


def existing_rollup(target, raw):
    pattern = re.compile(r"(?<![0-9a-f])" + re.escape(target) + r"(?![0-9a-f])", re.I)
    matches = [number for number, issue in raw.items() if issue.get("state") == "open"
               and "pull_request" not in issue and is_rollup(issue) and pattern.search(issue.get("title") or "")
               and (issue.get("author_association") in MAINTAINERS or _has_rollup_label(issue))]
    if len(matches) > 1:
        raise ValueError(f"{target} 对应多个开放汇总，请核对 {matches}")
    return matches[0] if matches else None


def pointer_status(thread, target, existing):
    if not existing:
        return ""
    ref = rf"#{re.escape(str(existing))}(?!\d)"
    pattern = re.compile(rf"^(?:已合并到\s*{ref}|其中\s*{re.escape(target)}\s*的进展请看\s*{ref})")
    for index, comment in reversed(list(enumerate(thread))):
        if role(comment) == "maintainer" and pattern.match((comment.get("body") or "").strip()):
            if any(role(later) == "user" for later in thread[index + 1:]):
                return "已有指向，后有用户回复，留待人工复核"
            return "已有指向，跳过"
    return ""


def diagnostics(target, texts):
    for text in texts:
        for device, product, tail in PAIR_LINE.findall(text):
            if device.upper() == target:
                yield _clean_inline(product), " ".join(usage.upper() for usage in USAGE.findall(tail))


def user_texts(issue, thread):
    return [issue.get("body") or ""] + [c.get("body") or "" for c in thread if role(c) == "user"]


def product_names(target, texts):
    return set(name for name, _ in diagnostics(target, texts) if name and name != "[redacted]")


def selected(rows, target, raw, comments):
    result = []
    for row in rows:
        number = str(row.get("编号") or "")
        if not number:
            continue
        issue = raw.get(number, {})
        if (issue.get("state", "open") != "open" or "pull_request" in issue or is_rollup(issue)
                or (row.get("标题") or "").startswith("[设备汇总]") or ("目标ID" in row and target not in device_ids(row))):
            continue
        if target == "05AC:024F":
            texts = user_texts(issue, comments.get(number, []))
            names = product_names(target, texts)
            if (names and all(F99.fullmatch(name) for name in names)) or (not names and F99.fullmatch(texts[0].strip())):
                continue
        result.append(row)
    return result


def evidence(number, body, target, comments, multi=False):
    texts = [text for text in (body, *comments) if isinstance(text, str)]
    result = dict.fromkeys(
        f"#{number}: 产品串 {_safe_inline_md(name)}；集合 {usages or '未注明'}"
        for name, usages in diagnostics(target, texts)
        if name and not (target == "05AC:024F" and F99.fullmatch(name))
    )
    # Keep pasted query/reply samples in order, including repeated zero-filled lines.
    quotes = []
    for text in texts:
        for line in text.splitlines():
            text_line = _clean_inline(line)
            if (not text_line or PAIR_LINE.match(text_line) or re.search(
                    r"<!--|</?\w+>|[a-z]:[/\\]|\\\\|https?://|(?:sha256|serial|序列号)\s*[:=：]|@[\w-]", text_line, re.I)):
                continue
            bound = target in text_line.upper()
            if multi and not bound:
                continue
            if re.search(r"官方(?:软件|驱动)|官网驱动|抓包|报文|被动监听|(?:feature|input|output|report)\b|"
                         r"^(?:[0-9a-f]{2} ){3,}[0-9a-f]{2}$|^HID Data:\s*[a-f0-9]{8,}", text_line, re.I):
                if len(text_line) <= 360:
                    quotes.append(f"#{number}: {text_line}")
                    if len(quotes) == 20:
                        return list(result) + quotes
    return list(result) + quotes


def render_rollup(target, rows, raw, comments, reviewed=()):
    active = selected(rows, target, raw, comments)
    name = TARGETS[target]
    groups = defaultdict(list)
    for row in active:
        names = product_names(target, user_texts(raw.get(row["编号"], {}), comments.get(row["编号"], [])))
        visible = [n for n in sorted(names) if not (target == "05AC:024F" and F99.fullmatch(n))]
        group = (" / ".join(visible) or MISSING_NAME) if target == "05AC:024F" else ""
        groups[group].append(row)
    lines = [f"# [设备汇总] {name}（{target}）", "", "## 设备", "", f"{name}，USB ID {target}。", "",
             "## 当前状态（未支持 / 候选 / 等资料）", "", "等资料。需按具体产品串及连接方式核对电量接口。"]
    if target == "05AC:024F":
        lines += ["", "### INFI75", "", "INFI75 当前为 D 级，尚未支持。有线记录为 MI_03 / FF13:0001（Feature 65 字节候选）"
                  "及 MI_02 / FF68:0061。FFB5:0001 的 2.4G 接收器归属仍待核实。[仓库记录](https://github.com/"
                  "wushuai0802/myfinder-device-battery/blob/main/docs/infi75-driver.md)", "",
                  "F99 MAX Dongle 已在 1.3.11-beta.20 加入有精确身份门禁的候选，本次排除该产品。"]
    lines += ["", "## 涉及的反馈（列表，含编号和标题）"]
    for group, sources in groups.items():
        if group:
            lines += ["", f"### {_safe_inline_md(group)}"]
        lines += [""] + [f"- #{row['编号']} {_safe_inline_md(row.get('标题'))}" for row in sources]
    existing = existing_rollup(target, raw)
    historical = [n for n, issue in raw.items() if str(n).isdigit() and issue.get("state") == "closed" and not is_rollup(issue)
                  and pointer_status(comments.get(n, []), target, existing)]
    lines += ["", "## 已收集的资料（逐条注明来源 #编号）", ""]
    entries = []
    for row in active:
        number = row["编号"]
        body, *supplements = user_texts(raw.get(number, {}), comments.get(number, []))
        entries += evidence(number, body, target, supplements, multi=len(device_ids(row)) > 1)
    if historical:
        lines += ["已归档的原帖只作资料来源：" + "、".join(f"#{n}" for n in sorted(historical, key=int)) + "。", ""]
        for number in sorted(historical, key=int):
            body, *supplements = user_texts(raw[number], comments.get(number, []))
            entries += evidence(number, body, target, supplements, multi=True)
    lines += [f"- {entry}" for entry in entries] or ["暂未取得可归属此 ID 的具体资料。"]
    if reviewed:
        lines += ["", "### 按型号核对的读数与协议资料"]
        for paragraph in reviewed:
            lines.extend(["", paragraph])
    lines += ["", "## 还缺什么", "", MISSING, "", "## 如何补充", "",
              "请在程序里的“我的反馈 → 补充资料”中附上完整型号、连接方式及同次对照。", ""]
    return "\n".join(lines)


def render_actions(target, rows, raw=None, comments=None):
    raw, comments = raw or {}, comments or {}
    existing = existing_rollup(target, raw)
    ref = f"#{existing}" if existing else "#<汇总编号>"
    single, multi, handled = [], [], []
    for row in selected(rows, target, raw, comments):
        number = row["编号"]
        thread = comments.get(number, [])
        status = pointer_status(thread, target, existing)
        if status:
            handled.append(f"- #{number}：{status}（{ref}）。")
            continue
        names = product_names(target, user_texts(raw.get(number, {}), thread))
        if device_ids(row) == {target} and len(names) <= 1 and not describes_multiple_devices(row, raw.get(number, {})):
            single.append(f"- #{number}：评论“已合并到 {ref}，后续进展会在那里更新。如果你的设备情况不同，回复这里即可重新打开。”；加 duplicate；关闭。")
        else:
            multi.append(f"- #{number}：仅评论“其中 {target} 的进展请看 {ref}”；保留开放。")
    lines = [f"# {target} 原 Issue 处理清单", "", f"汇总安排：{'复用 ' + ref if existing else '拟新建'}。",
             "本版待用户本人确认。执行前重读状态和最新评论，逐条记录对应的确认消息、实际动作及回执。",
             "", "## 单设备 issue", "", *(single or ["无。"]), "", "## 多设备 issue", "", *(multi or ["无。"]),
             "", "## 已处理或需复核", "", *(handled or ["无。"]), ""]
    return "\n".join(lines)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--snapshot", type=Path, default=Path("tmp/issue-snapshot"))
    parser.add_argument("--out", type=Path, default=Path("tmp/issue-snapshot/rollups"))
    parser.add_argument("--reviewed-notes", type=Path, help="按设备 ID 整理且注明原帖的本地 Markdown 段落（JSON）")
    args = parser.parse_args()
    rows, raw, comments = load(args.snapshot)
    notes = {}
    if args.reviewed_notes:
        loaded_notes = _read_json_bounded(args.reviewed_notes)
        if not isinstance(loaded_notes, dict):
            raise ValueError("reviewed notes must be a JSON object")
        for key, value in loaded_notes.items():
            if not isinstance(value, list) or not all(isinstance(item, str) for item in value):
                raise ValueError(f"reviewed notes for {key} must be a list of strings")
        notes = loaded_notes
    _reject_links(args.out)
    args.out.mkdir(parents=True, exist_ok=True)
    for target in TARGETS:
        stem = target.replace(":", "_")
        draft = render_rollup(target, rows, raw, comments, notes.get(target, []))
        draft_path = args.out / (stem + ".md")
        actions_path = args.out / (stem + "-actions.md")
        _write_atomic(draft_path, draft)
        _write_atomic(actions_path, render_actions(target, rows, raw, comments))


if __name__ == "__main__":
    main()

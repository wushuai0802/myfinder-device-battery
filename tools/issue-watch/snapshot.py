"""Read-only GitHub issue snapshot for MyFinder triage."""
from __future__ import annotations

import argparse
import csv
import html
import io
import json
import os
from collections import Counter, defaultdict
from pathlib import Path
import re
import subprocess
import sys
import tempfile


PAIR = re.compile(r"(?<![0-9A-Fa-f])([0-9A-Fa-f]{4})[:/]([0-9A-Fa-f]{4})(?![0-9A-Fa-f])")
VERSION = re.compile(r"来自程序内反馈 · 版本 (\S+)")
CATEGORY = re.compile(r"\*\*类型\*\*：([^\r\n]+)")
DESCRIPTION = re.compile(r"\*\*描述\*\*\s*\n```[^\n]*\n(.*?)\n```", re.DOTALL)
DIAGNOSTICS = re.compile(r"<summary>诊断信息</summary>.*?```+\n(.*?)\n```+", re.DOTALL)
TEMPLATE_DESCRIPTION = re.compile(r"^### 品牌与完整型号\s*\n(.*?)(?=^### 反馈报告\s*$)", re.DOTALL | re.MULTILINE)
TEMPLATE_REPORT = re.compile(r"^### 反馈报告\s*\n```text\n(.*?)\n```", re.DOTALL | re.MULTILINE)
UNADAPTED = "未取得电量的设备"
SYSTEM_NAME = re.compile(r"HIDI2C|ITE Device|GIGABYTE|HID VHF|N-KEY|MYSTIC LIGHT|extscreen|HUB|Touch", re.I)
SYSTEM_VIDS = {"8087", "06CB", "04F3", "27C6", "2808", "093A", "048D", "0DB0", "5E2A", "345F", "C019"}
NOT_DEVICE_VIDS = {"0000", "0001", "000B", "000C", "000D", "000F"}
MAINTAINERS = {"OWNER", "MEMBER", "COLLABORATOR"}
SUBPROCESS_TIMEOUT = 60
_REPO_SLUG = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_.-]*/[A-Za-z0-9][A-Za-z0-9_.-]*$")
_BIDI_OR_CONTROL = re.compile(r"[\x00-\x1f\x7f-\x9f\u061c\u200e\u200f\u2028\u2029\u202a-\u202e\u2066-\u2069]")


def _invalid_json_constant(token):
    raise ValueError(f"Unsupported JSON constant: {token}")


def _validate_repo(repo):
    if not isinstance(repo, str) or not _REPO_SLUG.fullmatch(repo):
        raise ValueError(f"Invalid GitHub repository slug: {repo!r}")
    owner, name = repo.split("/", 1)
    if owner in {".", ".."} or name in {".", ".."} or ".." in owner or ".." in name:
        raise ValueError(f"Invalid GitHub repository slug: {repo!r}")
    return repo


def gh_get_pages(repo, endpoint):
    safe_repo = _validate_repo(repo)
    command = ["gh", "api", "--paginate", "--slurp", "--", f"repos/{safe_repo}/{endpoint}"]
    raw = subprocess.check_output(command, text=True, encoding="utf-8", timeout=SUBPROCESS_TIMEOUT)
    return json.loads(raw, parse_constant=_invalid_json_constant)


def flatten_pages(value):
    if not isinstance(value, list):
        return []
    return [row for page in value for row in (page if isinstance(page, list) else [page]) if isinstance(row, dict)]


def id_text(pair):
    return f"{pair[0]:04X}:{pair[1]:04X}"


def pairs(text):
    result = []
    for match in PAIR.finditer(text or ""):
        vid, pid = match[1].upper(), match[2].upper()
        if vid not in NOT_DEVICE_VIDS and int(vid, 16) < 0xFF00:
            pair = (int(vid, 16), int(pid, 16))
            if pair not in result:
                result.append(pair)
    return result


def parse_body(body):
    body = body or ""
    version = VERSION.search(body)
    category = CATEGORY.search(body)
    description = DESCRIPTION.search(body) or TEMPLATE_DESCRIPTION.search(body)
    return (version.group(1) if version else "", category.group(1).strip() if category else "",
            description.group(1) if description else "")


def system_device(vid, name):
    return bool(SYSTEM_NAME.search(name or "")) or (vid in SYSTEM_VIDS and not re.search(r"Receiver|Mouse|Keyboard", name or "", re.I))


def diagnostic_devices(body):
    details = DIAGNOSTICS.search(body or "")
    template = TEMPLATE_REPORT.search(body or "")
    text = details.group(1) if details else template.group(1) if template else ""
    if not text:
        return []
    rows, inside = [], False
    for raw in text.splitlines():
        line = raw.strip()
        if line.startswith(UNADAPTED):
            inside = True
            continue
        if inside and line in {"有卡片的设备", "已隐藏的重复连接", "读取器健康"}:
            break
        if inside:
            found = re.match(r'^([0-9A-F]{4}):([0-9A-F]{4}) "(.*?)"', line, re.I)
            if found:
                vid, pid, name = found[1].upper(), found[2].upper(), found[3]
                if vid not in NOT_DEVICE_VIDS and int(vid, 16) < 0xFF00 and not system_device(vid, name):
                    rows.append((int(vid, 16), int(pid, 16), name))
    return rows


def target_ids(body, title=""):
    _version, _category, description = parse_body(body)
    described = pairs(description)
    if described:
        return described
    values = []
    for pair in pairs(title):
        if pair not in values:
            values.append(pair)
    diagnostic = diagnostic_devices(body)
    if diagnostic:
        for pair in [(vid, pid) for vid, pid, _name in diagnostic]:
            if pair not in values:
                values.append(pair)
    elif TEMPLATE_REPORT.search(body or ""):
        report = TEMPLATE_REPORT.search(body).group(1)
        report_pairs = []
        for line in report.splitlines():
            if re.search(r"VID\s*/\s*PID", line, re.I):
                report_pairs.extend(pairs(line))
        report_pairs = report_pairs or pairs(report)
        for pair in report_pairs:
            if pair not in values:
                values.append(pair)
    return values


def is_template_issue(body):
    return bool(TEMPLATE_REPORT.search(body or ""))


def load_known(engine_root=None):
    command = [sys.executable, "-I", "-B", "engine/known_ids.py", "--json"]
    if engine_root:
        command += ["--engine-root", str(engine_root)]
    raw = subprocess.check_output(command, text=True, encoding="utf-8", timeout=SUBPROCESS_TIMEOUT)
    value = json.loads(raw, parse_constant=_invalid_json_constant)
    ids, names, gated = set(), {}, set()
    for item in value.get("devices", []):
        pair = (item["vendorId"], item["productId"])
        ids.add(pair)
        names.setdefault(pair, item.get("name", ""))
        if item.get("requiresModelMatch") is True:
            gated.add(pair)
    return ids, names, gated


def comment_kind(comment):
    user = comment.get("user") if isinstance(comment.get("user"), dict) else {}
    if user.get("type") == "Bot":
        return "机器人"
    body = comment.get("body") if isinstance(comment.get("body"), str) else ""
    if body.lstrip().startswith("<!-- myfinder-supplement"):
        return "用户"
    return "维护者" if comment.get("author_association") in MAINTAINERS else "用户"


def last_speaker(issue, comments):
    comments = [row for row in comments if isinstance(row, dict) and comment_kind(row) != "机器人"]
    if not comments:
        created = issue.get("created_at") if isinstance(issue, dict) and isinstance(issue.get("created_at"), str) else ""
        return "用户", created
    latest = max(
        comments,
        key=lambda row: (
            row.get("created_at") if isinstance(row.get("created_at"), str) else "",
            row.get("id") if type(row.get("id")) is int else 0,
        ),
    )
    latest_at = latest.get("created_at") if isinstance(latest.get("created_at"), str) else ""
    return comment_kind(latest), latest_at


def group_for(ids, released, main):
    if not ids:
        return "D"
    if all(pair in released for pair in ids):
        return "A"
    return "B" if all(pair in main for pair in ids) else "C"


def rows_for(issues, comments, released, main, gated):
    comments_by_issue = defaultdict(list)
    for comment in comments:
        if not isinstance(comment, dict):
            continue
        number = str(comment.get("issue_url") or "").rstrip("/").split("/")[-1]
        if number.isdigit():
            comments_by_issue[int(number)].append(comment)
    rows = []
    for issue in issues:
        if not isinstance(issue, dict) or "pull_request" in issue:
            continue
        state = issue.get("state")
        number = issue.get("number")
        if not isinstance(state, str) or state.lower() != "open" or type(number) is not int or number <= 0:
            continue
        body = issue.get("body") if isinstance(issue.get("body"), str) else ""
        title = issue.get("title") if isinstance(issue.get("title"), str) else ""
        created_at = issue.get("created_at") if isinstance(issue.get("created_at"), str) else ""
        version, category, _description = parse_body(body)
        ids = target_ids(body, title)
        speaker, at = last_speaker(issue, comments_by_issue[number])
        diagnostic_names = defaultdict(list)
        for vid, pid, name in diagnostic_devices(body):
            if name and name != "[redacted]":
                diagnostic_names[(vid, pid)].append(name)
        rows.append({"编号": number, "日期": created_at, "版本": version, "类型": category,
                     "分组": group_for(ids, released, main), "目标ID": ";".join(map(id_text, ids)),
                     "含型号门禁ID": "是" if any(pair in gated for pair in ids) else "否",
                     "最后发言": speaker, "最后发言时间": at, "标题": title,
                     "模板格式": is_template_issue(body), "诊断名称": diagnostic_names})
    return sorted(rows, key=lambda row: row["编号"])


def _md_cell(value):
    text = " ".join(str(value or "").splitlines())
    cleaned = _BIDI_OR_CONTROL.sub("", text)
    return html.escape(cleaned, quote=False).replace("\\", r"\\").replace("|", r"\|")


def _csv_cell(value):
    if not isinstance(value, str) or not value:
        return value
    stripped = value.lstrip(" \t\r\n")
    if value[0] in ("=", "+", "-", "@", "\t", "\r") or (stripped and stripped[0] in ("=", "+", "-", "@")):
        return "'" + value
    return value


def _is_link(path):
    return path.is_symlink() or (hasattr(path, "is_junction") and path.is_junction())


def _reject_links(path):
    candidate = Path(path)
    for current in (candidate, *candidate.parents):
        if _is_link(current):
            raise ValueError(f"Refusing symlink/junction output path: {current}")


def _write_atomic(path, text, encoding="utf-8", newline="\n"):
    target = Path(path)
    _reject_links(target)
    fd, tmp_name = tempfile.mkstemp(prefix=f".{target.name}.", suffix=".tmp", dir=str(target.parent))
    tmp_path = Path(tmp_name)
    try:
        with os.fdopen(fd, "w", encoding=encoding, newline=newline) as stream:
            stream.write(text)
        _reject_links(target)
        os.replace(tmp_path, target)
    except BaseException:
        tmp_path.unlink(missing_ok=True)
        raise


def write_outputs(out, issues, comments, rows, names):
    out = Path(out)
    _reject_links(out)
    out.mkdir(parents=True, exist_ok=True)
    for name in ("issues-raw.json", "comments-raw.json", "issues.csv", "summary.md"):
        _reject_links(out / name)
    _write_atomic(out / "issues-raw.json", json.dumps(issues, ensure_ascii=False, indent=2))
    _write_atomic(out / "comments-raw.json", json.dumps(comments, ensure_ascii=False, indent=2))
    fields = ["编号", "日期", "版本", "类型", "分组", "目标ID", "含型号门禁ID", "最后发言", "最后发言时间", "标题"]
    csv_buf = io.StringIO(newline="")
    writer = csv.DictWriter(csv_buf, fieldnames=fields)
    writer.writeheader()
    writer.writerows({field: _csv_cell(row[field]) for field in fields} for row in rows)
    _write_atomic(out / "issues.csv", csv_buf.getvalue(), encoding="utf-8-sig", newline="")
    groups = Counter(row["分组"] for row in rows)
    speakers = Counter(row["最后发言"] for row in rows)
    unknown, unknown_names = defaultdict(list), defaultdict(Counter)
    for row in rows:
        if row["分组"] == "C":
            for value in filter(None, row["目标ID"].split(";")):
                unknown[value].append(row["编号"])
                pair = tuple(int(part, 16) for part in value.split(":"))
                unknown_names[value].update(row["诊断名称"].get(pair, []))
    ranked = sorted(unknown.items(), key=lambda item: (-len(set(item[1])), item[0]))[:50]
    lines = ["# Issue 快照汇总", "", "## 分组", "", "| 组 | 数量 |", "| --- | ---: |"]
    lines += [f"| {key} | {groups[key]} |" for key in "ABCD"]
    lines += ["", "## 最后发言", "", "| 类型 | 数量 |", "| --- | ---: |"]
    lines += [f"| {key} | {speakers[key]} |" for key in ("用户", "维护者", "机器人")]
    template_d = sum(row["分组"] == "D" and row["模板格式"] for row in rows)
    lines += [f"", f"D 组中模板格式 issue：{template_d}", "", "## 未知 ID 前 50", "", "| ID | 涉及 issue 数 | 常见名称 | issue |", "| --- | ---: | --- | --- |"]
    for identity, numbers in ranked:
        common = "、".join(_md_cell(name) for name, _count in unknown_names[identity].most_common(2))
        lines.append(f"| {identity} | {len(set(numbers))} | {common} | {', '.join(map(str, sorted(set(numbers))))} |")
    _write_atomic(out / "summary.md", "\n".join(lines) + "\n")


def release_index(root):
    path = Path(root) / "tmp" / "v1310"
    _reject_links(path)
    subprocess.run(["git", "worktree", "add", str(path), "v1.3.10"], check=True, timeout=SUBPROCESS_TIMEOUT)
    try:
        return load_known(path / "engine")
    finally:
        try:
            cleanup = subprocess.run(
                ["git", "worktree", "remove", "--force", str(path)],
                check=False,
                capture_output=True,
                text=True,
                encoding="utf-8",
                errors="replace",
                timeout=SUBPROCESS_TIMEOUT,
            )
            if cleanup.returncode != 0:
                sys.stderr.write(f"warning: failed to remove worktree {path}: {cleanup.stderr.strip()}\n")
        except (OSError, subprocess.SubprocessError) as error:
            sys.stderr.write(f"warning: failed to remove worktree {path}: {error}\n")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--repo", default="wushuai0802/myfinder-device-battery")
    parser.add_argument("--out", type=Path, default=Path("tmp/issue-snapshot"))
    args = parser.parse_args()
    issues = [row for row in flatten_pages(gh_get_pages(args.repo, "issues?state=all&per_page=100")) if "pull_request" not in row]
    comments = flatten_pages(gh_get_pages(args.repo, "issues/comments?per_page=100"))
    released, released_names, released_gated = release_index(Path.cwd())
    main_ids, main_names, main_gated = load_known()
    names = dict(released_names)
    names.update(main_names)
    write_outputs(args.out, issues, comments, rows_for(issues, comments, released, main_ids, released_gated | main_gated), names)


if __name__ == "__main__":
    main()

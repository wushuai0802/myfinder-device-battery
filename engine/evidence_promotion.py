"""Offline, per-capability C -> B sanitized evidence promotion aggregator (R-06-C).

Pure read-only analysis module: no network I/O, no mutation of compatibility.json
or builtin family files. Enforces strict capability isolation:
  * Read-only capabilities (battery / charging / dpi_read) at level C may become
    ``eligible_c_to_b`` when >= min_samples independent reporters confirm with zero
    contradictions.
  * Write capabilities (dpi_write / polling_rate_write / backlight_write / profile_write)
    ALWAYS require maintainer review and are NEVER auto-promoted by battery evidence.
  * Grade B -> A promotions ALWAYS require maintainer review.
  * Any record containing disallowed PII / local-path / serial fields is rejected.
"""
from __future__ import annotations

from collections import defaultdict
import re

READ_ONLY_CAPABILITIES = frozenset({"battery", "charging", "dpi_read"})
WRITE_CAPABILITIES = frozenset({"dpi_write", "polling_rate_write", "backlight_write", "profile_write"})
VALID_CAPABILITIES = READ_ONLY_CAPABILITIES | WRITE_CAPABILITIES
VALID_OUTCOMES = frozenset({"confirmed", "contradicted", "inconclusive"})
VALID_LEVELS = frozenset({"A", "B", "C", "D"})
DEFAULT_MIN_INDEPENDENT_SAMPLES = 2

_HEX4_RE = re.compile(r"\A[0-9A-Fa-f]{4}\Z")
_REPORTER_HASH_RE = re.compile(r"\A[0-9A-Fa-f]{8,64}\Z")
_FORBIDDEN_FIELDS = frozenset({
    "serial", "serialNumber", "serial_number",
    "path", "devicePath", "filePath", "userPath", "username", "user",
    "email", "cookie", "token", "apiKey", "api_key", "privateKey", "ip",
    "hostname", "computerName", "mac", "macAddress",
})
_PATH_LIKE_RE = re.compile(r"(?:[A-Za-z]:\\|\\\\|/Users/|/home/|AppData)", re.IGNORECASE)


def _norm_product_string(val) -> str:
    if not isinstance(val, str):
        return ""
    return " ".join(val.strip().split()).casefold()


def _validate_record(rec: object, index: int) -> tuple[dict | None, str | None]:
    if not isinstance(rec, dict):
        return None, f"record[{index}]: object expected"
    bad_keys = sorted(set(rec.keys()) & _FORBIDDEN_FIELDS)
    if bad_keys:
        return None, f"record[{index}]: forbidden PII/path fields {bad_keys}"
    for k, v in rec.items():
        if isinstance(v, str) and _PATH_LIKE_RE.search(v):
            return None, f"record[{index}]: field '{k}' looks like a local filesystem path"

    vid = str(rec.get("vendorId") or "").strip().upper()
    pid = str(rec.get("productId") or "").strip().upper()
    if not _HEX4_RE.match(vid) or not _HEX4_RE.match(pid):
        return None, f"record[{index}]: invalid vendorId/productId"

    cap = str(rec.get("capability") or "").strip()
    if cap not in VALID_CAPABILITIES:
        return None, f"record[{index}]: unknown capability '{cap}'"

    outcome = str(rec.get("outcome") or "").strip()
    if outcome not in VALID_OUTCOMES:
        return None, f"record[{index}]: invalid outcome '{outcome}'"

    owner = str(rec.get("familyOrProvider") or "").strip()
    if not owner or len(owner) > 64:
        return None, f"record[{index}]: missing or invalid familyOrProvider"

    reporter_hash = rec.get("reporterHash")
    issue_num = rec.get("issueNumber")
    has_hash = isinstance(reporter_hash, str) and _REPORTER_HASH_RE.match(reporter_hash.strip()) is not None
    has_issue = type(issue_num) is int and issue_num > 0
    if not has_hash and not has_issue:
        return None, f"record[{index}]: requires valid reporterHash or positive integer issueNumber"

    dedupe_key = f"hash:{reporter_hash.strip().lower()}" if has_hash else f"issue:{issue_num}"
    product_norm = _norm_product_string(rec.get("productString"))
    version = str(rec.get("appVersion") or "").strip()[:32]
    current_level = str(rec.get("currentLevel") or "").strip().upper()
    if current_level and current_level not in VALID_LEVELS:
        return None, f"record[{index}]: invalid currentLevel '{current_level}'"

    return {
        "vendorId": vid,
        "productId": pid,
        "productString": product_norm,
        "familyOrProvider": owner,
        "capability": cap,
        "outcome": outcome,
        "dedupeKey": dedupe_key,
        "issueNumber": issue_num if has_issue else None,
        "appVersion": version,
        "currentLevel": current_level or None,
    }, None


def evaluate_promotions(
    evidence_records: list[dict],
    catalog_levels: dict[tuple[str, str, str, str], str] | None = None,
    min_samples: int = DEFAULT_MIN_INDEPENDENT_SAMPLES,
) -> dict:
    """Aggregate sanitized evidence per (VID, PID, productString, owner, capability).

    ``catalog_levels`` optionally maps ``(VID, PID, familyOrProvider, capability)`` to
    its current grade (``"A"``, ``"B"``, ``"C"``, ``"D"``). Defaults to ``"C"``.
    """
    if type(min_samples) is not int or min_samples < 1:
        raise ValueError("min_samples must be an integer >= 1")
    levels_map = catalog_levels or {}
    groups: dict[tuple[str, str, str, str, str], dict] = defaultdict(
        lambda: {
            "confirmed": set(),
            "contradicted": set(),
            "inconclusive": set(),
            "issues": set(),
            "versions": set(),
            "recordLevel": None,
        }
    )
    rejected: list[str] = []
    accepted_count = 0

    for idx, raw in enumerate(evidence_records):
        parsed, err = _validate_record(raw, idx)
        if err is not None:
            rejected.append(err)
            continue
        accepted_count += 1
        key = (
            parsed["vendorId"],
            parsed["productId"],
            parsed["productString"],
            parsed["familyOrProvider"],
            parsed["capability"],
        )
        bucket = groups[key]
        bucket[parsed["outcome"]].add(parsed["dedupeKey"])
        if parsed["issueNumber"] is not None:
            bucket["issues"].add(parsed["issueNumber"])
        if parsed["appVersion"]:
            bucket["versions"].add(parsed["appVersion"])
        if parsed["currentLevel"] is not None:
            bucket["recordLevel"] = parsed["currentLevel"]

    candidates: list[dict] = []
    for (vid, pid, prod_norm, owner, cap), bucket in sorted(groups.items()):
        cur_level = (
            levels_map.get((vid, pid, owner, cap))
            or bucket["recordLevel"]
            or "C"
        )
        # If the same reporter ever contradicted this capability, treat them as contradicted.
        contradicted = bucket["contradicted"]
        confirmed = bucket["confirmed"] - contradicted
        inconclusive = bucket["inconclusive"] - contradicted - confirmed

        confirmed_n = len(confirmed)
        contradicted_n = len(contradicted)

        if cap in WRITE_CAPABILITIES:
            status = "blocked_write_requires_manual_review"
            proposed = None
            auto_ok = False
            manual = True
        elif cur_level == "A":
            status = "already_grade_a"
            proposed = None
            auto_ok = False
            manual = False
        elif cur_level == "D":
            status = "blocked_grade_d_unsupported"
            proposed = None
            auto_ok = False
            manual = True
        elif contradicted_n > 0:
            status = "blocked_contradiction"
            proposed = None
            auto_ok = False
            manual = True
        elif cur_level == "B":
            if confirmed_n >= min_samples:
                status = "candidate_a_requires_maintainer_review"
                proposed = "A"
                auto_ok = False
                manual = True
            else:
                status = "insufficient_samples"
                proposed = None
                auto_ok = False
                manual = False
        else:  # cur_level == "C" and cap in READ_ONLY_CAPABILITIES
            if confirmed_n >= min_samples:
                status = "eligible_c_to_b"
                proposed = "B"
                auto_ok = True
                manual = False
            else:
                status = "insufficient_samples"
                proposed = None
                auto_ok = False
                manual = False

        candidates.append({
            "vendorId": vid,
            "productId": pid,
            "productString": prod_norm,
            "familyOrProvider": owner,
            "capability": cap,
            "currentLevel": cur_level,
            "proposedLevel": proposed,
            "status": status,
            "autoPromotionAllowed": auto_ok,
            "requiresMaintainerReview": manual,
            "confirmedSamples": confirmed_n,
            "contradictedSamples": contradicted_n,
            "inconclusiveSamples": len(inconclusive),
            "issues": sorted(bucket["issues"]),
            "appVersions": sorted(bucket["versions"]),
        })

    return {
        "schema": 1,
        "minSamples": min_samples,
        "acceptedRecords": accepted_count,
        "rejectedRecords": len(rejected),
        "rejected": rejected,
        "candidates": candidates,
        "summary": {
            "eligibleCtoB": sum(1 for c in candidates if c["status"] == "eligible_c_to_b"),
            "candidateAReview": sum(1 for c in candidates if c["status"] == "candidate_a_requires_maintainer_review"),
            "blockedWrite": sum(1 for c in candidates if c["status"] == "blocked_write_requires_manual_review"),
            "blockedContradiction": sum(1 for c in candidates if c["status"] == "blocked_contradiction"),
            "insufficientSamples": sum(1 for c in candidates if c["status"] == "insufficient_samples"),
        },
    }


def render_markdown_report(result: dict) -> str:
    s = result.get("summary") or {}
    lines = [
        "# 脱敏证据分级晋升候选报告（R-06-C）",
        "",
        f"- 最低独立确认样本数：`{result.get('minSamples', DEFAULT_MIN_INDEPENDENT_SAMPLES)}`",
        f"- 已接受样本：`{result.get('acceptedRecords', 0)}` ｜ 已拒绝脏样本：`{result.get('rejectedRecords', 0)}`",
        f"- `C → B` 可自动采纳候选（仅只读能力）：**{s.get('eligibleCtoB', 0)}**",
        f"- `B → A` 需维护者复核：**{s.get('candidateAReview', 0)}**",
        f"- 写能力拦截（禁止自动晋升）：**{s.get('blockedWrite', 0)}**",
        f"- 存在反证阻断：**{s.get('blockedContradiction', 0)}**",
        "",
        "| 设备 | 产品串 | 归属 | 能力 | 当前→建议 | 状态 | 确认/反证 | 自动晋升 |",
        "| --- | --- | --- | --- | :---: | --- | :---: | :---: |",
    ]
    for c in result.get("candidates") or []:
        arrow = f"{c['currentLevel']}→{c['proposedLevel']}" if c.get("proposedLevel") else c["currentLevel"]
        auto = "是" if c["autoPromotionAllowed"] else "否"
        prod = c["productString"] or "—"
        lines.append(
            f"| `{c['vendorId']}:{c['productId']}` | {prod} | `{c['familyOrProvider']}` | `{c['capability']}` | {arrow} | `{c['status']}` | {c['confirmedSamples']}/{c['contradictedSamples']} | {auto} |"
        )
    if result.get("rejected"):
        lines.extend(["", "## 已拒绝脏样本", ""])
        for err in result["rejected"][:20]:
            lines.append(f"- `{err}`")
    return "\n".join(lines) + "\n"

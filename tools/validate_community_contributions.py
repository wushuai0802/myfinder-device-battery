"""Security & schema validator for community declarative device families and Schema v1.2 skins.

Enforces two-track community contribution guardrails:
1. Declarative device families (read-only HID specs):
   - Rejects any unsigned active HID write command fields/values (write, set_dpi, flash,
     send_raw_write, command_type=write, readOnly=false, etc.).
   - Rejects duplicate (VID:PID, interface, productString) collisions within or across families.
   - Enforces rate-gate / polling interval floors (forbids high-frequency active probing).
   - Validates full structure against engine/families/spec.py parse_family().
2. Community Schema v1.2 desktop skins:
   - Strict field allowlist aligned with plugins/transparent-skin-widget/skins/skin.schema.json.
   - Rejects <script>, javascript:, http://, https://, file://, path traversal, eval, or executable fields.
   - Validates required metadata, unique skin IDs, legal color/token syntax, and canvas/layout bounds.

Usage:
    python -X utf8 -I -B tools/validate_community_contributions.py --check-repo
    python -X utf8 -I -B tools/validate_community_contributions.py --families-dir <dir> --skins-dir <dir>
"""
from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path
from typing import Any

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT / "engine") not in sys.path:
    sys.path.insert(0, str(ROOT / "engine"))

from families import spec as family_spec  # noqa: E402

BUILTIN_FAMILIES_DIR = ROOT / "engine" / "families" / "builtin"
BUILTIN_SKINS_DIR = ROOT / "plugins" / "transparent-skin-widget" / "skins"
SKIN_SCHEMA_FILE = "skin.schema.json"

# Family active-write / unsafe field detection (case-insensitive normalized snake_case)
FORBIDDEN_FAMILY_KEYS = frozenset({
    "write",
    "writes",
    "hid_write",
    "raw_write",
    "send_raw_write",
    "send_write",
    "write_report",
    "send_output_write",
    "set_dpi",
    "write_dpi",
    "dpi_write",
    "flash",
    "flash_firmware",
    "firmware_update",
    "ota_write",
    "write_register",
    "write_eeprom",
    "set_rgb",
    "set_led",
    "set_polling_rate",
    "set_report_rate",
    "active_write",
    "allow_write",
    "write_command",
    "write_commands",
    "write_payload",
    "exec",
    "shell",
    "script",
    "eval",
})

NON_READONLY_COMMAND_VALUES = frozenset({
    "write",
    "raw_write",
    "active_write",
    "write_only",
    "writeonly",
    "readwrite",
    "read_write",
    "rw",
    "flash",
    "set",
    "set_dpi",
    "mutate",
    "program",
    "erase",
    "send_raw_write",
})

ALLOWED_FAMILY_TRANSPORTS = frozenset(family_spec.TRANSPORTS)
RATE_GATE_MIN_INTERVAL_MS = 1000
RATE_GATE_MIN_SECONDS = 1.0
RATE_GATE_MAX_PER_MINUTE = 60
ACTIVE_READ_MIN_TIMEOUT_MS = 50
ACTIVE_READ_MAX_READS = family_spec.MAX_READS

# Schema v1.2 strict allowlists (derived from plugins/transparent-skin-widget/skins/skin.schema.json)
SKIN_TOP_ALLOWED_KEYS = frozenset({
    "$schema",
    "schema",
    "schemaVersion",
    "minTier",
    "tier",
    "id",
    "name",
    "category",
    "tag",
    "author",
    "description",
    "tokens",
    "canvas",
    "layout",
    "elements",
    "deviceTemplate",
})

SKIN_TOKEN_ALLOWED_KEYS = frozenset({
    "surface",
    "surfaceElevated",
    "surfaceSubtle",
    "border",
    "borderStrong",
    "textPrimary",
    "textSecondary",
    "textMuted",
    "accent",
    "accentSoft",
    "success",
    "warning",
    "danger",
    "charging",
    "glassHighlight",
    "glassInnerRim",
})

SKIN_CANVAS_ALLOWED_KEYS = frozenset({
    "width",
    "height",
    "padding",
    "cornerRadius",
    "background",
    "backgroundEnd",
    "gradientAngle",
    "innerHighlightColor",
    "innerRimColor",
    "borderColor",
    "borderWidth",
    "shadowOpacity",
    "texture",
    "textureOpacity",
    "effect",
    "prismBorder",
})

SKIN_LAYOUT_ALLOWED_KEYS = frozenset({
    "mode",
    "itemWidth",
    "itemHeight",
    "gap",
    "columns",
    "maxDevices",
    "headerHeight",
    "footerHeight",
    "filterKinds",
    "emptyText",
})

SKIN_ELEMENT_ALLOWED_KEYS = frozenset({
    "type",
    "anchor",
    "x",
    "y",
    "width",
    "height",
    "cornerRadius",
    "fill",
    "fillEnd",
    "gradientAngle",
    "stroke",
    "strokeWidth",
    "color",
    "trackColor",
    "lowColor",
    "chargingColor",
    "colorStops",
    "text",
    "fontFamily",
    "fontSize",
    "bold",
    "align",
    "haloColor",
    "haloWidth",
    "direction",
    "segments",
    "segmentGap",
    "startAngle",
    "sweepAngle",
    "ticks",
    "armLength",
    "cols",
    "rows",
    "dotSize",
    "dotGap",
    "icon",
    "src",
    "visibleWhen",
    "opacity",
})

SKIN_COLOR_STOP_ALLOWED_KEYS = frozenset({"at", "color"})

SKIN_SCHEMA_VERSIONS = frozenset({"1.0", "1.1", "1.2"})
SKIN_TIERS = frozenset({"free", "supporter", "coffee", "founder"})
SKIN_CATEGORIES = frozenset({"card", "compact"})
SKIN_TEXTURES = frozenset({"none", "noise", "ceramic", "brushedMetal", "carbon", "acousticMesh", "splitFlap"})
SKIN_EFFECTS = frozenset({
    "none",
    "champagneGold",
    "prismSweep",
    "starPetals",
    "hudReticle",
    "acousticWave",
    "holoPrism",
    "splitFlapRail",
    "neoBrutalFrame",
})
SKIN_LAYOUT_MODES = frozenset({"horizontal", "vertical", "grid", "absolute"})
SKIN_FILTER_KINDS = frozenset({"mouse", "keyboard", "headset", "speaker", "gamepad", "device", "earbuds", "phone"})
SKIN_ELEMENT_TYPES = frozenset({"rect", "pill", "text", "bar", "ring", "icon", "image", "line", "brackets", "dots"})
SKIN_ANCHORS = frozenset({"topLeft", "topRight", "bottomLeft", "bottomRight"})
SKIN_ALIGNS = frozenset({"left", "center", "right"})
SKIN_DIRECTIONS = frozenset({"ltr", "rtl", "btt"})
SKIN_ICONS = frozenset({"auto", "mouse", "keyboard", "headset", "speaker", "gamepad", "bolt", "device"})
SKIN_VISIBLE_WHEN = frozenset({
    "any",
    "online",
    "offline",
    "charging",
    "notCharging",
    "low",
    "notFirst",
    "hasBuds",
    "noBuds",
    "hasDpi",
    "noDpi",
})

SKIN_ID_RE = re.compile(r"\A[a-zA-Z0-9][a-zA-Z0-9_-]{0,47}\Z")
HEX_COLOR_RE = re.compile(r"\A#(?:[0-9A-Fa-f]{6}|[0-9A-Fa-f]{8})\Z")
SEMANTIC_COLOR_KEYWORDS = frozenset({"transparent", "auto", "level", "charging", "low"})
STATIC_COLOR_KEYWORDS = frozenset({"transparent"})
TOKEN_REF_RE = re.compile(r"\A\$([A-Za-z][A-Za-z0-9_]*)\Z")

SKIN_DANGEROUS_PATTERNS = (
    ("script_tag", re.compile(r"<\s*/?\s*script\b", re.IGNORECASE)),
    ("javascript_uri", re.compile(r"javascript\s*:", re.IGNORECASE)),
    ("vbscript_uri", re.compile(r"vbscript\s*:", re.IGNORECASE)),
    ("data_html_uri", re.compile(r"data\s*:\s*text/html", re.IGNORECASE)),
    ("external_http_url", re.compile(r"https?://", re.IGNORECASE)),
    ("file_uri", re.compile(r"file://", re.IGNORECASE)),
    ("eval_call", re.compile(r"\beval\s*\(", re.IGNORECASE)),
    ("function_ctor", re.compile(r"\bnew\s+Function\s*\(", re.IGNORECASE)),
    ("path_traversal", re.compile(r"(?:^|[\\/])\.\.(?:[\\/]|$)")),
    ("windows_drive_path", re.compile(r"(?<![A-Za-z0-9_])[A-Za-z]:[\\/]")),
    ("unc_path", re.compile(r"\\\\[^\\\s]+\\")),
)

SKIN_EXECUTABLE_KEY_PATTERNS = re.compile(
    r"\A(?:on[A-Z]\w*|script|scripts|eval|exec|command|cmd|shell|href|url|srcUrl|externalUrl|code|handler|__proto__|constructor|prototype)\Z",
    re.IGNORECASE,
)


def _normalize_key(key: str) -> str:
    step1 = re.sub(r"([a-z0-9])([A-Z])", r"\1_\2", key)
    return step1.replace("-", "_").strip().lower()


def _is_int(val: Any) -> bool:
    return type(val) is int


def _is_number(val: Any) -> bool:
    return type(val) in (int, float)


def _load_json_strict(path: Path) -> tuple[Any, list[str]]:
    errors: list[str] = []
    try:
        raw = path.read_bytes()
    except OSError as exc:
        return None, [f"{path}: unable to read file ({exc})"]
    if raw.startswith(b"\xef\xbb\xbf"):
        errors.append(f"{path}: UTF-8 BOM is not allowed in community contribution JSON")
        raw = raw[3:]
    try:
        text = raw.decode("utf-8")
    except UnicodeDecodeError as exc:
        return None, [f"{path}: invalid UTF-8 ({exc})"]

    def _no_duplicate_keys(pairs: list[tuple[str, Any]]) -> dict[str, Any]:
        obj: dict[str, Any] = {}
        for k, v in pairs:
            if k in obj:
                raise ValueError(f"duplicate JSON key '{k}'")
            obj[k] = v
        return obj

    def _reject_constant(token: str) -> Any:
        raise ValueError(f"invalid JSON constant '{token}'")

    try:
        data = json.loads(text, object_pairs_hook=_no_duplicate_keys, parse_constant=_reject_constant)
    except ValueError as exc:
        return None, errors + [f"{path}: invalid JSON ({exc})"]
    return data, errors


def _scan_family_security(obj: Any, path_str: str, where: str, errors: list[str]) -> None:
    """Recursively reject unsigned active HID write directives and aggressive rate gates."""
    if isinstance(obj, dict):
        for raw_key, val in obj.items():
            norm = _normalize_key(str(raw_key))
            child_where = f"{where}.{raw_key}" if where else str(raw_key)

            if norm in FORBIDDEN_FAMILY_KEYS:
                errors.append(
                    f"{path_str}: forbidden unsigned HID write/executable field '{child_where}'"
                )
            elif norm in ("command_type", "operation", "op_type", "action", "access_mode", "mode"):
                if isinstance(val, str) and _normalize_key(val) in NON_READONLY_COMMAND_VALUES:
                    errors.append(
                        f"{path_str}: non-read-only directive '{child_where}={val!r}' is forbidden"
                    )
            elif norm == "read_only" and val is False:
                errors.append(f"{path_str}: '{child_where}=false' is forbidden (read-only specs only)")
            elif norm in ("disable_rate_gate", "bypass_rate_gate", "no_rate_gate") and val is True:
                errors.append(f"{path_str}: '{child_where}=true' is forbidden (rate gating cannot be disabled)")
            elif norm == "rate_gate":
                _check_rate_gate_value(val, path_str, child_where, errors)
            elif norm in ("poll_interval_ms", "min_interval_ms", "cooldown_ms", "rate_limit_ms"):
                if not _is_number(val) or val < RATE_GATE_MIN_INTERVAL_MS:
                    errors.append(
                        f"{path_str}: '{child_where}={val!r}' violates minimum polling interval "
                        f"(>= {RATE_GATE_MIN_INTERVAL_MS} ms required)"
                    )
            elif norm in ("poll_interval_s", "poll_interval_seconds", "min_interval_s", "min_interval_seconds", "cooldown_seconds", "interval_seconds"):
                if not _is_number(val) or val < RATE_GATE_MIN_SECONDS:
                    errors.append(
                        f"{path_str}: '{child_where}={val!r}' violates minimum polling interval "
                        f"(>= {RATE_GATE_MIN_SECONDS}s required)"
                    )
            elif norm in ("max_per_minute", "max_queries_per_minute"):
                if not _is_number(val) or val <= 0 or val > RATE_GATE_MAX_PER_MINUTE:
                    errors.append(
                        f"{path_str}: '{child_where}={val!r}' exceeds safe query rate ceiling "
                        f"(1..{RATE_GATE_MAX_PER_MINUTE}/min)"
                    )

            _scan_family_security(val, path_str, child_where, errors)
    elif isinstance(obj, list):
        for idx, item in enumerate(obj):
            _scan_family_security(item, path_str, f"{where}[{idx}]", errors)


def _check_rate_gate_value(val: Any, path_str: str, where: str, errors: list[str]) -> None:
    if val is None or val is False:
        errors.append(f"{path_str}: '{where}' cannot disable rate gating")
        return
    if _is_number(val):
        if val < RATE_GATE_MIN_INTERVAL_MS:
            errors.append(
                f"{path_str}: '{where}={val!r}' is below minimum rate gate ({RATE_GATE_MIN_INTERVAL_MS} ms)"
            )
        return
    if isinstance(val, dict):
        checked_any = False
        for k, v in val.items():
            nk = _normalize_key(str(k))
            if nk in ("enabled",) and v is False:
                errors.append(f"{path_str}: '{where}.{k}=false' is forbidden")
                checked_any = True
            elif nk in ("min_ms", "min_interval_ms", "interval_ms", "cooldown_ms", "poll_interval_ms"):
                checked_any = True
                if not _is_number(v) or v < RATE_GATE_MIN_INTERVAL_MS:
                    errors.append(
                        f"{path_str}: '{where}.{k}={v!r}' violates minimum rate gate "
                        f"(>= {RATE_GATE_MIN_INTERVAL_MS} ms)"
                    )
            elif nk in ("min_s", "min_seconds", "min_interval_s", "min_interval_seconds", "cooldown_seconds", "interval_seconds"):
                checked_any = True
                if not _is_number(v) or v < RATE_GATE_MIN_SECONDS:
                    errors.append(
                        f"{path_str}: '{where}.{k}={v!r}' violates minimum rate gate "
                        f"(>= {RATE_GATE_MIN_SECONDS}s)"
                    )
            elif nk in ("max_per_minute", "max_queries_per_minute"):
                checked_any = True
                if not _is_number(v) or v <= 0 or v > RATE_GATE_MAX_PER_MINUTE:
                    errors.append(
                        f"{path_str}: '{where}.{k}={v!r}' exceeds safe query rate ceiling "
                        f"(1..{RATE_GATE_MAX_PER_MINUTE}/min)"
                    )
        if not checked_any:
            errors.append(f"{path_str}: '{where}' must specify a positive min_interval_ms / min_seconds floor")
        return
    errors.append(f"{path_str}: '{where}' must be a number (ms) or rate-gate object")


def validate_families_dir(families_dir: Path) -> tuple[int, list[str]]:
    """Validate every declarative family JSON in families_dir. Returns (file_count, errors)."""
    errors: list[str] = []
    if not families_dir.is_dir():
        return 0, [f"families directory does not exist: {families_dir}"]

    files = sorted(families_dir.glob("*.json"))
    if not files:
        return 0, [f"no family JSON files found in: {families_dir}"]

    seen_family_ids: dict[str, str] = {}
    seen_identities: dict[tuple[str, str, int | None, str], str] = {}

    for path in files:
        rel = path.name
        data, load_errors = _load_json_strict(path)
        if load_errors:
            errors.extend(load_errors)
            continue
        if not isinstance(data, dict):
            errors.append(f"{rel}: top-level JSON must be an object")
            continue

        file_errors_before = len(errors)
        _scan_family_security(data, rel, "", errors)

        # Check reads transport & timing floor explicitly before strict schema parse
        reads = data.get("reads")
        if isinstance(reads, list):
            for idx, read_obj in enumerate(reads):
                if not isinstance(read_obj, dict):
                    continue
                transport = read_obj.get("transport")
                if transport not in ALLOWED_FAMILY_TRANSPORTS:
                    errors.append(
                        f"{rel}: reads[{idx}].transport={transport!r} not in read-only allowlist "
                        f"{sorted(ALLOWED_FAMILY_TRANSPORTS)}"
                    )
                if "timeoutMs" in read_obj:
                    t_ms = read_obj["timeoutMs"]
                    if not _is_int(t_ms) or t_ms < ACTIVE_READ_MIN_TIMEOUT_MS:
                        errors.append(
                            f"{rel}: reads[{idx}].timeoutMs={t_ms!r} below safe floor "
                            f"({ACTIVE_READ_MIN_TIMEOUT_MS} ms)"
                        )
                if "maxReads" in read_obj:
                    mr = read_obj["maxReads"]
                    if not _is_int(mr) or mr < 1 or mr > ACTIVE_READ_MAX_READS:
                        errors.append(
                            f"{rel}: reads[{idx}].maxReads={mr!r} outside 1..{ACTIVE_READ_MAX_READS}"
                        )
                if "waitMs" in read_obj:
                    wm = read_obj["waitMs"]
                    if not _is_int(wm) or wm < 0 or wm > 200:
                        errors.append(f"{rel}: reads[{idx}].waitMs={wm!r} outside 0..200")

        # Validate duplicate (VID:PID, interface, productString) even if parse_family would fail later
        top_iface = data.get("interface") if _is_int(data.get("interface")) else None
        raw_devices = data.get("devices")
        if isinstance(raw_devices, list):
            for idx, dev in enumerate(raw_devices):
                if not isinstance(dev, dict):
                    continue
                vid = str(dev.get("vendorId", "")).strip().upper()
                pid = str(dev.get("productId", "")).strip().upper()
                if not vid or not pid:
                    continue
                ps = str(dev.get("productString") or "").strip().lower()
                ident = (vid, pid, top_iface, ps)
                if ident in seen_identities:
                    other = seen_identities[ident]
                    iface_tag = f"if={top_iface}" if top_iface is not None else "if=any"
                    ps_tag = f"productString={ps!r}" if ps else "productString=any"
                    errors.append(
                        f"{rel}: devices[{idx}] {vid}:{pid} ({iface_tag}, {ps_tag}) conflicts with {other}"
                    )
                else:
                    seen_identities[ident] = rel

        # Run canonical engine/families/spec.py parser (strict schema & report bounds)
        try:
            parsed = family_spec.parse_family(data)
        except family_spec.SpecError as exc:
            # Avoid noisy redundant unknown-field error if we already flagged a specific security issue
            if len(errors) == file_errors_before:
                errors.append(f"{rel}: spec validation failed ({exc})")
            else:
                # Still record non-unknown spec errors if distinct
                if "unknown [" not in str(exc):
                    errors.append(f"{rel}: spec validation failed ({exc})")
            continue

        if parsed.id in seen_family_ids:
            errors.append(f"{rel}: duplicate family id '{parsed.id}' (already defined in {seen_family_ids[parsed.id]})")
        else:
            seen_family_ids[parsed.id] = rel

    return len(files), errors


def _scan_skin_strings(obj: Any, rel: str, where: str, errors: list[str]) -> None:
    if isinstance(obj, dict):
        for k, v in obj.items():
            child = f"{where}.{k}" if where else str(k)
            if SKIN_EXECUTABLE_KEY_PATTERNS.match(str(k)):
                errors.append(f"{rel}: forbidden executable/external field '{child}'")
            _scan_skin_strings(v, rel, child, errors)
    elif isinstance(obj, list):
        for idx, item in enumerate(obj):
            _scan_skin_strings(item, rel, f"{where}[{idx}]", errors)
    elif isinstance(obj, str):
        for rule_name, pattern in SKIN_DANGEROUS_PATTERNS:
            if pattern.search(obj):
                errors.append(f"{rel}: unsafe value at '{where}' matched forbidden rule '{rule_name}'")


def _validate_color_value(
    value: Any,
    rel: str,
    where: str,
    defined_tokens: set[str],
    allow_semantic: bool,
    allow_token_ref: bool,
    errors: list[str],
) -> None:
    if not isinstance(value, str) or not value.strip():
        errors.append(f"{rel}: '{where}' must be a non-empty color string")
        return
    s = value.strip()
    if HEX_COLOR_RE.match(s):
        return
    if s in (SEMANTIC_COLOR_KEYWORDS if allow_semantic else STATIC_COLOR_KEYWORDS):
        return
    if allow_token_ref:
        m = TOKEN_REF_RE.match(s)
        if m:
            tok_name = m.group(1)
            if tok_name not in SKIN_TOKEN_ALLOWED_KEYS and tok_name not in defined_tokens:
                errors.append(f"{rel}: '{where}' references unknown design token '{s}'")
            return
    errors.append(f"{rel}: '{where}' has invalid color value {value!r}")


def _check_int_range(obj: dict[str, Any], key: str, lo: int, hi: int, rel: str, where: str, errors: list[str]) -> None:
    if key not in obj:
        return
    val = obj[key]
    if not _is_int(val) or not (lo <= val <= hi):
        errors.append(f"{rel}: '{where}.{key}' must be an integer in {lo}..{hi} (got {val!r})")


def _check_num_range(obj: dict[str, Any], key: str, lo: float, hi: float, rel: str, where: str, errors: list[str]) -> None:
    if key not in obj:
        return
    val = obj[key]
    if not _is_number(val) or not (lo <= float(val) <= hi):
        errors.append(f"{rel}: '{where}.{key}' must be a number in {lo}..{hi} (got {val!r})")


def _validate_skin_element(elem: Any, rel: str, where: str, defined_tokens: set[str], errors: list[str]) -> None:
    if not isinstance(elem, dict):
        errors.append(f"{rel}: '{where}' must be an object")
        return
    extra = sorted(set(elem) - SKIN_ELEMENT_ALLOWED_KEYS)
    if extra:
        errors.append(f"{rel}: '{where}' has disallowed field(s): {extra}")
    etype = elem.get("type")
    if etype not in SKIN_ELEMENT_TYPES:
        errors.append(f"{rel}: '{where}.type' must be one of {sorted(SKIN_ELEMENT_TYPES)} (got {etype!r})")
    if "anchor" in elem and elem["anchor"] not in SKIN_ANCHORS:
        errors.append(f"{rel}: '{where}.anchor' invalid ({elem['anchor']!r})")
    if "align" in elem and elem["align"] not in SKIN_ALIGNS:
        errors.append(f"{rel}: '{where}.align' invalid ({elem['align']!r})")
    if "direction" in elem and elem["direction"] not in SKIN_DIRECTIONS:
        errors.append(f"{rel}: '{where}.direction' invalid ({elem['direction']!r})")
    if "icon" in elem and elem["icon"] not in SKIN_ICONS:
        errors.append(f"{rel}: '{where}.icon' invalid ({elem['icon']!r})")
    if "visibleWhen" in elem and elem["visibleWhen"] not in SKIN_VISIBLE_WHEN:
        errors.append(f"{rel}: '{where}.visibleWhen' invalid ({elem['visibleWhen']!r})")

    for num_key in ("x", "y", "gradientAngle", "startAngle", "sweepAngle"):
        if num_key in elem and not _is_number(elem[num_key]):
            errors.append(f"{rel}: '{where}.{num_key}' must be a number")
    _check_num_range(elem, "width", 0, 2048, rel, where, errors)
    _check_num_range(elem, "height", 0, 2048, rel, where, errors)
    _check_num_range(elem, "cornerRadius", 0, 128, rel, where, errors)
    _check_num_range(elem, "strokeWidth", 0.5, 16, rel, where, errors)
    _check_num_range(elem, "fontSize", 7, 96, rel, where, errors)
    _check_num_range(elem, "haloWidth", 0, 6, rel, where, errors)
    _check_int_range(elem, "segments", 0, 32, rel, where, errors)
    _check_num_range(elem, "segmentGap", 1, 12, rel, where, errors)
    _check_int_range(elem, "ticks", 0, 60, rel, where, errors)
    _check_num_range(elem, "armLength", 4, 48, rel, where, errors)
    _check_int_range(elem, "cols", 1, 24, rel, where, errors)
    _check_int_range(elem, "rows", 1, 16, rel, where, errors)
    _check_num_range(elem, "dotSize", 1, 8, rel, where, errors)
    _check_num_range(elem, "dotGap", 1, 16, rel, where, errors)
    _check_num_range(elem, "opacity", 0, 1, rel, where, errors)
    if "bold" in elem and type(elem["bold"]) is not bool:
        errors.append(f"{rel}: '{where}.bold' must be a boolean")

    for col_key in ("fill", "fillEnd", "stroke", "color", "trackColor", "lowColor", "chargingColor", "haloColor"):
        if col_key in elem:
            _validate_color_value(elem[col_key], rel, f"{where}.{col_key}", defined_tokens, True, True, errors)

    if "colorStops" in elem:
        stops = elem["colorStops"]
        if not isinstance(stops, list):
            errors.append(f"{rel}: '{where}.colorStops' must be a list")
        else:
            for s_idx, stop in enumerate(stops):
                sw = f"{where}.colorStops[{s_idx}]"
                if not isinstance(stop, dict):
                    errors.append(f"{rel}: '{sw}' must be an object")
                    continue
                extra_s = sorted(set(stop) - SKIN_COLOR_STOP_ALLOWED_KEYS)
                if extra_s:
                    errors.append(f"{rel}: '{sw}' has disallowed field(s): {extra_s}")
                if "at" not in stop or "color" not in stop:
                    errors.append(f"{rel}: '{sw}' requires 'at' and 'color'")
                    continue
                _check_int_range(stop, "at", 0, 100, rel, sw, errors)
                _validate_color_value(stop["color"], rel, f"{sw}.color", defined_tokens, True, True, errors)

    if "src" in elem:
        src = elem["src"]
        if not isinstance(src, str) or not src.strip():
            errors.append(f"{rel}: '{where}.src' must be a relative .png path")
        else:
            s = src.strip()
            if s.startswith(("/", "\\")) or ".." in s.replace("\\", "/").split("/") or not s.lower().endswith(".png"):
                errors.append(f"{rel}: '{where}.src' must be a safe relative .png path inside skin folder (got {src!r})")


def validate_skin_document(data: Any, rel: str) -> tuple[str | None, list[str]]:
    """Validate one Schema v1.2 skin JSON object. Returns (skin_id, errors)."""
    errors: list[str] = []
    if not isinstance(data, dict):
        return None, [f"{rel}: top-level JSON must be an object"]

    # 1. Deep dangerous content scan (scripts, external URLs, traversal, eval)
    _scan_skin_strings(data, rel, "", errors)

    # 2. Strict top-level allowlist
    extra_top = sorted(set(data) - SKIN_TOP_ALLOWED_KEYS)
    if extra_top:
        errors.append(f"{rel}: disallowed top-level field(s): {extra_top}")

    # 3. Required metadata
    for req in ("schema", "id", "name", "canvas", "layout"):
        if req not in data:
            errors.append(f"{rel}: missing required top-level field '{req}'")

    if "schema" in data and (not _is_int(data["schema"]) or data["schema"] != 1):
        errors.append(f"{rel}: 'schema' must be integer 1 (got {data['schema']!r})")
    if "schemaVersion" in data and data["schemaVersion"] not in SKIN_SCHEMA_VERSIONS:
        errors.append(f"{rel}: 'schemaVersion' must be one of {sorted(SKIN_SCHEMA_VERSIONS)}")
    if "minTier" in data and data["minTier"] not in SKIN_TIERS:
        errors.append(f"{rel}: 'minTier' must be one of {sorted(SKIN_TIERS)}")
    if "tier" in data and data["tier"] not in SKIN_TIERS:
        errors.append(f"{rel}: 'tier' must be one of {sorted(SKIN_TIERS)}")
    if "category" in data and data["category"] not in SKIN_CATEGORIES:
        errors.append(f"{rel}: 'category' must be one of {sorted(SKIN_CATEGORIES)}")

    skin_id = data.get("id")
    if not isinstance(skin_id, str) or not SKIN_ID_RE.match(skin_id):
        errors.append(f"{rel}: 'id' must be 1..48 chars matching [a-zA-Z0-9_-] (got {skin_id!r})")
        skin_id = None

    name = data.get("name")
    if not isinstance(name, str) or not name.strip() or len(name) > 48:
        errors.append(f"{rel}: 'name' must be a non-empty string <= 48 chars")

    for meta_key, max_len in (("tag", 32), ("author", 64), ("description", 160)):
        if meta_key in data:
            v = data[meta_key]
            if not isinstance(v, str) or len(v) > max_len:
                errors.append(f"{rel}: '{meta_key}' must be a string <= {max_len} chars")

    if "$schema" in data:
        sv = data["$schema"]
        if not isinstance(sv, str) or sv not in ("./skin.schema.json", "skin.schema.json"):
            errors.append(f"{rel}: '$schema' must be local './skin.schema.json' (got {sv!r})")

    # 4. Tokens
    defined_tokens: set[str] = set()
    if "tokens" in data:
        tokens = data["tokens"]
        if not isinstance(tokens, dict):
            errors.append(f"{rel}: 'tokens' must be an object")
        else:
            extra_tok = sorted(set(tokens) - SKIN_TOKEN_ALLOWED_KEYS)
            if extra_tok:
                errors.append(f"{rel}: 'tokens' has disallowed key(s): {extra_tok}")
            for tk, tv in tokens.items():
                defined_tokens.add(tk)
                _validate_color_value(tv, rel, f"tokens.{tk}", defined_tokens, False, False, errors)

    # 5. Canvas
    canvas = data.get("canvas")
    if isinstance(canvas, dict):
        extra_c = sorted(set(canvas) - SKIN_CANVAS_ALLOWED_KEYS)
        if extra_c:
            errors.append(f"{rel}: 'canvas' has disallowed field(s): {extra_c}")
        _check_int_range(canvas, "width", 0, 2048, rel, "canvas", errors)
        _check_int_range(canvas, "height", 0, 2048, rel, "canvas", errors)
        _check_int_range(canvas, "padding", 0, 64, rel, "canvas", errors)
        _check_num_range(canvas, "cornerRadius", 0, 128, rel, "canvas", errors)
        _check_num_range(canvas, "borderWidth", 0, 8, rel, "canvas", errors)
        _check_int_range(canvas, "shadowOpacity", 0, 100, rel, "canvas", errors)
        _check_num_range(canvas, "textureOpacity", 0, 0.65, rel, "canvas", errors)
        if "gradientAngle" in canvas and not _is_number(canvas["gradientAngle"]):
            errors.append(f"{rel}: 'canvas.gradientAngle' must be a number")
        if "texture" in canvas and canvas["texture"] not in SKIN_TEXTURES:
            errors.append(f"{rel}: 'canvas.texture' invalid ({canvas['texture']!r})")
        if "effect" in canvas and canvas["effect"] not in SKIN_EFFECTS:
            errors.append(f"{rel}: 'canvas.effect' invalid ({canvas['effect']!r})")
        if "prismBorder" in canvas and type(canvas["prismBorder"]) is not bool:
            errors.append(f"{rel}: 'canvas.prismBorder' must be a boolean")
        for ck in ("background", "backgroundEnd", "innerHighlightColor", "innerRimColor", "borderColor"):
            if ck in canvas:
                _validate_color_value(canvas[ck], rel, f"canvas.{ck}", defined_tokens, False, True, errors)
    elif "canvas" in data:
        errors.append(f"{rel}: 'canvas' must be an object")

    # 6. Layout
    layout = data.get("layout")
    if isinstance(layout, dict):
        extra_l = sorted(set(layout) - SKIN_LAYOUT_ALLOWED_KEYS)
        if extra_l:
            errors.append(f"{rel}: 'layout' has disallowed field(s): {extra_l}")
        if "mode" in layout and layout["mode"] not in SKIN_LAYOUT_MODES:
            errors.append(f"{rel}: 'layout.mode' invalid ({layout['mode']!r})")
        _check_int_range(layout, "itemWidth", 24, 640, rel, "layout", errors)
        _check_int_range(layout, "itemHeight", 18, 320, rel, "layout", errors)
        _check_int_range(layout, "gap", 0, 48, rel, "layout", errors)
        _check_int_range(layout, "columns", 1, 4, rel, "layout", errors)
        _check_int_range(layout, "maxDevices", 1, 8, rel, "layout", errors)
        _check_int_range(layout, "headerHeight", 0, 240, rel, "layout", errors)
        _check_int_range(layout, "footerHeight", 0, 120, rel, "layout", errors)
        if "filterKinds" in layout:
            fk = layout["filterKinds"]
            if not isinstance(fk, list) or any(item not in SKIN_FILTER_KINDS for item in fk):
                errors.append(f"{rel}: 'layout.filterKinds' contains invalid device kind")
        if "emptyText" in layout:
            et = layout["emptyText"]
            if not isinstance(et, str) or len(et) > 64:
                errors.append(f"{rel}: 'layout.emptyText' must be a string <= 64 chars")
    elif "layout" in data:
        errors.append(f"{rel}: 'layout' must be an object")

    # 7. Elements & deviceTemplate
    for arr_key in ("elements", "deviceTemplate"):
        if arr_key not in data:
            continue
        arr = data[arr_key]
        if not isinstance(arr, list):
            errors.append(f"{rel}: '{arr_key}' must be an array")
            continue
        if len(arr) > 64:
            errors.append(f"{rel}: '{arr_key}' exceeds maxItems=64 (got {len(arr)})")
            continue
        for idx, elem in enumerate(arr):
            _validate_skin_element(elem, rel, f"{arr_key}[{idx}]", defined_tokens, errors)

    return skin_id, errors


def validate_skins_dir(skins_dir: Path) -> tuple[int, list[str]]:
    """Validate every Schema v1.2 skin JSON in skins_dir (skipping skin.schema.json)."""
    errors: list[str] = []
    if not skins_dir.is_dir():
        return 0, [f"skins directory does not exist: {skins_dir}"]

    files = sorted(p for p in skins_dir.glob("*.json") if p.name != SKIN_SCHEMA_FILE)
    if not files:
        return 0, [f"no skin JSON files found in: {skins_dir}"]

    seen_ids: dict[str, str] = {}
    for path in files:
        rel = path.name
        data, load_errors = _load_json_strict(path)
        if load_errors:
            errors.extend(load_errors)
            continue
        skin_id, doc_errors = validate_skin_document(data, rel)
        errors.extend(doc_errors)
        if skin_id is not None:
            if skin_id in seen_ids:
                errors.append(f"{rel}: duplicate skin id '{skin_id}' (already defined in {seen_ids[skin_id]})")
            else:
                seen_ids[skin_id] = rel

    return len(files), errors


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--families-dir",
        type=Path,
        action="append",
        default=[],
        help="Directory containing declarative device family JSON files to validate.",
    )
    parser.add_argument(
        "--skins-dir",
        type=Path,
        action="append",
        default=[],
        help="Directory containing Schema v1.2 skin JSON files to validate.",
    )
    parser.add_argument(
        "--check-repo",
        action="store_true",
        help="Validate built-in engine/families/builtin and plugins/transparent-skin-widget/skins.",
    )
    parser.add_argument(
        "--json",
        action="store_true",
        help="Emit validation summary as JSON.",
    )
    args = parser.parse_args(argv)

    family_dirs = list(args.families_dir)
    skin_dirs = list(args.skins_dir)
    if args.check_repo or (not family_dirs and not skin_dirs):
        family_dirs.append(BUILTIN_FAMILIES_DIR)
        skin_dirs.append(BUILTIN_SKINS_DIR)

    total_families = 0
    total_skins = 0
    all_errors: list[str] = []

    for fdir in family_dirs:
        count, errs = validate_families_dir(fdir)
        total_families += count
        all_errors.extend(errs)

    for sdir in skin_dirs:
        count, errs = validate_skins_dir(sdir)
        total_skins += count
        all_errors.extend(errs)

    if args.json:
        payload = {
            "ok": not all_errors,
            "familiesValidated": total_families,
            "skinsValidated": total_skins,
            "errors": all_errors,
        }
        print(json.dumps(payload, ensure_ascii=False, indent=2))
    elif all_errors:
        for err in all_errors:
            print(f"COMMUNITY VALIDATION FAIL: {err}", file=sys.stderr)
    else:
        print(
            f"COMMUNITY VALIDATION OK: families={total_families}, skins={total_skins}, errors=0"
        )
    return 1 if all_errors else 0


if __name__ == "__main__":
    raise SystemExit(main())

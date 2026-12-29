"""Security & schema validator for community declarative device families and Schema v1.0-v1.3 skins.

Enforces two-track community contribution guardrails:
1. Declarative device families (read-only HID specs):
   - Rejects any unsigned active HID write command fields/values (write, set_dpi, flash,
     send_raw_write, command_type=write, readOnly=false, etc.).
   - Rejects duplicate (VID:PID, interface, productString) collisions within or across families.
   - Enforces rate-gate / polling interval floors (forbids high-frequency active probing).
   - Validates full structure against engine/families/spec.py parse_family().
2. Community Schema v1.0-v1.3 desktop skins:
   - Strict field allowlist aligned with plugins/transparent-skin-widget/skins/skin.schema.json.
   - Rejects <script>, javascript:, http://, https://, file://, path traversal, eval, or executable fields.
   - Accepts v1.3 fields and tokens only when schemaVersion is "1.3"; older versions keep their own rules.
   - Validates required metadata, unique skin IDs, legal color/token syntax, and canvas/layout bounds.

Usage:
    python -X utf8 -I -B tools/validate_community_contributions.py --check-repo
    python -X utf8 -I -B tools/validate_community_contributions.py --families-dir <dir> --skins-dir <dir>
"""
from __future__ import annotations

import argparse
import hashlib
import json
import math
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
ACTIVE_READ_MAX_TIMEOUT_MS = family_spec.MAX_TIMEOUT_MS
ACTIVE_READ_MAX_READS = family_spec.MAX_READS
MAX_FAMILY_POLL_BUDGET_MS = 10000
MAX_FAMILY_TOTAL_READS = 128

# Deterministic SHA-256 baseline of audited active outbound HID frames across the 66 built-in
# active families (out of 71 built-in families; the remaining 5 are passive listen-only).
# Any newly added or modified outbound query/gate/prelude/DPI frame outside this baseline is
# blocked until a maintainer manually audits the protocol evidence and refreshes this table.
AUDITED_ACTIVE_FAMILY_FINGERPRINTS: dict[str, str] = {
    "ajazz_aj200": "87a03bf514d7312adb108f65d0ae8debbf0ac92bc36b7ef473f9a0c32cd164b3",
    "akko_ff1c": "46e561b7a9c67564b53877671f82821676254be0eaef460a1896bc5cb0aef819",
    "alienware_aw610m": "bac86b7cba5585eb21f308d417d87f881148331e63321b21acf040d2990b529b",
    "asus_rog_falchion": "ca70e9e57efec8b95e93ec8840ddfd4822947a459042b8e8b8306c0ba3b4c369",
    "asus_rog_harpe2_mini": "9faa742c89ef9c19f05b0305b835973d065a1c71ee448b9f007fdfb50ec3b31d",
    "asus_rog_keyboard": "a56a602036498cf2756dde388e53cdcd11868e0e699d484b98789b52f4dbe2f0",
    "atk_z87_ff1c": "d45adf536f06966f47b4bef440ec63d7b1df58007c123160469b818b0cb0e01a",
    "aula_headset_38a6": "fe3e928000899440127192968769047995a5d0f58b613e065bb9950a0223fcd8",
    "aula_x5": "db9a8898a62a14a3313992f8415320d9a77de4035b3648b7ae6f88bbbc95eb18",
    "bytech_916_wired": "c78322670d4bd6772b0054e6c2ba9a538731a977e3e18ceb5b3ae7fa62dc960e",
    "bytech_mouse_uni": "0eb4b9502d43141a239e3aa5d8752949908635556927b00ccf5f6e483917683b",
    "cherry_evision_ff1c": "3f009deb9a4e2575d931314afbb09abde41651cbdb7b45121d38207af0eb37d6",
    "cherry_m50": "e6e33d7b4ce34b7c00574ef1a09335c6b63e9ce28dec462d105847d812e2d4ce",
    "cherry_mx2s_ff1c": "9d1473d5d3118670768af72259ee0b40453318218711b69b98c64128a07b2649",
    "cherry_mx3s_ff1c": "5126bc20c9beb20f20689aa649e74f5f04dd089cdbf47bf7a10b251626c3c0f6",
    "cherry_pixiu75_ff1c": "afc7adebe1123ea6facff62dd65781644bb3d2beddd2094ec42c03db11c043bd",
    "crociris_x7": "338b1e552e9e5ca6fca4f0fa0117bc66c9f2e5636d09ce26b8d77545f3a5807c",
    "dareu_jm_24g": "28f199924d5610bcfa53aade6aaf6418e912d416edd62efa8cd4816f7ccad43f",
    "dareu_jm_24g_ext": "8b52bbd50e9e3bb38f6fff6fd3827a81c47e9018fe3aee2a04b2e5f0dda5faa4",
    "darmoshark_n5_wired": "dc0e2fe0bd6ccde8ac6c091a1e492f385175b4261ccac70e65b2e72b557a6a38",
    "delux_m800_pro": "eef83d427d85f89a408d3f24f30facb611be7d5f88ed175b6da0fdbb33421750",
    "epos_h3pro_dongle": "8ef155d22b322c9ff6962574731018f011f3ddd532a188df5ef0ab1486b8e868",
    "epos_h3pro_wired": "afc00468ea784784340e16a5c5177cccdc904c994755b0ea32c049d005da4cc1",
    "eweadn_beiyin": "ae79a49f3ba50353d5eff49fe65b6a4758b50144e815beeeef331cf45898ebcc",
    "eweadn_wired_identify": "8aff8744e1597f94415f9c17f8489654873ca738d622509b52ea1be03de2a957",
    "fifine_ht6": "cbf0d918529d9fe602a49c0b29ee8e065175a4013c9f2a9155664206cdea3914",
    "glorious_model_o_wireless": "0320ad3c40257fb6fba88eaf70f5f2b92d38d0eedc2aa377947ed5602d836b03",
    "huawei_cd28s": "e8ff05cf985b840ec24eae6b3d616b38a1664a2643cc74012d8b9d18f2bf3c4d",
    "inphic_hs6219": "f218915b592ce24358595e2d8d86d024e944fca7a4b93a6b6f08382666b9170a",
    "keychron_nape_pro_wired": "376e21c2728627abba23c82c3e0360adde22bad915c2659b57226784cdb4eba9",
    "langtu_keyboard": "fcc8925f637fbb31c5661778845c78867b753f2c38eca0f3ccb5eb934757b9b9",
    "lofree_flow": "c71003b626dfaacba262573e5ab7e3de6ee5145188213e619d5dcdda14be4e43",
    "logitech_g325": "075c65135ba8ecf209f3ab4be6e35fa6f0d82947b7a4447b5f1646546bccb532",
    "machenike_l7_air": "3a856deb3dbd0a1d65b8b2d8637ed2e5c4ef83278efe89643c29501f1763d184",
    "mchose_qhw_wired": "f22c07e99e8d1270fa885d59f5b45336d704f3c02e339dfbe277d406aee6fb12",
    "misiom_aries_pro": "435b11d9b117be3850b329aaf28e9e974c0d711a65d004781659ad54887df1d6",
    "ninjutso_sora_v3": "dfdcd5a990088d64243b1b19723998aecf0ffa49463b7b99db57101468f0f68b",
    "raigor_1ea7": "b303563ae636287fc38e59c5b0858ce0491f155334031b4e95ca7f23fbc08cf7",
    "razer_blackshark_v2_hs_rx": "8502e9c1b2c871c871c3e953fe16f7fad111e60bc536b90ff1b01c53736c2f6f",
    "razer_blackshark_v2_hs_wired": "5742d875c3104fa5b4984e89c35bb3c151343b849110326a19b0c86cb6dfb00a",
    "razer_blackshark_v3": "77468079b1d04d9b1ad7ff6171d9144e7d759882bcc5635a84efd930243131e4",
    "razer_blackshark_v3_pro_rx": "ed7e0e70ef9529c84eac62b8af2ea3177d073436d702464cacbcdc61a68fdd36",
    "razer_blackshark_v3_pro_xbox_rx": "ba419f2fa6bd4dbefddb750d17938bed58417925ef2422b56f1614fa0e0a031f",
    "razer_blackshark_v3_wired": "f041a6baa2bd99198b6d53309ce2bb68e4a832b8540ff6362d19829f51be82b7",
    "razer_blackshark_v3x": "76f56d8967babf62b492af643df45e62c4b55b35dc94468f0a6067c2c600178d",
    "redragon_m690_pro": "d1d69d5d0aee1c03720fc135d9b8a1d7417a9b80a16a9f931c20c89804dc8129",
    "rongyuan": "6e4aca2bb63ae6890ef40612e2112c8355068dd1f8f0a98d7a567a2a75760c91",
    "rongyuan_checksum": "d0fda463d544b5aff00c3df0a4b690b4440cbcea75dd65ecf7a611439546f91f",
    "rongyuan_mouse": "c6437ea8e03c2cb5804c9d090ba5b62e78d1a13f0f95514f5875b1d5631f6a65",
    "rongyuan_mouse_402d": "f5c82e0d745b6fd7f7dc6738ea1211389344754e92f78fa64f7a205bd008a991",
    "rongyuan_mouse_gs01": "5f41fbd68af709f5f5708ffffcd57ece268fdfbe954786223b6cacebc058d8fd",
    "royal_kludge_mg6": "81716f208994ec9061572f0463fc2a42c910eaea5a257dad76e571370a80f4f4",
    "savage_sg": "73e23a1dec08f995550c0ba1e873db825a0df2033be4f30b3b7e692991d98525",
    "skn_ultralink_8k": "4ff67d4f867e7678ee5fa80dfcd2bd322bad9641c688cf807cffcfcff2aef9ba",
    "urx_core75": "218d6f02ea2709cd64241d4358808ddd56d7e192945b6599d72cb99cd08ceea9",
    "vgn_beiying_wired": "8590d5b251cba1e813c3ceec52b23123f305089c6a4e1b87253948f2a267d9f9",
    "vgn_compx_24g": "f591d0615b22e5f5cdf545d88862d211e849bd3ed07630641f78eb8e4082c361",
    "vgn_ldms": "735979ddc1b8872023cdc9ae1c6f1a33cbcd048980a943890e947bb4d41d3fc7",
    "vgn_ldms_64": "e40344c58718e0462e3f6c595619586b12819ddb6f8111f77cd049f6142f9dd2",
    "vgn_v98pro_v3_wired": "96ca62eb1d48f3939ddeddfc8235b43ab3d5b29442652223030b3c7ddf6870c2",
    "waizowl_ogm_8k": "6f9c9535c9b3c304ab31e5dcc840869b1c7b741f5f59188940014868d1d09816",
    "xiaomi_gaming2": "55fc2c3e0abcb7668d7d733f8ff5db63b2980c2ae8297bae3f19d8f318bf84f2",
    "xiberia": "dfc9b5eeef456338cb767d5d9ea5cb095d122b8d48cca3fc2915619272f52e2c",
    "xiberia_actions_4801": "e57156ddb69afc23a655e5d6e19e242b650615bc46a3b6edfddda2e02a5afee5",
    "xiberia_k03s_c001": "82714d91d2b5f391b52bc1890b2ff9d1821c5b1026a5f28c9f45bfcb7e485592",
    "yjx_mouse_f0": "01a632ad21eaf4342f41583ea0e960fa60c3402bb6e462460ae81a510f525113",
}

# Schema v1.0-v1.2 strict allowlists (derived from plugins/transparent-skin-widget/skins/skin.schema.json)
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

SKIN_SCHEMA_VERSIONS = frozenset({"1.0", "1.1", "1.2", "1.3"})
# Schema v1.3 additions
SKIN_V13_TOP_KEYS = frozenset({"lightTokens", "darkTokens"})
SKIN_V13_TOKEN_KEYS = frozenset({"track", "halo"})
SKIN_V13_CANVAS_KEYS = frozenset({"borderGradient"})
SKIN_V13_ELEMENT_KEYS = frozenset({"innerShadow", "lip", "barStyle", "valueSource"})
SKIN_V13_ELEMENT_TYPES = frozenset({"haze"})
SKIN_BAR_STYLES = frozenset({"flat", "tube", "segments"})
SKIN_VALUE_SOURCES = frozenset({"percent", "budsLeft", "budsRight", "budsCase"})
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
    ("javascript_uri", re.compile(r"\bjavascript\s*:", re.IGNORECASE)),
    ("vbscript_uri", re.compile(r"\bvbscript\s*:", re.IGNORECASE)),
    ("data_uri", re.compile(r"\bdata\s*:", re.IGNORECASE)),
    ("blob_uri", re.compile(r"\bblob\s*:", re.IGNORECASE)),
    ("about_uri", re.compile(r"\babout\s*:", re.IGNORECASE)),
    ("mailto_uri", re.compile(r"\bmailto\s*:", re.IGNORECASE)),
    ("shell_uri", re.compile(r"\b(?:shell|cmd|ms-[a-z0-9-]+)\s*:", re.IGNORECASE)),
    ("external_uri_scheme", re.compile(r"[a-zA-Z][a-zA-Z0-9+.-]*://")),
    ("file_uri", re.compile(r"\bfile\s*:", re.IGNORECASE)),
    ("eval_call", re.compile(r"\beval\s*\(", re.IGNORECASE)),
    ("function_ctor", re.compile(r"\bnew\s+Function\s*\(", re.IGNORECASE)),
    ("path_traversal", re.compile(r"(?:^|[\\/])\.\.(?:[\\/]|$)")),
    ("windows_drive_path", re.compile(r"(?<![A-Za-z0-9_])[A-Za-z]:[\\/]")),
    ("unc_path", re.compile(r"\\\\[^\\\s]+\\")),
)

WINDOWS_RESERVED_DEVICE_NAMES = frozenset({
    "CON", "PRN", "AUX", "NUL",
    "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
    "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
})

SKIN_MAX_RELATIVE_ASSET_PATH_LEN = 180
SKIN_MAX_EXPANDED_PRIMITIVES = 256
SKIN_MAX_COLOR_STOPS = 32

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
    return type(val) in (int, float) and math.isfinite(val)


def compute_family_active_frames_fingerprint(family: family_spec.Family) -> str | None:
    """Return a deterministic SHA-256 hex digest of all active outbound HID frames, or None if passive-only."""
    active_reads = [
        {
            "transport": r.transport,
            "request": r.request.hex(),
            "gate": r.gate.request.hex() if r.gate is not None else None,
            "prelude": [frame.hex() for frame in r.prelude],
            "sequenceAt": r.sequence_at,
            "controlFallback": [f"{v:04X}:{pid:04X}" for v, pid in r.control_fallback],
        }
        for r in family.reads
        if r.transport != "listen"
    ]
    active_dpi = [
        {"transport": ex.transport, "request": ex.request.hex()}
        for ex in (family.dpi.exchanges if family.dpi is not None else ())
    ]
    if not active_reads and not active_dpi:
        return None
    payload = {
        "id": family.id,
        "outputReport": [family.output_report.report_id, family.output_report.length] if family.output_report else None,
        "featureReport": [family.feature_report.report_id, family.feature_report.length] if family.feature_report else None,
        "reads": active_reads,
        "dpiExchanges": active_dpi,
    }
    return hashlib.sha256(
        json.dumps(payload, separators=(",", ":"), sort_keys=True).encode("utf-8")
    ).hexdigest()


def is_safe_skin_relative_asset_path(raw: Any) -> bool:
    """Mirror SkinModel.cs SkinSecurity.IsSafeRelativeAssetPath (+ mandatory .png extension)."""
    if not isinstance(raw, str) or not raw.strip():
        return False
    p = raw.strip()
    if len(p) > SKIN_MAX_RELATIVE_ASSET_PATH_LEN:
        return False
    if p.startswith(("/", "\\")):
        return False
    if ":" in p or "\x00" in p:
        return False
    if any(ord(ch) < 0x20 or ord(ch) == 0x7F for ch in p):
        return False
    if not p.lower().endswith(".png"):
        return False
    parts = re.split(r"[/\\]", p)
    for seg in parts:
        if not seg or seg in (".", ".."):
            return False
        if seg.endswith((".", " ")):
            return False
        base = seg.split(".", 1)[0].upper()
        if base in WINDOWS_RESERVED_DEVICE_NAMES:
            return False
    return True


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
    # Align collision key strictly with runtime engine/families/__init__.py:load():
    # (vendor_id, product_id, casefolded product_string or None) — independent of interface.
    seen_identities: dict[tuple[str, str, str | None], str] = {}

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

        # Check reads & dpi.exchanges transport and runtime polling execution budgets before strict schema parse
        reads = data.get("reads")
        total_poll_budget_ms = 0
        total_reads_budget = 0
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
                t_ms = read_obj.get("timeoutMs", 1000)
                if not _is_int(t_ms) or t_ms < ACTIVE_READ_MIN_TIMEOUT_MS or t_ms > ACTIVE_READ_MAX_TIMEOUT_MS:
                    errors.append(
                        f"{rel}: reads[{idx}].timeoutMs={t_ms!r} outside safe bounds "
                        f"({ACTIVE_READ_MIN_TIMEOUT_MS}..{ACTIVE_READ_MAX_TIMEOUT_MS} ms)"
                    )
                else:
                    total_poll_budget_ms += t_ms
                mr = read_obj.get("maxReads", 32)
                if not _is_int(mr) or mr < 1 or mr > ACTIVE_READ_MAX_READS:
                    errors.append(
                        f"{rel}: reads[{idx}].maxReads={mr!r} outside 1..{ACTIVE_READ_MAX_READS}"
                    )
                else:
                    total_reads_budget += mr
                if "waitMs" in read_obj:
                    wm = read_obj["waitMs"]
                    if not _is_int(wm) or wm < 0 or wm > 200:
                        errors.append(f"{rel}: reads[{idx}].waitMs={wm!r} outside 0..200")
                    else:
                        total_poll_budget_ms += wm
                if "preludeDelayMs" in read_obj:
                    pdm = read_obj["preludeDelayMs"]
                    if not _is_int(pdm) or pdm < 0 or pdm > 5000:
                        errors.append(f"{rel}: reads[{idx}].preludeDelayMs={pdm!r} outside 0..5000")
                    else:
                        total_poll_budget_ms += pdm

        dpi_obj = data.get("dpi")
        if isinstance(dpi_obj, dict) and isinstance(dpi_obj.get("exchanges"), list):
            for idx, ex_obj in enumerate(dpi_obj["exchanges"]):
                if not isinstance(ex_obj, dict):
                    continue
                et_ms = ex_obj.get("timeoutMs", 1000)
                if not _is_int(et_ms) or et_ms < ACTIVE_READ_MIN_TIMEOUT_MS or et_ms > ACTIVE_READ_MAX_TIMEOUT_MS:
                    errors.append(
                        f"{rel}: dpi.exchanges[{idx}].timeoutMs={et_ms!r} outside safe bounds "
                        f"({ACTIVE_READ_MIN_TIMEOUT_MS}..{ACTIVE_READ_MAX_TIMEOUT_MS} ms)"
                    )
                else:
                    total_poll_budget_ms += et_ms
                emr = ex_obj.get("maxReads", 32)
                if not _is_int(emr) or emr < 1 or emr > ACTIVE_READ_MAX_READS:
                    errors.append(
                        f"{rel}: dpi.exchanges[{idx}].maxReads={emr!r} outside 1..{ACTIVE_READ_MAX_READS}"
                    )
                else:
                    total_reads_budget += emr

        if total_poll_budget_ms > MAX_FAMILY_POLL_BUDGET_MS:
            errors.append(
                f"{rel}: combined polling execution budget {total_poll_budget_ms} ms exceeds "
                f"safe ceiling {MAX_FAMILY_POLL_BUDGET_MS} ms"
            )
        if total_reads_budget > MAX_FAMILY_TOTAL_READS:
            errors.append(
                f"{rel}: combined maxReads budget {total_reads_budget} exceeds safe ceiling {MAX_FAMILY_TOTAL_READS}"
            )

        # Validate duplicate (VID:PID, productString) matching runtime engine/families/__init__.py
        raw_devices = data.get("devices")
        if isinstance(raw_devices, list):
            for idx, dev in enumerate(raw_devices):
                if not isinstance(dev, dict):
                    continue
                vid = str(dev.get("vendorId", "")).strip().upper()
                pid = str(dev.get("productId", "")).strip().upper()
                if not vid or not pid:
                    continue
                raw_ps = dev.get("productString")
                norm_ps = raw_ps.strip().casefold() if isinstance(raw_ps, str) and raw_ps.strip() else None
                ident = (vid, pid, norm_ps)
                if ident in seen_identities:
                    other = seen_identities[ident]
                    ps_tag = f"productString={norm_ps!r}" if norm_ps is not None else "productString=any"
                    errors.append(
                        f"{rel}: devices[{idx}] {vid}:{pid} ({ps_tag}) conflicts with {other} "
                        "(runtime family identity key is (VID, PID, productString))"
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

        # Enforce audited active outbound HID frame whitelist (passive listen-only families always allowed).
        active_fp = compute_family_active_frames_fingerprint(parsed)
        if active_fp is not None:
            expected_fp = AUDITED_ACTIVE_FAMILY_FINGERPRINTS.get(parsed.id)
            if expected_fp is None:
                errors.append(
                    f"{rel}: unaudited active HID query/wake-up frame in family '{parsed.id}' "
                    f"(fingerprint={active_fp[:16]}...); active outbound HID frames require manual "
                    "maintainer protocol-evidence audit before adding to AUDITED_ACTIVE_FAMILY_FINGERPRINTS"
                )
            elif expected_fp != active_fp:
                errors.append(
                    f"{rel}: active HID query/wake-up frame modified in audited family '{parsed.id}' "
                    f"(got {active_fp[:16]}..., expected {expected_fp[:16]}...); any change to outbound "
                    "HID frames requires manual maintainer protocol-evidence audit"
                )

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


def _validate_border_gradient(ring: Any, rel: str, defined_tokens: set[str], errors: list[str]) -> None:
    where = "canvas.borderGradient"
    if not isinstance(ring, dict):
        errors.append(f"{rel}: '{where}' must be an object")
        return
    extra = sorted(set(ring) - {"angle", "width", "stops"})
    if extra:
        errors.append(f"{rel}: '{where}' has disallowed field(s): {extra}")
    if "angle" in ring and not _is_number(ring["angle"]):
        errors.append(f"{rel}: '{where}.angle' must be a finite number")
    _check_num_range(ring, "width", 0.5, 4, rel, where, errors)
    stops = ring.get("stops")
    if not isinstance(stops, list) or not 2 <= len(stops) <= 8:
        errors.append(f"{rel}: '{where}.stops' must list 2..8 color stops")
        return
    positions = []
    for idx, stop in enumerate(stops):
        if not isinstance(stop, dict) or set(stop) != SKIN_COLOR_STOP_ALLOWED_KEYS:
            errors.append(f"{rel}: '{where}.stops[{idx}]' must have exactly 'at' and 'color'")
            return
        _check_int_range(stop, "at", 0, 100, rel, f"{where}.stops[{idx}]", errors)
        _validate_color_value(stop["color"], rel, f"{where}.stops[{idx}].color", defined_tokens, False, True, errors)
        if not _is_int(stop["at"]):
            return
        positions.append(stop["at"])
    if positions[0] != 0 or positions[-1] != 100 or any(a >= b for a, b in zip(positions, positions[1:])):
        errors.append(f"{rel}: '{where}.stops' must increase strictly from 0 to 100 (got {positions})")


def _validate_v13_element_fields(elem: dict[str, Any], rel: str, where: str, defined_tokens: set[str], errors: list[str]) -> None:
    if "lip" in elem and type(elem["lip"]) is not bool:
        errors.append(f"{rel}: '{where}.lip' must be a boolean")
    for key, allowed in (("barStyle", SKIN_BAR_STYLES), ("valueSource", SKIN_VALUE_SOURCES)):
        if key in elem and (not isinstance(elem[key], str) or elem[key] not in allowed):
            errors.append(f"{rel}: '{where}.{key}' must be one of {sorted(allowed)} (got {elem[key]!r})")
    if "innerShadow" in elem:
        shade = elem["innerShadow"]
        if not isinstance(shade, dict):
            errors.append(f"{rel}: '{where}.innerShadow' must be an object")
            return
        extra = sorted(set(shade) - {"dx", "dy", "blur", "color"})
        if extra:
            errors.append(f"{rel}: '{where}.innerShadow' has disallowed field(s): {extra}")
        _check_num_range(shade, "dx", -12, 12, rel, f"{where}.innerShadow", errors)
        _check_num_range(shade, "dy", -12, 12, rel, f"{where}.innerShadow", errors)
        _check_num_range(shade, "blur", 0, 12, rel, f"{where}.innerShadow", errors)
        if "color" in shade:
            _validate_color_value(shade["color"], rel, f"{where}.innerShadow.color", defined_tokens, False, True, errors)


def _validate_skin_element(
    elem: Any, rel: str, where: str, defined_tokens: set[str], errors: list[str], v13: bool = False
) -> None:
    if not isinstance(elem, dict):
        errors.append(f"{rel}: '{where}' must be an object")
        return
    extra = sorted(set(elem) - SKIN_ELEMENT_ALLOWED_KEYS - (SKIN_V13_ELEMENT_KEYS if v13 else frozenset()))
    if extra:
        errors.append(f"{rel}: '{where}' has disallowed field(s): {extra}")
    etype = elem.get("type")
    types = SKIN_ELEMENT_TYPES | SKIN_V13_ELEMENT_TYPES if v13 else SKIN_ELEMENT_TYPES
    if etype not in types:
        errors.append(f"{rel}: '{where}.type' must be one of {sorted(types)} (got {etype!r})")
    if v13:
        _validate_v13_element_fields(elem, rel, where, defined_tokens, errors)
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

    for num_key in ("gradientAngle", "startAngle", "sweepAngle"):
        if num_key in elem and not _is_number(elem[num_key]):
            errors.append(f"{rel}: '{where}.{num_key}' must be a finite number")
    _check_num_range(elem, "x", -2048, 2048, rel, where, errors)
    _check_num_range(elem, "y", -2048, 2048, rel, where, errors)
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
        elif len(stops) > SKIN_MAX_COLOR_STOPS:
            errors.append(f"{rel}: '{where}.colorStops' exceeds maxItems={SKIN_MAX_COLOR_STOPS} (got {len(stops)})")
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
        if not is_safe_skin_relative_asset_path(src):
            errors.append(f"{rel}: '{where}.src' must be a safe relative .png path inside skin folder (got {src!r})")


def validate_skin_document(data: Any, rel: str) -> tuple[str | None, list[str]]:
    """Validate one Schema v1.0-v1.3 skin JSON object. Returns (skin_id, errors)."""
    errors: list[str] = []
    if not isinstance(data, dict):
        return None, [f"{rel}: top-level JSON must be an object"]

    # 1. Deep dangerous content scan (scripts, external URLs, traversal, eval)
    _scan_skin_strings(data, rel, "", errors)

    # 2. Strict top-level allowlist
    v13 = data.get("schemaVersion") == "1.3"
    extra_top = sorted(set(data) - SKIN_TOP_ALLOWED_KEYS - (SKIN_V13_TOP_KEYS if v13 else frozenset()))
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
    # track and halo have built-in defaults in v1.3, so a reference is valid even when the skin leaves them out.
    defined_tokens: set[str] = set(SKIN_V13_TOKEN_KEYS) if v13 else set()
    token_keys = SKIN_TOKEN_ALLOWED_KEYS | SKIN_V13_TOKEN_KEYS if v13 else SKIN_TOKEN_ALLOWED_KEYS
    for block in ("tokens", "lightTokens", "darkTokens") if v13 else ("tokens",):
        if block not in data:
            continue
        tokens = data[block]
        if not isinstance(tokens, dict):
            errors.append(f"{rel}: '{block}' must be an object")
        else:
            extra_tok = sorted(set(tokens) - token_keys)
            if extra_tok:
                errors.append(f"{rel}: '{block}' has disallowed key(s): {extra_tok}")
            for tk, tv in tokens.items():
                defined_tokens.add(tk)
                _validate_color_value(tv, rel, f"{block}.{tk}", defined_tokens, False, False, errors)

    # 5. Canvas
    canvas = data.get("canvas")
    if isinstance(canvas, dict):
        extra_c = sorted(set(canvas) - SKIN_CANVAS_ALLOWED_KEYS - (SKIN_V13_CANVAS_KEYS if v13 else frozenset()))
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
            errors.append(f"{rel}: 'canvas.gradientAngle' must be a finite number")
        if "texture" in canvas and canvas["texture"] not in SKIN_TEXTURES:
            errors.append(f"{rel}: 'canvas.texture' invalid ({canvas['texture']!r})")
        if "effect" in canvas and canvas["effect"] not in SKIN_EFFECTS:
            errors.append(f"{rel}: 'canvas.effect' invalid ({canvas['effect']!r})")
        if "prismBorder" in canvas and type(canvas["prismBorder"]) is not bool:
            errors.append(f"{rel}: 'canvas.prismBorder' must be a boolean")
        if v13 and "borderGradient" in canvas:
            _validate_border_gradient(canvas["borderGradient"], rel, defined_tokens, errors)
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
    elems_list = data.get("elements")
    tpl_list = data.get("deviceTemplate")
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
            _validate_skin_element(elem, rel, f"{arr_key}[{idx}]", defined_tokens, errors, v13)

    if isinstance(elems_list, list) or isinstance(tpl_list, list):
        elem_count = len(elems_list) if isinstance(elems_list, list) else 0
        tpl_count = len(tpl_list) if isinstance(tpl_list, list) else 0
        if elem_count + tpl_count == 0:
            errors.append(f"{rel}: skin must define at least one element in 'elements' or 'deviceTemplate'")
        elif elem_count + tpl_count > 64:
            errors.append(f"{rel}: combined elements + deviceTemplate exceeds 64 (got {elem_count + tpl_count})")
        max_devs = layout.get("maxDevices", 4) if isinstance(layout, dict) and _is_int(layout.get("maxDevices")) else 4
        worst_primitives = elem_count + tpl_count * max(1, min(8, max_devs))
        if worst_primitives > SKIN_MAX_EXPANDED_PRIMITIVES:
            errors.append(
                f"{rel}: expanded primitives ({worst_primitives}) exceeds safety ceiling {SKIN_MAX_EXPANDED_PRIMITIVES}"
            )

    return skin_id, errors


def validate_skins_dir(skins_dir: Path) -> tuple[int, list[str]]:
    """Validate every skin JSON in skins_dir (skipping skin.schema.json)."""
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

"""Bounded, data-driven reader diagnostic filtering and health projection.

Every string projected onto outgoing ReaderHealth.errorCode must come from an
explicit fixed allowlist or bounded numeric report proof — never raw paths,
serial numbers, product strings, or exception text.
"""
from __future__ import annotations

import re

A5V2_FAILURE_REASONS = frozenset({
    "A5V2 topology_unproven",
    "A5V2 collection_ambiguous",
    "A5V2 feature_unproven",
    "A5V2 set_failed",
    "A5V2 no_stable_reply",
    "A5V2 io_failed",
})
READER_DIAGNOSTIC_LIMIT = 1024  # Full diagnostic in engine JSON.
READER_HEALTH_LIMIT = 48  # Existing desktop ReaderHealth.ErrorCode bound.

FA6X_DIAGNOSTICS = {
    "missing or ambiguous passive input collection; not opened": "passive input collection missing or ambiguous",
    "input report 03 length unproven; not opened": "input report 03 length unproven",
    "no battery notification; no new measurement": "no valid battery notification",
    "USB parent unproven; collection uniqueness unknown; not opened": "USB parent unproven",
    "enumeration failed; retaining history": "enumeration failed; retaining history",
    "input read failed; no new measurement": "input read failed; no new measurement",
    "HID handle close failed": "HID handle close failed",
    "legacy FA65 companion missing or ambiguous; not opened": "legacy FA65 companion missing or ambiguous",
    "legacy FA65 state collection missing or ambiguous; not opened": "legacy FA65 state input missing or ambiguous",
    "legacy FA65 physical parent unproven; not opened": "legacy FA65 physical parent unproven",
    "legacy FA65 release unproven; not opened": "legacy FA65 release unproven",
    "legacy FA65 collection path unproven; not opened": "legacy FA65 collection path unproven",
    "unnumbered FA60 frame proof incomplete; not opened": "unnumbered FA60 proof incomplete",
    "wired FA2A identity unproven; not opened": "wired FA2A identity unproven",
    "unnumbered FA2A frame proof incomplete; not opened": "unnumbered FA2A proof incomplete",
    "SC680 8K state collection missing or ambiguous; not opened": "SC680 8K state input missing or ambiguous",
    "SC680 8K input proof incomplete; not opened": "SC680 8K input proof incomplete",
}
EWEADN_X23_DIAGNOSTICS = {
    "X23 Pro MI_01 Col04 000A:0000 missing or ambiguous; not opened": "X23 MI_01 Col04 000A:0000 missing/ambiguous",
    "X23 Pro USB parent unproven; not opened": "X23 USB parent unproven",
    "X23 Pro enumeration failed; retaining history": "X23 enumeration failed; retaining history",
    "X23 Pro HID handle close failed": "X23 HID handle close failed",
}
_EWEADN_X23_PROOF_PREFIXES = (
    ("X23 Pro opened; no battery push in initial window", "X23 no initial push"),
    ("X23 Pro opened; no queued battery push", "X23 no queued push"),
    ("X23 Pro input read failed; no new measurement", "X23 input read failed"),
)
CHERRY_DIAGNOSTICS = {
    "report IDs/lengths unknown or incompatible: nothing sent": "report sizes unproven",
    "single report 04/64 not proven: nothing sent": "single report 04/64 unproven",
    "unverified CHERRY interface/product: nothing sent": "CHERRY interface/product unverified",
    "physical parent unresolved; uniqueness unknown: nothing sent": "physical parent unresolved",
    "missing or ambiguous eligible collection: nothing sent": "collection missing or ambiguous",
    "enumeration failed: nothing sent": "enumeration failed",
    "battery I/O failed; connection unknown": "battery I/O failed",
    "short/failed battery query write; no retry": "battery query write short/failed",
    "rejected input report length": "input report length rejected",
    "rejected battery reply": "battery reply rejected",
    "no valid reply within deadline/read limit; connection unknown": "no valid battery reply",
    "HID handle close failed": "HID handle close failed",
}
LINGBAO_DIAGNOSTICS = {
    "HID backend unavailable": "HID backend unavailable",
    "enumeration failed": "enumeration failed",
    "physical parent unproven; not opened": "physical parent unproven",
    "collection missing or ambiguous; not opened": "collection missing or ambiguous",
    "identity/interface unverified; not opened": "identity/interface unverified",
    "collection path unproven; not opened": "collection path unproven",
    "Feature 0F/33 unproven; not opened": "Feature 0F/33 unproven",
    "battery I/O failed": "battery I/O failed",
    "charging placeholder; no new reading": "charging placeholder; no new reading",
    "invalid battery reply; no new reading": "invalid battery reply; no new reading",
    "HID handle close failed": "HID handle close failed",
}
ASUS_OMNI_DIAGNOSTICS = {
    "OMNI identity mismatch; not opened": "OMNI identity mismatch",
    "OMNI collection mismatch; not opened": "OMNI collection mismatch",
    "OMNI USB parent unproven; not opened": "OMNI USB parent unproven",
    "OMNI collection ambiguous; not opened": "OMNI collection ambiguous",
    "OMNI report 03/64 unproven; not opened": "OMNI report 03/64 unproven",
    "OMNI open failed": "OMNI open failed",
    "OMNI battery query write failed; no retry": "OMNI battery query write failed; no retry",
    "OMNI input read failed": "OMNI input read failed",
    "OMNI no echo within read limit": "OMNI no echo within read limit",
    "OMNI device error FF AA": "OMNI device error FF AA",
    "OMNI empty reply or asleep; no new reading": "OMNI empty reply or asleep; no new reading",
    "OMNI zero battery; no new reading": "OMNI zero battery; no new reading",
    "OMNI battery out of range": "OMNI battery out of range",
    "OMNI HID backend unavailable": "OMNI HID backend unavailable",
    "OMNI enumeration failed": "OMNI enumeration failed",
    "OMNI HID handle close failed": "OMNI HID handle close failed",
}
HYPERX_FLIGHT2_DIAGNOSTICS = {
    # #4249: distinguish passive waiting for headset push from collection/I/O failures.
    "opened; receiving dongle heartbeats; awaiting headset battery push": "Flight 2 heartbeats ok; awaiting battery push",
    "opened; listening passively; awaiting headset battery push": "Flight 2 listening; awaiting battery push",
    "opened; cached battery reading; awaiting headset push": "Flight 2 cached; awaiting battery push",
    "03F0:0AC1 FF90:FF00 64B collection not uniquely present": "Flight 2 FF90:FF00 64B collection missing",
    "HyperX Flight 2 enumeration failed": "Flight 2 enumeration failed",
    "HyperX Flight 2 HID open failed": "Flight 2 HID open failed",
    "HyperX Flight 2 HID read failed": "Flight 2 HID read failed",
    "HyperX Flight 2 frame parse failed": "Flight 2 frame parse failed",
    "read stopped: repeated empty fast returns": "Flight 2 read stopped (fast empty returns)",
    "HyperX Flight 2 HID close failed": "Flight 2 HID close failed",
}
ZHUAUDIO_DIAGNOSTICS = frozenset({
    "ZG4 collection missing or ambiguous", "ZG4 parent/path unproven",
    "ZG4 interface/product unverified", "ZG4 CE/CD byte reports unproven",
    "ZG4 all 256 FE sequences unresolved",
    "ZG4 query already pending", "ZG4 inventory invalid",
    "ZG4 write short/failed; no retry", "ZG4 no valid reply within limits",
    "ZG4 headset disconnected", "ZG4 input rejected",
    "ZG4 parent unresolved", "ZG4 enumeration failed", "ZG4 battery I/O failed",
    "HID handle close failed",
})

# #2904 / #2152: expose only the fixed failure stage. No exception text,
# raw reports, USB instance IDs or paths at either side of the IPC boundary.
_STATUS_QUERY_REASONS = {
    "ninjutso_legacy": frozenset({
        "Sora V2 endpoint or 05/32 proof missing", "short/failed status request; using legacy read",
        "no valid Sora V2 status; using legacy read", "battery I/O failed; connection unknown",
        # beta.1 legacy profile/settings path (8K, wired and fallback).
        "missing or ambiguous eligible collection: nothing sent",
        "legacy variant/report IDs/lengths unknown or incompatible: nothing sent",
        "short/failed profile read request; no retry", "no valid legacy profile; connection unknown",
        "short/failed settings read request; no retry", "no valid legacy battery reply; connection unknown",
    }),
    "aula_sc580se": frozenset({
        "feature 0x0C/33B collection not proven: nothing sent", "SC580 short or failed battery query",
        "SC580 no matching online battery reply", "battery I/O failed; connection unknown",
    }),
}


# Providers whose safe diagnosticSummary may be projected onto outgoing
# ReaderHealth.errorCode when no real errorCode is set.
PROJECTED_DIAGNOSTIC_PROVIDERS = frozenset({
    *_STATUS_QUERY_REASONS, "driver_queries",
    "families",
    "mchose_by_keyboard", "mchose_glw_keyboard", "mchose_k99v3", "mchose_qhw_keyboard",
    "mchose_headset", "atk_headset", "atk_n9_serial", "atk_hechi", "atk_hfd_keyboard", "vgn_kc2", "vgn_v4_keyboard", "sony_gamepad", "ikf_headset", "pmo_keyboard", "darmoshark_m3", "am_infinity_97", "mchose",
    "rapoo", "rapoo_mt560", "rapoo_vt9", "moondrop", "pulsar", "fa6x_passive", "eweadn_x23",
    "rainyrt", "inphic", "ajazz_ak980", "aula_keyboard", "aula_f87v2c", "cherry", "cherry_mw5500",
    "hyperx_flight2", "hyperx_flight_s", "hyperx_stinger_core", "hecate_g5max", "langtu_m8led", "leobog_gm3", "aula_sc360se", "lingbao", "zhuaudio", "asus_azoth", "asus_omni", "darkrim_headset", "eweadn_s9pro", "lunafury",
    "vaxee", "nuphy_io", "atk_holtek", "logitech_f2", "nintendo_switch",
    "dareu_hs", "dareu_headset", "eweadn_x98_8k", "eightbitdo", "incott",
    "atk_axe_gamepad", "atk_mercury", "vgn_zhou", "bloody_r72pro", "acer_okr239", "atk_nearlink",
    "machenike_iton", "vgn_siren_v2", "sony_inzone_mouse", "akko_yzw", "ikbc_1a81", "leadjoy_zhiwan",
    "xinput", "airpods_ble", "phone_link",
})

FIXED_FIRST_DIAGNOSTIC_PROVIDERS = frozenset({
    *_STATUS_QUERY_REASONS, "driver_queries",
    "rapoo", "rapoo_mt560", "rapoo_vt9", "rainyrt", "inphic", "eweadn_s9pro", "ajazz_ak980", "aula_f87v2c",
    "moondrop", "hyperx_cloud_flight", "hyperx_flight_s", "hyperx_stinger_core", "hecate_g5max", "langtu_m8led", "leobog_gm3", "aula_sc360se",
    "asus_azoth", "cherry_mw5500", "lunafury", "vgn_ry_ms", "vgn_v4_keyboard", "atk_hechi", "atk_hfd_keyboard", "atk_n9_serial", "sony_gamepad", "ikf_headset", "pmo_keyboard", "darmoshark_m3",
    "vaxee", "nuphy_io", "atk_holtek", "logitech_f2", "nintendo_switch",
    "dareu_hs", "dareu_headset", "eweadn_x98_8k", "eightbitdo", "incott",
    "atk_axe_gamepad", "atk_mercury", "vgn_zhou", "keychron", "bloody_r72pro", "acer_okr239", "machenike_l7mix", "atk_nearlink",
    "machenike_iton", "vgn_siren_v2", "sony_inzone_mouse", "akko_yzw", "ikbc_1a81", "leadjoy_zhiwan",
    "xinput", "airpods_ble", "phone_link",
})

_MCHOSE_HEADSET_REASONS = (
    "官方驱动确认该型号（BLK P1）不支持电量读取",
    "接收器固件低于 0008，官方驱动也不支持电量",
    "接收器固件低于 0006，官方驱动也不支持电量",
    "接收器固件版本未知，按原方式查询",
)

_MCHOSE_V3_PREFIXES = (
    "V3 missing or ambiguous FF01:0001 collection;",
    "V3 collection path unresolved;",
    "V3 input report 4D/64 length unproven;",
    "V3 output report 4D/64 length unproven;",
    "V3 power query write failed or short;",
    "V3 power I/O failed;",
    "no valid V3 power reply;",
)

_MCHOSE_BY_RULES = (
    (("report IDs/lengths unknown or incompatible: nothing sent",
      "single byte-array report not proven: nothing sent"), "report sizes unproven"),
    (("unrecognized wireless receiver name: nothing sent",), "receiver name unrecognized"),
    (("physical parent unresolved; uniqueness unknown: nothing sent",), "physical parent unresolved"),
    (("missing or ambiguous eligible collection: nothing sent",), "collection missing or ambiguous"),
    (("battery I/O failed; connection unknown",), "battery I/O failed"),
)

_BATTERY_HID_RULES = (
    ("report IDs/lengths unknown or incompatible: nothing sent", "report sizes unproven"),
    ("physical parent unresolved; uniqueness unknown: nothing sent", "physical parent unresolved"),
    ("missing or ambiguous eligible collection: nothing sent", "collection missing or ambiguous"),
    ("enumeration failed: nothing sent", "enumeration failed"),
    ("battery I/O failed; connection unknown", "battery I/O failed"),
    ("short/failed battery query write; no retry", "battery query write short/failed"),
    ("device asleep/offline; no new reading; connection unknown", "device asleep/offline"),
    ("invalid GLW active profile; no automatic repair", "GLW active profile invalid"),
    ("rejected GLW percentage outside 0..100", "GLW percentage out of range"),
    ("rejected input report length", "input report length rejected"),
    ("rejected battery reply", "battery reply rejected"),
    ("no valid reply within deadline/read limit; connection unknown", "no valid battery reply"),
    ("HID handle close failed", "HID handle close failed"),
)

_XIAOMI_MOUSE_RULES = (
    ("unexpected interface number; expected MI_02: nothing sent", "unexpected interface (expected MI_02)"),
    ("Xiaomi 4 Pro USB parent or path unproven: nothing sent", "USB parent or path unproven"),
) + _BATTERY_HID_RULES

_VGN_KEYBOARD_WIRED_RULES = (
    ("unlisted keyboard product name: nothing sent", "unlisted keyboard product name"),
    ("single report 04/64 not proven: nothing sent", "report 04/64 unproven"),
) + _BATTERY_HID_RULES

_DELUX_RULES = (
    ("physical parent unresolved; nothing sent", "physical parent unresolved"),
    ("report-8 input/output length unproven or incompatible: nothing sent", "report 08 lengths unproven"),
) + _BATTERY_HID_RULES

_BIGBIGWON_RULES = (
    ("ambiguous target collection: nothing sent", "collection ambiguous"),
    ("no valid BIGBIG WON power reply", "no valid battery reply"),
) + _BATTERY_HID_RULES

_BIGBIGWON_MISSING_RE = re.compile(r"^[0-9A-F]{4}:[0-9A-F]{4} unnumbered 64/65B collection missing: nothing sent$")
_BIGBIGWON_UNPROVEN_RE = re.compile(r"^[0-9A-F]{4}:[0-9A-F]{4} unnumbered 64/65B collection not proven: nothing sent\b")
_BIGBIGWON_SHORT_MODEL_RE = re.compile(r"^short model write ")
_BIGBIGWON_SHORT_WRITE_RE = re.compile(r"^short write ")
_BIGBIGWON_ENUM_RE = re.compile(r"^enumeration [0-9a-f]{4} failed: nothing sent$")

_VALKYRIE_RULES = (
    ("no eligible Valkyrie collection or HID backend; not opened; nothing sent", "collection missing or HID unavailable"),
    ("missing or ambiguous proven Feature 03 collection; not opened; nothing sent", "Feature 03 collection missing or ambiguous"),
    ("collection path/USB physical parent unresolved; not opened; nothing sent", "USB parent or path unproven"),
    ("short/failed battery read request; no retry", "battery query write short/failed"),
    ("device answered a status frame instead of the battery block; no valid battery reply; no new reading; connection unknown", "status frame received instead of battery"),
    ("no valid battery reply; no new reading; connection unknown", "no valid battery reply"),
) + _BATTERY_HID_RULES

_VALKYRIE_UNPROVEN_RE = re.compile(r"^[0-9A-F]{4}:0001 Feature 03 length unproven\b")

_AULA_KEYBOARD_RULES = (
    ("unverified AULA keyboard interface/product: nothing sent", "AULA interface/product unverified"),
    ("single unnumbered report 0/33 not proven: nothing sent", "report 0/33 unproven"),
    ("unverified AULA F108 product: nothing sent", "AULA F108 product unverified"),
    ("unverified AULA F99 product: nothing sent", "AULA F99 product unverified"),
) + _BATTERY_HID_RULES

_AM_INFINITY_97_RULES = (
    ("target USB parent unresolved; uniqueness unknown: nothing sent", "physical parent unresolved"),
    ("ambiguous target collection: nothing sent", "collection ambiguous"),
    ("product string/path unproven: nothing sent", "product or path unproven"),
    ("input queue did not drain within bounds: nothing sent", "input queue did not drain"),
    ("short/failed battery query write; no retry", "battery query write short/failed"),
    ("battery I/O failed; connection unknown", "battery I/O failed"),
    ("receiver reports no mouse; level unavailable", "receiver reports no mouse"),
    ("battery answer rejected (out of range or malformed)", "battery reply rejected"),
    ("no valid battery answer within bounds", "no valid battery reply"),
    ("enumeration failed; retaining history", "enumeration failed"),
    ("HID handle close failed", "HID handle close failed"),
)

_MCHOSE_GLW_QHW_RULES = (
    ("exact product name mismatch or missing: nothing sent", "product name mismatch"),
    ("input/output descriptor lengths unknown or incompatible: nothing sent", "report sizes unproven"),
    ("report IDs unknown, ambiguous or incompatible: nothing sent", "report IDs unproven"),
    ("missing or ambiguous eligible collection: nothing sent", "collection missing or ambiguous"),
    ("missing collection path: nothing sent", "collection path unresolved"),
    ("physical parent unresolved; collection uniqueness unknown: nothing sent", "physical parent unresolved"),
    ("enumeration failed: nothing sent", "enumeration failed"),
    ("hidapi unavailable: nothing sent", "hidapi unavailable"),
    ("battery I/O failed; no measurement, connection unknown", "battery I/O failed"),
    ("short/failed output write; no retry", "battery query write short/failed"),
    ("rejected input report length", "input report length rejected"),
    ("rejected input report ID", "input report ID rejected"),
    ("no valid reply within deadline/read limit; connection unknown", "no valid battery reply"),
    ("HID handle close failed", "HID handle close failed"),
)

_RAZER_FAILURE_RE = re.compile(
    r"razer_(?:no_reply|no_usable_interface|interfaces_cooling_down|"
    r"enumerate_failed|open_failed|send_failed|get_failed|short_reply|"
    r"busy_timeout|device_timeout_04|foreign_reply|reply_status_[0-9a-f]{2})"
)


_DARKRIM_RULES = (
    ("DARKRIM.exe running: standing aside to avoid receiver link reset", "DARKRIM.exe running; standing aside"),
    ("DARKRIM headset enumeration failed: nothing sent", "DARKRIM enumeration failed"),
    ("DARKRIM headset physical parent unproven: nothing sent", "DARKRIM physical parent unproven"),
    ("DARKRIM headset FF02:0002 MI_03 collection ambiguous: nothing sent", "DARKRIM MI_03 collection ambiguous"),
    ("DARKRIM headset report lengths unproven", "DARKRIM report lengths unproven"),
    ("DARKRIM headset open failed: nothing sent", "DARKRIM open failed"),
    ("DARKRIM headset GetBasicInfo write failed", "DARKRIM query write failed"),
    ("DARKRIM headset unlinked or asleep", "DARKRIM headset asleep or unlinked"),
    ("DARKRIM headset did not return a valid battery notice", "DARKRIM no valid battery reply"),
    ("DARKRIM headset I/O failed", "DARKRIM headset I/O failed"),
    ("DARKRIM headset handle close failed", "DARKRIM HID close failed"),
)

_BIDI_OR_CONTROL = re.compile(r"[\x00-\x1f\x7f-\x9f\u061c\u200e\u200f\u2028\u2029\u202a-\u202e\u2066-\u2069]")
_HEALTH_REPORT_UNPROVEN = re.compile(
    r"(?:(input|output|feature) )?report ([0-9A-F]{2}) (?:length )?unproven;"
)
_HEALTH_DECLARED = re.compile(r"; declared=([^;]+)")
_DESCRIPTOR_SUFFIX = re.compile(r"descriptor=([^;]+)$")
_PROOF_DECLARED_ENTRY = r"(?:out|in|feature):(?:[0-9A-F]{2}/[0-9]{1,4}|\+[0-9]{1,3}|none|unknown)"

# DESCRIPTOR_FAILURES is imported lazily, so the proof grammars that embed its
# alternation are compiled once on first use instead of being rebuilt (and
# re-hashed through re's pattern cache) for every diagnostic line.
_FA6X_UNPROVEN = None
_X23_PREFIXES = None
_X23_UNPROVEN = None


def _ensure_proof_patterns():
    global _FA6X_UNPROVEN, _X23_PREFIXES, _X23_UNPROVEN
    if _FA6X_UNPROVEN is not None:
        return
    from battery_hid import DESCRIPTOR_FAILURES
    reasons = "|".join(re.escape(reason) for reason in sorted(DESCRIPTOR_FAILURES | {"unknown"}))
    proof_optional = (r"(?:; proof=(?:caps|descriptor)|; proof=caps\+descriptor failed; descriptor=(?:"
                      + reasons + r"))?")
    proof = (r"(?:; proof=(?:caps|descriptor)|; proof=caps\+descriptor failed; descriptor=(?:"
             + reasons + r"))")
    entry = _PROOF_DECLARED_ENTRY
    _X23_PREFIXES = tuple(
        (raw_prefix, short_prefix, re.compile(re.escape(raw_prefix) + "(" + proof + ")"))
        for raw_prefix, short_prefix in _EWEADN_X23_PROOF_PREFIXES)
    _X23_UNPROVEN = re.compile(
        r"X23 Pro 32-byte input report unproven(" + proof + r")?(?:; declared=("
        + entry + r"(?:," + entry + r"){0,29}))?; not opened")
    # Publish the fast-path sentinel last: a thread that sees it non-None can
    # rely on _X23_PREFIXES and _X23_UNPROVEN already being initialized.
    _FA6X_UNPROVEN = re.compile(
        r"input report 03 length unproven" + proof_optional + r"; declared="
        + entry + r"(?:," + entry + r"){2,29}; not opened")


def _clean_diag(value):
    text = str(value).replace("\r\n", " ").replace("\r", " ").replace("\n", " ")
    return _BIDI_OR_CONTROL.sub("", text)


def reader_health_summary(value):
    """Fit the existing desktop bound; keep full details in diagnostics JSON."""
    text = _clean_diag(value)
    if len(text) <= READER_HEALTH_LIMIT:
        return text
    failure = _HEALTH_REPORT_UNPROVEN.match(text)
    declared = _HEALTH_DECLARED.search(text)
    if failure and declared:
        direction, report_id = failure.groups()
        label = {"input": "in:", "output": "out:", "feature": "feature:", None: ""}[direction]
        prefix = label + report_id + " unproven;declared="
        entries = declared.group(1).split(",")
        # Show one declaration per direction before spending space on extras.
        first = [next((item for item in entries if item.startswith(d + ":")), None)
                 for d in ("out", "in", "feature")]
        entries = [item for item in first if item is not None] + [item for item in entries if item not in first]
        for count in range(len(entries), -1, -1):
            summary = prefix + ",".join(entries[:count] + (["..."] if count < len(entries) else []))
            if len(summary) <= READER_HEALTH_LIMIT:
                return summary
    # Retain whole reason clauses, never half a word or report declaration.
    trimmed = text[:-len(": nothing sent")].rstrip() if text.endswith(": nothing sent") else text
    if trimmed.strip() and len(trimmed) <= READER_HEALTH_LIMIT:
        return trimmed
    clauses = [c for c in trimmed.split("; ") if c.strip()]
    for count in range(len(clauses), 0, -1):
        summary = "; ".join(clauses[:count] + (["..."] if count < len(clauses) else []))
        if len(summary) <= READER_HEALTH_LIMIT:
            return summary
    return "reader unavailable; details in engine JSON"


def fa6x_diagnostic_summary(line):
    """Accept only fixed FA6x reasons and the bounded numeric proof grammar."""
    if not isinstance(line, str) or len(line) > READER_DIAGNOSTIC_LIMIT:
        return None
    if line in FA6X_DIAGNOSTICS:
        return FA6X_DIAGNOSTICS[line]
    _ensure_proof_patterns()
    if _FA6X_UNPROVEN.fullmatch(line) is None:
        return None
    return reader_health_summary(line)


def eweadn_x23_diagnostic_summary(line):
    """Accept only fixed X23 Pro reasons and bounded proof/declared suffixes (<= 48 chars)."""
    if not isinstance(line, str) or len(line) > READER_DIAGNOSTIC_LIMIT:
        return None
    if line in EWEADN_X23_DIAGNOSTICS:
        return EWEADN_X23_DIAGNOSTICS[line]
    _ensure_proof_patterns()
    for raw_prefix, short_prefix, pattern in _X23_PREFIXES:
        if line == raw_prefix:
            return short_prefix
        matched = pattern.fullmatch(line)
        if matched is not None:
            candidate = short_prefix + matched.group(1)
            return candidate if len(candidate) <= READER_HEALTH_LIMIT else short_prefix
    unproven = _X23_UNPROVEN.fullmatch(line)
    if unproven is not None:
        proof_part, declared = unproven.group(1) or "", unproven.group(2) or ""
        if declared:
            in_items = [item for item in declared.split(",") if item.startswith("in:")]
            if in_items and in_items != ["in:unknown"]:
                prefix = "X23 "
                for count in range(len(in_items), 0, -1):
                    cand = prefix + ",".join(in_items[:count])
                    if len(cand) <= READER_HEALTH_LIMIT:
                        return cand
        desc_match = _DESCRIPTOR_SUFFIX.search(proof_part)
        if desc_match:
            cand = "X23 desc: " + desc_match.group(1)
            if len(cand) <= READER_HEALTH_LIMIT:
                return cand
        return "X23 32B input report unproven"
    return None


def filter_provider_diagnostics(name, lines):
    """Filter raw diagnostics collected from a provider before returning over IPC."""
    if name in _STATUS_QUERY_REASONS:
        # Fixed reasons only; a proof summary appended to a fixed reason is dropped.
        allowed = _STATUS_QUERY_REASONS[name]
        lines = [next((reason for reason in allowed if line.startswith(reason)), None)
                 for line in lines if isinstance(line, str)]
        lines = list(dict.fromkeys(line for line in lines if line))
    elif name == "zhuaudio":
        lines = [line for line in lines if isinstance(line, str) and line in ZHUAUDIO_DIAGNOSTICS]
    elif name == "cherry":
        lines = [reason for line in lines if isinstance(line, str)
                 for reason in CHERRY_DIAGNOSTICS if line == reason or line.startswith(reason + ";")]
    elif name == "fa6x_passive":
        lines = [line for line in lines if fa6x_diagnostic_summary(line) is not None]
    elif name == "eweadn_x23":
        lines = [line for line in lines if eweadn_x23_diagnostic_summary(line) is not None]
    elif name == "lingbao":
        lines = [line for line in lines if isinstance(line, str) and line in LINGBAO_DIAGNOSTICS]
    elif name == "asus_omni":
        lines = [line for line in lines if isinstance(line, str) and line in ASUS_OMNI_DIAGNOSTICS]
    elif name == "hyperx_flight2":
        lines = [line for line in lines if isinstance(line, str) and line in HYPERX_FLIGHT2_DIAGNOSTICS]
    elif name == "darkrim_headset":
        lines = [line for line in lines if isinstance(line, str)
                 and any(line == prefix or line.startswith(prefix) for prefix, _ in _DARKRIM_RULES)]
    elif name == "mchose_headset":
        for reason in _MCHOSE_HEADSET_REASONS:
            if any(isinstance(line, str) and line.strip() == reason for line in lines):
                return [reason]
        return []
    return lines if len(lines) <= 16 else lines[:6] + lines[-10:]


_FAMILIES_SELECT_RE = re.compile(
    r"^([a-z0-9_]{1,28}): (\d+) candidate collection\(s\), (\d+) with report proof; nothing sent$"
)
_FAMILIES_OUTCOME_RE = re.compile(
    r"^([a-z0-9_]{1,28})\.[a-z0-9_-]{1,32}: (silent|asleep|rejected|anomaly|throttled)\b"
)
_FAMILIES_FIXED_RE = re.compile(
    r"^([a-z0-9_]{1,28}): (open failed; nothing sent|no read left to try for this device; nothing sent|"
    r"vendor software running.*)$"
)


def _project_families_summary(diagnostics: list) -> str:
    """Project a bounded, path-free diagnostic summary for declarative families."""
    for line in diagnostics:
        if not isinstance(line, str):
            continue
        m = _FAMILIES_SELECT_RE.fullmatch(line)
        if m:
            fid, proved = m.group(1), int(m.group(3))
            reason = "proof unproven" if proved == 0 else "ambiguous"
            return reader_health_summary(f"{fid}: {reason}")
        m = _FAMILIES_OUTCOME_RE.match(line)
        if m:
            return reader_health_summary(f"{m.group(1)}: {m.group(2)}")
        m = _FAMILIES_FIXED_RE.fullmatch(line)
        if m:
            fid, tail = m.group(1), m.group(2)
            if tail.startswith("open failed"):
                return reader_health_summary(f"{fid}: open failed")
            if tail.startswith("no read left"):
                return reader_health_summary(f"{fid}: reads exhausted")
            return reader_health_summary(f"{fid}: vendor app running")
    return ""


def _match_prefix_rules(diagnostics, rules):
    for message, summary in rules:
        if any(line == message or line.startswith(message + ";")
               for line in diagnostics if isinstance(line, str)):
            return summary
    return None


def apply_reader_diagnostics(health_entry, name, measured, diagnostics, statuses, failure_code=""):
    """Populate bounded diagnostics and safe diagnosticSummary on a ReaderHealth entry."""
    if isinstance(diagnostics, (list, tuple)):
        if name in _STATUS_QUERY_REASONS:
            diagnostics = filter_provider_diagnostics(name, diagnostics)
        if name == "zhuaudio":
            diagnostics = [line for line in diagnostics if isinstance(line, str) and line in ZHUAUDIO_DIAGNOSTICS]
            if not measured and diagnostics:
                health_entry["diagnosticSummary"] = diagnostics[0]
        elif name == "cherry":
            diagnostics = [reason for line in diagnostics if isinstance(line, str)
                           for reason in CHERRY_DIAGNOSTICS if line == reason or line.startswith(reason + ";")]
            if not measured:
                for reason, summary in CHERRY_DIAGNOSTICS.items():
                    if reason in diagnostics:
                        health_entry["diagnosticSummary"] = summary
                        break
        elif name == "fa6x_passive":
            diagnostics = [line for line in diagnostics if fa6x_diagnostic_summary(line) is not None]
            if not measured and diagnostics:
                health_entry["diagnosticSummary"] = fa6x_diagnostic_summary(diagnostics[0])
        elif name == "eweadn_x23":
            diagnostics = [line for line in diagnostics if eweadn_x23_diagnostic_summary(line) is not None]
            if not measured and diagnostics:
                health_entry["diagnosticSummary"] = eweadn_x23_diagnostic_summary(diagnostics[0])
        elif name == "lingbao":
            diagnostics = [line for line in diagnostics if isinstance(line, str) and line in LINGBAO_DIAGNOSTICS]
            if not measured:
                for reason, summary in LINGBAO_DIAGNOSTICS.items():
                    if reason in diagnostics:
                        health_entry["diagnosticSummary"] = summary
                        break
            elif "HID handle close failed" in diagnostics:
                health_entry["diagnosticSummary"] = LINGBAO_DIAGNOSTICS["HID handle close failed"]
        elif name == "asus_omni":
            diagnostics = [line for line in diagnostics if isinstance(line, str) and line in ASUS_OMNI_DIAGNOSTICS]
            if diagnostics and not measured:
                health_entry["diagnosticSummary"] = ASUS_OMNI_DIAGNOSTICS[diagnostics[0]]
        elif name == "hyperx_flight2":
            diagnostics = [line for line in diagnostics if isinstance(line, str) and line in HYPERX_FLIGHT2_DIAGNOSTICS]
            if diagnostics and not measured:
                health_entry["diagnosticSummary"] = HYPERX_FLIGHT2_DIAGNOSTICS[diagnostics[0]]
        elif name == "darkrim_headset":
            diagnostics = filter_provider_diagnostics("darkrim_headset", diagnostics)
            if not measured and diagnostics:
                for prefix, summary in _DARKRIM_RULES:
                    if any(line == prefix or line.startswith(prefix) for line in diagnostics):
                        health_entry["diagnosticSummary"] = summary
                        break
        elif name == "mchose_headset":
            diagnostics = filter_provider_diagnostics("mchose_headset", diagnostics)
            if diagnostics and not measured:
                health_entry["diagnosticSummary"] = diagnostics[0]

        health_entry["diagnostics"] = [
            _clean_diag(line)[:READER_DIAGNOSTIC_LIMIT]
            for line in diagnostics[-16:]
            if isinstance(line, str)
        ]

        if name == "mchose":
            if not measured:
                for line in diagnostics:
                    if isinstance(line, str) and line.startswith(_MCHOSE_V3_PREFIXES):
                        if "; declared=" in line and line.startswith("V3 "):
                            compact = line[len("V3 "):].replace(
                                " report 4D/64 length unproven;", " report 4D length unproven;", 1)
                            health_entry["diagnosticSummary"] = reader_health_summary(compact)
                        else:
                            health_entry["diagnosticSummary"] = reader_health_summary(line.split(";", 1)[0])
                        break
                    if isinstance(line, str) and (
                            (line.startswith("K7ULTRA ") and line != "K7ULTRA stable_reply_C_pending_hardware")
                            or (line.startswith("A5ULTRA ") and line != "A5ULTRA stable_reply_C_pending_hardware")):
                        health_entry["diagnosticSummary"] = reader_health_summary(line)
                        break
            if "diagnosticSummary" not in health_entry:
                for line in diagnostics:
                    if isinstance(line, str) and line in A5V2_FAILURE_REASONS:
                        health_entry["diagnosticSummary"] = line
                        break
            if "diagnosticSummary" not in health_entry and not measured:
                for line in diagnostics:
                    if not isinstance(line, str):
                        continue
                    stripped = line.strip()
                    if stripped.startswith("M HUB running; stepping aside"):
                        health_entry["diagnosticSummary"] = "M HUB running; stepping aside"
                        break
                    if stripped == "open failed on report 0x11":
                        health_entry["diagnosticSummary"] = stripped
                        break
                    if stripped.startswith("no fresh reply to 0x06 on report 0x11"):
                        health_entry["diagnosticSummary"] = reader_health_summary(stripped)
                        break
        elif name == "families" and not measured:
            summary = _project_families_summary(diagnostics)
            if summary:
                health_entry["diagnosticSummary"] = summary
        elif name == "pulsar":
            has_fresh = any(
                getattr(s, "online", False) and not getattr(s, "cached", False) and getattr(s, "level", None) is not None
                for s in (statuses or ())
            )
            if not (measured and (has_fresh or not statuses)):
                for line in reversed(diagnostics):
                    if isinstance(line, str) and line != "valid battery reply":
                        summary = reader_health_summary(line)
                        if summary:
                            health_entry["diagnosticSummary"] = summary
                            break
        elif name in FIXED_FIRST_DIAGNOSTIC_PROVIDERS and not measured and diagnostics:
            first = next((line for line in diagnostics if isinstance(line, str) and _clean_diag(line)), None)
            if first is not None:
                health_entry["diagnosticSummary"] = reader_health_summary(first)
        elif name == "mchose_by_keyboard" and not measured:
            for messages, summary in _MCHOSE_BY_RULES:
                if any(line == message or line.startswith(message + ";")
                       for message in messages for line in diagnostics if isinstance(line, str)):
                    health_entry["diagnosticSummary"] = summary
                    break
        elif name in ("atk_headset", "vgn_kc2", "mchose_k99v3", "vgn_keyboard") and not measured:
            summary = _match_prefix_rules(diagnostics, _BATTERY_HID_RULES)
            if summary:
                health_entry["diagnosticSummary"] = summary
        elif name == "xiaomi_mouse" and not measured:
            summary = _match_prefix_rules(diagnostics, _XIAOMI_MOUSE_RULES)
            if summary:
                health_entry["diagnosticSummary"] = summary
        elif name == "vgn_keyboard_wired" and not measured:
            summary = _match_prefix_rules(diagnostics, _VGN_KEYBOARD_WIRED_RULES)
            if summary:
                health_entry["diagnosticSummary"] = summary
        elif name == "delux" and not measured:
            summary = _match_prefix_rules(diagnostics, _DELUX_RULES)
            if summary:
                health_entry["diagnosticSummary"] = summary
        elif name == "bigbigwon" and not measured:
            summary = _match_prefix_rules(diagnostics, _BIGBIGWON_RULES)
            if not summary:
                for line in diagnostics:
                    if not isinstance(line, str):
                        continue
                    if _BIGBIGWON_MISSING_RE.match(line):
                        summary = "collection missing"
                        break
                    if _BIGBIGWON_UNPROVEN_RE.match(line):
                        summary = "report sizes unproven"
                        break
                    if _BIGBIGWON_SHORT_MODEL_RE.match(line):
                        summary = "model query write short/failed"
                        break
                    if _BIGBIGWON_SHORT_WRITE_RE.match(line):
                        summary = "battery query write short/failed"
                        break
                    if _BIGBIGWON_ENUM_RE.match(line):
                        summary = "enumeration failed"
                        break
            if summary:
                health_entry["diagnosticSummary"] = summary
        elif name == "valkyrie" and not measured:
            summary = _match_prefix_rules(diagnostics, _VALKYRIE_RULES)
            if not summary:
                for line in diagnostics:
                    if isinstance(line, str) and _VALKYRIE_UNPROVEN_RE.match(line):
                        summary = "Feature 03 length unproven"
                        break
            if summary:
                health_entry["diagnosticSummary"] = summary
        elif name == "aula_keyboard" and not measured:
            summary = _match_prefix_rules(diagnostics, _AULA_KEYBOARD_RULES)
            if summary:
                health_entry["diagnosticSummary"] = summary
        elif name == "am_infinity_97" and not measured:
            for line in diagnostics:
                if not isinstance(line, str):
                    continue
                if line.startswith("numbered OUT 6 / IN 7 report (62 bytes) unproven: nothing sent"):
                    if "; declared=" in line:
                        declared = line[line.index("; declared="):]
                        health_entry["diagnosticSummary"] = reader_health_summary(
                            "report 06 unproven" + declared)
                    else:
                        health_entry["diagnosticSummary"] = "report sizes unproven"
                    break
            else:
                for message, summary in _AM_INFINITY_97_RULES:
                    if any(line == message or line.startswith(message + ";")
                           for line in diagnostics if isinstance(line, str)):
                        if message == "no valid battery answer within bounds":
                            matched = next(
                                line for line in diagnostics
                                if isinstance(line, str) and (line == message or line.startswith(message + ";"))
                            )
                            if matched.startswith(message + "; seen="):
                                summary = reader_health_summary(
                                    "no valid battery reply" + matched[len(message):]
                                )
                        health_entry["diagnosticSummary"] = summary
                        break
        elif name in ("mchose_glw_keyboard", "mchose_qhw_keyboard") and not measured:
            summary = _match_prefix_rules(diagnostics, _MCHOSE_GLW_QHW_RULES)
            if summary:
                health_entry["diagnosticSummary"] = summary

    if (name == "razer" and not any(s.online for s in statuses)
            and isinstance(failure_code, str)
            and _RAZER_FAILURE_RE.fullmatch(failure_code)):
        health_entry["errorCode"] = failure_code

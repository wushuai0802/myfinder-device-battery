"""Offline check of one declarative device family against captured reply frames.

    python tools/agent-kit/simulate_family.py <family.json> --sample-hex "05 A1 .."
        [--vid XXXX --pid YYYY --usage-page XXXX --usage XXXX --input-len N --feature-len N --probe]

The family goes through the same parser (engine/families/spec.py), contribution rules
(tools/validate_community_contributions.py) and reply decoder (engine/families/runner.py)
as in the app. Nothing here opens a device or sends anything.

Frames are written as hidapi returns them: input reports with report ID 0 have no ID
byte, all other reports start with their ID.

Exit code: 0 everything passed, 1 something failed, 2 wrong command line.
"""
from __future__ import annotations

import argparse
import json
import re
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
for _entry in (ROOT / "tools", ROOT / "engine"):
    _resolved = str(_entry.resolve())
    if _resolved in sys.path:
        sys.path.remove(_resolved)
    sys.path.insert(0, _resolved)

import families as family_registry  # noqa: E402
from families import runner, spec  # noqa: E402

try:
    import validate_community_contributions as community
except ImportError:  # a copied kit without the repository tools
    community = None

ACCEPTED = ("reading", "asleep")
UNAUDITED_FRAME = "active HID query/wake-up frame"


def _word(text: str) -> int:
    if re.fullmatch(r"(?:0[xX])?[0-9A-Fa-f]{1,4}", text) is None:
        raise argparse.ArgumentTypeError(f"hex number up to FFFF expected, got {text!r}")
    return int(text, 16)


def _length(text: str) -> int:
    value = int(text) if text.isdecimal() else 0
    if not 1 <= value <= spec.MAX_REPORT:
        raise argparse.ArgumentTypeError(f"report length 1..{spec.MAX_REPORT} expected, got {text!r}")
    return value


def _frame(text: str) -> bytes:
    compact = re.sub(r"0[xX]|[\s,:-]", "", text)
    if not compact or re.fullmatch(r"(?:[0-9A-Fa-f]{2})+", compact) is None:
        raise argparse.ArgumentTypeError(f"hex bytes expected, got {text!r}")
    return bytes.fromhex(compact)


def load_family(path: Path):
    """(family, excluded product IDs, notes). Raises SpecError with the reason."""
    try:
        document = family_registry._read_family_json(path)
    except (OSError, UnicodeError, ValueError) as error:
        raise spec.SpecError(f"cannot read JSON: {error}") from None
    notes = []
    local_exclusions = ()
    # An engine without excludeProductIds support would refuse the field; check it here instead.
    if (isinstance(document, dict) and "excludeProductIds" in document
            and "exclude_product_ids" not in spec.Family.__dataclass_fields__):
        document = dict(document)
        raw = document.pop("excludeProductIds")
        if not isinstance(raw, list):
            raise spec.SpecError("family.excludeProductIds: list expected")
        local_exclusions = tuple(spec._word(v, f"family.excludeProductIds[{i}]") for i, v in enumerate(raw))
        notes.append("this engine version does not know excludeProductIds yet; it was checked by the simulator only")
    family = spec.parse_family(document)
    excluded = tuple(getattr(family, "exclude_product_ids", ())) or local_exclusions
    listed = sorted({d.product_id for d in family.devices} & set(excluded))
    if listed:
        raise spec.SpecError("family.excludeProductIds: listed device is excluded: "
                             + ", ".join(f"{pid:04X}" for pid in listed))
    return family, excluded, notes, document


def _cross_family_arbitration(family) -> tuple[frozenset[tuple[int, int]], frozenset[tuple[int, int]]]:
    """(listed exact pairs, excluded bootloader/IAP/DFU pairs) across builtin families + candidate."""
    others = [other for other in family_registry.builtin_families().values() if other.id != family.id]
    current = others + [family]
    arbitrate = getattr(family_registry, "_arbitration", None)
    if arbitrate is not None:
        return arbitrate(current)
    listed, excluded = set(), set()
    for item in current:
        listed.update((d.vendor_id, d.product_id) for d in item.devices)
        for vid in item.vendor_ids:
            excluded.update((vid, pid) for pid in getattr(item, "exclude_product_ids", ()))
    return frozenset(listed), frozenset(excluded)


def contribution_findings(family, document) -> tuple[list[str], list[str]]:
    """(errors, notes) from the repository's contribution rules."""
    errors, notes = [], []
    if community is None:
        notes.append("tools/validate_community_contributions.py not found; contribution rules were not checked")
    else:
        with tempfile.TemporaryDirectory() as folder:
            (Path(folder) / f"{family.id}.json").write_text(json.dumps(document), encoding="utf-8")
            _, found = community.validate_families_dir(Path(folder))
        for message in found:
            if UNAUDITED_FRAME in message:
                notes.append("this family sends query bytes; a maintainer must audit them before it can be merged")
            else:
                errors.append(message)
    builtins = [other for other in family_registry.builtin_families().values() if other.id != family.id]
    mine = {(d.vendor_id, d.product_id, (d.product_string or "").casefold()) for d in family.devices}
    builtin_excluded = {
        (vid, pid)
        for other in builtins
        for vid in other.vendor_ids
        for pid in getattr(other, "exclude_product_ids", ())
    }
    for other in builtins:
        for d in other.devices:
            if (d.vendor_id, d.product_id, (d.product_string or "").casefold()) in mine:
                errors.append(f"{d.vendor_id:04X}:{d.product_id:04X} is already read by family {other.id}")
    for d in family.devices:
        if (d.vendor_id, d.product_id) in builtin_excluded:
            errors.append(f"{d.vendor_id:04X}:{d.product_id:04X} is excluded as bootloader/IAP/DFU by a builtin family")
    if family.probe:
        notes.append("probeVendorIds is stage-2 whole-vendor probing (disabled by default; community families should list exact devices)")
    if family.id.startswith("example_"):
        notes.append("template placeholders are still in place; replace them with evidence from the real device")
    return errors, notes


def descriptor_errors(family, excluded, args, notes: list[str] | None = None) -> list[str]:
    """Why this enumerated collection would not be read. Mirrors spec.Family.device_for & two-stage probe arbitration."""
    errors = []
    probe_on = bool(getattr(args, "probe", False))
    if args.pid is not None:
        listed_pairs, arbitrated_excluded = _cross_family_arbitration(family)
        pair = (args.vid, args.pid)
        own_listed = {(d.vendor_id, d.product_id) for d in family.devices}
        if args.pid in excluded or pair in arbitrated_excluded:
            errors.append(f"product ID {args.pid:04X} is excluded (bootloader/IAP/DFU); never opened")
        else:
            # Stage 1: exact VID:PID (+ optional productString) never depends on probing.
            exact = family.device_for(args.vid, args.pid, args.product_string, probe=False)
            if exact is None:
                if pair in own_listed:
                    # spec.py stage-1 gate: an exact pair whose productString fails never falls back to stage-2 probing.
                    wanted = {d.product_string for d in family.devices
                              if (d.vendor_id, d.product_id) == pair and d.product_string}
                    errors.append(f"{args.vid:04X}:{args.pid:04X} needs product string {sorted(wanted)}" if wanted
                                  else f"{args.vid:04X}:{args.pid:04X} is not listed")
                elif family.probe and args.vid in family.probe_vendor_ids:
                    # Stage 2: whole-vendor probe yields to any family's exact device or probe_exclude_pairs,
                    # and stays inert unless probing (--probe) is enabled.
                    probe_excluded = getattr(family, "probe_exclude_pairs", frozenset())
                    if pair in listed_pairs or pair in probe_excluded:
                        errors.append(f"{args.vid:04X}:{args.pid:04X} yields to an exact listed device; stage-2 vendor probe never claims it")
                    elif not probe_on:
                        errors.append(f"{args.vid:04X}:{args.pid:04X} is not in devices (stage-2 probeVendorIds is disabled without --probe)")
                    else:
                        probe_fn = getattr(family_registry, "probe_device_for", None)
                        matched = (probe_fn(family, {"vendor_id": args.vid, "product_id": args.pid,
                                                     "product_string": args.product_string},
                                            True, listed_pairs, arbitrated_excluded)
                                   if probe_fn is not None
                                   else family.device_for(args.vid, args.pid, args.product_string, probe=True))
                        if matched is None:
                            errors.append(f"{args.vid:04X}:{args.pid:04X} was rejected by stage-2 probe arbitration")
                        elif notes is not None:
                            notes.append(f"{args.vid:04X}:{args.pid:04X} matched via stage-2 probeVendorIds (--probe)")
                else:
                    errors.append(f"{args.vid:04X}:{args.pid:04X} is not listed")
    if args.usage_page is not None:
        if (args.usage_page, args.usage) not in family.collections:
            errors.append(f"collection {args.usage_page:04X}:{args.usage:04X} is not listed")
        else:
            port_matches = getattr(family, "port_matches", None)
            if port_matches is not None and getattr(family, "pins_ports", False):
                if not port_matches({"usage_page": args.usage_page, "usage": args.usage,
                                     "input_report_length": args.input_len, "feature_report_length": args.feature_len}):
                    errors.append("pinned collection report length not proven")
    if args.interface is not None and family.interface is not None and args.interface != family.interface:
        errors.append(f"interface {args.interface} differs from {family.interface}")
    for name, actual, report in (("input", args.input_len, family.input_report),
                                 ("output", args.output_len, family.output_report),
                                 ("feature", args.feature_len, family.feature_report)):
        if actual is not None and report is not None and actual != report.length:
            errors.append(f"{name} report length {actual} differs from {report.length}")
    return errors


def decode(family, read, frame: bytes) -> runner.Outcome:
    report = family.feature_report if read.transport in ("feature", "featureGet") else family.input_report
    longest = report.length - (report is family.input_report and report.report_id == 0)
    if len(frame) > longest:
        return runner.Outcome("rejected", note=f"frame has {len(frame)} bytes, the report only {longest}")
    if read.transport in ("output", "feature"):
        sent = family.output_report if read.transport == "output" else family.feature_report
        echo = runner._padded(read.request, sent.length)
        if read.transport == "output":
            echo = runner._echo(echo, family.input_report.report_id)
        if frame[:len(echo)] == echo[:len(frame)]:
            return runner.Outcome("rejected", note="this is the request read back, not an answer")
    return runner.parse(read.reply, frame)


def simulate(args) -> dict:
    result = {"ok": False, "family": None, "errors": [], "notes": [], "descriptor": None, "samples": []}
    try:
        family, excluded, notes, document = load_family(args.family)
    except spec.SpecError as error:
        result["errors"].append(str(error))
        return result
    result["family"] = family.id
    errors, more = contribution_findings(family, document)
    result["errors"] += errors
    result["notes"] += notes + more

    if any(v is not None for v in (args.vid, args.usage_page, args.interface, args.input_len, args.output_len, args.feature_len)):
        problems = descriptor_errors(family, excluded, args, result["notes"])
        result["descriptor"] = {"ok": not problems, "problems": problems}

    reads = [r for r in family.reads if args.read in (None, r.name)]
    if not reads:
        result["errors"].append(f"no read named {args.read!r}; available: {[r.name for r in family.reads]}")
    for frame in args.sample_hex:
        attempts = [(read, decode(family, read, frame)) for read in reads]
        # With several reads, show the one that accepts the frame.
        attempts.sort(key=lambda item: item[1].kind not in ACCEPTED)
        if not attempts:
            continue
        read, outcome = attempts[0]
        result["samples"].append({
            "ok": outcome.kind in ACCEPTED, "bytes": len(frame), "read": read.name, "result": outcome.kind,
            "percent": outcome.level, "charging": outcome.charging if outcome.charging_known else None,
            "reason": outcome.note or None})
    if not args.sample_hex:
        result["notes"].append("no --sample-hex given; reply decoding was not checked")
    result["ok"] = (not result["errors"] and all(s["ok"] for s in result["samples"])
                    and (result["descriptor"] is None or result["descriptor"]["ok"]))
    return result


def print_readable(result: dict) -> None:
    print(f"family: {result['family'] or 'invalid'}")
    for error in result["errors"]:
        print(f"  FAIL {error}")
    if result["descriptor"] is not None:
        for problem in result["descriptor"]["problems"]:
            print(f"  FAIL descriptor: {problem}")
        if result["descriptor"]["ok"]:
            print("  PASS descriptor")
    for index, sample in enumerate(result["samples"], 1):
        detail = sample["reason"] or ""
        if sample["result"] == "reading":
            charging = {True: "yes", False: "no", None: "unknown"}[sample["charging"]]
            detail = f"{sample['percent']}%, charging: {charging}"
        print(f"  {'PASS' if sample['ok'] else 'FAIL'} sample {index} [{sample['read']}] {sample['result']}: {detail}")
    for note in result["notes"]:
        print(f"  NOTE {note}")
    print("RESULT: " + ("PASS" if result["ok"] else "FAIL"))


def main(argv=None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("family", type=Path, help="family JSON file")
    parser.add_argument("--sample-hex", type=_frame, action="append", default=[], help="one captured reply frame; repeatable")
    parser.add_argument("--read", help="only try the read with this name")
    parser.add_argument("--vid", type=_word)
    parser.add_argument("--pid", type=_word)
    parser.add_argument("--product-string")
    parser.add_argument("--interface", type=int)
    parser.add_argument("--usage-page", type=_word)
    parser.add_argument("--usage", type=_word)
    parser.add_argument("--input-len", type=_length, help="input report bytes including the report ID byte")
    parser.add_argument("--output-len", type=_length)
    parser.add_argument("--feature-len", type=_length)
    parser.add_argument("--probe", action="store_true", help="enable stage-2 probeVendorIds matching (off by default)")
    parser.add_argument("--json", action="store_true", help="print the result as JSON")
    args = parser.parse_args(argv)
    if (args.vid is None) != (args.pid is None):
        parser.error("--vid and --pid belong together")
    if (args.usage_page is None) != (args.usage is None):
        parser.error("--usage-page and --usage belong together")
    if args.product_string is not None and args.vid is None:
        parser.error("--product-string needs --vid and --pid")
    result = simulate(args)
    if args.json:
        print(json.dumps(result, ensure_ascii=False, indent=2))
    else:
        print_readable(result)
    return 0 if result["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())

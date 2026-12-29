"""Read-only L98 evidence, not a battery provider. No raw frames or device paths in output."""
from __future__ import annotations

import argparse
from contextlib import ExitStack
from dataclasses import dataclass
import json
import os
from pathlib import Path
import sys
import time

if __name__ == "__main__":
    sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "engine"))

import hid_guard
import hid_inventory


@dataclass(frozen=True)
class Channel:
    pid: str
    product: str
    version: str
    mi: str
    col: str | None
    usage: str
    report_id: int
    lengths: tuple[int, int, int]  # Windows Input / Output / Feature, including ID

    def matches(self, row):
        if row.get("errors") != [] or row.get("product") != self.product:
            return False
        if (row.get("version"), row.get("usagePage"), row.get("usage")) != (
                self.version, "FF01", self.usage):
            return False
        kinds = hid_inventory.REPORT_TYPES
        if tuple(row.get(k + "ReportByteLength") for k in kinds) != self.lengths:
            return False
        expected = [(k.lower(), f"{self.report_id:02X}", n)
                    for k, n in zip(kinds, self.lengths) if n]
        actual = [(r.get("type"), r.get("reportId"), r.get("reportByteLength"))
                  for r in row.get("reports", [])]
        return actual == expected


USB = Channel("484A", "USB Gaming Keyboard", "0110", "01", "07", "0001", 7, (0, 8, 8))
STATUS = Channel("7FFF", "2.4G Wireless Device", "0000", "01", "04", "FF01", 6, (4, 0, 0))
DATA = Channel("7FFF", "2.4G Wireless Device", "0000", "02", None, "0001", 0, (65, 65, 0))


class Unproven(ValueError):
    """Fixed diagnostic codes only; never include OS error text or identifiers."""


def select(api, channels):
    # Reject duplicate receivers before opening either endpoint. A matching PID
    # (also used by AULA) or a 65-byte report alone is insufficient.
    selected = {}
    for path in api.paths():
        fields = hid_inventory.path_fields(path)
        for ch in channels:
            if (fields["vid"], fields["pid"], fields["mi"], fields["col"]) != (
                    "1A2C", ch.pid, ch.mi, ch.col):
                continue
            if ch in selected:
                raise Unproven("ambiguous")
            if not ch.matches(api.describe(path, fields)):
                raise Unproven("descriptor_mismatch")
            selected[ch] = os.fsencode(path)
    if len(selected) != len(channels):
        raise Unproven("incomplete" if selected else "not_present")
    return selected


def summarize(ch, frame, reference):
    # hidapi strips only the leading zero ID from unnumbered input reports.
    length = ch.lengths[2] if ch == USB else ch.lengths[0] - int(ch.report_id == 0)
    if not frame or len(frame) != length or (ch.report_id and frame[0] != ch.report_id):
        raise Unproven("unexpected_report")
    if ch == STATUS:  # Vendor button array: count only, do not retain button values.
        return "button_array", set()
    start = int(ch.report_id != 0)
    if not any(frame[start:]):
        return "zero_payload", set()
    return "nonzero_payload", {i for i in range(start, length) if frame[i] == reference}


def reports(devices, seconds, clock):
    if USB in devices:
        # Exactly one descriptor-backed GET. No SET, prelude or retry.
        yield USB, devices[USB].get_feature_report(USB.report_id, USB.lengths[2])
        return
    deadline = clock() + seconds
    while True:
        for ch, dev in devices.items():
            remaining = deadline - clock()
            if remaining <= 0:
                return
            frame = dev.read(ch.lengths[0], max(1, min(50, int(remaining * 1000))))
            if frame:
                yield ch, frame


def sample(api, *, seconds, reference=None, clock=time.monotonic):
    channels = (USB,) if seconds is None else (STATUS, DATA)
    paths = select(api, channels)
    result = {ch.mi: {"reports": 0} for ch in channels}
    offsets = None
    with ExitStack() as stack:
        devices = {}
        for ch in channels:
            path = paths[ch]
            dev = stack.enter_context(hid_guard.open_device("langtu_l98_evidence", allowed_paths=[path]))
            dev.open_path(path)
            if (dev.get_product_string() or "").strip() != ch.product:
                raise Unproven("product_changed")
            devices[ch] = dev

        for ch, frame in reports(devices, seconds, clock):
            kind, matches = summarize(ch, frame, reference)
            counts = result[ch.mi]
            counts["reports"] += 1
            counts[kind] = counts.get(kind, 0) + 1
            if reference is not None and kind == "nonzero_payload":
                offsets = matches if offsets is None else offsets & matches
                counts["common_reference_offsets"] = sorted(offsets)
    # A disappearing interface is not a successful sample, even after an empty GET.
    if select(api, channels) != paths:
        raise Unproven("device_changed")
    return result


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--usb-get", action="store_true", help="One USB Feature GET (07, 8 bytes)")
    mode.add_argument("--receiver", type=int, metavar="SECONDS", help="Passive 2.4 GHz listen (1-180 s)")
    parser.add_argument("--reference", type=int, help="Independent simultaneous level, 1-100; never inferred")
    args = parser.parse_args(argv)
    if args.receiver is not None and not 1 <= args.receiver <= 180:
        parser.error("--receiver must be between 1 and 180 seconds")
    if args.reference is not None and not 1 <= args.reference <= 100:
        parser.error("--reference must be between 1 and 100")
    if os.name != "nt":
        parser.error("Windows HID required")
    try:
        data = sample(hid_inventory.WindowsInventory(), seconds=args.receiver, reference=args.reference)
    except Unproven as exc:
        parser.exit(1, f"No reading: {exc}\n")
    except (OSError, RuntimeError, ValueError, ImportError):
        parser.exit(1, "No reading: HID unavailable or disconnected\n")
    print(json.dumps({"transport": "usb" if args.usb_get else "receiver", "interfaces": data,
                      "battery": None, "charging": None}))


if __name__ == "__main__":
    main()

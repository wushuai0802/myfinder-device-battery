"""Offline unit tests for Rapoo V700DIY-98 Long Battery Edition (24AE:1924 / 4824)."""
from __future__ import annotations

from contextlib import contextmanager
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import hid_guard
from providers import rapoo as R
from providers import rapoo_mt560 as MT560
import server
from test_rapoo import PassiveBus
# CI uses python -I and omits the repository root from sys.path.
sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
try:
    from tools.check_code_hygiene import check_provider_ast_guards
finally:
    sys.path.pop(0)


def kb_descriptor(
    pid=0x1924,
    usage_page=0xFF00,
    usage=0x0002,
    physical=None,
    path=None,
    **changes,
):
    phys = physical if physical is not None else rf"pnp:usb\vid_24ae&pid_{pid:04x}\kbd1"
    col_path = (
        path
        if path is not None
        else rf"\\?\hid#vid_24ae&pid_{pid:04x}&mi_02#{usage_page:04x}_{usage:04x}".encode()
    )
    info = {
        "vendor_id": 0x24AE,
        "product_id": pid,
        "product_string": "Rapoo 2.4G Wireless Device" if pid == 0x1924 else "Rapoo Gaming Keyboard",
        "interface_number": 2,
        "physical_id": phys,
        "path": col_path,
        "usage_page": usage_page,
        "usage": usage,
        "input_report_length": 12,
        "input_report_sizes": {"189": 12},
    }
    info.update(changes)
    return info


_DEFAULT_SIZES = object()


def full_v700_inventory(pid=0x1924, physical=None, bd_usage=0x0002, extra_sizes=_DEFAULT_SIZES):
    """Realistic Windows HID inventory matching #399/#416/#679/#809/#1392."""
    phys = physical if physical is not None else rf"pnp:usb\vid_24ae&pid_{pid:04x}\kbd1"
    other_usage = 0x000E if bd_usage == 0x0002 else 0x0002
    rows = [
        kb_descriptor(pid, 0x0001, 0x0002, phys, input_report_length=8, input_report_sizes=None),
        kb_descriptor(pid, 0x0001, 0x0006, phys, input_report_length=8, input_report_sizes=None),
        kb_descriptor(pid, 0x0001, 0x0080, phys, input_report_length=4, input_report_sizes=None),
        kb_descriptor(pid, 0x000C, 0x0001, phys, input_report_length=4, input_report_sizes=None),
        kb_descriptor(pid, 0xFF00, 0x000F, phys, input_report_length=32, input_report_sizes=None),
        kb_descriptor(
            pid,
            0xFF00,
            other_usage,
            phys,
            input_report_length=32,
            input_report_sizes={"186": 32} if extra_sizes is _DEFAULT_SIZES else extra_sizes,
        ),
        kb_descriptor(pid, 0xFF00, bd_usage, phys),
    ]
    return rows


def bd_frame(level=84, state=1, sub=0x01, length=12):
    raw = [0xBD, sub, 0x00, 0x07, 0x00, 0x46, 0x00, state, level, 0xAD, 0xCF, 0x7D]
    if length <= len(raw):
        return raw[:length]
    return raw + [0] * (length - len(raw))


def r07_frame(level=84, state=1, length=19):
    raw = [0x07, 0x02, 0x01, 0xD0, 0x07, 0xD0, 0x07, state, level]
    if length <= len(raw):
        return raw[:length]
    return raw + [0] * (length - len(raw))


@contextmanager
def kb_fixture(frames=(), inventory=None):
    bus = PassiveBus(full_v700_inventory() if inventory is None else inventory, frames)
    provider = R.RapooProvider()
    try:
        with patch.object(R.hidlist, "enumerate", side_effect=lambda vid: bus.inventory), \
                patch.object(R.hid, "device", side_effect=bus.device), \
                patch.object(R.time, "monotonic", side_effect=lambda: bus.now):
            yield provider, bus
    finally:
        provider.close()
    if bus.forbidden:
        raise AssertionError(bus.forbidden)


class RapooKeyboardSelectionTests(unittest.TestCase):
    def test_selects_unique_proven_ff00_0002_or_000e_with_zero_writes(self):
        # HaloBattery golden capture: bd 01 00 07 00 46 00 01 54 ad cf 7d (12B)
        capture = list(bytes.fromhex("bd 01 00 07 00 46 00 01 54 ad cf 7d"))
        for pid in (0x1924, 0x4824):
            for usage in (0x0002, 0x000E):
                inv = full_v700_inventory(pid=pid, bd_usage=usage)
                with self.subTest(pid=hex(pid), usage=hex(usage)), kb_fixture([capture], inv) as (provider, bus):
                    status, = provider.poll()
                    self.assertEqual(status.name, "Rapoo V700DIY-98 Long Battery Edition")
                    self.assertEqual(status.kind, "keyboard")
                    self.assertEqual(status.source, "rapoo")
                    self.assertEqual(status.verification_level, "C")
                    self.assertEqual((status.level, status.charging, status.charging_known), (84, False, True))
                    self.assertIsNone(status.dpi)
                    expected_path = inv[-1]["path"]
                    self.assertEqual(bus.opened, [expected_path])
                    self.assertEqual(bus.forbidden, [])

    def test_unproven_ambiguous_or_wrong_identity_never_opens(self):
        cases = [
            ("unlisted_v700_1905", [kb_descriptor(pid=0x1905)]),
            ("unlisted_v700_4805", [kb_descriptor(pid=0x4805)]),
            ("wrong_vid", [kb_descriptor(vendor_id=0x24AF)]),
            ("native_mouse_page", [kb_descriptor(usage_page=0x0001, usage=0x0002)]),
            ("native_keyboard_page", [kb_descriptor(usage_page=0x0001, usage=0x0006)]),
            ("ff00_000f_ignored", [kb_descriptor(usage_page=0xFF00, usage=0x000F)]),
            ("missing_physical_id", [kb_descriptor(physical="")]),
            ("unresolved_collection_parent", [kb_descriptor(physical="collection:unresolved")]),
            ("empty_path", [kb_descriptor(path=b"")]),
            ("unproven_sizes_none", [kb_descriptor(input_report_sizes=None)]),
            ("sizes_max_mismatch", [kb_descriptor(input_report_length=32, input_report_sizes={"189": 12})]),
            ("bd_len_under_9", [kb_descriptor(input_report_length=8, input_report_sizes={"189": 8})]),
            ("only_ba_control_report", [kb_descriptor(input_report_length=32, input_report_sizes={"186": 32})]),
            (
                "unproven_sibling_fails_closed",
                full_v700_inventory(extra_sizes=None),
            ),
            (
                "ambiguous_both_collections_prove_bd",
                [
                    kb_descriptor(usage=0x0002),
                    kb_descriptor(usage=0x000E),
                ],
            ),
            (
                "ambiguous_both_collections_prove_07_only",
                [
                    kb_descriptor(usage=0x0002, input_report_length=19, input_report_sizes={"7": 19}),
                    kb_descriptor(usage=0x000E, input_report_length=19, input_report_sizes={"7": 19}),
                ],
            ),
            (
                "duplicate_path",
                [
                    kb_descriptor(usage=0x0002, path=b"dup"),
                    kb_descriptor(usage=0x000E, path=b"dup"),
                ],
            ),
            (
                "mixed_pids_same_physical",
                [
                    kb_descriptor(pid=0x1924, usage=0x0002, physical=r"pnp:usb\vid_24ae&pid_1924\shared"),
                    kb_descriptor(pid=0x4824, usage=0x000E, physical=r"pnp:usb\vid_24ae&pid_1924\shared"),
                ],
            ),
        ]
        for label, inv in cases:
            with self.subTest(case=label), kb_fixture([bd_frame()], inv) as (provider, bus):
                self.assertEqual(provider.poll(), [])
                self.assertEqual(bus.opened, [])
                self.assertEqual(bus.forbidden, [])

    def test_mt560_does_not_claim_keyboard_pids_and_ast_is_strictly_passive(self):
        with patch.object(R.hidlist, "enumerate", return_value=full_v700_inventory()):
            self.assertEqual(MT560.RapooMT560Provider().poll(), [])
        policy = hid_guard.policy_for("rapoo", allowed_paths=hid_guard.UNRESTRICTED_PATHS)
        self.assertFalse(policy.allow_write)
        self.assertFalse(policy.allow_feature)
        errors: list[str] = []
        src = Path(R.__file__).read_text(encoding="utf-8")
        check_provider_ast_guards(src, Path("engine/providers/rapoo.py"), "rapoo", errors)
        self.assertEqual(errors, [])


class RapooKeyboardParsingTests(unittest.TestCase):
    def test_parses_bd_and_padded_windows_report_and_charging_states(self):
        for level in (0, 1, 50, 100):
            for state, charging in ((1, False), (2, True)):
                frame = bd_frame(level=level, state=state)
                frame[3:5] = [0x02, 0x03]  # 0x0302 would be 770 DPI on mice; must never emit DPI on keyboards
                with self.subTest(level=level, state=state), kb_fixture([frame]) as (provider, _bus):
                    status, = provider.poll()
                    self.assertEqual((status.level, status.charging, status.charging_known), (level, charging, True))
                    self.assertIsNone(status.dpi)
                    public = server.normalise(status, None, server.utcnow())
                    self.assertEqual(public["charging"], charging)
                    self.assertEqual(public["kind"], "keyboard")

        # Windows hidapi pads reads to InputReportByteLength (e.g. 32B) when sibling report is larger.
        padded_info = kb_descriptor(input_report_length=32, input_report_sizes={"189": 12, "186": 32})
        with kb_fixture([bd_frame(67, 2, length=32)], [padded_info]) as (provider, _bus):
            status, = provider.poll()
            self.assertEqual((status.level, status.charging), (67, True))

    def test_fallback_report_07_on_unique_proven_collection(self):
        inv = [
            kb_descriptor(usage=0x0002, input_report_length=19, input_report_sizes={"7": 19}),
            kb_descriptor(usage=0x000E, input_report_length=32, input_report_sizes={"186": 32}),
        ]
        for state, charging in ((1, False), (2, True), (3, True)):
            with self.subTest(state=state), kb_fixture([r07_frame(78, state)], inv) as (provider, bus):
                status, = provider.poll()
                self.assertEqual((status.level, status.charging, status.charging_known), (78, charging, True))
                self.assertEqual(status.kind, "keyboard")
                self.assertIsNone(status.dpi)
                self.assertEqual(bus.opened, [inv[0]["path"]])

    def test_rejects_bad_frames_and_accepts_subsequent_valid_bd(self):
        bad_frames = [
            bd_frame(sub=0xA0),                     # bad subcommand
            bd_frame(sub=0x00),                     # bad subcommand
            bd_frame(state=0),                      # state 0 invalid
            bd_frame(state=3),                      # state 3 invalid on 0xBD
            bd_frame(state=255),                    # state 255 invalid
            bd_frame(level=101),                    # percent > 100
            bd_frame(level=255),                    # percent > 100
            bd_frame()[:8],                         # truncated < 9
            bd_frame(length=11),                    # unproven length 11
            bd_frame(length=13),                    # unproven length 13
            [0xBA, 0x01, 0x01, 0, 0, 0, 0, 1, 50, 0, 0, 0],  # 0xBA control report
            r07_frame(level=60, state=1, length=12),           # 0x07 not proven on 0xBD-only collection
            [0xBD, 0x01, 0, 0, 0, 0, 0, 1, None, 0, 0, 0],     # non-int byte
        ]
        for bad in bad_frames:
            with self.subTest(bad=bad), kb_fixture([bad]) as (provider, _bus):
                self.assertEqual(provider.poll(), [])

        with kb_fixture(bad_frames + [bd_frame(91, 2)]) as (provider, bus):
            status, = provider.poll()
            self.assertEqual((status.level, status.charging), (91, True))
            self.assertEqual(len(bus.reads), len(bad_frames) + 1)

        # Direct parser rejects invalid 0x07 states (0 / 4 / >100) while keeping valid 1/2/3.
        self.assertIsNone(R.parse_keyboard_battery(r07_frame(level=50, state=0)))
        self.assertIsNone(R.parse_keyboard_battery(r07_frame(level=50, state=4)))
        self.assertIsNone(R.parse_keyboard_battery(r07_frame(level=101, state=1)))

    def test_kept_handle_drains_queued_bd_and_preserves_keyboard_history(self):
        inv = full_v700_inventory(pid=0x1924)
        with kb_fixture([], inv) as (provider, bus):
            self.assertEqual(provider.poll(), [])
            self.assertEqual(len(bus.opened), 1)
            self.assertEqual(bus.closed, [])
            bus.frames = [bd_frame(45, 1), bd_frame(sub=0xA0), bd_frame(55, 2)]
            status, = provider.poll()
            self.assertEqual((status.level, status.charging, status.cached, status.kind), (55, True, False, "keyboard"))
            stale, = provider.poll()
            self.assertEqual((stale.level, stale.online, stale.cached, stale.wake_on_input, stale.kind),
                             (55, False, True, True, "keyboard"))
            self.assertFalse(stale.charging_known)
            bus.inventory = []
            self.assertEqual(provider.poll(), [])

    def test_mouse_and_keyboard_coexist_with_distinct_kinds(self):
        mouse_info = {
            "vendor_id": 0x24AE,
            "product_id": 0x1412,
            "physical_id": r"pnp:usb\vid_24ae&pid_1412\mouse1",
            "path": br"\\?\hid#vid_24ae&pid_1412&mi_01#mouse",
            "usage_page": 0xFF00,
            "usage": 0x0002,
            "input_report_length": 19,
            "input_report_sizes": {"7": 19},
        }
        kb_info = kb_descriptor(pid=0x4824)
        mouse_frame = [0x07, 0x10, 0x01, 0x40, 0x06, 0x40, 0x06, 0x01, 0x44] + [0] * 10
        with kb_fixture([mouse_frame, bd_frame(88, 2)], [mouse_info, kb_info]) as (provider, _bus):
            statuses = provider.poll()
            by_kind = {s.kind: s for s in statuses}
            self.assertEqual(set(by_kind), {"mouse", "keyboard"})
            self.assertEqual((by_kind["mouse"].level, by_kind["mouse"].dpi["current"]), (68, 1600))
            self.assertEqual((by_kind["keyboard"].level, by_kind["keyboard"].charging, by_kind["keyboard"].dpi),
                             (88, True, None))


if __name__ == "__main__":
    unittest.main()

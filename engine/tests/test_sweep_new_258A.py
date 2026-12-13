"""Offline regression tests for Bytech 916 wired 258A:019D (#2669 YD-Y95)."""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import _hidstub  # noqa: E402, F401
from battery_hid import report_descriptor_proof  # noqa: E402
import families  # noqa: E402
from families import runner as family_runner  # noqa: E402
from families.spec import Report  # noqa: E402
import hid_guard  # noqa: E402
import known_ids  # noqa: E402
from providers import families as families_provider  # noqa: E402
from providers import leobog_gm3 as gm3_provider  # noqa: E402


def _pad520(hex_prefix: str) -> bytes:
    raw = bytes.fromhex(hex_prefix)
    assert len(raw) <= 520
    return raw + bytes(520 - len(raw))


REQ_520 = _pad520("09 87 00 00 01 00 02")
REPLY_FULL_100_CHG = _pad520("09 87 00 00 01 00 02 00 64 11")
REPLY_75_CHG = _pad520("09 87 00 00 01 00 02 00 4B 10")
REPLY_75_DISCHG = _pad520("09 87 00 00 01 00 02 00 4B 00")
REPLY_1_MIN = _pad520("09 87 00 00 01 00 02 00 01 00")
REPLY_SHORT_10B = bytes.fromhex("09 87 00 00 01 00 02 00 4B 10")
REPLY_ASLEEP_NONZERO = _pad520("09 87 00 00 01 00 02 00 00 01")
REPLY_ASLEEP_SHORT = bytes.fromhex("09 87 00 00 01 00 02 00 00 00")


def _y95_inventory(product: str = "YD-Y95") -> list[dict]:
    """Real #2669 multi-collection USB HID inventory for 258A:019D."""
    parent = r"pnp:usb\vid_258a&pid_019d\5&yd-y95"
    common = {
        "vendor_id": 0x258A,
        "product_id": 0x019D,
        "product_string": product,
        "manufacturer_string": "SINO WEALTH",
        "physical_id": parent,
    }
    return [
        dict(common, interface_number=0, usage_page=0x0001, usage=0x0006,
             path=b"y95-mi00", input_report_length=9, output_report_length=2),
        dict(common, interface_number=1, usage_page=0x0001, usage=0x0080,
             path=b"y95-mi01-col01", input_report_length=2),
        dict(common, interface_number=1, usage_page=0x000C, usage=0x0001,
             path=b"y95-mi01-col02", input_report_length=3),
        dict(common, interface_number=1, usage_page=0xFF02, usage=0x0001,
             path=b"y95-mi01-col03", input_report_length=4,
             input_report_sizes={"3": 4}),
        dict(common, interface_number=1, usage_page=0x0001, usage=0x0006,
             path=b"y95-mi01-col04", input_report_length=16),
        dict(common, interface_number=1, usage_page=0xFF00, usage=0x0001,
             path=b"y95-mi01-col05", feature_report_length=6),
        dict(common, interface_number=1, usage_page=0xFF00, usage=0x0001,
             path=b"y95-mi01-col06", feature_report_length=1032),
        dict(common, interface_number=1, usage_page=0xFF02, usage=0x0002,
             path=b"y95-mi01-col07", input_report_length=8, feature_report_length=520,
             input_report_sizes={"9": 8}, input_report_proof="descriptor",
             feature_report_sizes={"9": 520}, feature_report_proof="descriptor"),
        dict(common, interface_number=1, usage_page=0x0001, usage=0x0002,
             path=b"y95-mi01-col08", input_report_length=8),
    ]


class _FakeFeatureDevice:
    def __init__(self, feature_replies=(), *, short_write: bool = False, io_error: bool = False):
        self._replies = list(feature_replies)
        self.short_write = short_write
        self.io_error = io_error
        self.opened: list[bytes] = []
        self.feature_writes: list[bytes] = []
        self.feature_gets: list[tuple[int, int]] = []
        self.closed = 0

    def open_path(self, path):
        self.opened.append(path)

    def write(self, _data):
        raise AssertionError("bytech_916_wired must not issue Output writes")

    def read(self, _length, _timeout_ms=0):
        raise AssertionError("bytech_916_wired must not read Input reports")

    def send_feature_report(self, data):
        frame = bytes(data)
        self.feature_writes.append(frame)
        if self.io_error:
            raise OSError("feature send failed")
        return 8 if self.short_write else len(frame)

    def get_feature_report(self, report_id, length):
        self.feature_gets.append((report_id, length))
        return self._replies.pop(0) if self._replies else b""

    def close(self):
        self.closed += 1


class SweepNew258ATests(unittest.TestCase):
    def test_collection_identity_selection_and_zero_writes_on_mismatch(self):
        fam = families.builtin_families()["bytech_916_wired"]
        self.assertEqual(fam.level, "C")
        self.assertEqual(fam.kind, "keyboard")
        self.assertEqual(fam.interface, 1)
        self.assertEqual(fam.collections, ((0xFF02, 0x0002),))
        self.assertEqual(fam.input_report, Report(0x09, 8))
        self.assertIsNone(fam.output_report)
        self.assertEqual(fam.feature_report, Report(0x09, 520))
        self.assertTrue(fam.prefer_product_name)
        self.assertTrue(families.wants_caps(0x258A, 0x019D, 0xFF02, 0x0002))
        self.assertEqual(
            families.listed_fallback_directions(0x258A, 0x019D, 0xFF02, 0x0002),
            ("input", "feature"),
        )

        # Synthetic MI_01 raw descriptor matching #2669 (duplicate FF00:0001 + unique FF02:0002 i:09=8, f:09=520).
        raw_mi01 = bytes.fromhex(
            "06 00 ff 09 01 a1 01 85 05 75 08 95 05 b1 02 c0 "
            "06 00 ff 09 01 a1 01 85 06 75 08 96 07 04 b1 02 c0 "
            "06 02 ff 09 02 a1 01 85 09 75 08 95 07 81 00 96 07 02 b1 02 c0"
        )
        parsed, reason = report_descriptor_proof(raw_mi01, target=(0xFF02, 0x0002))
        self.assertIsNone(reason)
        self.assertEqual(parsed, {(0xFF02, 0x0002): {"input": {"9": 8}, "output": {}, "feature": {"9": 520}}})

        inv = _y95_inventory()
        chosen, notes = families.select(inv)
        self.assertEqual(len(chosen), 1, notes)
        sel_fam, sel_dev, sel_info = chosen[0]
        self.assertEqual(sel_fam.id, "bytech_916_wired")
        self.assertEqual((sel_dev.vendor_id, sel_dev.product_id), (0x258A, 0x019D))
        self.assertEqual(sel_info["path"], b"y95-mi01-col07")

        # Indexed offline under families/keyboard.
        idx = {(d["vendorId"], d["productId"]): d for d in known_ids.build_index()["devices"]}
        self.assertEqual(idx[(0x258A, 0x019D)]["provider"], "families")
        self.assertEqual(idx[(0x258A, 0x019D)]["kind"], "keyboard")

        # Cross-isolation: leobog_gm3 (258A:0138) must never touch 258A:019D.
        gm3 = gm3_provider.LeobogGm3Provider()
        with patch.object(gm3_provider.hidlist, "enumerate", return_value=inv), \
                patch.object(gm3_provider.hid_guard, "open_device") as mock_gm3_open:
            self.assertEqual(gm3.poll(), [])
        mock_gm3_open.assert_not_called()

        # Mismatched / unproven collections, wrong PIDs (incl. 258A:0138), missing Input 0x09/8B,
        # missing Feature 0x09/520B, duplicate FF02:0002, or unresolved parent -> zero HID opens/writes.
        col07 = next(r for r in inv if r["path"] == b"y95-mi01-col07")
        no_col07 = [r for r in inv if r["path"] != b"y95-mi01-col07"]
        defects = [
            no_col07,
            [dict(col07, vendor_id=0x391D)],
            [dict(col07, product_id=0x0138, product_string="Gaming MS")],
            [dict(col07, product_id=0x024E)],
            [dict(col07, interface_number=0)],
            [dict(col07, usage_page=0xFF02, usage=0x0001)],
            [dict(col07, usage_page=0xFF00, usage=0x0002)],
            [dict(col07, input_report_length=0, input_report_sizes=None)],
            [dict(col07, input_report_length=7, input_report_sizes={"9": 7})],
            [dict(col07, input_report_sizes={"8": 8})],
            [dict(col07, input_report_sizes=None)],
            [dict(col07, feature_report_length=519, feature_report_sizes={"9": 519})],
            [dict(col07, feature_report_length=1032, feature_report_sizes={"9": 1032})],
            [dict(col07, feature_report_sizes={"6": 520})],
            [dict(col07, feature_report_sizes=None)],
            [dict(col07, path=b"")],
            [dict(col07, physical_id="collection:unknown")],
            [col07, dict(col07, path=b"y95-mi01-col07-dup")],
        ]
        for bad_inv in defects:
            with self.subTest(bad_inv=bad_inv):
                dev = _FakeFeatureDevice([REPLY_FULL_100_CHG])
                prov = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 100.0)
                with patch.object(families_provider.hid, "device", return_value=dev), \
                        patch.object(families_provider.hidlist, "enumerate",
                                     side_effect=lambda vid=0: [r for r in bad_inv if r["vendor_id"] == vid]), \
                        patch.object(family_runner.time, "sleep"):
                    self.assertEqual(prov.poll(), [])
                self.assertEqual((dev.opened, dev.feature_writes, dev.feature_gets), ([], [], []))

    def test_valid_request_echo_skip_short_and_full_reply_parsing(self):
        policy = hid_guard.policy_for("families", allowed_paths=(b"y95-mi01-col07",))
        self.assertTrue(policy.allow_feature)

        expected_req = bytes.fromhex("09 87 00 00 01 00 02 00") + bytes(512)
        self.assertEqual(REQ_520, expected_req)

        cases = [
            ("YD-Y95", [REPLY_FULL_100_CHG], "YD-Y95", 100),
            ("YD-Y95", [REQ_520, REPLY_FULL_100_CHG], "YD-Y95", 100),
            ("YD-Y95", [REPLY_75_CHG], "YD-Y95", 75),
            ("YD-Y95", [REPLY_75_DISCHG], "YD-Y95", 75),
            ("YD-Y95", [REPLY_1_MIN], "YD-Y95", 1),
            ("YD-Y95", [REPLY_SHORT_10B], "YD-Y95", 75),
            ("", [REPLY_75_CHG], "银雕 YD-Y95", 75),
            ("Mercury K1", [REPLY_75_DISCHG], "Mercury K1", 75),
        ]
        for product_str, replies, expected_name, expected_lvl in cases:
            with self.subTest(product_str=product_str, expected_lvl=expected_lvl, count=len(replies)):
                dev = _FakeFeatureDevice(replies)
                inv = _y95_inventory(product=product_str)
                prov = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 100.0)
                with patch.object(families_provider.hid, "device", return_value=dev), \
                        patch.object(families_provider.hidlist, "enumerate",
                                     side_effect=lambda vid=0: [r for r in inv if r["vendor_id"] == vid]), \
                        patch.object(family_runner.time, "sleep"):
                    statuses = prov.poll()
                self.assertEqual(len(statuses), 1)
                st = statuses[0]
                self.assertEqual(
                    (st.name, st.level, st.charging, st.charging_known, st.kind,
                     st.verification_level, st.model_source),
                    (expected_name, expected_lvl, False, False, "keyboard", "C", "family:bytech_916_wired"),
                )
                self.assertEqual(dev.opened, [b"y95-mi01-col07"])
                self.assertEqual(dev.closed, 1)
                self.assertEqual(dev.feature_writes, [REQ_520])
                self.assertEqual(dev.feature_gets, [(0x09, 520)] * len(replies))

    def test_rejects_bad_frames_echo_asleep_and_short_write(self):
        fam = families.builtin_families()["bytech_916_wired"]
        read = fam.reads[0]
        self.assertEqual(read.wait_ms, 25)

        # Full 520B echo equals sent_bytes -> skipped as echo -> silent (no reading).
        echo_out = family_runner.run(_FakeFeatureDevice([REQ_520]), fam, read, sleep=lambda _s: None)
        self.assertEqual(echo_out.kind, "silent")

        # Zero battery with distinct trailing byte or 10B echo -> asleep (never 0% reading).
        for asleep_frame in (REPLY_ASLEEP_NONZERO, REPLY_ASLEEP_SHORT):
            self.assertEqual(family_runner.parse(read.reply, asleep_frame).kind, "asleep")
            out = family_runner.run(_FakeFeatureDevice([asleep_frame]), fam, read, sleep=lambda _s: None)
            self.assertEqual(out.kind, "asleep")
            self.assertIsNone(out.level)

        bad_frames = [
            bytes(520),                                           # all-zero 520B
            bytes(10),                                            # all-zero 10B
            bytes.fromhex("09 87 00 00 01 00 02 00 4B"),          # too short (9B < 10B)
            bytes.fromhex("09 87 00 00 01 00 02"),                # too short (7B)
            _pad520("06 87 00 00 01 00 02 00 4B 10"),             # wrong report ID
            _pad520("09 86 00 00 01 00 02 00 4B 10"),             # wrong command
            _pad520("09 87 01 00 01 00 02 00 4B 10"),             # bad byte 2
            _pad520("09 87 00 01 01 00 02 00 4B 10"),             # bad byte 3
            _pad520("09 87 00 00 02 00 02 00 4B 10"),             # bad byte 4
            _pad520("09 87 00 00 01 01 02 00 4B 10"),             # bad byte 5
            _pad520("09 87 00 00 01 00 03 00 4B 10"),             # bad byte 6
            _pad520("09 87 00 00 01 00 02 00 65 10"),             # level 101 > 100
            _pad520("09 87 00 00 01 00 02 00 FF 00"),             # level 255 > 100
        ]
        for frame in bad_frames:
            with self.subTest(prefix=frame[:10].hex(" "), length=len(frame)):
                out = family_runner.run(_FakeFeatureDevice([frame]), fam, read, sleep=lambda _s: None)
                self.assertEqual(out.kind, "rejected")
                self.assertIsNone(out.level)

        # Short write stops immediately without calling get_feature_report.
        dev_short = _FakeFeatureDevice([REPLY_FULL_100_CHG], short_write=True)
        prov = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 100.0)
        inv = _y95_inventory()
        with patch.object(families_provider.hid, "device", return_value=dev_short), \
                patch.object(families_provider.hidlist, "enumerate",
                             side_effect=lambda vid=0: [r for r in inv if r["vendor_id"] == vid]), \
                patch.object(family_runner.time, "sleep"):
            self.assertEqual(prov.poll(), [])
        self.assertEqual(dev_short.feature_writes, [REQ_520])
        self.assertEqual(dev_short.feature_gets, [])
        self.assertEqual(dev_short.closed, 1)


if __name__ == "__main__":
    unittest.main()

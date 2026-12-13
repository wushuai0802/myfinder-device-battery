"""DURGOD #1840: synthetic unnumbered reports only. Never open the hardware."""
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
from test_families import FakeDevice, collection, frame, poll


class InfiniteLinkTests(unittest.TestCase):
    def setUp(self):
        self.row = collection(
            vendor_id=0x2F68, product_id=0x8041, product_string="DURGOD Infinite Link",
            manufacturer_string="Hoksi Technology", release_number=0x0111, interface_number=2,
            physical_id=r"pnp:usb\vid_2f68&pid_8041\hub", path=b"mi02", usage_page=0xFFC2, usage=2,
            input_report_length=65, input_report_sizes={"0": 65}, output_report_length=65,
            output_report_sizes={"0": 65}, feature_report_length=65, feature_report_sizes={"0": 65})
        self.valid = frame("83 07 E3 00 C1 01 00 01 49")

    def scan(self, rows, replies, opened=True):
        dev = FakeDevice(replies)
        results, _ = poll(rows, dev)
        self.assertEqual(dev.opened, [b"mi02"] if opened else [])
        self.assertEqual((dev.writes, dev.feature_sets, dev.feature_gets), ([], [], []))
        return results

    def test_passive_k330w_numeric_state_only(self):
        for flag in (0, 0x10):
            sample = self.valid.copy()
            sample[3] = flag
            row, = self.scan([self.row], [[0] * 64, sample])
            self.assertEqual((row.name, row.kind, row.level, row.charging_known, row.verification_level),
                             ("DURGOD K330W", "keyboard", 73, False, "C"))

    def test_wrong_pid_dongle_icon_truncated_or_silent_is_not_a_reading(self):
        for index, value in ((0, 0), (1, 9), (2, 0xE2), (3, 1), (4, 0xC2), (5, 2), (6, 1),
                             (7, 0), (7, 2), (7, 4), (8, 0), (8, 101), (8, 255)):
            sample = self.valid.copy()
            sample[index] = value
            self.assertEqual(self.scan([self.row], [sample]), [])
        for replies in ([], [self.valid[:-1]], [[0]+self.valid], [self.valid+[0]]):
            self.assertEqual(self.scan([self.row], replies), [])

    def test_missing_or_ambiguous_endpoint_never_opened(self):
        for change in (dict(interface_number=0), dict(usage_page=0xFF01), dict(usage=1),
                       dict(product_string="DURGOD"), dict(manufacturer_string=""),
                       dict(release_number=1), dict(physical_id=""), dict(input_report_length=64),
                       dict(input_report_sizes={}), dict(input_report_sizes={"0": 65, "3": 2})):
            self.assertFalse(self.scan([dict(self.row, **change)], [self.valid], False))
        other = dict(self.row, path=b"other", product_string="", input_report_sizes={})
        self.assertFalse(self.scan([self.row, other], [self.valid], False))

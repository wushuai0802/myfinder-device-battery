"""Offline SC580SE receiver exchanges. No HID library or receiver required."""
from pathlib import Path
import sys
import unittest
from unittest.mock import Mock, call, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import battery_hid
import hid_guard
from providers import aula_sc580se as A


def receiver(**changes):
    info = dict(vendor_id=0x248D, product_id=0x5B5F, usage_page=0xFF00, usage=1,
                product_string="Wireless-Receiver", manufacturer_string="XC TECH",
                release_number=0x0212, interface_number=1, input_report_length=0, output_report_length=0,
                physical_id=r"pnp:usb\vid_248d&pid_5b5f\test",
                path=br"\\?\hid#vid_248d&pid_5b5f&mi_01&col04#test",
                feature_report_length=33, feature_report_sizes={"12": 33}, feature_report_proof="caps")
    info.update(changes)
    return info


# Public AULA SC580SE sample in ferloom/Wireless-Device-Battery-Monitor #1124.
def report(seq=1, level=76):
    r = bytearray.fromhex("0C 01 20 00 01 01 10 00 4D 30 35 37 70 01 00 25 56 02 4C 00 FF 01")
    r[4], r[18] = seq, level
    return r + bytes(11)


class Sc580Receiver(unittest.TestCase):
    def setUp(self):
        self.reader = A.AulaSc580seProvider()
        self.rows = [receiver()]
        self.hid = self.enterContext(patch.object(battery_hid, "hid", Mock()))
        self.enterContext(patch.object(battery_hid.hidlist, "enumerate", return_value=self.rows))
        self.enterContext(patch.object(A.time, "sleep"))
        self.dev = self.hid.device.return_value
        self.dev.send_feature_report.return_value = 33

    def test_each_poll_has_one_refresh_and_requires_its_own_reply(self):
        self.dev.get_feature_report.side_effect = [report(), report(), report(2, 71)]
        first, = self.reader.poll()
        second, = self.reader.poll()
        self.assertEqual((first.level, second.level, second.charging), (76, 71, False))
        self.assertEqual(self.dev.send_feature_report.call_args_list, [
            call(bytes.fromhex("0C 01 20 00 01") + bytes(28)),
            call(bytes.fromhex("0C 01 20 00 02") + bytes(28))])
        self.assertEqual(self.dev.get_feature_report.call_args_list, [call(12, 33)] * 3)
        self.reader._sequence = 255
        self.dev.get_feature_report.side_effect = [report()]
        self.reader.poll()
        self.dev.send_feature_report.assert_called_with(A.make_request(1))

    def test_never_send_on_another_mouse_or_endpoint(self):
        # beta.1 selection is kept: only collection, ID and the 0C/33 Feature proof gate the
        # query; the M-series model tag in the reply rejects other mice on the shared ID.
        for change in (dict(product_id=0x5B2F), dict(usage_page=0xFF01),
                       dict(feature_report_length=32),
                       dict(feature_report_sizes={"12": 32}), dict(feature_report_sizes={"13": 33})):
            with self.subTest(change=change):
                self.rows[:] = [receiver(**change)]
                self.assertEqual(self.reader.poll(), [])
        self.rows[:] = [receiver(), receiver()]
        self.assertEqual(self.reader.poll(), [])
        self.hid.device.assert_not_called()
        self.dev.send_feature_report.assert_not_called()

    def test_bad_input_never_updates_battery_or_triggers_second_write(self):
        for offset, value in ((0, 0), (1, 2), (2, 0), (3, 2), (4, 2), (5, 0), (6, 0),
                              (8, 65), (10, 57), (18, 101), (19, 2), (19, 3), (21, 0), (21, 2)):
            bad = report()
            bad[offset] = value
            self.assertIsNone(A.parse_reply(bad, sequence=1))
        for bad in (report()[:-1], report()+b"\0", A.make_request()):
            self.assertIsNone(A.parse_reply(bad, sequence=1))
        self.dev.get_feature_report.return_value = report(255)
        self.assertEqual(self.reader.poll(), [])
        self.dev.send_feature_report.assert_called_once()
        self.assertEqual(self.dev.get_feature_report.call_count, 3)
        self.dev.send_feature_report.return_value = 0
        self.assertEqual(self.reader.poll(), [])
        self.assertEqual(self.dev.get_feature_report.call_count, 3)

    def test_charging_placeholder_never_becomes_full(self):
        raw = report(level=100)
        raw[19] = 1
        self.dev.get_feature_report.return_value = raw
        status, = self.reader.poll()
        self.assertTrue(status.charging and status.level_unavailable)
        self.assertIsNone(status.level)
        raw[19] = 2
        self.assertEqual(A.parse_reply(raw, sequence=1), (100, False, ""))

    def test_guard_allows_only_fixed_query_with_nonzero_sequence(self):
        policy = hid_guard.policy_for("aula_sc580se")
        self.assertFalse(policy.allow_write)
        for seq in (1, 19, 255):
            frame = A.make_request(seq)
            self.assertIsNone(policy.feature_validator(frame))
            for offset in range(33):
                bad = bytearray(frame)
                bad[offset] = 0 if offset == 4 else bad[offset] ^ 1
                self.assertIsNotNone(policy.feature_validator(bytes(bad)))
            self.assertIsNotNone(policy.feature_validator(frame[:-1]))
            self.assertIsNotNone(policy.feature_validator(frame+b"\0"))

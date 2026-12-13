"""Offline X87 identity, byte-offset, and shared-receiver regressions."""
from pathlib import Path
import sys
import unittest
from unittest.mock import MagicMock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import battery_hid
from providers.eweadn_x87 import EweadnX87Provider


def receiver(length=33, **changes):
    base = dict(vendor_id=0x0C45, product_id=0xFEFE, path=b"x87", interface_number=3,
                product_string="2.4G Dongle", physical_id=r"pnp:usb\vid_0c45&pid_fefe\fixture",
                usage_page=0xFF60, usage=0x61, input_report_length=length, output_report_length=length,
                input_report_sizes={"0": length}, output_report_sizes={"0": length})
    return dict(base, **changes)


def fixture(size=32, percent=37):
    data = bytearray(size)
    data[:8] = bytes.fromhex("55 10 18 00 00 00 01 00")
    data[20:26] = bytes((2, 0, 5, 0, 2, percent))
    return data


class X87Tests(unittest.TestCase):
    def test_revision_parents_and_2732_device_info(self):
        from providers.weikav_nut75 import Nut75Provider
        for pid, provider in ((0xFEF9, Nut75Provider()), (0xFEFE, EweadnX87Provider())):
            prefix = rf"pnp:usb\vid_0c45&pid_{pid:04x}"
            for length in (33, 65):
                info = receiver(length, product_id=pid, physical_id=prefix + r"&rev_0116\receiver")
                self.assertIs(provider._pick([info]), info)
                for bad in (prefix + r"&mi_03\x", prefix + r"&rev_0116\x\y", "collection:x"):
                    self.assertIsNone(provider._pick([dict(info, physical_id=bad)]))
                if pid == 0xFEF9:
                    for fallback in ((False, True) if length == 65 else (False,)):
                        dev = MagicMock()
                        frame = bytearray(length - 1)
                        command = 0x18 if length == 33 else 0x38 if fallback else 0x30
                        frame[:4] = bytes((0x55, 0x10, command, 0))
                        frame[25] = 0x3F
                        dev.write.return_value = length
                        dev.read.side_effect = ([[]] if fallback else []) + [frame] * 3
                        self.assertEqual(provider._query(dev, info), (63, False, ""))
                        if length == 65:
                            expected = [bytes.fromhex("00 aa 10 30 00 00 00 01")]
                            if fallback:
                                expected.append(bytes.fromhex("00 aa 10 38 00 00 00 01"))
                            self.assertEqual([c.args[0] for c in dev.write.call_args_list],
                                             [cmd.ljust(65, b"\0") for cmd in expected])

    def test_one_identity_read_yields_level_on_both_proven_report_sizes(self):
        for length, level in ((33, 37), (65, 100)):
            dev = MagicMock()
            dev.write.return_value = length
            dev.read.return_value = list(fixture(length - 1, level))
            with patch.object(battery_hid.hidlist, "enumerate", return_value=[receiver(length)]), \
                 patch.object(battery_hid.hid, "device", return_value=dev):
                card, = EweadnX87Provider().poll()
            self.assertEqual((card.level, card.kind, card.charging_known), (level, "keyboard", False))
            dev.write.assert_called_once_with(bytes.fromhex("00 aa 10 18 00 00 00 01 00").ljust(length, b"\0"))
            dev.read.assert_called_once_with(length - 1, 600)
            dev.send_feature_report.assert_not_called()
            dev.close.assert_called_once()

    def test_shared_id_with_another_model_or_invalid_page_produces_no_reading(self):
        for pos, value in ((0, 0xAA), (1, 0x20), (3, 24), (4, 1), (20, 3),
                           (22, 6), (24, 1), (25, 0), (25, 101)):
            data = fixture()
            data[pos] = value
            dev = MagicMock()
            dev.read.return_value = data
            dev.write.return_value = 33
            self.assertIsNone(EweadnX87Provider()._query(dev, receiver()))
            self.assertEqual(dev.write.call_count, 1)
        dev.read.return_value = []
        self.assertIsNone(EweadnX87Provider()._query(dev, receiver()))

    def test_x87_pro_33b_sonix_20_01_fallback_and_dynamic_checksum(self):
        # Exact #1514 hardware capture: 20 01 00 64 00 ... 00 85 -> 100%
        sonix_100 = bytearray(32)
        sonix_100[:4] = bytes((0x20, 0x01, 0x00, 0x64))
        sonix_100[31] = sum(sonix_100[:31]) & 0xFF
        self.assertEqual(sonix_100[31], 0x85)

        # Case 1: silent on Huafenda AA 10 18 -> falls back once to Sonix 20 01 -> 100%
        dev = MagicMock()
        dev.write.return_value = 33
        dev.read.side_effect = [[], list(sonix_100)]
        with patch.object(battery_hid.hidlist, "enumerate", return_value=[receiver(33)]), \
             patch.object(battery_hid.hid, "device", return_value=dev):
            card, = EweadnX87Provider().poll()
        self.assertEqual((card.level, card.kind, card.charging_known), (100, "keyboard", False))
        self.assertEqual(dev.write.call_count, 2)
        self.assertEqual(dev.write.call_args_list[1].args[0], bytes([0x00, 0x20, 0x01] + [0] * 29 + [0x21]))

        # Case 2: Huafenda header with all-zero identity bytes [20:25] -> falls back to Sonix 20 01
        zero_id = fixture(32, 0)
        zero_id[20:25] = bytes(5)
        sonix_73 = bytearray(32)
        sonix_73[:4] = bytes((0x20, 0x01, 0x00, 73))
        sonix_73[31] = sum(sonix_73[:31]) & 0xFF
        dev2 = MagicMock()
        dev2.write.return_value = 33
        dev2.read.side_effect = [list(zero_id), list(sonix_73)]
        self.assertEqual(EweadnX87Provider()._query(dev2, receiver(33)), (73, False, ""))

        # Case 3: bad checksum or 0% asleep placeholder rejected; 65B never sends Sonix 33B
        bad_csum = bytearray(sonix_100)
        bad_csum[31] ^= 0x01
        asleep = bytearray(32)
        asleep[:4] = bytes((0x20, 0x01, 0x00, 0x00))
        asleep[31] = sum(asleep[:31]) & 0xFF
        for bad in (bad_csum, asleep):
            dev_bad = MagicMock()
            dev_bad.write.return_value = 33
            dev_bad.read.side_effect = [[], list(bad), []]
            self.assertIsNone(EweadnX87Provider()._query(dev_bad, receiver(33)))

        dev65 = MagicMock()
        dev65.write.return_value = 65
        dev65.read.return_value = []
        self.assertIsNone(EweadnX87Provider()._query(dev65, receiver(65)))
        self.assertEqual(dev65.write.call_count, 1)

    def test_other_receivers_or_unproven_interfaces_never_open(self):
        for rows in ([receiver(product_string="AULA F87ProV2D Dongle")], [receiver(product_id=0xFEF9)],
                     [receiver(usage_page=0xFF59)], [receiver(interface_number=1)],
                     [receiver(physical_id=r"pnp:usb\vid_0c45&pid_fef9\fixture")],
                     [receiver(input_report_sizes=None)], [receiver(output_report_sizes={"1": 33})],
                     [receiver(output_report_length=65)], [receiver(), receiver(path=b"ambiguous")]):
            with self.subTest(rows=rows), patch.object(battery_hid.hidlist, "enumerate", return_value=rows), \
                 patch.object(battery_hid.hid, "device") as factory:
                self.assertEqual(EweadnX87Provider().poll(), [])
                factory.assert_not_called()

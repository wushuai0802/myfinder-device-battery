"""Offline regression tests for 2026-12-06 Wave 7:
- #1818 AULA G9 (38A6:0021/0030 FFAB:0000 AB 47 4D 06 -> AB 47 4D 86 len 3 & 4)
- #2101 Inphic 2.4G 8K Receiver (1D57:FA65 ver=0116 unnumbered 5B 000A:0000)
- #2100 AJAZZ AK992 (320F:50C3 FF1C:0092 in akko_ff1c.json)
- #1847/#1849 Razer Kraken V4 / BlackShark V2 HS passive listen non-zero seq match
"""
from __future__ import annotations

import pathlib
import sys
import unittest

ENGINE = pathlib.Path(__file__).resolve().parents[1]
TESTS = pathlib.Path(__file__).resolve().parent
for p in (str(TESTS), str(ENGINE)):
    if p not in sys.path:
        sys.path.insert(0, p)

import _hidstub  # noqa: F401
import families
from families import runner as family_runner
from providers import fa6x_passive as FA


class Wave7Tests(unittest.TestCase):
    def test_aula_g9_declarative_family_len3_len4_and_asleep(self):
        loaded = families.load()
        spec = loaded["aula_g9"]
        pids = {(d.vendor_id, d.product_id) for d in spec.devices}
        self.assertEqual(pids, {(0x38A6, 0x0021), (0x38A6, 0x0030)})
        reply = spec.reads[0].reply

        # len=03: AB 47 4D 86 03 01 <connected=1> <pct=77>
        f_len3 = bytes([0xAB, 0x47, 0x4D, 0x86, 0x03, 0x01, 0x01, 77]) + bytes(56)
        o3 = family_runner.parse(reply, f_len3)
        self.assertEqual((o3.kind, o3.level, o3.charging_known), ("reading", 77, False))

        # len=03 disconnected
        f_len3_off = bytes([0xAB, 0x47, 0x4D, 0x86, 0x03, 0x01, 0x00, 77]) + bytes(56)
        self.assertEqual(family_runner.parse(reply, f_len3_off).kind, "asleep")

        # len=04 discharging (charge=00)
        f_len4_dis = bytes([0xAB, 0x47, 0x4D, 0x86, 0x04, 0x01, 64, 0x00, 0x00]) + bytes(55)
        o4d = family_runner.parse(reply, f_len4_dis)
        self.assertEqual((o4d.kind, o4d.level, o4d.charging), ("reading", 64, False))

        # len=04 charging (charge=01 and 02)
        for chg in (0x01, 0x02):
            f_len4_chg = bytes([0xAB, 0x47, 0x4D, 0x86, 0x04, 0x01, 88, chg, 0x00]) + bytes(55)
            o4c = family_runner.parse(reply, f_len4_chg)
            self.assertEqual((o4c.kind, o4c.level, o4c.charging, o4c.charging_known), ("reading", 88, True, True))

        # len=04 disconnected
        f_len4_off = bytes([0xAB, 0x47, 0x4D, 0x86, 0x04, 0x00, 88, 0x00, 0x00]) + bytes(55)
        self.assertEqual(family_runner.parse(reply, f_len4_off).kind, "asleep")

    def test_inphic_24g_8k_receiver_ver0116_unnumbered_passive(self):
        parent = r"pnp:usb\vid_1d57&pid_fa65\in10_8k"
        comp = {
            "vendor_id": 0x1D57, "product_id": 0xFA65, "release_number": 0x0116,
            "usage_page": 0xFF00, "usage": 0x0001,
            "product_string": "Inphic 2.4G 8K Receiver",
            "physical_id": parent, "path": rb"\\?\hid#vid_1d57&pid_fa65&mi_02&col04#in10",
            "input_report_length": 64, "input_report_sizes": {"4": 64},
        }
        state = {
            "vendor_id": 0x1D57, "product_id": 0xFA65, "release_number": 0x0116,
            "usage_page": 0x000A, "usage": 0x0000,
            "product_string": "Inphic 2.4G 8K Receiver",
            "physical_id": parent, "path": rb"\\?\hid#vid_1d57&pid_fa65&mi_02&col03#in10",
            "input_report_length": 5, "input_report_sizes": {"0": 5},
            "input_report_proof": "descriptor",
        }
        picked = FA.Fa6xPassiveProvider()._pick([comp, state])
        self.assertIsNotNone(picked)
        self.assertEqual(picked["fa6x_variant"], "kp_8k_unnumbered")
        self.assertEqual(FA.parse_kp_8k_unnumbered_battery(bytes([0x03, 0x93, 0x40, 0x01, 72]), allow_in10_models=True), 72)
        self.assertEqual(FA.parse_kp_8k_unnumbered_battery(bytes([0x03, 0x73, 0x41, 0x01, 65]), allow_in10_models=True), 65)
        self.assertIsNone(FA.parse_kp_8k_unnumbered_battery(bytes([0x03, 0x93, 0x40, 0x03, 100]), allow_in10_models=True))
        self.assertIsNone(FA.parse_kp_8k_unnumbered_battery(bytes([0x03, 0x93, 0x40, 0x01, 72]), allow_in10_models=False))

    def test_ajazz_ak992_in_akko_ff1c_and_kraken_v4_passive_nonzero_seq(self):
        loaded = families.load()
        akko = loaded["akko_ff1c"]
        row = akko.device_for(0x320F, 0x50C3, "2.4G Receiver")
        self.assertIsNotNone(row)
        self.assertEqual((row.name, row.kind), ("AJAZZ AK992", "keyboard"))
        self.assertIsNone(akko.device_for(0x320F, 0x50C3, "Other Receiver"))

        # Kraken V4 passive push with non-zero sequence (byte[2] = 0x67, seq=7)
        rx = loaded["razer_blackshark_v2_hs_rx"]
        frame = bytearray(64)
        frame[0] = 0x02
        frame[2] = 0x67
        frame[9] = 0x80
        frame[10] = 0x21
        frame[11] = 0x01
        frame[12] = 0x01
        frame[13] = 84
        xor = 0
        for b in frame[:62]:
            xor ^= b
        frame[62] = xor
        out = family_runner.parse(rx.reads[0].reply, bytes(frame))
        self.assertEqual((out.kind, out.level), ("reading", 84))

        wired = loaded["razer_blackshark_v2_hs_wired"]
        out_w = family_runner.parse(wired.reads[0].reply, bytes(frame))
        self.assertEqual((out_w.kind, out_w.level), ("reading", 84))


if __name__ == "__main__":
    unittest.main()

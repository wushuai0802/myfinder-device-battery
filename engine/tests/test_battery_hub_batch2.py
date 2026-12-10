"""Offline unit tests for Clean-Room Batch 2 absorption (battery-hub@577c5991 MIT).

Covers:
- skn_ultralink_8k (362D:D028 + 391D Keychron platform wired PIDs)
- hecate_g5max (35BB:A00B/A228/A23F wireless 0xD0 & A211/A229/A23E wired 0xE0)
- razer_blackshark_v2_hs_rx / razer_blackshark_v2_hs_wired / razer_blackshark_v3x
- waizowl_ogm_8k & darmoshark_n5_wired (Nordic sum==0xA1 checksum)
- asus_rog_keyboard & asus_rog_falchion & asus_headset (1D41 / 1AD3)
- vgn_ldms (Falcon 3 Extreme / Extreme+ / F1 V2 Extreme)
- redragon_m690_pro (Feature 05 8B gate + read)
- logitech_g325 (Centurion 0x50 64B)
- hyperx_cloud_flight (0951:1749 & 03F0:0E90)
"""
from __future__ import annotations

import unittest
from unittest.mock import patch

from test_battery_hub_batch1 import FeatureDevice, PathRouterDevice
from test_families import FakeDevice, collection, families, poll, runner
from providers import asus_headset as ah
from providers import hecate_g5max as hg
from providers import hyperx_cloud_flight as cf


class Batch2DeclarativeFamiliesTests(unittest.TestCase):
    def test_skn_ultralink_8k_level_charging_and_asleep(self):
        row = collection(
            vendor_id=0x362D, product_id=0xD028, product_string="Ultra-Link 8K",
            usage_page=0xFFC1, usage=1, path=b"skn-ffc1",
            physical_id=r"pnp:usb\vid_362d&pid_d028\rx1",
            input_report_length=64, output_report_length=64,
            input_report_sizes={"180": 64}, output_report_sizes={"179": 64},
        )
        rep = bytearray(64)
        rep[0], rep[1], rep[20] = 0xB4, 0x06, 0x80 | 85
        dev = FakeDevice(replies=[bytes(rep)])
        statuses, _ = poll([row], dev)
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging, statuses[0].charging_known), (85, True, True))
        self.assertEqual(dev.writes[0][:2], b"\xB3\x06")

        rep_sleep = bytearray(64)
        rep_sleep[0], rep_sleep[1], rep_sleep[20] = 0xB4, 0x06, 0x00
        statuses_off, _ = poll([row], FakeDevice(replies=[bytes(rep_sleep)]))
        self.assertEqual(statuses_off, [])

        # Keychron Launcher / SKN keyboard pushed frame B6 E2 <mode> <linked> <charging> <level> (#1508)
        rep_b6 = bytearray(64)
        rep_b6[:6] = bytes((0xB6, 0xE2, 0x01, 0x01, 0x00, 0x55))  # 85%, discharging
        statuses_b6, _ = poll([row], FakeDevice(replies=[bytes(rep_b6)]))
        self.assertEqual(len(statuses_b6), 1)
        self.assertEqual((statuses_b6[0].level, statuses_b6[0].charging, statuses_b6[0].charging_known), (85, False, True))

        rep_b6_chg = bytearray(64)
        rep_b6_chg[:6] = bytes((0xB6, 0xE2, 0x01, 0x01, 0x01, 96))  # 96%, charging
        statuses_b6_chg, _ = poll([row], FakeDevice(replies=[bytes(rep_b6_chg)]))
        self.assertEqual((statuses_b6_chg[0].level, statuses_b6_chg[0].charging, statuses_b6_chg[0].charging_known), (96, True, True))

        rep_b6_off = bytearray(64)
        rep_b6_off[:6] = bytes((0xB6, 0xE2, 0x01, 0x00, 0x00, 85))  # unlinked / asleep
        statuses_b6_off, _ = poll([row], FakeDevice(replies=[bytes(rep_b6_off)]))
        self.assertEqual(statuses_b6_off, [])

    def test_razer_v2_hs_rx_and_wired_passive_first_and_cooldown(self):
        from providers.families import _ACTIVE_COOLDOWN_SECONDS
        self.assertEqual(_ACTIVE_COOLDOWN_SECONDS.get(("razer_blackshark_v2_hs_rx", "battery-query")), 60.0)
        self.assertEqual(_ACTIVE_COOLDOWN_SECONDS.get(("razer_blackshark_v2_hs_wired", "battery-query")), 60.0)

        for pid, domain in ((0x056C, 0x80), (0x0574, 0x80), (0x056E, 0x00), (0x0567, 0x00)):
            with self.subTest(pid=hex(pid)):
                row = collection(
                    vendor_id=0x1532, product_id=pid, product_string="Razer Headset",
                    usage_page=0xFF14, usage=1, path=b"rz-ff14",
                    physical_id=rf"pnp:usb\vid_1532&pid_{pid:04x}\dev1",
                    input_report_length=64, output_report_length=64,
                    input_report_sizes={"2": 64}, output_report_sizes={"2": 64},
                )
                frame = bytearray(64)
                frame[0], frame[2], frame[9], frame[10], frame[11], frame[12], frame[13] = (
                    0x02, 0x60, domain, 0x21, 0x01, 0x01, 77
                )
                x = 0
                for b in frame[:62]:
                    x ^= b
                frame[62] = x
                dev = FakeDevice(replies=[bytes(frame)])
                statuses, _ = poll([row], dev)
                self.assertEqual(len(statuses), 1)
                self.assertEqual(statuses[0].level, 77)
                self.assertEqual(dev.writes, [])

    def test_razer_blackshark_v3x_feature_xor_checksum(self):
        row = collection(
            vendor_id=0x1532, product_id=0x057D, product_string="BlackShark V3 X",
            usage_page=0xFF82, usage=1, path=b"bsv3x-ff82",
            physical_id=r"pnp:usb\vid_1532&pid_057d\rx1",
            feature_report_length=64, feature_report_sizes={"7": 64},
        )
        rep = bytearray(64)
        rep[0], rep[1], rep[2], rep[7], rep[8], rep[10] = 0x07, 0x02, 0x03, 0x07, 0x80, 66
        x = 0
        for b in rep[3:62]:
            x ^= b
        rep[62] = x
        dev = FeatureDevice(feature_replies=[bytes(rep)])
        with patch.object(runner.time, "sleep", lambda *_: None):
            statuses, _ = poll([row], dev)
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 66)
        self.assertEqual(dev.sent_features[0][62], 0x85)

    def test_waizowl_ogm_8k_and_darmoshark_n5_nordic_sum_a1(self):
        for pid, req_byte1, tail_byte, alt_layout in (
            (0x0723, 0x41, 0xDE, False),
            (0x0728, 0x41, 0xDE, True),
            (0x073C, 0x01, 0x1E, False),
        ):
            with self.subTest(pid=hex(pid), alt=alt_layout):
                row = collection(
                    vendor_id=0x1915, product_id=pid, product_string="NRF Mouse",
                    usage_page=0xFF0A, usage=1, path=b"nrf-ff0a",
                    physical_id=rf"pnp:usb\vid_1915&pid_{pid:04x}\rx1",
                    input_report_length=65, output_report_length=65,
                    input_report_sizes={"0": 65}, output_report_sizes={"0": 65},
                )
                rep = bytearray(64)
                rep[0], rep[3] = 0x41, 0x01
                if alt_layout:
                    rep[6], rep[7], rep[11] = 0x15, 0x19, 63
                else:
                    rep[6] = 63
                rep[63] = (0xA1 - sum(rep[:63])) & 0xFF
                dev = FakeDevice(replies=[bytes(rep)])
                statuses, _ = poll([row], dev)
                self.assertEqual(len(statuses), 1)
                self.assertEqual(statuses[0].level, 63)
                self.assertEqual(dev.writes[0][1], req_byte1)
                self.assertEqual(dev.writes[0][64], tail_byte)

    def test_asus_rog_keyboard_and_falchion_read_only_12_01(self):
        for pid, pct_idx in ((0x1B3F, 5), (0x1B04, 10)):
            with self.subTest(pid=hex(pid)):
                row = collection(
                    vendor_id=0x0B05, product_id=pid, product_string="ROG Keyboard",
                    usage_page=0xFF00, usage=1, path=b"rog-ff00",
                    physical_id=rf"pnp:usb\vid_0b05&pid_{pid:04x}\kbd1",
                    input_report_length=65, output_report_length=65,
                    input_report_sizes={"0": 65}, output_report_sizes={"0": 65},
                )
                rep = bytearray(64)
                rep[0], rep[1], rep[pct_idx], rep[8] = 0x12, 0x01, 91, 0x01
                dev = FakeDevice(replies=[bytes(rep)])
                statuses, _ = poll([row], dev)
                self.assertEqual(len(statuses), 1)
                self.assertEqual((statuses[0].level, statuses[0].charging, statuses[0].kind), (91, True, "keyboard"))
                self.assertEqual(dev.writes[0][:3], b"\x00\x12\x01")

    def test_vgn_ldms_redragon_m690_pro_and_logitech_g325(self):
        # VGN ldMs (Falcon 3 Extreme+, 33B A0/A0)
        row_vgn = collection(
            vendor_id=0x391D, product_id=0x1A29, product_string="Falcon 3 Extreme+",
            usage_page=0xFFA0, usage=2, path=b"vgn-ffa0",
            physical_id=r"pnp:usb\vid_391d&pid_1a29\rx1",
            input_report_length=33, output_report_length=33,
            input_report_sizes={"160": 33}, output_report_sizes={"160": 33},
        )
        rep_vgn = bytes([0xA0, 0x02, 0x25, 72]) + bytes(29)
        s_vgn, _ = poll([row_vgn], FakeDevice(replies=[rep_vgn]))
        self.assertEqual(len(s_vgn), 1)
        self.assertEqual(s_vgn[0].level, 72)

        # VGN ldMs 64B A0/A1 (#912 Falcon 3 Extreme 391D:1A2A real-hardware capture: A1 02 25 57 -> 87%)
        row_vgn64 = collection(
            vendor_id=0x391D, product_id=0x1A2A, product_string="Falcon 3 Extreme",
            usage_page=0xFFA0, usage=2, path=b"vgn-ffa0-64",
            physical_id=r"pnp:usb\vid_391d&pid_1a2a\rx1",
            input_report_length=64, output_report_length=64,
            input_report_sizes={"161": 64}, output_report_sizes={"160": 64},
        )
        rep_vgn64 = bytes([0xA1, 0x02, 0x25, 0x57]) + bytes(60)
        dev_vgn64 = FakeDevice(replies=[rep_vgn64])
        s_vgn64, _ = poll([row_vgn64], dev_vgn64)
        self.assertEqual(len(s_vgn64), 1)
        self.assertEqual(s_vgn64[0].name, "VGN Falcon 3 Extreme")
        self.assertEqual(s_vgn64[0].level, 87)
        self.assertFalse(s_vgn64[0].charging_known)
        self.assertEqual(len(dev_vgn64.writes), 1)
        self.assertEqual(len(dev_vgn64.writes[0]), 64)
        self.assertEqual(dev_vgn64.writes[0][:3], b"\xA0\x02\x25")

        # 33B A0/A0 fallback on 391D:1A2A still works if a unit exposes 33B reports,
        # and wrong report lengths/IDs send zero bytes.
        row_vgn33_1a2a = collection(
            vendor_id=0x391D, product_id=0x1A2A, product_string="Falcon 3 Extreme",
            usage_page=0xFFA0, usage=2, path=b"vgn-ffa0-33",
            physical_id=r"pnp:usb\vid_391d&pid_1a2a\rx2",
            input_report_length=33, output_report_length=33,
            input_report_sizes={"160": 33}, output_report_sizes={"160": 33},
        )
        s_vgn33, _ = poll([row_vgn33_1a2a], FakeDevice(replies=[rep_vgn]))
        self.assertEqual(len(s_vgn33), 1)
        self.assertEqual(s_vgn33[0].level, 72)
        dev_vgn_unproven = FakeDevice(replies=[rep_vgn64])
        row_vgn_wrong_id = collection(
            vendor_id=0x391D, product_id=0x1A2A, product_string="Falcon 3 Extreme",
            usage_page=0xFFA0, usage=2, path=b"vgn-ffa0-bad",
            physical_id=r"pnp:usb\vid_391d&pid_1a2a\rx3",
            input_report_length=64, output_report_length=64,
            input_report_sizes={"160": 64}, output_report_sizes={"160": 64},
        )
        s_vgn_bad, _ = poll([row_vgn_wrong_id], dev_vgn_unproven)
        self.assertEqual(s_vgn_bad, [])
        self.assertEqual(dev_vgn_unproven.writes, [])

        # Redragon M690 PRO (Feature 05 8B gate + read)
        row_rd = collection(
            vendor_id=0x258A, product_id=0x002F, product_string="Redragon M690 PRO",
            usage_page=0xFF00, usage=1, interface_number=1, path=b"rd-ff00",
            physical_id=r"pnp:usb\vid_258a&pid_002f\rx1",
            feature_report_length=8, feature_report_sizes={"5": 8},
        )
        gate_ok = bytes([0x05, 0x80, 0x01, 0, 0, 0, 0, 0])
        batt_ok = bytes([0x05, 0x90, 0x11, 58, 0, 0, 0, 0])
        dev_rd = FeatureDevice(feature_replies=[gate_ok, batt_ok])
        with patch.object(runner.time, "sleep", lambda *_: None):
            s_rd, _ = poll([row_rd], dev_rd)
        self.assertEqual(len(s_rd), 1)
        self.assertEqual(s_rd[0].level, 58)
        self.assertEqual(dev_rd.sent_features[0][:2], b"\x05\x80")
        self.assertEqual(dev_rd.sent_features[1][:2], b"\x05\x90")

        # Logitech G325 LIGHTSPEED
        row_g325 = collection(
            vendor_id=0x046D, product_id=0x0B21, product_string="G325 LIGHTSPEED",
            usage_page=0xFFA0, usage=1, interface_number=3, path=b"g325-ffa0",
            physical_id=r"pnp:usb\vid_046d&pid_0b21\rx1",
            input_report_length=64, output_report_length=64,
            input_report_sizes={"80": 64}, output_report_sizes={"80": 64},
        )
        rep_g325 = bytearray(64)
        rep_g325[0:3] = b"\x50\x23\x0B"
        rep_g325[5], rep_g325[9], rep_g325[12], rep_g325[13] = 0x10, 0x07, 84, 0x02
        s_g325, _ = poll([row_g325], FakeDevice(replies=[bytes(rep_g325)]))
        self.assertEqual(len(s_g325), 1)
        self.assertEqual((s_g325[0].level, s_g325[0].charging, s_g325[0].kind), (84, True, "headset"))


class Batch2ProviderTests(unittest.TestCase):
    def test_hecate_g5max_disambiguates_multiple_ff02_by_report_id_and_never_wakes_led(self):
        phys = r"pnp:usb\vid_35bb&pid_a00b\rx1"
        led_col = {
            "vendor_id": 0x35BB, "product_id": 0xA00B, "path": b"hecate-col04-led",
            "physical_id": phys, "usage_page": 0xFF02, "usage": 2,
            "input_report_sizes": {"237": 64}, "output_report_sizes": {"237": 64},
        }
        other_col = {
            "vendor_id": 0x35BB, "product_id": 0xA00B, "path": b"hecate-col02-other",
            "physical_id": phys, "usage_page": 0xFF02, "usage": 2,
            "input_report_sizes": {"1": 32}, "output_report_sizes": {"1": 32},
        }
        ctrl_col = {
            "vendor_id": 0x35BB, "product_id": 0xA00B, "path": b"hecate-col03-ctrl",
            "physical_id": phys, "usage_page": 0xFF02, "usage": 2,
            "input_report_sizes": {"208": 32}, "output_report_sizes": {"208": 32},
        }
        reply = bytes([0xD0, 0x35, 0xBB, 0x04, 0x00, 0x01, 78, 0x01]) + bytes(24)
        dev_led = FakeDevice()
        dev_ctrl = FakeDevice(replies=[reply])
        router = PathRouterDevice({b"hecate-col04-led": dev_led, b"hecate-col03-ctrl": dev_ctrl})
        with patch.object(hg.hidlist, "enumerate", return_value=[led_col, other_col, ctrl_col]), \
             patch.object(hg.hid, "device", return_value=router):
            statuses = hg.HecateG5MaxProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging, statuses[0].charging_known), (78, True, True))
        self.assertEqual(dev_led.writes, [])
        self.assertEqual(len(dev_ctrl.writes), 1)
        self.assertEqual(len(dev_ctrl.writes[0]), 32)
        self.assertEqual(dev_ctrl.writes[0][:5], bytes([0xD0, 0x35, 0xBB, 0x01, 0x00]))

        # Offline (linked == 0) -> no card
        off_reply = bytes([0xD0, 0x35, 0xBB, 0x04, 0x00, 0x00, 78, 0x00]) + bytes(24)
        with patch.object(hg.hidlist, "enumerate", return_value=[ctrl_col]), \
             patch.object(hg.hid, "device", return_value=FakeDevice(replies=[off_reply])):
            self.assertEqual(hg.HecateG5MaxProvider().poll(), [])

        # Out-of-range level (e.g. 150 or 255) must be rejected, never wrapped via modulo;
        # unknown charge byte (e.g. 0xFF) keeps level but marks charging_known=False.
        bad_lvl = bytes([0xD0, 0x35, 0xBB, 0x04, 0x00, 0x01, 150, 0x01]) + bytes(24)
        self.assertIsNone(hg.parse_reply(bad_lvl, hg.REPORT_WIRELESS, 32))
        unk_chg = bytes([0xD0, 0x35, 0xBB, 0x04, 0x00, 0x01, 64, 0xFF]) + bytes(24)
        self.assertEqual(hg.parse_reply(unk_chg, hg.REPORT_WIRELESS, 32), (64, False, False))

    def test_hyperx_cloud_flight_hp_and_ps_pids_and_asus_headset_pids(self):
        self.assertIn((0x0951, 0x1749), cf.PIDS)
        self.assertIn((0x03F0, 0x0E90), cf.PIDS)
        self.assertIn(0x1D41, ah.PIDS)
        self.assertIn(0x1AD3, ah.PIDS)

        hp_row = {
            "vendor_id": 0x03F0, "product_id": 0x0E90, "path": b"hp-flight",
            "physical_id": r"pnp:usb\vid_03f0&pid_0e90\rx1",
            "usage_page": 0xFF90, "usage": 0x0303,
            "input_report_length": 20, "output_report_length": 20,
            "input_report_sizes": {"33": 20}, "output_report_sizes": {"33": 20},
        }
        mv = 3900
        rep = bytes([0x21, 0xFF, 0x05, mv >> 8, mv & 0xFF]) + bytes(15)
        dev = FakeDevice(replies=[rep])
        with patch.object(cf.hidlist, "enumerate", side_effect=lambda v: [hp_row] if v == 0x03F0 else []), \
             patch.object(cf.hid, "device", return_value=dev):
            statuses = cf.HyperXCloudFlightProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertTrue(70 <= statuses[0].level <= 100)


if __name__ == "__main__":
    unittest.main()

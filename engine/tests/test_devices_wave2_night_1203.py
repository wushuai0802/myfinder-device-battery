"""Offline regressions for 2026-12-03 evening Wave 2 device batch."""
import os
import sys
import unittest
from unittest.mock import patch

ENGINE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if ENGINE not in sys.path:
    sys.path.insert(0, ENGINE)
TESTS_DIR = os.path.dirname(os.path.abspath(__file__))
if TESTS_DIR not in sys.path:
    sys.path.insert(0, TESTS_DIR)

import _hidstub  # noqa: E402, F401
from providers import atk_holtek, logitech_f2, nintendo_switch, nuphy_io, pulsar, vaxee
import server


class AkkoPulse01Tests(unittest.TestCase):
    def test_3554_fb2a_enrolled_and_reads_compx_reply(self):
        self.assertIn((0x3554, 0xFB2A), pulsar.AKKO_STRICT_IDS)
        self.assertEqual(pulsar.PIDS[0x3554][0xFB2A], "Akko Pulse01 8K Receiver")
        for holtek_pid in (0x10F0, 0x10F1, 0x1178):
            self.assertIn(holtek_pid, pulsar.ATK_DEDICATED_PIDS)

        reply = bytearray(17)
        reply[0] = 0x08
        reply[1] = 0x04
        reply[5] = 0x02
        reply[6] = 50
        reply[16] = (0x55 - sum(reply[:16])) & 0xFF

        row = {
            "vendor_id": 0x3554,
            "product_id": 0xFB2A,
            "product_string": "Akko 8K Receiver",
            "usage_page": 0xFF02,
            "usage": 0x0002,
            "interface_number": 1,
            "path": rb"\\?\hid#vid_3554&pid_fb2a&mi_01#akko",
            "physical_id": r"pnp:usb\vid_3554&pid_fb2a\serial01",
            "input_report_length": 17,
            "output_report_length": 17,
            "input_report_sizes": {"8": 17},
            "output_report_sizes": {"8": 17},
            "input_report_proof": "caps",
            "output_report_proof": "caps",
        }

        class _FakeCompX:
            def open_path(self, p): pass
            def set_nonblocking(self, f): pass
            def write(self, d): return len(d)
            def read(self, n, timeout_ms=0): return list(reply)
            def close(self): pass

        with patch.object(pulsar.hidlist, "enumerate",
                          side_effect=lambda vid=0: [row] if vid in (0, 0x3554) else []), \
             patch.object(pulsar.hid, "device", return_value=_FakeCompX()):
            statuses = pulsar.PulsarProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 50)
        self.assertIs(statuses[0].charging_known, False)


class VaxeeProviderTests(unittest.TestCase):
    def _row(self, pid=0x2001, feat_sizes=None):
        return {
            "vendor_id": 0x3057,
            "product_id": pid,
            "product_string": "VAXEE 4K Wireless 1.0",
            "usage_page": 0xFF05,
            "usage": 0x0001,
            "path": rb"\\?\hid#vid_3057&pid_2001&mi_01#vaxee",
            "physical_id": r"pnp:usb\vid_3057&pid_2001\vx01",
            "feature_report_length": 64,
            "feature_report_sizes": {"14": 64} if feat_sizes is None else feat_sizes,
        }

    def test_vaxee_reads_5pct_steps_and_charging(self):
        class _FakeVaxee:
            def __init__(self):
                self.sent = []
                self.closed = False

            def open_path(self, p): pass

            def send_feature_report(self, data):
                self.sent.append(bytes(data))
                return len(data)

            def get_feature_report(self, rid, length):
                cmd = self.sent[-1][2]
                resp = bytearray(64)
                resp[0] = 0x0E
                resp[1] = 0xA5
                resp[2] = cmd
                resp[5] = 17 if cmd == 0x0B else 1  # 85%, charging=True
                return list(resp)

            def close(self):
                self.closed = True

        fake = _FakeVaxee()
        with patch.object(vaxee.hidlist, "enumerate", return_value=[self._row()]), \
             patch.object(vaxee, "open_device", return_value=fake), \
             patch.object(vaxee.time, "sleep"):
            statuses = vaxee.VaxeeProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 85)
        self.assertIs(statuses[0].charging, True)
        self.assertIs(statuses[0].charging_known, True)
        self.assertEqual(len(fake.sent), 2)
        self.assertTrue(fake.closed)

    def test_vaxee_unproven_feature_zero_writes(self):
        with patch.object(vaxee.hidlist, "enumerate", return_value=[self._row(feat_sizes={})]), \
             patch.object(vaxee, "open_device") as mock_open:
            self.assertEqual(vaxee.VaxeeProvider().poll(), [])
        mock_open.assert_not_called()


class NuPhyIoProviderTests(unittest.TestCase):
    def _row(self, pid=0x1037, in_sizes=None):
        return {
            "vendor_id": 0x19F5,
            "product_id": pid,
            "product_string": "NuPhy Node 100 LP",
            "usage_page": 0x0001,
            "usage": 0x0000,
            "interface_number": 3,
            "path": rf"\\?\hid#vid_19f5&pid_{pid:04x}&mi_03#nuphy".encode(),
            "physical_id": rf"pnp:usb\vid_19f5&pid_{pid:04x}\np01",
            "input_report_length": 65,
            "output_report_length": 65,
            "input_report_sizes": {"0": 65} if in_sizes is None else in_sizes,
            "output_report_sizes": {"0": 65},
        }

    def test_nuphy_mode_and_checksummed_battery_and_twin_folding(self):
        self.assertEqual(
            server.CHARGING_TWINS.get((0x19F5, 0x1037)),
            (0x19F5, 0x2620),
        )

        # Mode = 2 -> offset = 2*64 + 32 = 160 (0x00A0), battery = 73 | 0x80 (73% charging)
        mode_resp = bytearray(64)
        mode_resp[0] = 0xAA
        mode_resp[1] = 0x04
        mode_resp[8] = 2

        batt_resp = bytearray(64)
        batt_resp[0] = 0xAA
        batt_resp[1] = 0x05
        batt_resp[2] = 0x00
        batt_resp[4] = 0x01
        batt_resp[5] = 0xA0
        batt_resp[6] = 0x00
        batt_resp[7] = 0x00
        batt_resp[8] = 73 | 0x80
        batt_resp[3] = sum(batt_resp[4:]) & 0xFF

        class _FakeNuPhy:
            def __init__(self):
                self.writes = []
                self.queue = []

            def open_path(self, p): pass
            def set_nonblocking(self, f): pass

            def write(self, data):
                raw = bytes(data)
                self.writes.append(raw)
                if raw[2] == 0x04:
                    self.queue.append(list(mode_resp))
                elif raw[2] == 0x05:
                    self.queue.append(list(batt_resp))
                return len(raw)

            def read(self, n, timeout_ms=0):
                return self.queue.pop(0) if self.queue else []

            def close(self): pass

        fake = _FakeNuPhy()
        with patch.object(nuphy_io.hidlist, "enumerate", return_value=[self._row()]), \
             patch.object(nuphy_io, "open_device", return_value=fake):
            statuses = nuphy_io.NuPhyIoProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 73)
        self.assertIs(statuses[0].charging, True)
        self.assertEqual(len(fake.writes), 2)

        # Bad checksum must be rejected
        bad = bytearray(batt_resp)
        bad[3] ^= 0xFF
        self.assertIsNone(nuphy_io.parse_battery_reply(bad, 0xA0))

    def test_nuphy_xor_key_decryption_and_diagnostic_classification(self):
        # NuPhyIO 2.2.7 WebHID XOR payload decoding (#1489): key = raw[2], data = raw[8] ^ key
        xor_key = 0x5A
        mode_resp = bytearray(64)
        mode_resp[0] = 0xAA
        mode_resp[1] = 0x04
        mode_resp[2] = xor_key
        mode_resp[8] = 3 ^ xor_key  # mode = 3 -> offset = 3*64 + 32 = 224 (0xE0)
        mode_resp[3] = sum(mode_resp[4:]) & 0xFF
        self.assertEqual(nuphy_io.parse_mode_reply(mode_resp), 3)

        batt_resp = bytearray(64)
        batt_resp[0] = 0xAA
        batt_resp[1] = 0x05
        batt_resp[2] = xor_key
        batt_resp[4] = 0x01
        batt_resp[5] = 0xE0
        batt_resp[6] = 0x00
        batt_resp[7] = 0x00
        batt_resp[8] = (86 | 0x80) ^ xor_key
        batt_resp[3] = sum(batt_resp[4:]) & 0xFF
        self.assertEqual(nuphy_io.parse_battery_reply(batt_resp, 0xE0), (86, True))

        # Decrypted zero byte must still be rejected (never fake a reading)
        zero_resp = bytearray(batt_resp)
        zero_resp[8] = 0x00 ^ xor_key
        zero_resp[3] = sum(zero_resp[4:]) & 0xFF
        self.assertIsNone(nuphy_io.parse_battery_reply(zero_resp, 0xE0))

        # Diagnostic distinguishes unparsed 0x05 reply from silent timeout
        prov = nuphy_io.NuPhyIoProvider()
        self.assertEqual(prov._classify_battery_failure([], 0x20), "NuPhy IO no reply within timeout")
        self.assertEqual(
            prov._classify_battery_failure([zero_resp], 0xE0),
            "NuPhy IO 05 unparsed off=E0 k=5A v=00",
        )
        bad_cs = bytearray(zero_resp)
        bad_cs[3] ^= 0x01
        self.assertEqual(prov._classify_battery_failure([bad_cs], 0xE0), "NuPhy IO 05 reply checksum mismatch")

    def test_nuphy_unproven_zero_writes(self):
        with patch.object(nuphy_io.hidlist, "enumerate", return_value=[self._row(in_sizes={})]), \
             patch.object(nuphy_io, "open_device") as mock_open:
            self.assertEqual(nuphy_io.NuPhyIoProvider().poll(), [])
        mock_open.assert_not_called()


class AtkHoltekProviderTests(unittest.TestCase):
    def _row(self, pid=0x1178, feat_sizes=None):
        return {
            "vendor_id": 0x373B,
            "product_id": pid,
            "product_string": "ATK 8K Nano Dongle",
            "usage_page": 0xFF10,
            "usage": 0x0001,
            "path": rb"\\?\hid#vid_373b&pid_1178&mi_01#holtek",
            "physical_id": r"pnp:usb\vid_373b&pid_1178\hk01",
            "feature_report_length": 9,
            "feature_report_sizes": {"0": 9} if feat_sizes is None else feat_sizes,
            "input_report_length": 17,
            "input_report_sizes": {"0": 17},
        }

    def test_holtek_reads_battery_charging_and_offline_gate(self):
        online_frame = [0x82, 1, 2, 0, 0, 0, 0, 0, 64 | 0x80, 1] + [0] * 6
        offline_frame = [0x82, 1, 2, 0, 0, 0, 0, 0, 64, 0] + [0] * 6

        class _FakeHoltek:
            def __init__(self, frame):
                self.frame = frame
                self.sent = []
                self.served = False

            def open_path(self, p): pass
            def set_nonblocking(self, f): pass

            def send_feature_report(self, data):
                self.sent.append(bytes(data))
                return len(data)

            def read(self, n, timeout_ms=0):
                if timeout_ms == 0 or self.served:
                    return []
                self.served = True
                return list(self.frame)

            def close(self): pass

        fake_on = _FakeHoltek(online_frame)
        with patch.object(atk_holtek.hidlist, "enumerate", return_value=[self._row()]), \
             patch.object(atk_holtek, "open_device", return_value=fake_on):
            statuses = atk_holtek.AtkHoltekProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 64)
        self.assertIs(statuses[0].charging, True)
        self.assertEqual(fake_on.sent, [bytes([0x00, 0x82, 0, 0, 0, 0, 0, 0, 0])])

        fake_off = _FakeHoltek(offline_frame)
        with patch.object(atk_holtek.hidlist, "enumerate", return_value=[self._row()]), \
             patch.object(atk_holtek, "open_device", return_value=fake_off):
            self.assertEqual(atk_holtek.AtkHoltekProvider().poll(), [])

    def test_holtek_unproven_zero_writes(self):
        with patch.object(atk_holtek.hidlist, "enumerate", return_value=[self._row(feat_sizes={})]), \
             patch.object(atk_holtek, "open_device") as mock_open:
            self.assertEqual(atk_holtek.AtkHoltekProvider().poll(), [])
        mock_open.assert_not_called()


class LogitechF2ProviderTests(unittest.TestCase):
    def _row(self, vid=0x046D, pid=0x0AD8, proven=True):
        return {
            "vendor_id": vid,
            "product_id": pid,
            "product_string": "G735 Wireless Gaming Headset",
            "usage_page": 0xFF03,
            "usage": 0x0001,
            "path": rb"\\?\hid#vid_046d&pid_0ad8&mi_03#g735",
            "physical_id": rf"pnp:usb\vid_{vid:04x}&pid_{pid:04x}\f201",
            "input_report_length": 271,
            "output_report_length": 271,
            "input_report_sizes": {"242": 271} if proven else {},
            "output_report_sizes": {"242": 271} if proven else {},
        }

    def test_g735_f2_two_step_hidpp_read(self):
        class _FakeF2:
            def __init__(self):
                self.writes = []
                self.queue = []

            def open_path(self, p): pass
            def set_nonblocking(self, f): pass

            def write(self, data):
                raw = bytes(data)
                self.writes.append(raw)
                idx, fnsw = raw[16], raw[17]
                resp = bytearray(271)
                resp[0] = 0xF2
                resp[1] = 0x00
                if idx == 0x00 and fnsw == 0x0B and raw[18] == 0x01 and raw[19] == 0x04:
                    resp[16], resp[17], resp[18] = 0x00, 0x0B, 0x09  # battery feature at index 9
                elif idx == 0x09 and fnsw == 0x0B:
                    resp[16], resp[17], resp[18], resp[19], resp[20] = 0x09, 0x0B, 81, 80, 1  # 81% charging
                self.queue.append(list(resp))
                return len(raw)

            def read(self, n, timeout_ms=0):
                if timeout_ms == 0:
                    return []
                return self.queue.pop(0) if self.queue else []

            def close(self): pass

        fake = _FakeF2()
        with patch.object(logitech_f2.hidlist, "enumerate",
                          side_effect=lambda vid=0: [self._row()] if vid == 0x046D else []), \
             patch.object(logitech_f2, "open_device", return_value=fake):
            statuses = logitech_f2.LogitechF2Provider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 81)
        self.assertIs(statuses[0].charging, True)
        self.assertEqual(len(fake.writes), 2)

    def test_g735_unproven_zero_writes(self):
        with patch.object(logitech_f2.hidlist, "enumerate",
                          side_effect=lambda vid=0: [self._row(proven=False)] if vid == 0x046D else []), \
             patch.object(logitech_f2, "open_device") as mock_open:
            self.assertEqual(logitech_f2.LogitechF2Provider().poll(), [])
        mock_open.assert_not_called()


class NintendoSwitchProviderTests(unittest.TestCase):
    def _row(self, pid=0x2009, proven=True):
        return {
            "vendor_id": 0x057E,
            "product_id": pid,
            "product_string": "Pro Controller",
            "usage_page": 0x0001,
            "usage": 0x0005,
            "path": rb"\\?\hid#vid_057e&pid_2009#procon",
            "physical_id": r"pnp:bthenum\vid_057e&pid_2009\sw01",
            "input_report_length": 49,
            "output_report_length": 49,
            "input_report_sizes": {"33": 49, "48": 49} if proven else {},
            "output_report_sizes": {"1": 49} if proven else {},
        }

    def test_switch_passive_first_and_subcmd_fallback(self):
        # 1) Queued 0x30 full report -> zero writes, 75% (step 3 -> 0x60) + charging (0x10) = 0x70
        class _PassiveSwitch:
            def __init__(self):
                self.writes = []
                self.queue = [[0x30, 0x01, 0x70, 0x00]]

            def open_path(self, p): pass
            def set_nonblocking(self, f): pass
            def write(self, data):
                self.writes.append(bytes(data))
                return len(data)
            def read(self, n, timeout_ms=0):
                return self.queue.pop(0) if self.queue else []
            def close(self): pass

        fake_p = _PassiveSwitch()
        with patch.object(nintendo_switch.hidlist, "enumerate", return_value=[self._row()]), \
             patch.object(nintendo_switch, "open_device", return_value=fake_p):
            statuses = nintendo_switch.NintendoSwitchProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 75)
        self.assertIs(statuses[0].charging, True)
        self.assertEqual(statuses[0].approx, "~")
        self.assertEqual(fake_p.writes, [])

        # 2) Empty queue -> sends one read-only DEVICE_INFO subcmd 0x02, reads 0x21 reply (step 2 -> 50%, not charging)
        class _ActiveSwitch:
            def __init__(self):
                self.writes = []
                self.queue = []

            def open_path(self, p): pass
            def set_nonblocking(self, f): pass

            def write(self, data):
                raw = bytes(data)
                self.writes.append(raw)
                self.queue.append([0x21, 0x02, 0x40, 0x00])
                return len(raw)

            def read(self, n, timeout_ms=0):
                if timeout_ms == 0:
                    return []
                return self.queue.pop(0) if self.queue else []

            def close(self): pass

        fake_a = _ActiveSwitch()
        with patch.object(nintendo_switch.hidlist, "enumerate", return_value=[self._row()]), \
             patch.object(nintendo_switch, "open_device", return_value=fake_a):
            statuses_a = nintendo_switch.NintendoSwitchProvider().poll()
        self.assertEqual(len(statuses_a), 1)
        self.assertEqual(statuses_a[0].level, 50)
        self.assertIs(statuses_a[0].charging, False)
        self.assertEqual(len(fake_a.writes), 1)
        self.assertEqual(fake_a.writes[0][10], 0x02)

    def test_switch_unproven_zero_writes(self):
        with patch.object(nintendo_switch.hidlist, "enumerate", return_value=[self._row(proven=False)]), \
             patch.object(nintendo_switch, "open_device") as mock_open:
            self.assertEqual(nintendo_switch.NintendoSwitchProvider().poll(), [])
        mock_open.assert_not_called()


if __name__ == "__main__":
    unittest.main()

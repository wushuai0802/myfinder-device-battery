"""Offline unit tests for 2026-12-03 hardware-verified LANGTU & BETOP KP20EB protocols."""
from __future__ import annotations

import unittest
from unittest.mock import patch

from test_battery_hub_batch1 import FeatureDevice
from test_families import FakeDevice, collection, families, poll
from providers import betop
from providers import langtu_m8led as m8


class LangtuKeyboardTests(unittest.TestCase):
    def test_langtu_1a2c_8fff_reading_and_asleep(self):
        loaded = families.load()
        self.assertIn("langtu_keyboard", loaded)
        row = collection(
            vendor_id=0x1A2C, product_id=0x8FFF, product_string="2.4 Wireless Device",
            usage_page=0xFF02, usage=2, path=b"langtu-ff02",
            physical_id=r"pnp:usb\vid_1a2c&pid_8fff\rx1",
            input_report_length=65, output_report_length=65,
            input_report_sizes={"0": 65}, output_report_sizes={"0": 65},
        )
        # Hardware-verified LANGTU T75 83% (hidapi strips leading report ID 0x00)
        reply_ok = bytes([0xAA, 0x55, 0xCC, 0x33, 0x0E, 83]) + bytes(58)
        dev = FakeDevice(replies=[reply_ok])
        statuses, _ = poll([row], dev)
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].kind, statuses[0].charging_known), (83, "keyboard", False))
        self.assertEqual(len(dev.writes[0]), 65)
        self.assertEqual(dev.writes[0][:6], bytes([0x00, 0xAA, 0x55, 0xCC, 0x33, 0x0E]))

        # Byte 5 == 0x00 (asleep/echo) -> no card
        reply_sleep = bytes([0xAA, 0x55, 0xCC, 0x33, 0x0E, 0x00]) + bytes(58)
        statuses_off, _ = poll([row], FakeDevice(replies=[reply_sleep]))
        self.assertEqual(statuses_off, [])


class LangtuM8LedTests(unittest.TestCase):
    def _entry(self, **overrides):
        row = {
            "vendor_id": 0xB6A4,
            "product_id": 0x40C1,
            "path": b"m8led-ff01",
            "physical_id": r"pnp:usb\vid_b6a4&pid_40c1\rx1",
            "usage_page": 0xFF01,
            "usage": 1,
            "feature_report_length": 41,
            "feature_report_sizes": {"6": 41},
        }
        row.update(overrides)
        return row

    def test_m8led_three_step_sequence_and_sleep_filtering(self):
        seed_reply = bytes([0x06]) + bytes(40)
        batt_reply = bytearray(41)
        batt_reply[0], batt_reply[3], batt_reply[8], batt_reply[10] = 0x06, 0x81, 0x03, 75
        dev = FeatureDevice(feature_replies=[seed_reply, bytes(batt_reply)])
        sleeps = []
        with patch.object(m8.hidlist, "enumerate", return_value=[self._entry()]), \
             patch.object(m8.hid, "device", return_value=dev), \
             patch.object(m8.time, "sleep", side_effect=sleeps.append):
            statuses = m8.LangtuM8LedProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].kind, statuses[0].charging_known), (75, "mouse", False))
        # Seed GetFeature precedes SetFeature, followed by >=300ms settle and GetFeature read
        self.assertEqual(len(dev.feature_gets), 2)
        self.assertEqual(len(dev.sent_features), 1)
        self.assertEqual(len(dev.sent_features[0]), 41)
        self.assertEqual((dev.sent_features[0][0], dev.sent_features[0][3]), (0x06, 0x81))
        self.assertIn(m8.SETTLE_S, sleeps)

        # Sleeping mouse (byte[10] == 0) -> no card
        sleep_reply = bytearray(41)
        sleep_reply[0], sleep_reply[3], sleep_reply[10] = 0x06, 0x81, 0x00
        dev_sleep = FeatureDevice(feature_replies=[seed_reply, bytes(sleep_reply), bytes(sleep_reply)])
        with patch.object(m8.hidlist, "enumerate", return_value=[self._entry()]), \
             patch.object(m8.hid, "device", return_value=dev_sleep), \
             patch.object(m8.time, "sleep", lambda *_: None):
            self.assertEqual(m8.LangtuM8LedProvider().poll(), [])

    def test_m8led_refuses_unproven_feature_length(self):
        dev = FeatureDevice()
        with patch.object(m8.hidlist, "enumerate", return_value=[self._entry(feature_report_length=64, feature_report_sizes={"6": 64})]), \
             patch.object(m8.hid, "device", return_value=dev):
            self.assertEqual(m8.LangtuM8LedProvider().poll(), [])
        self.assertEqual(dev.opened, [])
        self.assertEqual(dev.sent_features, [])

    def test_lingbao_m8_wireless_wired_and_hid_guard(self):
        import hid_guard
        import server

        # 2.4G wireless B6A4:4001 live (85%, not charging) and asleep (byte[9]==0)
        req_4001 = m8.make_request(1, pid=0x4001)
        self.assertEqual(len(req_4001), 41)
        self.assertEqual(req_4001[:9], [0x06, 0x00, 0x00, 0x81, 0x01, 0x00, 0x00, 0x00, 0x03])
        self.assertEqual(req_4001[9:], [0] * 32)
        rep_live = bytearray(41)
        rep_live[0], rep_live[3], rep_live[9], rep_live[10] = 0x06, 0x81, 0x01, 85
        dev_w = FeatureDevice(feature_replies=[bytes(rep_live)])
        info_4001 = self._entry(product_id=0x4001, physical_id=r"pnp:usb\vid_b6a4&pid_4001\rx1")
        with patch.object(m8.hidlist, "enumerate", return_value=[info_4001]), \
             patch.object(m8.hid, "device", return_value=dev_w), \
             patch.object(m8.time, "sleep", lambda *_: None):
            st, = m8.LangtuM8LedProvider().poll()
        self.assertEqual((st.name, st.level, st.charging, st.charging_known, st.wake_on_input),
                         ("凌豹 M8", 85, False, True, True))
        self.assertEqual(len(dev_w.feature_gets), 1)  # no seed read for Lingbao M8

        rep_asleep = bytearray(41)
        rep_asleep[0], rep_asleep[3], rep_asleep[9], rep_asleep[10] = 0x06, 0x81, 0x00, 85
        self.assertIsNone(m8.parse_reply(bytes(rep_asleep), pid=0x4001))

        # Charging bit on 4001 (0xD0 -> 80%, charging=True)
        rep_chg = bytearray(41)
        rep_chg[0], rep_chg[3], rep_chg[9], rep_chg[10] = 0x06, 0x81, 0x01, 0xD0
        dev_chg = FeatureDevice(feature_replies=[bytes(rep_chg)])
        with patch.object(m8.hidlist, "enumerate", return_value=[info_4001]), \
             patch.object(m8.hid, "device", return_value=dev_chg), \
             patch.object(m8.time, "sleep", lambda *_: None):
            st_chg, = m8.LangtuM8LedProvider().poll()
        self.assertEqual((st_chg.level, st_chg.charging, st_chg.charging_known), (80, True, True))

        # Wired node B6A4:4000 always reports charging=True
        info_4000 = self._entry(product_id=0x4000, path=b"m8-wired", physical_id=r"pnp:usb\vid_b6a4&pid_4000\c1")
        rep_wired = bytearray(41)
        rep_wired[0], rep_wired[3], rep_wired[9], rep_wired[10] = 0x06, 0x81, 0x00, 62
        dev_wired = FeatureDevice(feature_replies=[bytes(rep_wired)])
        with patch.object(m8.hidlist, "enumerate", return_value=[info_4000]), \
             patch.object(m8.hid, "device", return_value=dev_wired), \
             patch.object(m8.time, "sleep", lambda *_: None):
            st_wired, = m8.LangtuM8LedProvider().poll()
        self.assertEqual((st_wired.name, st_wired.level, st_wired.charging, st_wired.charging_known, st_wired.wake_on_input),
                         ("凌豹 M8", 62, True, True, False))

        # hid_guard allowlist enforces read-only Feature 0x81 frames and forbids Output write()
        pol = hid_guard.policy_for("langtu_m8led", allowed_paths=hid_guard.UNRESTRICTED_PATHS)
        for pid in (0x40C1, 0x4101, 0x4001, 0x4000):
            self.assertIsNone(pol.feature_validator(bytes(m8.make_request(5, pid=pid))))
        bad_feat = bytearray(m8.make_request(5, pid=0x4001))
        bad_feat[3] = 0x02
        self.assertIsNotNone(pol.feature_validator(bytes(bad_feat)))
        self.assertIsNotNone(pol.write_validator(bytes(m8.make_request(5, pid=0x4001))))
        self.assertEqual(server.CHARGING_TWINS.get((0xB6A4, 0x4000)), (0xB6A4, 0x4001))


class BetopKp20EbGateTests(unittest.TestCase):
    def _entry(self, vid=0x20BC, pid=0x5191):
        return {
            "vendor_id": vid,
            "product_id": pid,
            "product_string": "BETOP Kunpeng 20 EB",
            "path": b"betop-5191",
            "physical_id": rf"pnp:usb\vid_{vid:04x}&pid_{pid:04x}\rx1",
            "usage_page": 0x00FF,
            "usage": 0x0003,
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"2": 64},
            "output_report_sizes": {"2": 64},
        }

    def test_20bc_5191_writes_nothing_when_xinput_offline_and_reads_when_online(self):
        # Offline -> MUST NOT open or write!
        dev_off = FakeDevice()
        with patch.object(betop.hidlist, "enumerate", side_effect=lambda v: [self._entry()] if v == 0x20BC else []), \
             patch.object(betop.hid, "device", return_value=dev_off):
            p_off = betop.BetopProvider(xinput_online=lambda: False)
            self.assertEqual(p_off.poll(), [])
        self.assertEqual(dev_off.opened, [])
        self.assertEqual(dev_off.writes, [])

        # Online -> reads hardware-verified 69% plain reply
        reply = bytes([0x02, 0x15, 69, 0x00, 0x50]) + bytes(59)
        dev_on = FakeDevice(replies=[reply])
        with patch.object(betop.hidlist, "enumerate", side_effect=lambda v: [self._entry()] if v == 0x20BC else []), \
             patch.object(betop.hid, "device", return_value=dev_on):
            p_on = betop.BetopProvider(xinput_online=lambda: True)
            statuses = p_on.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging, statuses[0].kind), (69, False, "gamepad"))
        self.assertEqual(dev_on.writes[0][:2], b"\x02\x15")

    def test_20dd_5191_is_explicitly_excluded_and_never_opened(self):
        dev = FakeDevice()
        with patch.object(betop.hidlist, "enumerate", side_effect=lambda v: [self._entry(vid=0x20DD, pid=0x5191)] if v == 0x20DD else []), \
             patch.object(betop.hid, "device", return_value=dev):
            p = betop.BetopProvider(xinput_online=lambda: True)
            self.assertEqual(p.poll(), [])
        self.assertEqual(dev.opened, [])
        self.assertEqual(dev.writes, [])


if __name__ == "__main__":
    unittest.main()

"""Offline unit tests for Clean-Room Batch 1 absorption (battery-hub@577c5991 MIT).

Covers:
- crociris_x7 (36F9:AA20)
- raigor_1ea7 (1EA7:0066/0064, passive-first B5 67 heartbeat + B5 05 fallback)
- delux_m800_pro (248A:5B2F/5B2E, Feature 0C 33B with rolling sequenceAt & waitMs)
- ninjutso_sora_v3 (093A:EB02/E010, Feature 06 16B disambiguating dual FF01:0001)
- razer_blackshark_v3 (1532:0576/0579/057A, passive listen + 60s throttled 0x21)
- hyperx_stinger_core Cloud Core Wireless (0951:173F/1740)
- atk_n9_serial N9 Pro (373B:11CB/11CA) & N9 Ultra wired (373B:1203) + pulsar exclusion
"""
from __future__ import annotations

import unittest
from unittest.mock import patch

from test_families import FakeDevice, collection, families, poll, runner
from providers import atk_n9_serial as n9
from providers import hyperx_stinger_core as hx
from providers import pulsar


class FeatureDevice(FakeDevice):
    """Fake HID device supporting get_feature_report queues and recording sent frames."""

    def __init__(self, feature_replies=()):
        super().__init__()
        self._feat_replies = list(feature_replies)
        self.sent_features = []

    def send_feature_report(self, data):
        self.sent_features.append(bytes(data))
        return len(data)

    def get_feature_report(self, report_id, length):
        self.feature_gets.append((report_id, length))
        return self._feat_replies.pop(0) if self._feat_replies else b""


class PathRouterDevice:
    """Routes open_path() calls to per-path fake devices."""

    def __init__(self, by_path):
        self._by_path = dict(by_path)
        self._current = None

    def open_path(self, path):
        self._current = self._by_path[path]
        self._current.open_path(path)

    def write(self, data):
        return self._current.write(data)

    def read(self, length, timeout):
        return self._current.read(length, timeout)

    def send_feature_report(self, data):
        return self._current.send_feature_report(data)

    def get_feature_report(self, report_id, length):
        return self._current.get_feature_report(report_id, length)

    def close(self):
        if self._current is not None:
            self._current.close()


class Batch1DeclarativeFamiliesTests(unittest.TestCase):
    def test_crociris_x7_reading_charging_and_asleep(self):
        loaded = families.load()
        self.assertIn("crociris_x7", loaded)
        row = collection(
            vendor_id=0x36F9, product_id=0xAA20, product_string="X7 Receiver 8K",
            usage_page=0xFF0A, usage=1, path=b"crociris-ff0a",
            physical_id=r"pnp:usb\vid_36f9&pid_aa20\rx1",
            input_report_length=65, output_report_length=65,
            input_report_sizes={"0": 65}, output_report_sizes={"0": 65},
        )
        # Active linked 97%, charging
        reply_ok = bytes([0x55, 0x12, 0x05, 0x00, 0x01, 97, 0x00, 0x01]) + bytes(56)
        dev = FakeDevice(replies=[reply_ok])
        statuses, _ = poll([row], dev)
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging, statuses[0].charging_known), (97, True, True))
        self.assertEqual(dev.writes[0][:5], bytes([0x00, 0xAA, 0x12, 0x00, 0x00]))
        self.assertEqual(len(dev.writes[0]), 65)

        # Unlinked (low nibble 0) -> asleep, no card
        reply_off = bytes([0x55, 0x12, 0x05, 0x00, 0x00, 97, 0x00, 0x00]) + bytes(56)
        dev2 = FakeDevice(replies=[reply_off])
        statuses2, _ = poll([row], dev2)
        self.assertEqual(statuses2, [])

        # Linked flag 1 but percent == 0 -> asleep rule evaluated before variants
        reply_zero = bytes([0x55, 0x12, 0x05, 0x00, 0x00, 0x00, 0x00, 0x01]) + bytes(56)
        dev3 = FakeDevice(replies=[reply_zero])
        statuses3, _ = poll([row], dev3)
        self.assertEqual(statuses3, [])

    def test_raigor_1ea7_passive_first_zero_writes_and_register_fallback(self):
        row = collection(
            vendor_id=0x1EA7, product_id=0x0066, product_string="2.4G Mouse",
            usage_page=0xFFB5, usage=1, path=b"1ea7-ffb5",
            physical_id=r"pnp:usb\vid_1ea7&pid_0066\rx1",
            input_report_length=8, output_report_length=8,
            input_report_sizes={"181": 8}, output_report_sizes={"181": 8},
        )
        # Passive heartbeat B5 67 -> zero writes!
        hb = bytes([0xB5, 0x67, 0x00, 0x00, 0x00, 0x00, 0x01, 82])
        dev = FakeDevice(replies=[hb])
        statuses, _ = poll([row], dev)
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging_known), (82, False))
        self.assertEqual(dev.writes, [])

        # Quiet listen -> falls back to B5 05 register 0x94 dump
        other_reg = bytes([0xB5, 0x05, 0x90, 0x04, 0x00, 0x00, 0x11, 0x00])
        batt_reg = bytes([0xB5, 0x05, 0x94, 0x04, 0x00, 0x00, 65, 0x00])
        dev2 = FakeDevice(replies=[b"", other_reg, batt_reg])
        statuses2, _ = poll([row], dev2)
        self.assertEqual(len(statuses2), 1)
        self.assertEqual(statuses2[0].level, 65)
        self.assertEqual(dev2.writes, [bytes([0xB5, 0x05, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00])])

    def test_delux_m800_pro_feature_rolls_sequence_and_parses_level_and_charging(self):
        row = collection(
            vendor_id=0x248A, product_id=0x5B2F, product_string="Wireless-Receiver",
            usage_page=0xFF00, usage=1, path=b"delux-ff00",
            physical_id=r"pnp:usb\vid_248a&pid_5b2f\rx1",
            feature_report_length=33, feature_report_sizes={"12": 33},
        )
        stale = bytearray(33)
        stale[0] = 0x0C
        reply = bytearray(33)
        reply[0], reply[2], reply[18], reply[19] = 0x0C, 0x20, 74, 0x01
        dev1 = FeatureDevice(feature_replies=[bytes(stale), bytes(reply)])
        dev2 = FeatureDevice(feature_replies=[bytes(reply)])
        with patch.object(runner.time, "sleep", lambda *_: None):
            s1, _ = poll([row], dev1)
            s2, _ = poll([row], dev2)
        self.assertEqual(len(s1), 1)
        self.assertEqual((s1[0].level, s1[0].charging, s1[0].charging_known), (74, True, True))
        self.assertEqual(len(dev1.sent_features), 1)
        self.assertEqual(len(dev1.sent_features[0]), 33)
        self.assertEqual(dev1.sent_features[0][:4], bytes([0x0C, 0x01, 0x20, 0x00]))
        # Consecutive polls must increment the rolling sequence byte at offset 4.
        self.assertNotEqual(dev1.sent_features[0][4], dev2.sent_features[0][4])

    def test_ninjutso_sora_v3_disambiguates_dual_ff01_by_feature_report_06_proof(self):
        phys = r"pnp:usb\vid_093a&pid_eb02\rx1"
        other_ff01 = collection(
            vendor_id=0x093A, product_id=0xEB02, product_string="Ninjutso Sora V3",
            usage_page=0xFF01, usage=1, path=b"sora-ff01-other", physical_id=phys,
            feature_report_length=65, feature_report_sizes={"1": 65},
        )
        batt_ff01 = collection(
            vendor_id=0x093A, product_id=0xEB02, product_string="Ninjutso Sora V3",
            usage_page=0xFF01, usage=1, path=b"sora-ff01-batt", physical_id=phys,
            feature_report_length=16, feature_report_sizes={"6": 16},
        )
        reply = bytearray(16)
        reply[0], reply[1], reply[8] = 0x06, 0x12, 88
        dev_other = FeatureDevice()
        dev_batt = FeatureDevice(feature_replies=[bytes(reply)])
        router = PathRouterDevice({b"sora-ff01-other": dev_other, b"sora-ff01-batt": dev_batt})
        with patch.object(runner.time, "sleep", lambda *_: None):
            statuses, _ = poll([other_ff01, batt_ff01], router)
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging_known), (88, False))
        self.assertEqual(dev_other.sent_features, [])
        self.assertEqual(dev_batt.sent_features[0][:5], bytes([0x06, 0x12, 0x00, 0x00, 0x01]))

    def test_razer_blackshark_v3_pc_lineup_and_60s_cooldown(self):
        from providers.families import _ACTIVE_COOLDOWN_SECONDS
        self.assertEqual(_ACTIVE_COOLDOWN_SECONDS.get(("razer_blackshark_v3", "battery-query")), 60.0)
        for pid in (0x0576, 0x0579, 0x057A):
            with self.subTest(pid=hex(pid)):
                row = collection(
                    vendor_id=0x1532, product_id=pid, product_string="BlackShark V3 HID",
                    usage_page=0xFF14, usage=1, path=b"bsv3-ff14",
                    physical_id=rf"pnp:usb\vid_1532&pid_{pid:04x}\rx1",
                    input_report_length=64, output_report_length=64,
                    input_report_sizes={"2": 64}, output_report_sizes={"2": 64},
                )
                frame = bytearray(64)
                frame[:3] = b"\x02\x02\x60"
                frame[6], frame[9] = 0x05, 0x80
                frame[10:14] = bytes([0x21, 0x01, 0x01, 63])
                xor_val = 0
                for b in frame[:62]:
                    xor_val ^= b
                frame[62] = xor_val
                dev = FakeDevice(replies=[bytes(frame)])
                statuses, _ = poll([row], dev)
                self.assertEqual(len(statuses), 1)
                self.assertEqual((statuses[0].level, statuses[0].kind), (63, "headset"))
                self.assertEqual(dev.writes, [])  # passive listen succeeded without active query


class Batch1ProviderExtensionTests(unittest.TestCase):
    def test_hyperx_cloud_core_wireless_reads_voltage_and_handles_offline(self):
        entry = {
            "vendor_id": 0x0951, "product_id": 0x173F,
            "path": b"hyperx-cloud-core",
            "physical_id": r"pnp:usb\vid_0951&pid_173f\rx1",
            "usage_page": 0xFF00, "usage": 1,
            "feature_report_length": 64, "feature_report_sizes": {"255": 64},
        }
        # 3900 mV -> discharging curve estimate
        reply = bytearray(64)
        reply[0], reply[1], reply[3] = 0xFF, 0x12, 0xFE
        reply[11:13] = (3900).to_bytes(2, "little")
        dev = FeatureDevice(feature_replies=[bytes(reply)])
        with patch.object(hx.hidlist, "enumerate", side_effect=lambda v: [entry] if v == 0x0951 else []), \
             patch.object(hx.hid, "device", return_value=dev), \
             patch.object(hx.time, "sleep", lambda *_: None):
            statuses = hx.HyperXStingerCoreProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].name, "HyperX Cloud Core Wireless")
        self.assertTrue(50 <= statuses[0].level <= 80)
        self.assertFalse(statuses[0].charging_known)
        # Cloud Core skips CONNECTION_PREFIX and sends only BATTERY_PREFIX.
        self.assertEqual(len(dev.sent_features), 1)
        self.assertTrue(dev.sent_features[0].startswith(hx.BATTERY_PREFIX))

        # Early stale mv==0 followed by valid 3900 mV inside the 4-read window -> recovers
        stale_zero = bytearray(64)
        stale_zero[0], stale_zero[1], stale_zero[3] = 0xFF, 0x12, 0xFE
        dev_recover = FeatureDevice(feature_replies=[bytes(stale_zero), bytes(reply)])
        with patch.object(hx.hidlist, "enumerate", side_effect=lambda v: [entry] if v == 0x0951 else []), \
             patch.object(hx.hid, "device", return_value=dev_recover), \
             patch.object(hx.time, "sleep", lambda *_: None):
            recovered = hx.HyperXStingerCoreProvider().poll()
        self.assertEqual(len(recovered), 1)
        self.assertTrue(50 <= recovered[0].level <= 80)

        # Persistent mv == 0 across read window -> offline, no card
        off_reply = bytearray(64)
        off_reply[0], off_reply[1], off_reply[3] = 0xFF, 0x12, 0xFE
        dev_off = FeatureDevice(feature_replies=[bytes(off_reply)] * 4)
        with patch.object(hx.hidlist, "enumerate", side_effect=lambda v: [entry] if v == 0x0951 else []), \
             patch.object(hx.hid, "device", return_value=dev_off), \
             patch.object(hx.time, "sleep", lambda *_: None):
            self.assertEqual(hx.HyperXStingerCoreProvider().poll(), [])

    def test_atk_n9_pro_serial_normalization_and_pulsar_exclusion(self):
        for pid_hex in ("1204", "1203", "11CB", "11CA"):
            ok = n9.normalize_port_entry(
                rf"USB\VID_373B&PID_{pid_hex}&MI_05\7&1234&0&0005",
                rf"USB\VID_373B&PID_{pid_hex}\SER01",
                "COM6",
            )
            self.assertEqual(ok, (rf"pnp:usb\vid_373b&pid_{pid_hex.lower()}\ser01", "COM6"))
        # Mismatched child/parent PIDs must be rejected
        self.assertIsNone(n9.normalize_port_entry(
            r"USB\VID_373B&PID_11CB&MI_05\7&1234&0&0005",
            r"USB\VID_373B&PID_1204\SER01",
            "COM6",
        ))
        # pulsar never probes N9 serial PIDs
        for pid in (0x11CA, 0x11CB, 0x1203, 0x1204):
            self.assertIn(pid, pulsar.ATK_HEADSET_PIDS)


if __name__ == "__main__":
    unittest.main()

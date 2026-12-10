"""Offline regression tests for 2026-12-07 Wave 1 device fixes & adaptations.

Covers:
1. #2086/#2146 Inphic KP 8K ver=0116 (1D57:FA65) full INPHIC 8K model set & state 0x00/0x01
2. #2144 XIBERIA K03S (10D6:4801) t10_status 55 10 01 + 55 AA 55 AA 55 prelude & 03/00 charging
3. #2152 AULA SC580 (248D:5B5F) XC TECH M-series 4-byte ASCII model tag generalization
4. #2136 Valkyrie VK 75 Wireless Receiver (05AC:024F) on aula_keyboard
5. #2127 ZAP68 (3151:502F) on rongyuan_checksum
6. #2137 RK T98 2.4G (19F5:8F0B) on nuphy_io
7. #2143 Ninjutso Sora V2 8K (1915:AE8A/AE8C) compact 74B & wired AE11..AE16 on ninjutso_legacy
8. #1955/#2132 Dareu EM901 (260D:1016 wired & 260D:1026 2.4G) on dareu
9. Xiaomi Gaming Mouse 2 (2717:5111/5110) declarative family xiaomi_gaming2
"""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from types import SimpleNamespace
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import battery_hid as H
import families
from families import runner
from providers import aula_keyboard, aula_sc580se, dareu, fa6x_passive, ninjutso_legacy, nuphy_io


class InphicKp8kWave1Tests(unittest.TestCase):
    def test_kp8k_accepts_official_inphic_8k_models_and_state_00_or_01(self):
        # Official INPHIC web product table maps 0x71/0x76/0x77/0x78/0x79/0x90 to "Inphic KP 8K"
        for model in (0x71, 0x73, 0x74, 0x76, 0x77, 0x78, 0x79, 0x90, 0x93, 0x95):
            for state in (0x00, 0x01):
                for event in (0x40, 0x41):
                    frame = bytes([0x03, model, event, state, 67])
                    self.assertEqual(
                        fa6x_passive.parse_kp_8k_unnumbered_battery(frame, allow_in10_models=True),
                        67,
                    )
        # Synthetic states 0x02 (forced 100%) and 0x03 (charging animation) stay strictly rejected
        self.assertIsNone(fa6x_passive.parse_kp_8k_unnumbered_battery(bytes([0x03, 0x71, 0x41, 0x02, 100]), allow_in10_models=True))
        self.assertIsNone(fa6x_passive.parse_kp_8k_unnumbered_battery(bytes([0x03, 0x71, 0x41, 0x03, 80]), allow_in10_models=True))
        self.assertIsNone(fa6x_passive.parse_kp_8k_unnumbered_battery(bytes([0x03, 0x71, 0x41, 0x04, 80]), allow_in10_models=True))
        self.assertIsNone(fa6x_passive.parse_kp_8k_unnumbered_battery(bytes([0x03, 0x2A, 0x40, 0x01, 80]), allow_in10_models=True))

    def test_kp8k_runtime_receive_uses_full_model_set_for_kp_8k_product(self):
        provider = fa6x_passive.Fa6xPassiveProvider()
        info = {
            "vendor_id": 0x1D57,
            "product_id": 0xFA65,
            "usage_page": 0x000A,
            "usage": 0x0000,
            "release_number": 0x0116,
            "product_string": "Inphic KP 8K",
            "physical_id": "pnp:usb\\vid_1d57&pid_fa65\\kp8k",
            "path": b"kp8k-000a",
            "input_report_length": 5,
            "input_report_sizes": {"0": 5},
            "input_report_proof": "descriptor",
            "fa6x_variant": "kp_8k_unnumbered",
        }
        frames = [bytes([0x03, 0x71, 0x41, 0x00, 78])]

        class FakeDev:
            def read(self, _length, _timeout):
                return frames.pop(0) if frames else b""

        res = provider._receive(FakeDev(), info, newly_opened=True)
        self.assertEqual(res, (78, 0x71, False, False))


class XiberiaActions4801PreludeTests(unittest.TestCase):
    def test_xiberia_actions_4801_has_charging_variants_and_t10_prelude(self):
        fam = families.builtin_families()["xiberia_actions_4801"]
        read_names = [r.name for r in fam.reads]
        self.assertEqual(read_names, ["battery", "battery_556501", "t10_status"])
        t10 = fam.reads[2]
        self.assertEqual(t10.request, bytes([0x55, 0x10, 0x01]))
        self.assertEqual(t10.prelude, (bytes([0x55, 0xAA, 0x55, 0xAA, 0x55]),))
        self.assertEqual(t10.prelude_delay_ms, 2500)
        # Verify charging state 0x03 on 55 65 01
        r_chg = bytes([0x55, 0x65, 64, 0x03]) + bytes(60)
        parsed = runner.parse(fam.reads[1].reply, r_chg)
        self.assertEqual((parsed.kind, parsed.level, parsed.charging), ("reading", 64, True))
        # Verify t10_status online reply (byte[4]=01, byte[7]=0x80|82 -> 82%)
        r_t10 = bytes([0x55, 0x10, 0x01, 0x00, 0x01, 0x00, 0x00, 0x80 | 82]) + bytes(56)
        out_t10 = runner.parse(t10.reply, r_t10)
        self.assertEqual((out_t10.kind, out_t10.level, out_t10.charging), ("reading", 82, False))
        # Verify t10_status cold/asleep reply (byte[4]=00)
        r_cold = bytes([0x55, 0x10, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00]) + bytes(56)
        self.assertEqual(runner.parse(t10.reply, r_cold).kind, "asleep")
        # Verify #2557 XIBERIA K01S (10D6:4801 "K01S") enrolled while unrelated 10D6:4801 stays excluded
        k01s = fam.device_for(0x10D6, 0x4801, "K01S")
        self.assertIsNotNone(k01s)
        self.assertEqual(k01s.name, "XIBERIA K01S")
        self.assertIsNone(fam.device_for(0x10D6, 0x4801, "Baseus AeQur G10"))
        self.assertIn(("xiberia_actions_4801", 0x10D6, 0x4801), families._RECEIVER_PARENTS)


class AulaSc580ModelTagTests(unittest.TestCase):
    def _frame(self, tag=b"M137", pct=83, state=0, online=1):
        buf = bytearray(33)
        buf[0:7] = bytes([0x0C, 0x01, 0x20, 0x00, 0x01, 0x01, 0x10])
        buf[8:12] = tag
        buf[18] = pct
        buf[19] = state
        buf[21] = online
        return bytes(buf)

    def test_accepts_m057_m137_and_valid_m_series_tags_while_rejecting_other_vendors(self):
        self.assertEqual(aula_sc580se.parse_reply(self._frame(b"M057", 76, 0)), (76, False, ""))
        self.assertEqual(aula_sc580se.parse_reply(self._frame(b"M137", 83, 1)), (83, True, ""))
        self.assertEqual(aula_sc580se.parse_reply(self._frame(b"M058", 55, 2)), (55, False, ""))
        # Reject non-M tags or non-alnum tags
        self.assertIsNone(aula_sc580se.parse_reply(self._frame(b"X057", 76, 0)))
        self.assertIsNone(aula_sc580se.parse_reply(self._frame(b"M\x00\x00\x00", 76, 0)))
        self.assertIsNone(aula_sc580se.parse_reply(self._frame(b"M137", 83, 0, online=0)))

    def test_device_name_tracks_model_tag_per_device(self):
        p = aula_sc580se.AulaSc580seProvider()
        info_a = {"vendor_id": 0x248D, "product_id": 0x5B5F, "physical_id": "pnp:usb\\vid_248d&pid_5b5f\\a"}
        info_b = {"vendor_id": 0x248D, "product_id": 0x5B5F, "physical_id": "pnp:usb\\vid_248d&pid_5b5f\\b"}
        p._model_tags[p._device_key(info_a)] = b"M057"
        p._model_tags[p._device_key(info_b)] = b"M137"
        self.assertEqual(p.device_name(info_a), "AULA SC580SE")
        self.assertEqual(p.device_name(info_b), "AULA SC580")
        p._model_tags[p._device_key(info_b)] = b"M099"
        self.assertEqual(p.device_name(info_b), "AULA SC580")
        self.assertEqual(p.device_name(info_a), "AULA SC580SE")


class ValkyrieVk75Tests(unittest.TestCase):
    def test_vk75_candidate_and_mi3_pick(self):
        info_mi3 = {
            "vendor_id": 0x05AC,
            "product_id": 0x024F,
            "usage_page": 0xFF60,
            "usage": 0x0061,
            "interface_number": 3,
            "product_string": "VK 75 Wireless Receiver",
            "physical_id": "pnp:usb\\vid_05ac&pid_024f\\vk75",
            "path": b"vk75-mi3",
            "input_report_length": 33,
            "output_report_length": 33,
            "input_report_sizes": {"0": 33},
            "output_report_sizes": {"0": 33},
        }
        info_mi4 = dict(info_mi3, interface_number=4, path=b"vk75-mi4",
                        input_report_length=65, output_report_length=65,
                        input_report_sizes={"0": 65}, output_report_sizes={"0": 65})
        self.assertTrue(aula_keyboard.is_candidate_info(info_mi3))
        self.assertIn("VK 75 Wireless Receiver", aula_keyboard.SONIX_AA1018_FALLBACK_PRODUCTS)
        provider = aula_keyboard.AulaF108ProProvider()
        picked = provider._pick([info_mi3, info_mi4])
        self.assertIsNotNone(picked)
        self.assertEqual(picked["path"], b"vk75-mi3")
        self.assertEqual(provider.device_name(picked), "瓦尔基里 VK75")


class Zap68AndRkT98Tests(unittest.TestCase):
    def test_zap68_selected_by_rongyuan_checksum(self):
        fam = families.builtin_families()["rongyuan_checksum"]
        dev = fam.device_for(0x3151, 0x502F, "ZAP68")
        self.assertIsNotNone(dev)
        self.assertEqual(dev.name, "ZAP68")

    def test_rk_t98_8f0b_picked_by_nuphy_io(self):
        self.assertIn(0x8F0B, nuphy_io.PIDS)
        provider = nuphy_io.NuPhyIoProvider()
        info = {
            "vendor_id": 0x19F5,
            "product_id": 0x8F0B,
            "usage_page": 0x0001,
            "usage": 0x0000,
            "product_string": "RK T98 2.4G",
            "physical_id": "pnp:usb\\vid_19f5&pid_8f0b\\t98",
            "path": b"rkt98-0001",
            "input_report_length": 65,
            "output_report_length": 65,
            "input_report_sizes": {"0": 65},
            "output_report_sizes": {"0": 65},
        }
        picked = provider._pick([info])
        self.assertIsNotNone(picked)
        self.assertEqual(picked["product_id"], 0x8F0B)


class NinjutsoSoraV28kTests(unittest.TestCase):
    def _compact_reply(self, level=74, charging=1):
        frame = [4] + [0] * 73
        frame[16] = level
        frame[17] = charging
        csum = sum(frame[:71])
        frame[72], frame[73] = csum & 0xFF, csum >> 8
        return frame

    def test_compact_74b_request_and_parse(self):
        req = ninjutso_legacy.settings_request(2, compact=True)
        self.assertEqual(len(req), 74)
        self.assertEqual(req[:7], [4, 0x26, 0, 0, 1, 0, 2])
        frame = self._compact_reply(74, 1)
        self.assertEqual(ninjutso_legacy.parse_reply(frame, compact=True), (74, True, ""))
        # Default compact=False rejects 74-byte frames
        self.assertIsNone(ninjutso_legacy.parse_reply(frame))
        # Checksum mismatch rejected
        bad = list(frame)
        bad[72] ^= 1
        self.assertIsNone(ninjutso_legacy.parse_reply(bad, compact=True))

    def test_ae8a_8k_end_to_end_poll(self):
        info = {
            "vendor_id": 0x1915,
            "product_id": 0xAE8A,
            "usage_page": 0xFFA0,
            "usage": 0x0001,
            "product_string": "Ninjutso Sora V2 8K",
            "physical_id": "pnp:usb\\vid_1915&pid_ae8a\\sora8k",
            "path": b"sora8k-ffa0",
            "feature_report_length": 74,
            "feature_report_sizes": {"4": 74, "5": 32},
        }
        profile_reply = [5] + [0] * 31
        profile_reply[9] = 1
        frames = [profile_reply, self._compact_reply(68, 0)]
        reads, writes = [], []

        class Handle:
            def open_path(self, _p):
                pass
            def send_feature_report(self, f):
                writes.append(list(f))
                return len(f)
            def get_feature_report(self, rid, length):
                reads.append((rid, length))
                return frames.pop(0)
            def close(self):
                pass

        fake_hid = SimpleNamespace(device=Handle)
        with patch.object(H, "hid", fake_hid), \
                patch.object(H.hidlist, "enumerate", return_value=[info]), \
                patch.object(ninjutso_legacy, "time", SimpleNamespace(sleep=lambda _s: None)):
            statuses = ninjutso_legacy.NinjutsoLegacyProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].charging),
                         ("Ninjutso Sora V2 8K", 68, False))
        self.assertEqual(reads, [(5, 32), (4, 74)])
        self.assertEqual(len(writes[1]), 74)


class DareuEm901AndXiaomiGaming2Tests(unittest.TestCase):
    def test_dareu_1016_and_1026_picked(self):
        for pid, expected_name in ((0x1016, "Dareu EM901 (wired)"), (0x1026, "Dareu EM901")):
            info = {
                "vendor_id": 0x260D,
                "product_id": pid,
                "usage_page": 0xFF02,
                "usage": 0x0002,
                "physical_id": f"pnp:usb\\vid_260d&pid_{pid:04x}\\em901",
                "path": f"em901-{pid:04x}".encode(),
                "feature_report_length": 17,
                "feature_report_sizes": {"8": 17},
                "input_report_length": 17,
                "input_report_sizes": {"9": 17},
            }
            p = dareu.DareuProvider()
            picked = p._pick([info])
            self.assertIsNotNone(picked)
            self.assertEqual(p.device_name(picked), expected_name)

    def test_xiaomi_gaming2_family_loads_and_parses(self):
        fam = families.builtin_families()["xiaomi_gaming2"]
        self.assertEqual(fam.kind, "mouse")
        self.assertIsNotNone(fam.device_for(0x2717, 0x5111, "Xiaomi Gaming Mouse 2"))
        self.assertIsNotNone(fam.device_for(0x2717, 0x5110, "Xiaomi Gaming Mouse 2"))
        read = fam.reads[0]
        # Discharging (state 1 -> 59%)
        o1 = runner.parse(read.reply, bytes([0x05, 0x01, 0x16, 0x03, 0x01, 59]) + bytes(58))
        self.assertEqual((o1.kind, o1.level, o1.charging), ("reading", 59, False))
        # Discharging (state 3 -> 59%)
        o3 = runner.parse(read.reply, bytes([0x05, 0x01, 0x16, 0x03, 0x03, 59]) + bytes(58))
        self.assertEqual((o3.kind, o3.level, o3.charging), ("reading", 59, False))
        # Charging (state 2 -> 80%, charging=True)
        o2 = runner.parse(read.reply, bytes([0x05, 0x01, 0x16, 0x03, 0x02, 80]) + bytes(58))
        self.assertEqual((o2.kind, o2.level, o2.charging), ("reading", 80, True))
        # Full (state 4 -> 100%, charging=True)
        o4 = runner.parse(read.reply, bytes([0x05, 0x01, 0x16, 0x03, 0x04, 100]) + bytes(58))
        self.assertEqual((o4.kind, o4.level, o4.charging), ("reading", 100, True))
        # Still busy (byte 1 = 0x11) must not parse as a reading
        self.assertEqual(runner.parse(read.reply, bytes([0x05, 0x11, 0x16, 0x01, 0x00, 0x00]) + bytes(58)).kind, "rejected")


if __name__ == "__main__":
    unittest.main()

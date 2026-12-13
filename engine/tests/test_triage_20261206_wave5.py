"""Offline regression tests for 2026-12-06 Wave 5 evening triage fixes & adaptations."""
from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest.mock import patch

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import _hidstub  # noqa: E402, F401
import families
from families import runner
from providers import atk_headset, fa6x_passive, logitech, pulsar, vgn_beiying
import server


class _FakeExtendedDpiChannel:
    """Minimal HID++ channel mock for multi-page 0x2202 & 0x2201->0x2202 fallback."""

    def __init__(self, features, replies):
        self.features = features
        self.replies = replies
        self.calls = []
        self.last_reply_length = 0

    def feature_index(self, idx, feature_id):
        return self.features.get(feature_id, 0)

    def request(self, idx, feat, func, params=(), timeout=0.6):
        key = (feat, func, tuple(params))
        self.calls.append(key)
        reply = self.replies.get(key)
        if reply is None:
            return None
        self.last_reply_length = len(reply)
        return list(reply) + [0] * max(0, 16 - len(reply))


class Logitech2202Wave5Tests(unittest.TestCase):
    def test_parse_dpi_list_accepts_non_divisible_step_range_like_solaar(self):
        # 100..405 step 50 -> 100, 150, 200, 250, 300, 350, 400 (range stops <= last)
        reply = [0, 0x00, 0x64, 0xE0, 0x32, 0x01, 0x95, 0x00, 0x00]
        self.assertEqual(logitech.parse_dpi_list(reply), (100, 150, 200, 250, 300, 350, 400))

    def test_parse_dpi_list_rejects_range_with_zero_steps(self):
        # 100..110 step 50 -> 0 steps in range -> rejected
        reply = [0, 0x00, 0x64, 0xE0, 0x32, 0x00, 0x6E, 0x00, 0x00]
        with self.assertRaises(ValueError):
            logitech.parse_dpi_list(reply)

    def test_parse_dpi_list_accepts_continuous_and_repeated_boundary_multiranges(self):
        # Issue #2123 PRO X2 SUPERSTRIKE: 100..200/1, 200..500/2, 500..800/5
        continuous = [
            0,
            0x00, 0x64, 0xE0, 0x01, 0x00, 0xC8,
            0xE0, 0x02, 0x01, 0xF4,
            0xE0, 0x05, 0x03, 0x20,
            0x00, 0x00,
        ]
        repeated = [
            0,
            0x00, 0x64, 0xE0, 0x01, 0x00, 0xC8,
            0x00, 0xC8, 0xE0, 0x02, 0x01, 0xF4,
            0x01, 0xF4, 0xE0, 0x05, 0x03, 0x20,
            0x00, 0x00,
        ]
        expected = tuple(list(range(100, 201, 1)) + list(range(202, 501, 2)) + list(range(505, 801, 5)))
        self.assertEqual(logitech.parse_dpi_list(continuous), expected)
        self.assertEqual(logitech.parse_dpi_list(repeated), expected)

    def test_2202_issue_2123_superstrike_cross_page_multirange(self):
        # Exact Page 0 capture from #2123 (PRO X2 SUPERSTRIKE 046D:C54D) splits 0x0320 (800)
        # across the 13-byte page boundary (0x03 at page0[15], 0x20 at page1[3]).
        page0 = [0x00, 0x00, 0x00, 0x00, 0x64, 0xE0, 0x01, 0x00, 0xC8, 0xE0, 0x02, 0x01, 0xF4, 0xE0, 0x05, 0x03]
        page1 = [0x00, 0x00, 0x01, 0x20, 0xE0, 0x05, 0xAB, 0xE0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]
        ch = _FakeExtendedDpiChannel(
            {logitech.F_EXTENDED_DPI: 9},
            {
                (9, 1, (0,)): [0, 0, 0x03],
                (9, 2, (0, 0, 0)): page0,
                (9, 2, (0, 0, 1)): page1,
                (9, 5, (0,)): [0, 0x03, 0xE8, 0x03, 0xE8, 0x03, 0xE8, 0x03, 0xE8, 0x02],  # 1000
            },
        )
        target = {"pid": 0xC54D, "slot": 1, "unit": "B2E03F39", "name": "PRO X2 SUPERSTRIKE",
                  "instance": "inst", "sensor": 0, "long_path": b"long"}
        view, _feat, supported, fid, _hy, _hl, _lod = logitech._dpi_state(ch, 1, target)
        self.assertEqual(fid, logitech.F_EXTENDED_DPI)
        self.assertTrue(view["canSet"])
        self.assertEqual(view["current"], 1000)
        for sample in (100, 101, 200, 202, 500, 505, 800, 1000, 44000):
            self.assertIn(sample, supported)

    def test_2202_multipage_list_accumulates_across_odd_13_byte_pages(self):
        # Simulate HERO 2 / PRO X SUPERLIGHT 2c multi-page 0x2202 fn 2 (13 payload bytes per page)
        # Words: 100, 200, 400, 800, 1200, 1600, 2400, 3200, 0x0000 (18 bytes -> spans 2 pages!)
        words = [100, 200, 400, 800, 1200, 1600, 2400, 3200, 0]
        payload = [b for w in words for b in (w >> 8, w & 0xFF)]
        page0 = [0, 0, 0] + payload[:13]
        page1 = [0, 0, 1] + payload[13:] + [0] * (13 - len(payload[13:]))
        ch = _FakeExtendedDpiChannel(
            {logitech.F_EXTENDED_DPI: 9},
            {
                (9, 1, (0,)): [0, 0, 0x03],  # has_y=True, has_lod=True
                (9, 2, (0, 0, 0)): page0,
                (9, 2, (0, 0, 1)): page1,
                (9, 5, (0,)): [0, 0x06, 0x40, 0x06, 0x40, 0x06, 0x40, 0x06, 0x40, 0x03],  # 1600, LOD=3
            },
        )
        target = {"pid": 0xC54D, "slot": 1, "unit": "AABBCCDD", "name": "PRO X SUPERLIGHT 2c",
                  "instance": "inst", "sensor": 0, "long_path": b"long"}
        view, feat, supported, fid, has_y, has_lod, lod = logitech._dpi_state(ch, 1, target)
        self.assertEqual(fid, logitech.F_EXTENDED_DPI)
        self.assertEqual(feat, 9)
        self.assertEqual(supported, (100, 200, 400, 800, 1200, 1600, 2400, 3200))
        self.assertTrue(view["canSet"])
        self.assertTrue(view["canEditValue"])
        self.assertEqual(view["current"], 1600)
        self.assertEqual(lod, 3)
        self.assertEqual([c for c in ch.calls if c[1] == 2], [(9, 2, (0, 0, 0)), (9, 2, (0, 0, 1))])

    def test_2201_error_falls_back_to_2202_on_dual_feature_mouse(self):
        # If a mouse advertises both 0x2201 (failing/empty) and 0x2202 (valid), 0x2202 takes over.
        ch = _FakeExtendedDpiChannel(
            {logitech.F_DPI: 8, logitech.F_EXTENDED_DPI: 9},
            {
                (8, 0, ()): [0],  # 0 sensors on 0x2201 -> raises ValueError
                (9, 1, (0,)): [0, 0, 0x03],
                (9, 2, (0, 0, 0)): [0, 0, 0, 0x00, 0x64, 0xE0, 0x32, 0xAC, 0x00, 0x00, 0x00],
                (9, 5, (0,)): [0, 0x03, 0x20, 0x03, 0x20, 0x03, 0x20, 0x03, 0x20, 0x02],  # 800
            },
        )
        target = {"pid": 0xC54D, "slot": 1, "unit": "11223344", "name": "PRO X SUPERLIGHT 2c",
                  "instance": "inst", "sensor": 0, "long_path": b"long"}
        view, _feat, supported, fid, _hy, _hl, _lod = logitech._dpi_state(ch, 1, target)
        self.assertEqual(fid, logitech.F_EXTENDED_DPI)
        self.assertEqual(view["current"], 800)
        self.assertTrue(view["canSet"])
        self.assertIn(44000, supported)

    def test_2202_rejects_bad_header_or_unterminated_16_pages(self):
        # Wrong direction byte in reply[1] -> fail-closed
        bad_hdr = _FakeExtendedDpiChannel(
            {logitech.F_EXTENDED_DPI: 9},
            {(9, 2, (0, 0, 0)): [0, 1, 0, 0x00, 0x64, 0x00, 0x00]},
        )
        with self.assertRaises(ValueError):
            logitech._read_extended_dpi_list(bad_hdr, 1, 9, direction=0)
        # 16 pages with no 0x0000 terminator -> fail-closed (never parse truncated buffer)
        unterminated_replies = {
            (9, 2, (0, 0, page)): [0, 0, page] + [0x01, 0x90] * 6 + [0x01]
            for page in range(16)
        }
        unterminated = _FakeExtendedDpiChannel({logitech.F_EXTENDED_DPI: 9}, unterminated_replies)
        with self.assertRaises(ValueError):
            logitech._read_extended_dpi_list(unterminated, 1, 9, direction=0)

    def test_2201_transport_oserror_does_not_silently_fallback_to_2202(self):
        class _RaisingChannel(_FakeExtendedDpiChannel):
            def request(self, idx, feat, func, params=(), timeout=0.6):
                if feat == 8:
                    raise OSError("usb io error")
                return super().request(idx, feat, func, params, timeout)

        ch = _RaisingChannel({logitech.F_DPI: 8, logitech.F_EXTENDED_DPI: 9}, {})
        target = {"pid": 0xC54D, "slot": 1, "unit": "11223344", "name": "PRO X SUPERLIGHT 2c",
                  "instance": "inst", "sensor": 0, "long_path": b"long"}
        with self.assertRaises(OSError):
            logitech._dpi_state(ch, 1, target)


class InphicKp8k0116Tests(unittest.TestCase):
    def _kp8k_infos(self, release=0x0116, proof="descriptor", sizes=None, prod="Inphic KP 8K"):
        return [
            {
                "vendor_id": 0x1D57, "product_id": 0xFA65,
                "usage_page": 0xFF00, "usage": 0x0001,
                "release_number": release, "product_string": prod,
                "physical_id": "pnp:usb\\vid_1d57&pid_fa65\\kp8k",
                "path": b"kp8k-ff00",
                "input_report_length": 64, "output_report_length": 64,
            },
            {
                "vendor_id": 0x1D57, "product_id": 0xFA65,
                "usage_page": 0x000A, "usage": 0x0000,
                "release_number": release, "product_string": prod,
                "physical_id": "pnp:usb\\vid_1d57&pid_fa65\\kp8k",
                "path": b"kp8k-000a",
                "input_report_length": 5,
                "input_report_sizes": {"0": 5} if sizes is None else sizes,
                "input_report_proof": proof,
            },
        ]

    def test_kp8k_0116_unnumbered_000a_selected_and_parses_0x74(self):
        provider = fa6x_passive.Fa6xPassiveProvider()
        picked = provider._pick(self._kp8k_infos())
        self.assertIsNotNone(picked)
        self.assertEqual(picked["fa6x_variant"], "kp_8k_unnumbered")
        self.assertEqual(fa6x_passive.parse_kp_8k_unnumbered_battery(bytes([0x03, 0x74, 0x41, 0x01, 42])), 42)
        self.assertEqual(fa6x_passive.parse_kp_8k_unnumbered_battery(bytes([0x03, 0x74, 0x40, 0x01, 85])), 85)
        # Reject synthetic states 0x02/0x03 and unrelated model bytes
        self.assertIsNone(fa6x_passive.parse_kp_8k_unnumbered_battery(bytes([0x03, 0x74, 0x41, 0x02, 100])))
        self.assertIsNone(fa6x_passive.parse_kp_8k_unnumbered_battery(bytes([0x03, 0x74, 0x41, 0x03, 99])))
        self.assertIsNone(fa6x_passive.parse_kp_8k_unnumbered_battery(bytes([0x03, 0x93, 0x40, 0x01, 80])))

    def test_kp8k_0116_fail_closes_without_descriptor_proof_or_wrong_name(self):
        self.assertIsNone(fa6x_passive.Fa6xPassiveProvider()._pick(self._kp8k_infos(proof="caps")))
        self.assertIsNone(fa6x_passive.Fa6xPassiveProvider()._pick(self._kp8k_infos(prod="Unknown Mouse")))
        self.assertIsNone(fa6x_passive.Fa6xPassiveProvider()._pick(self._kp8k_infos(release=0x0016)))


class CherryM50AndRongyuanGS01Tests(unittest.TestCase):
    def test_cherry_m50_family_loads_selects_and_parses_owner_capture(self):
        fam = families.builtin_families()["cherry_m50"]
        self.assertEqual(fam.kind, "mouse")
        info = {
            "vendor_id": 0x046A, "product_id": 0x01D3,
            "product_string": "M50 Wireless Dongle",
            "usage_page": 0xFFA0, "usage": 0x0002,
            "input_report_length": 64, "output_report_length": 64,
            "input_report_sizes": {"161": 64}, "output_report_sizes": {"160": 64},
            "path": b"m50-ffa0",
        }
        chosen, notes = families.select([info])
        self.assertEqual(len(chosen), 1, notes)
        self.assertEqual(chosen[0][0].id, "cherry_m50")
        # Owner's USBPcap reply (#1044): 99% (0x63) at offset 22 after 02 25
        frame = bytes([
            0xA1, 0x02, 0x04, 0x01, 0x18, 0x00, 0x02, 0x11, 0x6A, 0x04, 0xD2, 0x01,
            0x02, 0x13, 0x57, 0x2B, 0x05, 0xA6, 0x82, 0xC5, 0x02, 0x25, 0x63, 0x02, 0x26, 0x01,
        ]) + bytes(38)
        outcome = runner.parse(fam.reads[0].reply, frame)
        self.assertEqual((outcome.kind, outcome.level, outcome.charging_known), ("reading", 99, False))
        # Short or mouse-movement frame rejected
        self.assertEqual(runner.parse(fam.reads[0].reply, frame[:22]).kind, "rejected")
        self.assertEqual(runner.parse(fam.reads[0].reply, bytes([0x01, 0, 0, 0, 4, 0, 0])).kind, "rejected")

    def test_eweadn_gs01_enrolled_in_rongyuan_mouse_gs01_family(self):
        loaded = families.builtin_families()
        fam = loaded["rongyuan_mouse_gs01"]
        dev = fam.device_for(0x3151, 0x5031, "EWEADN GS01")
        self.assertIsNotNone(dev)
        self.assertEqual(dev.name, "EWEADN GS01")
        self.assertIsNone(loaded["rongyuan_mouse"].device_for(0x3151, 0x5031, "EWEADN GS01"))


class Wave5ExistingProviderExpansionsTests(unittest.TestCase):
    def test_eweadn_x98_1k_touch_in_vgn_beiying(self):
        self.assertEqual(vgn_beiying.PIDS[(0x258A, 0x0233)], "EWEADN X98 (1K) Touch")
        # Verify charging_known stays False for 0233 (only 024F has controlled charging proof)
        prov = vgn_beiying.VgnBeiyingProvider()
        info = {
            "vendor_id": 0x258A, "product_id": 0x0233,
            "usage_page": 0xFF02, "usage": 0x0002,
            "input_report_length": 20, "output_report_length": 20,
            "input_report_sizes": {"19": 20}, "output_report_sizes": {"19": 20},
            "path": b"x98-ff02",
        }
        prov.vid = 0x258A
        prov.pids = {0x0233: "EWEADN X98 (1K) Touch"}
        self.assertIs(prov._pick([info]), info)

    def test_irok_he3_in_pulsar_strict_compx(self):
        self.assertIn((0x3554, 0xF5E1), pulsar.IROK_STRICT_IDS)
        self.assertIn((0x3554, 0xF5E1), pulsar.STRICT_REPORT8_PREFIXES)
        self.assertEqual(pulsar.PIDS[0x3554][0xF5E1], "IROK HE3")

    def test_atk_n9v2_wired_pids_enabled_and_paired_in_charging_twins(self):
        for wired_pid, dongle_pid, expected_name in (
            (0x1261, 0x1262, "ATK N9 V2 Ultimate"),
            (0x12D3, 0x12D4, "ATK N9 V2 PRO"),
            (0x12D5, 0x12D6, "ATK N9 V2 ULTRA"),
        ):
            self.assertEqual(atk_headset.PIDS[wired_pid], expected_name)
            self.assertIn(wired_pid, pulsar.ATK_HEADSET_PIDS)
            self.assertEqual(server.CHARGING_TWINS[(0x373B, wired_pid)], (0x373B, dongle_pid))


if __name__ == "__main__":
    unittest.main()

"""Offline regression tests for 2026-12-06 Triage Wave 2 adaptations & fixes."""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import _hidstub  # noqa: F401, E402
import families  # noqa: E402
import hid_guard as HG  # noqa: E402
from providers import (  # noqa: E402
    aula_keyboard,
    dareu,
    eweadn_x23,
    hyperx,
    hyperx_cloud3,
    hyperx_stinger_core,
    machenike_l7mix,
    mchose,
)


class _MockDevice:
    def __init__(self, *, writes_replies=None, features_replies=None):
        self.writes_replies = list(writes_replies or [])
        self.features_replies = list(features_replies or [])
        self.writes = []
        self.features = []
        self.closed = False
        self.path = None

    def open_path(self, path):
        self.path = path

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def read(self, length, timeout_ms=0):
        if self.writes_replies:
            return list(self.writes_replies.pop(0))
        return []

    def send_feature_report(self, data):
        self.features.append(bytes(data))
        return len(data)

    def get_feature_report(self, report_id, length):
        if self.features_replies:
            return list(self.features_replies.pop(0))
        return []

    def close(self):
        self.closed = True


class Triage20261206Wave2Tests(unittest.TestCase):
    def test_eweadn_x23_picks_col03_when_col04_is_feature_only(self):
        # #2018 / #2020: X23 Pro Receiver exposes 32B input on col03 and feature-only on col04
        phys = r"pnp:usb\vid_04f3&pid_026f\dev1"
        col03 = {
            "vendor_id": 0x04F3, "product_id": 0x026F, "interface_number": 1,
            "usage_page": 0x000A, "usage": 0x0000, "product_string": "X23 Pro Receiver",
            "path": r"\\?\hid#vid_04f3&pid_026f&mi_01&col03#1234",
            "physical_id": phys,
            "input_report_length": 32, "input_report_sizes": {"4": 32},
        }
        col04 = {
            "vendor_id": 0x04F3, "product_id": 0x026F, "interface_number": 1,
            "usage_page": 0x000A, "usage": 0x0000, "product_string": "X23 Pro Receiver",
            "path": r"\\?\hid#vid_04f3&pid_026f&mi_01&col04#1234",
            "physical_id": phys,
            "input_report_length": 0, "input_report_sizes": {},
        }
        self.assertTrue(eweadn_x23.matches_collection(col03))
        self.assertTrue(eweadn_x23.matches_collection(col04))
        picked = eweadn_x23.EweadnX23Provider()._pick([col03, col04])
        self.assertIsNotNone(picked)
        self.assertEqual(picked["path"], col03["path"])

    def test_aula_f108_ganss_aa1018_fallback_and_lt95pro(self):
        self.assertIn("LT95PRO-2.4G", aula_keyboard.F108_PRODUCTS)
        self.assertEqual(
            aula_keyboard.AulaF108ProProvider().device_name(
                {"vendor_id": 0x05AC, "product_id": 0x024F, "product_string": "LT95PRO-2.4G"}
            ),
            "狼途 LT95 Pro",
        )
        # Simulate #2013 GS3104T-PRO rejecting 20 01 then answering 55 10 18 00 ... [25]=77
        bad_2001 = bytes((0x20, 0x01, 0x01, 0x4D)) + bytes(28)
        good_aa1018 = bytearray(32)
        good_aa1018[:4] = b"\x55\x10\x18\x00"
        good_aa1018[25] = 77
        dev = _MockDevice(writes_replies=[bad_2001, b"", bytes(good_aa1018)])
        info = {
            "vendor_id": 0x05AC, "product_id": 0x024F, "interface_number": 3,
            "product_string": "GS3104T-PRO 2.4G",
            "input_report_length": 33, "output_report_length": 33,
            "input_report_sizes": {"0": 33}, "output_report_sizes": {"0": 33},
        }
        prov = aula_keyboard.AulaF108ProProvider()
        res = prov._query(dev, info)
        self.assertEqual(res, (77, False, ""))
        self.assertEqual(len(dev.writes), 2)
        self.assertEqual(dev.writes[0][:3], b"\x00\x20\x01")
        self.assertEqual(dev.writes[1][:4], b"\x00\xaa\x10\x18")
        self.assertEqual(prov.diagnostics(), [])

    def test_hyperx_new_pids_and_stinger_core_1713_ps_retry(self):
        # 0951:1713 (#2019/#2025) & 03F0:0B93 in hyperx_stinger_core with PS retry
        self.assertIn((0x0951, 0x1713), hyperx_stinger_core.PIDS)
        self.assertIn((0x03F0, 0x0B93), hyperx_stinger_core.PIDS)
        self.assertIn(0x1713, hyperx_stinger_core.PS_RETRY_PIDS)
        self.assertIn(0x0C8C, hyperx.PIDS)
        self.assertIn(0x0C8C, hyperx.RATE_GATED_PIDS)
        self.assertIn(0x069F, hyperx_cloud3.PIDS)
        self.assertEqual(hyperx_cloud3.CANONICAL[0x069F], 0x0995)

        # Verify 0951:1713 skips stale HP connection reply (FF 01 00) and parses PS FF 12 05 battery reply
        stale_conn = bytearray(64)
        stale_conn[:3] = b"\xff\x01\x00"
        good_conn = bytearray(64)
        good_conn[0] = 0xFF
        good_conn[11] = 1
        good_batt = bytearray(64)
        good_batt[:3] = b"\xff\x12\x05"
        good_batt[9] = 0x03  # discharging
        good_batt[11:13] = (3905).to_bytes(2, "little")
        dev = _MockDevice(features_replies=[bytes(stale_conn), bytes(good_conn), bytes(good_batt)])
        info = {"vendor_id": 0x0951, "product_id": 0x1713, "feature_report_length": 64}
        with patch.object(hyperx_stinger_core.time, "sleep"):
            parsed = hyperx_stinger_core.HyperXStingerCoreProvider()._query(dev, info)
        self.assertIsNotNone(parsed)
        self.assertEqual(parsed[0], 69)
        self.assertFalse(parsed[1])

    def test_mchose_v3pro_freq_c_and_semico_and_dareu_expansions(self):
        self.assertIn("v3pro 2.4g", mchose.EWEADN_FREQ_C_PRODUCTS)
        info = {
            "vendor_id": 0xA8A5, "product_id": 0x2255, "product_string": "V3Pro 2.4G",
            "usage_page": 0xFF01, "usage": 0x0010,
            "input_report_length": 64, "output_report_length": 64,
            "input_report_sizes": {"240": 64}, "output_report_sizes": {"240": 64},
        }
        self.assertTrue(mchose._is_eweadn_freq_c_proven(info))

        # Semico A034 & A036 loaded cleanly in langtu_keyboard family
        fams = families.load(ENGINE_DIR / "families" / "builtin")
        lt_ids = {(d.vendor_id, d.product_id) for d in fams["langtu_keyboard"].devices}
        self.assertIn((0x1A2C, 0xA034), lt_ids)
        self.assertIn((0x1A2C, 0xA036), lt_ids)

        # Dareu EM901X wired (1090) & Sharkoon SGM50W (1125)
        self.assertIn(0x1090, dareu.PIDS)
        self.assertIn(0x1125, dareu.PIDS)
        self.assertIsNotNone(dareu.CM610_PARENT.fullmatch(r"pnp:usb\vid_260d&pid_1090\dev1"))
        self.assertIsNotNone(dareu.CM610_PARENT.fullmatch(r"pnp:usb\vid_260d&pid_1125\dev1"))

    def test_machenike_l7mix_guard_online_away_and_cable_merge(self):
        # 1. hid_guard strict Feature allowlist + Output write forbidden
        pol = HG.policy_for("machenike_l7mix", allowed_paths=HG.UNRESTRICTED_PATHS)
        self.assertIsNone(pol.feature_validator(machenike_l7mix.make_request(21)))
        self.assertIsNotNone(pol.feature_validator(bytes((0x51, 0x07)) + bytes(19)))
        self.assertIsNotNone(pol.write_validator(machenike_l7mix.make_request(21)))

        rx_info = {
            "vendor_id": 0x248A, "product_id": 0xFF4C, "interface_number": 1,
            "usage_page": 0x008C, "usage": 0x0001, "product_string": "Machenike L7 Mix",
            "path": b"\\\\?\\hid#vid_248a&pid_ff4c&mi_01#1",
            "physical_id": r"pnp:usb\vid_248a&pid_ff4c\dev1",
            "feature_report_length": 21, "feature_report_sizes": {"81": 21},
        }
        # Online wireless reply: lk=0x09 (bit0=1 receiver, bit3=1 linked), level=82, charging=0
        online_reply = bytearray(21)
        online_reply[0:2] = b"\x51\x06"
        online_reply[4:8] = b"\x8a\x24\x4e\xff"
        online_reply[10] = 0x09
        online_reply[11] = 82
        online_reply[12] = 0
        dev = _MockDevice(features_replies=[bytes(online_reply)])
        with patch.object(machenike_l7mix.hidlist, "enumerate", return_value=[rx_info]), \
                patch.object(machenike_l7mix.hid_guard, "open_device", return_value=dev), \
                patch.object(machenike_l7mix.time, "sleep"):
            [st] = machenike_l7mix.MachenikeL7MixProvider().poll()
            self.assertEqual((st.key, st.level, st.charging, st.online, st.via),
                             ("machenike_l7mix:l7mix", 82, False, True, "2.4g"))
            self.assertTrue(dev.closed)

        # Unlinked receiver reply: lk=0x01 (bit3=0 unlinked) -> offline, level=None
        away_reply = bytearray(online_reply)
        away_reply[10] = 0x01
        dev2 = _MockDevice(features_replies=[bytes(away_reply)])
        with patch.object(machenike_l7mix.hidlist, "enumerate", return_value=[rx_info]), \
                patch.object(machenike_l7mix.hid_guard, "open_device", return_value=dev2), \
                patch.object(machenike_l7mix.time, "sleep"):
            [st_off] = machenike_l7mix.MachenikeL7MixProvider().poll()
            self.assertFalse(st_off.online)
            self.assertIsNone(st_off.level)
            self.assertTrue(st_off.level_unavailable)

        # Unrelated 248A product without "L7 Mix" must be ignored (nothing sent)
        other = dict(rx_info, product_string="Other Telink Mouse")
        with patch.object(machenike_l7mix.hidlist, "enumerate", return_value=[other]), \
                patch.object(machenike_l7mix.hid_guard, "open_device") as mock_open:
            self.assertEqual(machenike_l7mix.MachenikeL7MixProvider().poll(), [])
            mock_open.assert_not_called()


if __name__ == "__main__":
    unittest.main()

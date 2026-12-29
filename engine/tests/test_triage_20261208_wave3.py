"""Offline regression tests for 2026-12-08 Evening Triage Wave 3 (#2318-#2342):
- #2319 Ninjutso Sora V2 (1915:AE1C): raw-descriptor fallback allow-list in topology.py
- #2328 EWEADN S7Max (372E:106E): waitMs=100 + reply[4] in (0x00, 0x02) in eweadn_beiyin.json
- #2332 Corsair K65 PLUS Wireless (1B1C:2B07): Bragi 65B framed battery query with kind="keyboard"
- #2322 AULA F-NB98 (05AC:024F "KB98 Dongle"): aula_keyboard MI_03 enrollment + AA 10 18 fallback
"""
from __future__ import annotations

import pathlib
import sys
import unittest
from unittest.mock import patch

ENGINE = pathlib.Path(__file__).resolve().parents[1]
TESTS = pathlib.Path(__file__).resolve().parent
for p in (str(TESTS), str(ENGINE)):
    if p not in sys.path:
        sys.path.insert(0, p)

import _hidstub  # noqa: F401
import families
from families import runner as family_runner
from providers import aula_keyboard as AK
from providers import corsair as C


class _FakeK65Dongle:
    def __init__(self, bat_reply):
        self._bat_reply = list(bat_reply)
        self._pending = []
        self.writes = []

    def open_path(self, path):
        self.path = path

    def write(self, data):
        buf = bytes(data)
        self.writes.append(buf)
        if len(buf) == 65 and list(buf[:4]) == [0x00, 0x09, 0x02, 0x0F]:
            self._pending.append(self._bat_reply)
        return len(buf)

    def read(self, length, timeout_ms=0):
        if self._pending:
            return list(self._pending.pop(0))
        return []

    def close(self):
        pass


class Triage20261208Wave3Tests(unittest.TestCase):
    def test_eweadn_beiyin_wait_and_seq_00_or_02_match(self):
        loaded = families.load()
        eb = loaded["eweadn_beiyin"]
        self.assertEqual(eb.reads[0].wait_ms, 100)
        reply_spec = eb.reads[0].reply
        s7max = eb.device_for(0x372E, 0x106E, "EWEADN S7Max")
        self.assertIsNotNone(s7max)

        # seq=0x02 reply (03 50 00 0B 02 01 49 -> 73%, not charging)
        f02 = bytearray(64)
        f02[:7] = [0x03, 0x50, 0x00, 0x0B, 0x02, 0x01, 0x49]
        r02 = family_runner.parse(reply_spec, bytes(f02))
        self.assertEqual((r02.kind, r02.level, r02.charging), ("reading", 73, False))

        # seq=0x00 reply (03 50 00 0B 00 01 C8 -> 72%, charging)
        f00 = bytearray(64)
        f00[:7] = [0x03, 0x50, 0x00, 0x0B, 0x00, 0x01, 0x80 | 72]
        r00 = family_runner.parse(reply_spec, bytes(f00))
        self.assertEqual((r00.kind, r00.level, r00.charging), ("reading", 72, True))

        # Unrelated byte[4] (e.g. 0x01 or 0x03) must still be rejected
        for bad_b4 in (0x01, 0x03, 0x04, 0xFF):
            fb = bytearray(64)
            fb[:7] = [0x03, 0x50, 0x00, 0x0B, bad_b4, 0x01, 50]
            self.assertEqual(family_runner.parse(reply_spec, bytes(fb)).kind, "rejected")

    def test_corsair_k65_plus_bragi_reports_keyboard_kind(self):
        self.assertIn(0x2B07, C.BRAGI_PIDS)
        self.assertEqual(C.BRAGI_KEYS[0x2B07], "corsair:k65-plus")
        self.assertEqual(C.BRAGI_KINDS[0x2B07], "keyboard")

        # Two confirming Bragi replies: 01 02 00 E8 03 (1000 -> 100%)
        bat_reply = bytearray(64)
        bat_reply[:5] = [0x01, 0x02, 0x00, 0xE8, 0x03]
        fake_dev = _FakeK65Dongle(bat_reply)

        info = {
            "vendor_id": C.CORSAIR_VID,
            "product_id": 0x2B07,
            "interface_number": 1,
            "usage_page": C.BRAGI_VENDOR_PAGE,
            "usage": C.BRAGI_USAGE,
            "product_string": "K65 PLUS Wireless Receiver",
            "path": rb"\\?\hid#vid_1b1c&pid_2b07&mi_01#k65",
        }
        prov = C.CorsairProvider()
        with patch.object(C.hidlist, "enumerate", return_value=[info]), \
             patch.object(C.hid, "device", return_value=fake_dev):
            statuses = prov.poll()

        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual(st.key, "corsair:k65-plus")
        self.assertEqual(st.name, "Corsair K65 PLUS Wireless")
        self.assertEqual(st.kind, "keyboard")
        self.assertEqual(st.level, 100)
        self.assertTrue(st.online)
        # Framed 65B Bragi write: 00 09 02 0F ...
        self.assertTrue(len(fake_dev.writes) >= 1)
        self.assertEqual(len(fake_dev.writes[0]), 65)
        self.assertEqual(list(fake_dev.writes[0][:4]), [0x00, 0x09, 0x02, 0x0F])

    def test_aula_fnb98_kb98_dongle_picks_mi03_and_excludes_mi04(self):
        mi03 = {
            "vendor_id": 0x05AC, "product_id": 0x024F,
            "interface_number": 3, "usage_page": 0xFF60, "usage": 0x0061,
            "product_string": "KB98 Dongle",
            "physical_id": r"pnp:usb\vid_05ac&pid_024f\kb98",
            "path": rb"\\?\hid#vid_05ac&pid_024f&mi_03#kb98",
            "input_report_length": 33, "output_report_length": 33,
            "input_report_sizes": {"0": 33}, "output_report_sizes": {"0": 33},
        }
        mi04 = dict(
            mi03, interface_number=4,
            path=rb"\\?\hid#vid_05ac&pid_024f&mi_04#kb98",
            input_report_length=65, output_report_length=65,
            input_report_sizes={"0": 65}, output_report_sizes={"0": 65},
        )
        self.assertTrue(AK.is_candidate_info(mi03))
        self.assertIn("KB98 Dongle", AK.SONIX_AA1018_FALLBACK_PRODUCTS)
        prov = AK.AulaF108ProProvider()
        picked = prov._pick([mi04, mi03])
        self.assertIsNotNone(picked)
        self.assertEqual(picked["interface_number"], 3)
        self.assertEqual(prov.device_name(picked), "狼蛛 F-NB98")

    def test_aula_fnb98_alt_product_string_picks_mi03_and_excludes_mi04(self):
        mi03 = {
            "vendor_id": 0x05AC, "product_id": 0x024F,
            "interface_number": 3, "usage_page": 0xFF60, "usage": 0x0061,
            "product_string": "F-NB98 Dongle",
            "physical_id": r"pnp:usb\vid_05ac&pid_024f\fnb98",
            "path": rb"\\?\hid#vid_05ac&pid_024f&mi_03#fnb98",
            "input_report_length": 33, "output_report_length": 33,
            "input_report_sizes": {"0": 33}, "output_report_sizes": {"0": 33},
        }
        mi04 = dict(
            mi03, interface_number=4,
            path=rb"\\?\hid#vid_05ac&pid_024f&mi_04#fnb98",
            input_report_length=65, output_report_length=65,
            input_report_sizes={"0": 65}, output_report_sizes={"0": 65},
        )
        self.assertTrue(AK.is_candidate_info(mi03))
        self.assertIn("F-NB98 Dongle", AK.SONIX_AA1018_FALLBACK_PRODUCTS)
        prov = AK.AulaF108ProProvider()
        picked = prov._pick([mi04, mi03])
        self.assertIsNotNone(picked)
        self.assertEqual(picked["interface_number"], 3)
        self.assertEqual(prov.device_name(picked), "狼蛛 F-NB98")
        # MI_04 only and unrelated 05AC:024F product strings must fail closed.
        self.assertIsNone(prov._pick([mi04]))
        unrelated = dict(mi03, product_string="Other 024F Dongle")
        self.assertFalse(AK.is_candidate_info(unrelated))
        self.assertIsNone(prov._pick([unrelated]))


if __name__ == "__main__":
    unittest.main()

"""Offline regression tests for v1.4.3-beta.2 Wave 1 (2026-12-05 morning triage):
- #1678 AOC GKM100 (1A2C:8FFF langtu_keyboard.json at4=0xFD variant)
- #1755 Jingzao JZ990 Pro V2 (0C45:FEF9 weikav_nut75.py "JZ990 Pro")
- #343  Astro A50 Gen 4 (9886:002C astro.py charging_known=True)
- #1819 Ausdom G02-G04 & M05-M06 (363C:FF9B et al. in ajazz_aj200.json)
- #1817 LEOBOG GM5 / GM5 Pro (04F3:026F eweadn_x23.py passive Report 0x04)
- #1842/#1843/#1821 aula_sc360se unproven proof diagnostic summary
- #1753 MCHOSE G7 parse_g7 strict charging byte == 1
"""
from __future__ import annotations

import pathlib
import sys
import types
import unittest
from unittest import mock

ENGINE = pathlib.Path(__file__).resolve().parents[1]
TESTS = pathlib.Path(__file__).resolve().parent
for p in (str(TESTS), str(ENGINE)):
    if p not in sys.path:
        sys.path.insert(0, p)

import _hidstub  # noqa: F401
import battery_hid
import families
from families import runner as family_runner
import server
from providers import aula_sc360se, eweadn_x23, mchose, weikav_nut75


class _FakeHidDev:
    def __init__(self, reads=None):
        self.opened = []
        self.writes = []
        self.closed = False
        self._reads = list(reads or [])

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        payload = bytes(data)
        self.writes.append(payload)
        return len(payload)

    def read(self, length, timeout_ms=0):
        if self._reads:
            return self._reads.pop(0)
        return b""

    def close(self):
        self.closed = True


class Beta2Wave1Tests(unittest.TestCase):
    def test_aoc_gkm100_1a2c_8fff_fd_and_0e_variants(self):
        loaded = families.load()
        spec = loaded["langtu_keyboard"]
        reply_spec = spec.reads[0].reply
        # AOC GKM100 (#1678): at4=0xFD, at5=0x62 (98%), at6=0x01 (unconfirmed -> charging_known=False)
        frame_fd = bytes([0xAA, 0x55, 0xCC, 0x33, 0xFD, 0x62, 0x01]) + bytes(57)
        out_fd = family_runner.parse(reply_spec, frame_fd)
        self.assertEqual((out_fd.kind, out_fd.level, out_fd.charging_known), ("reading", 98, False))
        # Original LANGTU at4=0x0E still works
        frame_0e = bytes([0xAA, 0x55, 0xCC, 0x33, 0x0E, 0x53, 0x00]) + bytes(57)
        out_0e = family_runner.parse(reply_spec, frame_0e)
        self.assertEqual((out_0e.kind, out_0e.level, out_0e.charging_known), ("reading", 83, False))
        # Asleep 0%
        frame_zero = bytes([0xAA, 0x55, 0xCC, 0x33, 0xFD, 0x00, 0x01]) + bytes(57)
        self.assertEqual(family_runner.parse(reply_spec, frame_zero).kind, "asleep")
        # Unknown at4=0xFF rejected
        frame_bad = bytes([0xAA, 0x55, 0xCC, 0x33, 0xFF, 0x55, 0x01]) + bytes(57)
        self.assertEqual(family_runner.parse(reply_spec, frame_bad).kind, "rejected")

    def test_jz990_pro_0c45_fef9_reads_and_excludes_unrelated_24g_dongle(self):
        jz_info = {
            "vendor_id": 0x0C45,
            "product_id": 0xFEF9,
            "path": b"\\\\?\\hid#vid_0c45&pid_fef9&mi_03#jz990",
            "product_string": "JZ990 Pro",
            "physical_id": r"pnp:usb\vid_0c45&pid_fef9\jz990",
            "usage_page": 0xFF60,
            "usage": 0x0061,
            "input_report_length": 65,
            "output_report_length": 65,
            "input_report_sizes": {"0": 65},
            "output_report_sizes": {"0": 65},
        }
        frame = bytearray(64)
        frame[:4] = b"\x55\x10\x30\x00"
        frame[25] = 87
        dev = _FakeHidDev(reads=[bytes(frame)])
        with mock.patch.object(battery_hid.hidlist, "enumerate", return_value=[jz_info]), \
             mock.patch.object(battery_hid, "hid", types.SimpleNamespace(device=lambda: dev)):
            cards = weikav_nut75.Nut75Provider().poll()
        self.assertEqual(len(cards), 1)
        self.assertEqual((cards[0].name, cards[0].level, cards[0].kind, cards[0].charging_known),
                         ("京造 JZ990 Pro", 87, "keyboard", False))
        self.assertEqual(dev.writes, [weikav_nut75.Nut75Provider.make_request()])

        self.assertEqual(server.recognized_candidate_count("weikav_nut75", [jz_info]), 1)
        other_fef9 = dict(jz_info, product_string="Unknown 2.4G Dongle")
        self.assertEqual(server.recognized_candidate_count("weikav_nut75", [other_fef9]), 0)
        dev2 = _FakeHidDev()
        with mock.patch.object(battery_hid.hidlist, "enumerate", return_value=[other_fef9]), \
             mock.patch.object(battery_hid, "hid", types.SimpleNamespace(device=lambda: dev2)):
            self.assertEqual(weikav_nut75.Nut75Provider().poll(), [])
        self.assertEqual(dev2.opened, [])

    def test_ausdom_g04_pro_363c_ff9b_enrolled_in_ajazz_aj200_family(self):
        loaded = families.load()
        spec = loaded["ajazz_aj200"]
        pids = {(d.vendor_id, d.product_id): d.name for d in spec.devices}
        self.assertEqual(pids[(0x363C, 0xFF9B)], "AUSDOM G04 Pro")
        self.assertEqual(pids[(0x363C, 0xFF9A)], "AUSDOM G04 Pro")
        self.assertEqual(pids[(0x363C, 0xFF9D)], "AUSDOM G04 Ultra")
        self.assertEqual(pids[(0x363C, 0xFF99)], "AUSDOM G03 Pro")
        # Wireless receiver reply (raw[20]==1, raw[18]==74%)
        reply = bytearray(64)
        reply[0], reply[1], reply[3], reply[17], reply[18], reply[20] = 0x0B, 0x13, 0x00, 0x00, 74, 0x01
        out_ausdom = family_runner.parse(spec.reads[0].reply, bytes(reply))
        self.assertEqual((out_ausdom.kind, out_ausdom.level, out_ausdom.charging_known), ("reading", 74, False))

    def test_leobog_gm5_pro_04f3_026f_passive_picks_unique_report_id4(self):
        col03_other = {
            "path": rb"\\?\HID#VID_04F3&PID_026F&MI_01&Col03#gm5#{test}",
            "vendor_id": 0x04F3,
            "product_id": 0x026F,
            "interface_number": 1,
            "usage_page": 0x000A,
            "usage": 0x0000,
            "product_string": "2.4G Wireless Receiver",
            "physical_id": r"pnp:usb\vid_04f3&pid_026f\gm5",
            "input_report_length": 32,
            "input_report_sizes": {"5": 32},
        }
        col04_id4 = dict(
            col03_other,
            path=rb"\\?\HID#VID_04F3&PID_026F&MI_01&Col04#gm5#{test}",
            input_report_sizes={"4": 32},
        )
        frame = bytes([0x04, 0x01, 0x02, 0x01, 88, 0x00]) + bytes(26)
        dev = _FakeHidDev(reads=[frame])
        provider = eweadn_x23.EweadnX23Provider()
        try:
            with mock.patch.object(eweadn_x23.hidlist, "enumerate", return_value=[col03_other, col04_id4]), \
                 mock.patch.object(eweadn_x23, "hid", types.SimpleNamespace(device=lambda: dev)):
                cards = provider.poll()
            self.assertEqual(len(cards), 1)
            self.assertEqual((cards[0].name, cards[0].level, cards[0].charging_known, cards[0].online),
                             ("2.4G 无线鼠标（04F3:026F）", 88, False, True))
            self.assertEqual(dev.opened, [col04_id4["path"]])
            self.assertEqual(dev.writes, [])
        finally:
            provider.close()

        # 0% placeholder on generic 2.4G Wireless Receiver must be ignored
        zero_frame = bytes([0x04, 0x00, 0x00, 0x00, 0x00, 0x00]) + bytes(26)
        self.assertIsNone(eweadn_x23.parse_report(zero_frame, 4, allow_zero=False))

    def test_aula_sc360se_unproven_reports_include_proof_summary(self):
        info = {
            "vendor_id": 0x249A,
            "product_id": 0x5C2F,
            "interface_number": 2,
            "usage_page": 0x0001,
            "usage": 0x0000,
            "path": rb"\\?\hid#vid_249a&pid_5c2f&mi_02#1",
            "physical_id": r"pnp:usb\vid_249a&pid_5c2f\xctech1",
            "input_report_length": 64,
            "output_report_length": 33,
            "input_report_sizes": None,
            "output_report_sizes": None,
            "input_report_proof": "failed",
            "report_descriptor_error": "ambiguous collection usage",
            "declared_report_sizes": {"input": {}, "output": {}, "feature": {}},
        }
        prov = aula_sc360se.AulaSc360SeProvider(running=lambda _names: False)
        with mock.patch.object(aula_sc360se.hidlist, "enumerate", side_effect=lambda vid: [info] if vid == 0x249A else []), \
             mock.patch.object(aula_sc360se, "hid", types.SimpleNamespace(device=lambda: _FakeHidDev())):
            self.assertEqual(prov.poll(), [])
        diag = " ".join(prov.diagnostics())
        self.assertIn("ambiguous collection usage", diag)

    def test_mchose_g7_charging_only_accepts_explicit_one(self):
        not_charging = bytes([0xAA, 0x30, 0xA5, 0x0B, 0x0A, 0x01, 0x01, 0x01, 80, 0x00, 0x00, 0x00])
        charging = bytes([0xAA, 0x30, 0xA5, 0x3C, 0x0A, 0x01, 0x01, 0x01, 80, 0x01, 0x00, 0x00])
        non_one_flag = bytes([0xAA, 0x30, 0xA5, 0x0B, 0x0A, 0x01, 0x01, 0x01, 80, 0x02, 0x00, 0x00])
        self.assertEqual(mchose.parse_g7(not_charging), (80, False))
        self.assertEqual(mchose.parse_g7(charging), (80, True))
        self.assertEqual(mchose.parse_g7(non_one_flag), (80, False))

    def test_mchose_g7_sleep_zero_unplugged_ignored_2453(self):
        sleep_zero = bytes([0xAA, 0x30, 0xA5, 0x0B, 0x0A, 0x01, 0x01, 0x01, 0, 0x00, 0x00, 0x00])
        charging_zero = bytes([0xAA, 0x30, 0xA5, 0x3C, 0x0A, 0x01, 0x01, 0x01, 0, 0x01, 0x00, 0x00])
        freq_c_sleep_zero = bytes([0xF0, 0x30, 0xA5, 0x0B, 0x0A, 0x01, 0x01, 0x01, 0, 0x00, 0x00, 0x00])
        self.assertIsNone(mchose.parse_g7(sleep_zero))
        self.assertEqual(mchose.parse_g7(charging_zero), (0, True))
        self.assertIsNone(mchose.parse_g7(freq_c_sleep_zero, allow_f0=True))

        # End-to-end poll preserves last cached reading (online=False) instead of overwriting with 0%
        awake_reply = bytes([0xAA, 0x30, 0xA5, 0x0B, 0x0A, 0x01, 0x01, 0x01, 64, 0x00, 0x00, 0x00])
        g7_info = {
            "vendor_id": mchose.G7_VID,
            "product_id": mchose.G7_PID,
            "usage_page": mchose.CONFIG_PAGE,
            "usage": 0x0010,
            "interface_number": 2,
            "product_string": "MCHOSE G7",
            "path": b"\\\\?\\hid#vid_a8a5&pid_2255&mi_02#fixture",
        }

        class _G7Dev:
            def __init__(self, frames):
                self._frames = list(frames)
            def open_path(self, _p): pass
            def set_nonblocking(self, _v): pass
            def write(self, data): return len(data)
            def read(self, _n): return list(self._frames.pop(0)) if self._frames else []
            def close(self): pass

        prov = mchose.MchoseProvider()
        with mock.patch.object(mchose.hidlist, "enumerate", side_effect=lambda vid: [g7_info] if vid == mchose.G7_VID else []), \
             mock.patch.object(mchose, "G7_READ_GAP", 0.0), \
             mock.patch.object(mchose, "hid", types.SimpleNamespace(device=lambda: _G7Dev([awake_reply]))):
            first = prov.poll()
        self.assertEqual(len(first), 1)
        self.assertEqual((first[0].level, first[0].online), (64, True))

        with mock.patch.object(mchose.hidlist, "enumerate", side_effect=lambda vid: [g7_info] if vid == mchose.G7_VID else []), \
             mock.patch.object(mchose, "G7_READ_GAP", 0.0), \
             mock.patch.object(mchose, "hid", types.SimpleNamespace(device=lambda: _G7Dev([sleep_zero]))):
            second = prov.poll()
        self.assertEqual(len(second), 1)
        self.assertEqual((second[0].level, second[0].online), (64, False))


if __name__ == "__main__":
    unittest.main()

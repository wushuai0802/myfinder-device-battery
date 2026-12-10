"""Offline regression tests for 2026-12-08 Evening Triage Wave 2 (#2271-#2317):
- #2316/#2286 HyperX Cloud Flight 2 (03F0:0AC1): background drain thread survives 70Hz heartbeats & off->on recovery
- #2315 Corsair HS80 MAX (1B1C:0A97): MI_04 FF42:0001 selection + bare 64B Report 0x02 write fallback
- #2307 MCHOSE V7 (3837:1016): V3 parse_v3 treats only data[11]==1 as charging (not 2)
- #2304 EWEADN S9 (089D:062F): descriptor fallback allow-list in topology.py
- #2281 VK M5 (374A:A322): kind="mouse" in rongyuan.json
- #2280 EWEADN GS01 (3151:5031): waitMs=20 + single-slot fallback variants in rongyuan_mouse.json
- #2279 AULA NOVA98 wired (38A6:273B): aula_f87v2c Mode A + LE 38A6:273B identity check
- #2288 WEIKAV NUT87 (0C45:FEF9 "NUT87 2.4G"): weikav_nut75 enrollment
- #2284/#2285 XIBERIA S21 (36F9:C001) & #2282 XIBERIA S21GS (36F9:F039): declarative enrollment
"""
from __future__ import annotations

import pathlib
import sys
import time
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
from providers import aula_f87v2c as AF
from providers import corsair as C
from providers import hyperx_flight2 as HF2
from providers import mchose as M
from providers import weikav_nut75 as NUT


class _FakeFlight2Dev:
    def __init__(self, frames):
        self._frames = list(frames)
        self.writes = []
        self.closed = False

    def open_path(self, path):
        self.path = path

    def write(self, data):
        self.writes.append(bytes(data))
        raise AssertionError("hyperx_flight2 must never write")

    def read(self, length, timeout_ms=0):
        if self._frames:
            return list(self._frames.pop(0))
        time.sleep(0.01)
        return []

    def close(self):
        self.closed = True


class _FakeCorsair0A97Dev:
    def __init__(self, hb_reply, bat_reply):
        self._hb_reply = list(hb_reply)
        self._bat_reply = list(bat_reply)
        self._pending = []
        self.writes = []
        self.closed = False

    def open_path(self, path):
        self.path = path

    def write(self, data):
        buf = bytes(data)
        self.writes.append(buf)
        # Simulate Windows rejecting 65-byte Report-ID-00 write on HS80 MAX (o:02=64)
        if len(buf) == 65 and buf[0] == 0x00:
            raise OSError("Windows HID ERROR_INVALID_PARAMETER for report ID 0x00")
        # Queue reply matching bare 64B [0x02, endpoint, sub, cmd, ...]
        if len(buf) == 64 and buf[0] == 0x02:
            if buf[1] == C.HEADSET_ENDPOINT and buf[3] == C.CMD_HEARTBEAT:
                self._pending.append(self._hb_reply)
            elif buf[1] == C.HEADSET_ENDPOINT and buf[3] == C.CMD_BATTERY:
                self._pending.append(self._bat_reply)
        return len(buf)

    def read(self, length, timeout_ms=0):
        if self._pending:
            return list(self._pending.pop(0))
        return []

    def close(self):
        self.closed = True


class Triage20261208Wave2Tests(unittest.TestCase):
    def test_hyperx_flight2_background_thread_survives_heartbeats_and_recovers_on(self):
        # 500 heartbeat frames -> off -> 500 heartbeat frames -> on + 62% reconnect frame
        hb = bytes([0x45, 0x02, 0x00, 0x00]) + bytes(60)
        off = bytes([0xFB, 0x0A, 0x00]) + bytes(61)
        on = bytes([0xFB, 0x0A, 0x01]) + bytes(61)
        bat = bytes([0x51, 0x02, 62]) + bytes(61)
        fake_dev = _FakeFlight2Dev([hb] * 500 + [off] + [hb] * 500 + [on, bat])

        info = {
            "vendor_id": 0x03F0, "product_id": 0x0AC1,
            "usage_page": 0xFF90, "usage": 0xFF00,
            "input_report_length": 64,
            "physical_id": r"pnp:usb\vid_03f0&pid_0ac1\cf2",
            "path": rb"\\?\hid#vid_03f0&pid_0ac1&mi_03&col04#cf2",
        }
        prov = HF2.HyperxFlight2Provider()
        try:
            with patch.object(HF2.hidlist, "enumerate", return_value=[info]), \
                 patch.object(HF2, "open_hid_device", return_value=fake_dev):
                out = []
                for _ in range(15):
                    out = prov.poll()
                    if out and out[0].online and out[0].level == 62:
                        break
                    time.sleep(0.02)
            self.assertEqual(len(out), 1)
            self.assertTrue(out[0].online)
            self.assertEqual(out[0].level, 62)
            self.assertEqual(fake_dev.writes, [])
        finally:
            prov.close()

    def test_corsair_hs80_max_picks_ff42_0001_and_falls_back_to_bare_64b_report_02(self):
        prov = C.CorsairProvider()
        col02 = {
            "vendor_id": 0x1B1C, "product_id": 0x0A97, "interface_number": 4,
            "usage_page": 0xFF42, "usage": 0x0002, "output_report_length": 0,
            "path": rb"\\?\hid#vid_1b1c&pid_0a97&mi_04&col02#hs80",
        }
        col01 = {
            "vendor_id": 0x1B1C, "product_id": 0x0A97, "interface_number": 4,
            "usage_page": 0xFF42, "usage": 0x0001, "output_report_length": 64,
            "path": rb"\\?\hid#vid_1b1c&pid_0a97&mi_04&col01#hs80",
        }
        # Even when input-only col02 appears first, _pick selects col01 FF42:0001
        self.assertEqual(prov._pick([col02, col01]), col01)
        # Non-vendor collection on interface 4 (e.g. Consumer Control 0x000C) must be refused
        consumer = {
            "vendor_id": 0x1B1C, "product_id": 0x0A97, "interface_number": 4,
            "usage_page": 0x000C, "usage": 0x0001, "output_report_length": 64,
            "path": rb"\\?\hid#vid_1b1c&pid_0a97&mi_04&col03#hs80",
        }
        self.assertIsNone(prov._pick([consumer]))
        # Missing output_report_length on col02 does not trick _pick over col01 with output_report_length=64
        col_no_len = {
            "vendor_id": 0x1B1C, "product_id": 0x0A97, "interface_number": 4,
            "usage_page": 0xFF99, "usage": 0x0002,
            "path": rb"\\?\hid#vid_1b1c&pid_0a97&mi_04&col02#hs80",
        }
        col_with_len = {
            "vendor_id": 0x1B1C, "product_id": 0x0A97, "interface_number": 4,
            "usage_page": 0xFF99, "usage": 0x0001, "output_report_length": 64,
            "path": rb"\\?\hid#vid_1b1c&pid_0a97&mi_04&col01#hs80",
        }
        self.assertEqual(prov._pick([col_no_len, col_with_len]), col_with_len)

        # Query falls back from 65B [0x00, 0x02, ...] to bare 64B [0x02, ...] and parses 750 -> 75%
        hb_reply = bytes([0x01, 0x01, 0x12, 0x00]) + bytes(60)
        bat_reply = bytes([0x01, 0x01, 0x02, 0x00, 0xEE, 0x02]) + bytes(58)  # 0x02EE = 750 -> 75%
        fake_dev = _FakeCorsair0A97Dev(hb_reply, bat_reply)
        with patch.object(C.hid, "device", return_value=fake_dev):
            reply = prov._query(col01["path"])
        self.assertIsNotNone(reply)
        self.assertEqual(C.parse_level(reply), 75)
        # First write was 65B (rejected), second and subsequent writes were bare 64B starting with 0x02
        self.assertEqual(len(fake_dev.writes[0]), 65)
        self.assertEqual(len(fake_dev.writes[1]), 64)
        self.assertEqual(fake_dev.writes[1][0], 0x02)
        self.assertTrue(all(len(w) == 64 and w[0] == 0x02 for w in fake_dev.writes[1:]))

    def test_mchose_v3_charging_requires_exact_one(self):
        def make_v3_frame(charge_byte: int, pct: int) -> bytes:
            data = bytearray(14)
            data[0:2] = (0x3837).to_bytes(2, "little")
            data[10] = 2  # wireless receiver link
            data[11] = charge_byte
            data[12] = pct
            hdr = bytearray([0x4D, 0x01, 0x01, len(data), 0x00, 0x09, 0x00, 0x00])
            body = hdr + data
            xor = 0
            for b in body[2:]:
                xor ^= b
            body.append(xor)
            return bytes(body).ljust(64, b"\x00")

        self.assertEqual(M.parse_v3(make_v3_frame(0, 100)), (100, False))
        self.assertEqual(M.parse_v3(make_v3_frame(1, 85)), (85, True))
        self.assertEqual(M.parse_v3(make_v3_frame(2, 100)), (100, False))

    def test_rongyuan_vk_m5_is_mouse_and_rongyuan_mouse_supports_wait_and_single_slot(self):
        loaded = families.load()
        ry = loaded["rongyuan"]
        m5 = ry.device_for(0x374A, 0xA322, "VK M5")
        self.assertIsNotNone(m5)
        self.assertEqual(m5.kind, "mouse")

        rm = loaded["rongyuan_mouse"]
        self.assertEqual(rm.reads[0].wait_ms, 20)
        gs01 = rm.device_for(0x3151, 0x5031, "EWEADN GS01")
        self.assertIsNotNone(gs01)
        reply = rm.reads[0].reply
        # Standard mouse slot (byte[7]=0x02, byte[3]=67, byte[5]=0)
        f_std = bytearray(65)
        f_std[3], f_std[5], f_std[7] = 67, 0, 0x02
        self.assertEqual((family_runner.parse(reply, bytes(f_std)).kind, family_runner.parse(reply, bytes(f_std)).level), ("reading", 67))
        # Single-slot mouse dongle (byte[7]=0x00, byte[2]=0, byte[3]=54, byte[5]=0)
        f_single = bytearray(65)
        f_single[3], f_single[5], f_single[7] = 54, 0, 0x00
        self.assertEqual((family_runner.parse(reply, bytes(f_single)).kind, family_runner.parse(reply, bytes(f_single)).level), ("reading", 54))
        # Keyboard-only combo reply (byte[7]=0x01) must still be rejected by rongyuan_mouse
        f_kb_only = bytearray(65)
        f_kb_only[2], f_kb_only[3], f_kb_only[7] = 54, 44, 0x01
        self.assertEqual(family_runner.parse(reply, bytes(f_kb_only)).kind, "rejected")
        # All-zero buffer must always be rejected
        self.assertEqual(family_runner.parse(reply, bytes(65)).kind, "rejected")

    def test_aula_nova98_wired_and_weikav_nut87_and_xiberia_s21_enrollments(self):
        # AULA NOVA98 wired (38A6:273B, #2279)
        nova_info = {
            "vendor_id": 0x38A6, "product_id": 0x273B,
            "interface_number": 2, "usage_page": 0xFF68, "usage": 0x0061,
            "product_string": "AULA NOVA98",
            "physical_id": r"pnp:usb\vid_38a6&pid_273b\nova98",
            "path": rb"\\?\hid#vid_38a6&pid_273b&mi_02#nova98",
            "input_report_length": 65, "output_report_length": 65,
            "input_report_sizes": {"0": 65}, "output_report_sizes": {"0": 65},
        }
        self.assertTrue(AF.is_candidate_info(nova_info))
        prov = AF.AulaF87V2CProvider()
        picked = prov._pick([nova_info])
        self.assertIsNotNone(picked)
        self.assertEqual(prov.device_name(picked), "AULA NOVA98")

        reply_nova = bytearray(64)
        reply_nova[0:4] = [0x55, 0x10, 0x38, 0x00]
        reply_nova[12:16] = [0xA6, 0x38, 0x3B, 0x27]
        reply_nova[25] = 78
        self.assertEqual(AF.parse_reply(bytes(reply_nova), expected_pid=0x273B), (78, False, ""))
        self.assertIsNone(AF.parse_reply(bytes(reply_nova), expected_pid=0x2712))

        # WEIKAV NUT87 (0C45:FEF9 "NUT87 2.4G", #2288)
        nut_info = {
            "vendor_id": 0x0C45, "product_id": 0xFEF9,
            "interface_number": 3, "usage_page": 0xFF60, "usage": 0x0061,
            "product_string": "NUT87 2.4G",
            "physical_id": r"pnp:usb\vid_0c45&pid_fef9\nut87",
            "path": rb"\\?\hid#vid_0c45&pid_fef9&mi_03#nut87",
            "input_report_length": 65, "output_report_length": 65,
            "input_report_sizes": {"0": 65}, "output_report_sizes": {"0": 65},
        }
        nut_prov = NUT.Nut75Provider()
        self.assertIsNotNone(nut_prov._pick([nut_info]))
        self.assertEqual(nut_prov.device_name(nut_info), "WEIKAV NUT87")

        # VEGA108 2.4G (0C45:FEF9 "VEGA108 2.4G", #2561, HFD/Sonix MI_03 FF60:0061 65B)
        vega_info = dict(
            nut_info,
            product_string="VEGA108 2.4G",
            physical_id=r"pnp:usb\vid_0c45&pid_fef9\vega108",
            path=rb"\\?\hid#vid_0c45&pid_fef9&mi_03#vega108",
        )
        self.assertIsNotNone(nut_prov._pick([vega_info]))
        self.assertEqual(nut_prov.device_name(vega_info), "VEGA108 2.4G")
        self.assertIsNone(nut_prov._pick([dict(vega_info, product_string="Unknown 0C45:FEF9")]))

        # XIBERIA S21 (36F9:C001) & S21GS (36F9:F039)
        loaded = families.load()
        s21 = loaded["xiberia_k03s_c001"].device_for(0x36F9, 0xC001, "XIBERIA S21 Wireless 7.1")
        self.assertIsNotNone(s21)
        self.assertEqual(s21.name, "XIBERIA S21")
        s21gs = loaded["xiberia_actions_4801"].device_for(0x36F9, 0xF039, "S21GS")
        self.assertIsNotNone(s21gs)
        self.assertEqual(s21gs.name, "XIBERIA S21GS")
        self.assertIn(("xiberia_actions_4801", 0x36F9, 0xF039), families._RECEIVER_PARENTS)


if __name__ == "__main__":
    unittest.main()

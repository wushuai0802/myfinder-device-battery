"""Offline regression tests for 2026-12-08 Morning Triage Wave 1 (#2241-#2269):
- P0 #2257/#2258 AULA G9 (38A6:0021/0030): zero-write passive listen only + no false charging on len=04
- #2248/#2250 server.py: DEDICATED_GAMEPAD_PROVIDERS XInput dedup + GameSir/MCHOSE CHARGING_TWINS folding
- #2257 AUSDOM G04 Pro 8K (363C:FF9B): 256B collection output_report_length proof & padded write
- #2269 LANGTU T88 (05AC:024F "T88-2.4G") + #2156/#2199 LT75PRO/PD100M MI_03 gate fix in aula_keyboard
- #2264 SteelSeries Sensei Pro / Rival Pro (1038:1880): MI_02 FFC0:0001 65B 00 92 -> 92 00 <pct>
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
import server
from families import runner as family_runner
from providers import aula_keyboard as AK
from providers import families as families_provider
from providers import steelseries as SS


class _FakeClock:
    def __init__(self):
        self.t = 0.0

    def __call__(self):
        self.t += 0.05
        return self.t


class _FakeHidDev:
    def __init__(self, replies):
        self.replies = list(replies)
        self.writes = []
        self.closed = False

    def open_path(self, path):
        self.path = path

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def read(self, length, timeout_ms=0):
        if self.replies:
            return list(self.replies.pop(0))
        return []

    def close(self):
        self.closed = True


class Triage20261208Wave1Tests(unittest.TestCase):
    def test_p0_aula_g9_is_zero_write_passive_listen_without_false_charging(self):
        loaded = families.load()
        spec = loaded["aula_g9"]
        self.assertEqual(len(spec.reads), 1)
        read = spec.reads[0]
        self.assertEqual(read.name, "aula-g9-battery-listen")
        self.assertEqual(read.transport, "listen")
        self.assertEqual(read.request, b"")
        self.assertIsNone(spec.output_report)
        self.assertEqual((spec.input_report.report_id, spec.input_report.length), (0xAB, 64))

        # len=04 push with effect=0x01, spatial=0x02 must NEVER call dev.write and must NEVER report charging
        frame = bytes([0xAB, 0x47, 0x4D, 0x86, 0x04, 0x01, 60, 0x01, 0x02]) + bytes(55)
        dev = _FakeHidDev([frame])
        outcome = family_runner.run(dev, spec, read, clock=_FakeClock())
        self.assertEqual(dev.writes, [])
        self.assertEqual(outcome.kind, "reading")
        self.assertEqual(outcome.level, 60)
        self.assertFalse(outcome.charging)
        self.assertFalse(outcome.charging_known)

        # Unrelated frame followed by asleep push (connected=0)
        noise = bytes([0xAB, 0x47, 0x4D, 0x08, 0x01, 0x00]) + bytes(58)
        off = bytes([0xAB, 0x47, 0x4D, 0x86, 0x04, 0x00, 60, 0x01, 0x01]) + bytes(55)
        dev2 = _FakeHidDev([noise, off])
        outcome2 = family_runner.run(dev2, spec, read, clock=_FakeClock())
        self.assertEqual(dev2.writes, [])
        self.assertEqual(outcome2.kind, "asleep")

    def test_dedicated_gamepad_xinput_dedup_and_charging_twins(self):
        for prov in ("atk_axe_gamepad", "gamesir", "flydigi", "bigbigwon", "betop"):
            self.assertIn(prov, server.DEDICATED_GAMEPAD_PROVIDERS)

        # Suppress unknown-battery XInput card when GameSir reports a live percentage (#2248)
        xinput_key = server.public_id("xinput:0")
        gs_key = server.public_id("gamesir:pnp:usb\\vid_3537&pid_10b9\\g7")
        devices = {
            gs_key: {
                "provider": "gamesir",
                "kind": "gamepad",
                "online": True,
                "percent": 100,
                "name": "GameSir G7 Pro",
            },
            xinput_key: {
                "provider": "xinput",
                "kind": "gamepad",
                "online": True,
                "percent": None,
                "name": "Xbox 手柄",
            },
        }
        filtered = server.suppress_dedicated_gamepad_xinput(devices)
        self.assertIn(gs_key, filtered)
        self.assertNotIn(xinput_key, filtered)

        # Charging twins declarations (#2248 & #2250)
        self.assertEqual(server.CHARGING_TWINS[(0x3537, 0x10B7)], (0x3537, 0x10B9))
        self.assertEqual(server.CHARGING_TWINS[(0x3537, 0x10C5)], (0x3537, 0x10C6))
        self.assertEqual(server.CHARGING_TWINS[(0x3837, 0x402A)], (0x3837, 0x1016))

        # GameSir G7 Pro cable folds into receiver card while charging
        cable_g7 = {
            "id": "gs-wired", "vendorId": 0x3537, "productId": 0x10B7,
            "kind": "gamepad", "name": "GameSir G7 Pro", "online": True,
            "physicalId": r"pnp:usb\vid_3537&pid_10b7\a",
            "charging": True, "chargingKnown": True, "measurementState": "current",
            "percent": 82, "measuredAtUtc": "2026-12-08T01:00:00Z",
        }
        rx_g7 = {
            "id": "gs-rx", "vendorId": 0x3537, "productId": 0x10B9,
            "kind": "gamepad", "name": "GameSir G7 Pro", "online": True,
            "physicalId": r"pnp:usb\vid_3537&pid_10b9\b",
            "charging": False, "chargingKnown": True, "measurementState": "cached",
            "percent": 80, "measuredAtUtc": "2026-12-08T00:50:00Z",
        }
        folded, hidden = server.fold_charging_twins([cable_g7, rx_g7])
        self.assertEqual(len(folded), 1)
        self.assertEqual(len(hidden), 1)
        self.assertEqual(folded[0]["id"], "gs-rx")
        self.assertTrue(folded[0]["charging"])
        self.assertEqual(folded[0]["percent"], 82)

        # MCHOSE V7 (3837:402A -> 1016) folds only when names match (name-guarded shared 1K receiver)
        cable_v7 = {
            "id": "v7-wired", "vendorId": 0x3837, "productId": 0x402A,
            "kind": "mouse", "name": "MCHOSE V7", "online": True,
            "physicalId": r"pnp:usb\vid_3837&pid_402a\a",
            "charging": True, "chargingKnown": True, "measurementState": "current",
            "percent": 89, "measuredAtUtc": "2026-12-08T01:00:00Z",
        }
        rx_other = {
            "id": "g3-rx", "vendorId": 0x3837, "productId": 0x1016,
            "kind": "mouse", "name": "MCHOSE G3 V3", "online": True,
            "physicalId": r"pnp:usb\vid_3837&pid_1016\b",
            "charging": False, "chargingKnown": True, "measurementState": "cached",
            "percent": 88, "measuredAtUtc": "2026-12-08T00:50:00Z",
        }
        unfolded_v7, hidden_none = server.fold_charging_twins([cable_v7, rx_other])
        self.assertEqual(len(unfolded_v7), 2)
        self.assertEqual(hidden_none, [])
        rx_v7 = dict(rx_other, id="v7-rx", name="MCHOSE V7")
        folded_v7, hidden_v7 = server.fold_charging_twins([cable_v7, rx_v7])
        self.assertEqual(len(folded_v7), 1)
        self.assertEqual(len(hidden_v7), 1)
        self.assertEqual(folded_v7[0]["id"], "v7-rx")

    def test_ausdom_g04_pro_256b_output_proof_and_padded_write(self):
        loaded = families.load()
        aj = loaded["ajazz_aj200"]
        info_ok = {
            "vendor_id": 0x363C,
            "product_id": 0xFF9B,
            "usage_page": 0xFFA0,
            "usage": 0x0002,
            "product_string": "G04 Pro 8K Dongle",
            "physical_id": r"pnp:usb\vid_363c&pid_ff9b\g04",
            "path": rb"\\?\hid#vid_363c&pid_ff9b&mi_01&col05#g04",
            "input_report_length": 64,
            "input_report_sizes": {"10": 64, "161": 64},
            "output_report_length": 256,
            "output_report_sizes": {"11": 64, "162": 256},
        }
        self.assertTrue(families.proven(aj, info_ok))

        # Reject if Report 0x0B (11) is not explicitly proven 64B, or if max(out_sizes) != out_len
        info_bad = dict(info_ok, output_report_sizes={"162": 256})
        self.assertFalse(families.proven(aj, info_bad))
        info_bad_max = dict(info_ok, output_report_sizes={"11": 64})
        self.assertFalse(families.proven(aj, info_bad_max))

        # Runner pads output write to proven 256B collection length and parses 64B 0A 13 reply
        reply = bytearray(64)
        reply[0], reply[1], reply[2], reply[3] = 0x0A, 0x13, 20, 0x00
        reply[17], reply[18], reply[20] = 0x00, 74, 0x01
        dev = _FakeHidDev([bytes(reply)])
        prov = families_provider.FamiliesProvider(clock=_FakeClock())
        with patch.object(families_provider.hidlist, "enumerate", side_effect=lambda v: [info_ok] if v == 0x363C else []), \
             patch.object(families_provider.hid, "device", return_value=dev):
            out = prov.poll()
        self.assertEqual(len(out), 1)
        self.assertEqual((out[0].name, out[0].level, out[0].charging), ("AUSDOM G04 Pro", 74, False))
        self.assertEqual(len(dev.writes), 1)
        self.assertEqual(len(dev.writes[0]), 256)
        self.assertEqual(dev.writes[0][:3], b"\x0b\x13\x00")

    def test_aula_keyboard_t88_and_lt75pro_pd100m_mi3_pick(self):
        provider = AK.AulaF108ProProvider()
        cases = [
            ("T88-2.4G", "狼途 T88"),
            ("LT75PRO-2.4G", "狼途 LT75 Pro"),
            ("PD100M 2.4G", "PD100M 2.4G"),
        ]
        for prod, expected_name in cases:
            with self.subTest(prod=prod):
                parent = r"pnp:usb\vid_05ac&pid_024f\sonix"
                mi3 = {
                    "vendor_id": 0x05AC, "product_id": 0x024F,
                    "interface_number": 3, "usage_page": 0xFF60, "usage": 0x0061,
                    "product_string": prod, "physical_id": parent,
                    "path": rb"\\?\hid#vid_05ac&pid_024f&mi_03#sonix",
                    "input_report_length": 33, "output_report_length": 33,
                    "input_report_sizes": {"0": 33}, "output_report_sizes": {"0": 33},
                }
                mi4 = dict(mi3, interface_number=4, path=rb"\\?\hid#vid_05ac&pid_024f&mi_04#sonix",
                           input_report_length=65, output_report_length=65,
                           input_report_sizes={"0": 65}, output_report_sizes={"0": 65})
                picked = provider._pick([mi3, mi4])
                self.assertIsNotNone(picked)
                self.assertEqual(picked["interface_number"], 3)
                self.assertEqual(provider.device_name(picked), expected_name)
                # Reject MI_04 only
                self.assertIsNone(provider._pick([mi4]))

    def test_steelseries_sensei_pro_1880_parse_and_poll(self):
        self.assertIn(0x1880, SS.MOUSE_MODELS)
        self.assertEqual(SS.MOUSE_EXCHANGE[0x1880], (SS.RIVAL_PRO_REQUEST, SS.RIVAL_PRO_ECHO))

        self.assertEqual(SS.parse_rival_pro([0x92, 0x00, 83, 0x01, 95]), (83, False, True))
        self.assertEqual(SS.parse_rival_pro([0x00, 0x92, 0x00, 42, 0x00, 0x00]), (42, False, True))
        self.assertEqual(SS.parse_rival_pro([0x92, 0x00, 0, 0x00, 0x00]), (None, False, False))
        self.assertEqual(SS.parse_rival_pro([0x92, 0x00, 101, 0x00, 0x00]), (None, False, False))
        self.assertEqual(SS.parse_rival_pro([0x92, 0x01, 55, 0x00, 0x00]), (None, False, False))

        info = {
            "vendor_id": 0x1038,
            "product_id": 0x1880,
            "interface_number": 2,
            "usage_page": 0xFFC0,
            "usage": 0x0001,
            "product_string": "Sensei Pro",
            "path": rb"\\?\hid#vid_1038&pid_1880&mi_02#sensei",
        }
        # First reply is unrelated 0x92 0x01 frame (must be skipped), second is real battery reply
        stray = bytes([0x92, 0x01, 0xFF]) + bytes(61)
        valid = bytes([0x92, 0x00, 76, 0x00, 100]) + bytes(59)
        dev = _FakeHidDev([stray, valid])
        prov = SS.SteelSeriesProvider()
        with patch.object(SS.hidlist, "enumerate", return_value=[info]), \
             patch.object(SS.hid, "device", return_value=dev):
            out = prov.poll()
        self.assertEqual(len(out), 1)
        self.assertEqual((out[0].name, out[0].level, out[0].kind), ("SteelSeries Sensei Pro / Rival Pro", 76, "mouse"))
        self.assertEqual(len(dev.writes), 1)
        self.assertEqual(len(dev.writes[0]), 65)
        self.assertEqual(dev.writes[0][:2], b"\x00\x92")


if __name__ == "__main__":
    unittest.main()

"""Offline regression tests for 2026-12-09 Morning Triage Wave 1 (#2346-#2378):
- #2365 AJAZZ AJ159 NearLink (7768:6426): inphic.py zero-write passive MI_01 Col02 FFB2:0001
- #2374 SteelSeries Arctis Nova 7 WoW Edition (1038:22AB): MODELS parse_nova7
- #2355 SteelSeries Rival 650 Wireless (1038:1726 / 172B): MOUSE_MODELS MI_00 FFC0:0001 parse_rival3
- #2363 XIBERIA K03S (36F9:C009): xiberia_actions_4801 declarative enrollment + _RECEIVER_PARENTS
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
from providers import inphic as I
from providers import steelseries as S


class _FakePassiveDev:
    def __init__(self, frames):
        self._frames = list(frames)
        self.writes = []

    def open_path(self, path):
        self.path = path

    def write(self, data):
        self.writes.append(bytes(data))
        raise AssertionError("inphic passive reader must never write")

    def read(self, length, timeout_ms=0):
        if self._frames:
            return list(self._frames.pop(0))
        return []

    def close(self):
        pass


class _FakeSteelDev:
    def __init__(self, reply):
        self._reply = list(reply)
        self.writes = []

    def open_path(self, path):
        self.path = path

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def read(self, length, timeout_ms=0):
        if self._reply:
            r, self._reply = self._reply, []
            return r
        return []

    def close(self):
        pass


class Triage20261209Wave1Tests(unittest.TestCase):
    def test_ajazz_aj159_nearlink_7768_6426_col02_passive_reading(self):
        # Real-hardware capture from #2365: 06 FA 03 00 00 03 3C 00 ... (60%)
        frame = [0x06, 0xFA, 0x03, 0x00, 0x00, 0x03, 0x3C, 0x00] + [0] * 56
        info = {
            "vendor_id": 0x7768,
            "product_id": 0x6426,
            "interface_number": 1,
            "usage_page": 0xFFB2,
            "usage": 0x0001,
            "product_string": "AJAZZ NearLink",
            "physical_id": r"pnp:usb\vid_7768&pid_6426\20240401",
            "path": rb"\\?\hid#vid_7768&pid_6426&mi_01&col02#8&1234&0&0001#{4d1e55b2}",
            "input_report_length": 64,
            "input_report_sizes": {"6": 64},
            "input_report_proof": "descriptor",
        }
        self.assertTrue(I.matches_collection(info))
        # Wrong product string on 7768:6426 must be rejected
        self.assertFalse(I.matches_collection(dict(info, product_string="Unknown Device")))

        fake_dev = _FakePassiveDev([frame])
        prov = I.InphicProvider()
        try:
            with patch.object(I.hidlist, "enumerate", return_value=[info]), \
                 patch.object(I.hid, "device", return_value=fake_dev):
                out = prov.poll()
            self.assertEqual(len(out), 1)
            self.assertEqual(out[0].name, "AJAZZ AJ159 NearLink")
            self.assertEqual(out[0].level, 60)
            self.assertFalse(out[0].charging_known)
            self.assertEqual(fake_dev.writes, [])
        finally:
            prov.close()

    def test_steelseries_nova7_wow_22ab_and_rival650_1726(self):
        self.assertIn(0x22AB, S.MODELS)
        self.assertEqual(S.MODELS[0x22AB][0], "Arctis Nova 7 WoW Edition")
        self.assertIn(0x1726, S.MOUSE_MODELS)
        self.assertIn(0x172B, S.MOUSE_MODELS)

        # Nova 7 WoW 1038:22AB reply: B0 03 4B 03 -> 75% discharging online
        nova_info = {
            "vendor_id": S.STEELSERIES_VID, "product_id": 0x22AB,
            "interface_number": 3, "usage_page": 0xFFC0, "usage": 0x0001,
            "path": b"nova7-wow",
        }
        # Rival 650 1038:1726 on MI_00 FFC0:0001 reply: AA 55 00 01 -> 85% charging
        rival_info = {
            "vendor_id": S.STEELSERIES_VID, "product_id": 0x1726,
            "interface_number": 0, "usage_page": 0xFFC0, "usage": 0x0001,
            "path": b"rival650-mi00",
        }
        prov = S.SteelSeriesProvider()
        with patch.object(S.hidlist, "enumerate", return_value=[nova_info]), \
             patch.object(S.hid, "device", return_value=_FakeSteelDev([0xB0, 0x03, 75, 0x03] + [0] * 60)):
            out_n = prov.poll()
        self.assertEqual(len(out_n), 1)
        self.assertEqual((out_n[0].name, out_n[0].kind, out_n[0].level, out_n[0].charging),
                         ("Arctis Nova 7 WoW Edition", "headset", 75, False))

        with patch.object(S.hidlist, "enumerate", return_value=[rival_info]), \
             patch.object(S.hid, "device", return_value=_FakeSteelDev([0xAA, 85, 0x00, 0x01] + [0] * 60)):
            out_r = prov.poll()
        self.assertEqual(len(out_r), 1)
        self.assertEqual((out_r[0].name, out_r[0].kind, out_r[0].level, out_r[0].charging),
                         ("SteelSeries Rival 650 Wireless", "mouse", 85, True))

    def test_xiberia_k03s_36f9_c009_enrolled(self):
        loaded = families.load()
        dev = loaded["xiberia_actions_4801"].device_for(0x36F9, 0xC009, "XIBERIA K03S")
        self.assertIsNotNone(dev)
        self.assertEqual(dev.name, "XIBERIA K03S")
        self.assertIn(("xiberia_actions_4801", 0x36F9, 0xC009), families._RECEIVER_PARENTS)


if __name__ == "__main__":
    unittest.main()

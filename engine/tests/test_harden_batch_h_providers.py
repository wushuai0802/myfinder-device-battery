"""Offline hardening regression tests for Batch H final 9 untouched providers.

Covers airpods_ble, mchose_qhw_keyboard, misiom_scorpio, veekos_shine60,
g3m, vgn_dragonfly3, vgn_keyboard, vgn_keyboard_wired, and xiaomi_mouse.
No real HID, BLE, or USB IOCTL hardware is accessed.
"""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import _hidstub  # noqa: F401, E402
from providers import (  # noqa: E402
    airpods_ble,
    g3m,
    mchose_qhw_keyboard,
    misiom_scorpio,
    veekos_shine60,
    vgn_dragonfly3,
    vgn_keyboard,
    vgn_keyboard_wired,
    xiaomi_mouse,
)


class BatchHHardeningTests(unittest.TestCase):
    # 1. airpods_ble
    def test_airpods_ble_winrt_init_failure_resets_running_flag_and_nan_guards(self):
        self.assertIsNone(airpods_ble._utc_iso(float("nan")))
        self.assertIsNone(airpods_ble._utc_iso(1e20))
        self.assertIsNone(airpods_ble._utc_iso(True))
        self.assertIsNone(airpods_ble.parse_proximity(None))  # type: ignore[arg-type]
        self.assertIsNone(airpods_ble.parse_apple_manufacturer_data(None))  # type: ignore[arg-type]
        self.assertIsNone(airpods_ble.combine_adverts([], float("nan")))

        prov = airpods_ble.AirPodsBleProvider(
            paired_probe=lambda: [airpods_ble.AppleAudioDevice("AirPods Pro", 0x2014, True, True)],
            advert_scanner=lambda: [None, ("bad",), (1, -50, b"\x00")],  # type: ignore[list-item]
            clock=lambda: float("nan"),
        )
        self.assertEqual(prov.poll(), [])
        self.assertIsNone(prov.on_advert(True, -50, b"\x07\x19\x01" + b"\x00" * 24))  # type: ignore[arg-type]

        # WinDLL failure before thread start MUST reset _WINRT_WORKER_RUNNING so scanning never deadlocks.
        airpods_ble._WINRT_WORKER_RUNNING = False
        with patch.object(airpods_ble.sys, "platform", "win32"), \
                patch.object(airpods_ble.ctypes, "WinDLL", side_effect=OSError("missing combase"), create=True), \
                patch.object(airpods_ble.ctypes, "WINFUNCTYPE", object(), create=True):
            with self.assertRaises(OSError):
                airpods_ble._winrt_scan_apple_inproc()
        self.assertFalse(airpods_ble._WINRT_WORKER_RUNNING)

    # 2. mchose_qhw_keyboard
    def test_mchose_qhw_keyboard_accepts_bytes_and_rejects_bools(self):
        frame_bytes = bytes([1, 3, 2, 4, 9, 0, 7, 1, 84, 0])
        self.assertEqual(mchose_qhw_keyboard.parse_reply(frame_bytes, 7), (84, True))
        for bad in (None, 123, [1, 3, 2, 4, 9, 0, 7, True, 84, 0]):
            with self.assertRaises(ValueError):
                mchose_qhw_keyboard.parse_reply(bad, 7)
        with self.assertRaises(ValueError):
            mchose_qhw_keyboard.parse_reply(frame_bytes, True)

    # 3. misiom_scorpio
    def test_misiom_scorpio_guards(self):
        self.assertIsNone(misiom_scorpio._read_battery(None))
        self.assertIsNone(misiom_scorpio._read_battery("bad\x00path"))
        self.assertIsNone(misiom_scorpio._matches_identity(None))
        self.assertIsNone(misiom_scorpio._matches_identity({"vendor_id": 0x3206, "product_id": [0x7015]}))
        self.assertIsNone(misiom_scorpio._matches_identity({
            "vendor_id": 0x3206, "product_id": 0x7015, "product_string": 123,
        }))
        with patch.object(misiom_scorpio.hidlist, "enumerate", side_effect=OSError("enum fail")):
            self.assertEqual(misiom_scorpio.MisiomScorpioProvider().poll(), [])

    # 4. veekos_shine60
    def test_veekos_shine60_none_reply_and_bool_guards(self):
        class _Dev:
            def __init__(self, reply):
                self._reply = reply

            def get_feature_report(self, rid, length):
                return self._reply

        prov = veekos_shine60.Shine60Provider()
        info = {"feature_report_sizes": {"0": 65}}
        self.assertIsNone(prov._query(_Dev(None), info))
        bool_reply = [0, 0, True, 100] + [0] * 61
        self.assertIsNone(prov._query(_Dev(bool_reply), info))
        good_reply = [0, 0, 67, 100] + [0] * 61
        self.assertEqual(prov._query(_Dev(good_reply), info), (67, False, ""))
        self.assertIsNone(prov._pick([
            None,
            {"vendor_id": 0x3151, "product_id": [0x5026], "usage_page": 0xFFFF, "usage": 2},
        ]))

    # 5. g3m
    def test_g3m_none_and_bool_guards(self):
        self.assertIsNone(g3m.parse_reply(None))
        bad = [0x04, 0, 0, 0x1A, 0, 0, 0, 0, True] + [0] * 55
        self.assertIsNone(g3m.parse_reply(bad))
        good = [0x04, 0, 0, 0x1A, 0, 0, 0, 0, 79] + [0] * 55
        self.assertEqual(g3m.parse_reply(good), (79, False, ""))

    # 6. vgn_dragonfly3
    def test_vgn_dragonfly3_none_and_bool_guards(self):
        self.assertIsNone(vgn_dragonfly3.parse_reply(None))
        bad = [0, 0x30, 0, 0, 0, 0, 0, 0, True, 0] + [0] * 54
        self.assertIsNone(vgn_dragonfly3.parse_reply(bad))
        good = [0, 0x30, 0, 0, 0, 0, 0, 0, 61, 0] + [0] * 54
        self.assertEqual(vgn_dragonfly3.parse_reply(good), (61, False, ""))

    # 7. vgn_keyboard
    def test_vgn_keyboard_none_and_bool_guards(self):
        self.assertIsNone(vgn_keyboard.parse_reply(None))
        prov = vgn_keyboard.VgnKeyboardProvider()
        self.assertFalse(prov.no_reading_reply(None))
        bad = [0x04, 0, 0, 0x1A, 0x06, 0, 0, 0, True] + [0] * 55
        self.assertIsNone(vgn_keyboard.parse_reply(bad))
        self.assertEqual(prov.device_name({"product_id": 0x5088, "product_string": 123}), "VGN 2.4G 键盘")

    # 8. vgn_keyboard_wired
    def test_vgn_keyboard_wired_pick_and_name_guards(self):
        prov = vgn_keyboard_wired.VgnKeyboardWiredProvider()
        self.assertEqual(prov.device_name({"product_id": 0x5055, "product_string": 123}), "VGN / VXE Wired Keyboard")
        base = {
            "vendor_id": 0x320F, "product_id": 0x5055, "product_string": "ATK V75X",
            "usage_page": 0xFF1C, "usage": 0x0092,
            "path": b"ok", "physical_id": r"pnp:usb\vid_320f&pid_5055\1",
            "input_report_length": 64, "output_report_length": 64,
            "input_report_sizes": {"4": 64}, "output_report_sizes": {"4": 64},
        }
        self.assertIsNone(prov._pick([dict(base, path=b"bad\x00path")]))
        self.assertIsNone(prov._pick([dict(base, input_report_sizes={"4": True})]))

    # 9. xiaomi_mouse
    def test_xiaomi_mouse_guards(self):
        self.assertFalse(xiaomi_mouse._valid_parent("COLLECTION:unresolved"))
        self.assertFalse(xiaomi_mouse._valid_path(r"\\?\hid#vid_2717&pid_50fc#bad" + "\x00"))
        self.assertFalse(xiaomi_mouse.matches_collection(None))
        self.assertFalse(xiaomi_mouse.matches_collection({
            "vendor_id": 0x2717, "product_id": [0x50FC],
            "interface_number": 2, "usage_page": 0xFF03, "usage": 0,
        }))


if __name__ == "__main__":
    unittest.main()

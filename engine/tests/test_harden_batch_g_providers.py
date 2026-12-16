"""Offline hardening regression tests for Batch G untouched providers (11 modules).

Verifies Red-Line-1 Windows padded write tolerance, fallback preservation,
path-scoped guard isolation, and malformed-frame/inventory guards.
No real HID hardware is accessed.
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
    atk_headset,
    atk_holtek,
    bloody_r72pro,
    cherry,
    eweadn,
    logitech_f2,
    nintendo_switch,
    nuphy_io,
    valkyrie,
    vaxee,
    weikav_nut75,
)


class _ScriptedHidDevice:
    def __init__(self, *, write_results=(), feature_results=(), read_results=(), get_feature_results=()):
        self.write_results = list(write_results)
        self.feature_results = list(feature_results)
        self.read_results = list(read_results)
        self.get_feature_results = list(get_feature_results)
        self.writes = []
        self.features = []
        self.opened_path = None
        self.nonblocking = 0
        self.closed = False

    def open_path(self, path):
        self.opened_path = path

    def set_nonblocking(self, flag):
        self.nonblocking = flag

    def write(self, data):
        self.writes.append(bytes(data))
        if self.write_results:
            return self.write_results.pop(0)
        return len(data)

    def send_feature_report(self, data):
        self.features.append(bytes(data))
        if self.feature_results:
            return self.feature_results.pop(0)
        return len(data)

    def read(self, length, timeout_ms=0):
        if self.nonblocking:
            return []
        if self.read_results:
            return self.read_results.pop(0)
        return []

    def get_feature_report(self, report_id, length):
        if self.get_feature_results:
            return self.get_feature_results.pop(0)
        return []

    def close(self):
        self.closed = True


class BatchGHardeningTests(unittest.TestCase):
    # 1. atk_holtek
    def test_atk_holtek_padded_feature_write_and_guards(self):
        reply = [0x82, 0, 0, 0, 0, 0, 0, 0, 0x80 | 64, 1] + [0] * 5
        info = {
            "vendor_id": 0x373B, "product_id": 0x1178,
            "usage_page": 0xFF10, "usage": 1,
            "path": b"holtek-ok",
            "physical_id": r"pnp:usb\vid_373b&pid_1178\dev1",
            "feature_report_length": 9, "feature_report_sizes": {"0": 9},
            "input_report_length": 16, "input_report_sizes": {"0": 16},
        }
        dev = _ScriptedHidDevice(feature_results=[10], read_results=[reply])
        with patch.object(atk_holtek, "open_device", return_value=dev):
            self.assertEqual(atk_holtek.AtkHoltekProvider()._query(info), (64, True))
        self.assertTrue(dev.closed)
        for bad_w in (-1, 0, 8, True, None):
            dev_bad = _ScriptedHidDevice(feature_results=[bad_w], read_results=[reply])
            with patch.object(atk_holtek, "open_device", return_value=dev_bad):
                self.assertIsNone(atk_holtek.AtkHoltekProvider()._query(info))
        self.assertIsNone(atk_holtek.AtkHoltekProvider()._pick([
            None, {"vendor_id": 0x373B, "product_id": [0x1178]},
            dict(info, path=b"bad\x00path"),
        ]))

    # 2. logitech_f2
    def test_logitech_f2_padded_write_and_guards(self):
        with self.assertRaises(ValueError):
            logitech_f2.make_request(True, 0)
        self.assertIsNone(logitech_f2.parse_battery(None))  # type: ignore[arg-type]
        hdr = [0xF2, 0x00] + [0] * 14
        feat_reply = hdr + [0x00, 0x0B, 0x05] + [0] * 10
        batt_reply = hdr + [0x05, 0x0B, 77, 0, 1] + [0] * 10
        info = {
            "vendor_id": 0x046D, "product_id": 0x0AD8,
            "usage_page": 0xFF03, "usage": 1,
            "path": b"f2-ok",
            "physical_id": r"pnp:usb\vid_046d&pid_0ad8\dev1",
            "input_report_length": 271, "output_report_length": 271,
            "input_report_sizes": {"242": 271}, "output_report_sizes": {"242": 271},
        }
        dev = _ScriptedHidDevice(write_results=[272, 272], read_results=[feat_reply, batt_reply])
        with patch.object(logitech_f2, "open_device", return_value=dev):
            self.assertEqual(logitech_f2.LogitechF2Provider()._query(info), (77, True, True))
        self.assertTrue(dev.closed)
        self.assertIsNone(logitech_f2.LogitechF2Provider()._pick([
            None, {"vendor_id": 0x046D, "product_id": [0x0AD8]},
        ]))

    # 3. nintendo_switch
    def test_nintendo_switch_padded_write_and_guards(self):
        with self.assertRaises(ValueError):
            nintendo_switch.make_request(True, 49)
        reply = [0x21, 0x00, (3 << 5) | 0x10] + [0] * 46  # 75%, charging
        info = {
            "vendor_id": 0x057E, "product_id": 0x2009,
            "usage_page": 0x0001, "usage": 5,
            "path": b"sw-ok", "physical_id": "pnp:usb\\vid_057e&pid_2009\\1",
            "input_report_length": 49, "input_report_sizes": {"33": 49},
            "output_report_sizes": {"1": 49},
        }
        dev = _ScriptedHidDevice(write_results=[50], read_results=[reply])
        with patch.object(nintendo_switch, "open_device", return_value=dev):
            self.assertEqual(nintendo_switch.NintendoSwitchProvider()._query(info, 49, 49), (75, True))
        self.assertIsNone(nintendo_switch.NintendoSwitchProvider()._pick([
            None, dict(info, input_report_sizes={"33": True}),
            dict(info, physical_id="COLLECTION:bad"),
        ]))

    # 4. nuphy_io
    def test_nuphy_io_padded_writes_and_mode_failure_fallback(self):
        def make_batt_reply(offset, level, key=0x12):
            lo, hi = offset & 0xFF, (offset >> 8) & 0xFF
            body = [0x01, lo, hi, 0x00, level ^ key] + [0] * 55
            return [0xAA, 0x05, key, sum(body) & 0xFF] + body

        info = {
            "vendor_id": 0x19F5, "product_id": 0x2620,
            "usage_page": 1, "usage": 0,
            "path": b"np-ok", "physical_id": r"pnp:usb\vid_19f5&pid_2620\1",
            "input_report_length": 65, "output_report_length": 65,
            "input_report_sizes": {"0": 65}, "output_report_sizes": {"0": 65},
        }
        # Mode write fails (-1), must still proceed to GetFunc(0x20) with padded write (66 > 65)!
        dev = _ScriptedHidDevice(write_results=[-1, 66], read_results=[make_batt_reply(0x20, 88)])
        with patch.object(nuphy_io, "open_device", return_value=dev):
            self.assertEqual(nuphy_io.NuPhyIoProvider()._query(info), (88, False))
        # Mode write padded (66) -> mode=1 (offset=96) -> GetFunc(96) no reply -> fallback 0x20 padded (66) succeeds!
        mode_reply = [0xAA, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01] + [0] * 55
        dev2 = _ScriptedHidDevice(
            write_results=[66, 66, 66],
            read_results=[mode_reply, [], make_batt_reply(0x20, 62)],
        )
        with patch.object(nuphy_io, "open_device", return_value=dev2):
            self.assertEqual(nuphy_io.NuPhyIoProvider()._query(info), (62, False))
        self.assertIsNone(nuphy_io.parse_battery_reply(make_batt_reply(0x20, 50), True))

    # 5. valkyrie
    def test_valkyrie_padded_feature_write_and_guards(self):
        reply = [0x03, 0x50, 0x00, 0x0B, 0x02, 0x01, 0x80 | 83] + [0] * 9
        dev = _ScriptedHidDevice(feature_results=[65], get_feature_results=[reply])
        with patch.object(valkyrie.time, "sleep"):
            self.assertEqual(valkyrie.ValkyrieProvider()._query(dev, {}), (83, True, ""))
        self.assertFalse(valkyrie.matches_collection(None))
        self.assertFalse(valkyrie._usb_parent({"product_id": True, "physical_id": r"pnp:usb\vid_374a&pid_0001\x"}))

    # 6. vaxee
    def test_vaxee_padded_feature_write_and_guards(self):
        with self.assertRaises(ValueError):
            vaxee.make_request(True)
        self.assertIsNone(vaxee.parse_reply([0x0E, 0xA5, 0x0B, 1, 1, 10], True))
        bat_reply = [0x0E, 0xA5, 0x0B, 1, 1, 14] + [0] * 58  # 70%
        chg_reply = [0x0E, 0xA5, 0x10, 1, 1, 1] + [0] * 58
        info = {
            "vendor_id": 0x3057, "product_id": 0x2001,
            "usage_page": 0xFF05, "usage": 1,
            "path": b"vx-ok", "physical_id": r"pnp:usb\vid_3057&pid_2001\1",
            "feature_report_length": 64, "feature_report_sizes": {"14": 64},
        }
        dev = _ScriptedHidDevice(feature_results=[65, 65], get_feature_results=[bat_reply, chg_reply])
        with patch.object(vaxee, "open_device", return_value=dev), patch.object(vaxee.time, "sleep"):
            self.assertEqual(vaxee.VaxeeProvider()._query(info), (70, True, True))
        self.assertIsNone(vaxee.VaxeeProvider()._pick([None, dict(info, path=b"bad\x00path")]))

    # 7. weikav_nut75
    def test_weikav_nut75_padded_writes_and_bool_guard(self):
        reply64 = [0x55, 0x10] + [0] * 23 + [72] + [0] * 38
        bool_reply = list(reply64)
        bool_reply[25] = True
        self.assertIsNone(weikav_nut75.Nut75Provider.parse_reply(bool_reply))
        self.assertEqual(weikav_nut75.Nut75Provider.parse_reply(reply64), (72, False, ""))

        dev = _ScriptedHidDevice(write_results=[66], read_results=[reply64])
        self.assertEqual(
            weikav_nut75.Nut75Provider()._query(dev, {"output_report_length": 65, "product_string": "NUT75 2.4G"}),
            (72, False, ""),
        )
        # 33B path with padded write (34 > 33)
        reply32 = [0x55, 0x10, 0x18, 0x00] + [0] * 21 + [54] + [0] * 6
        dev33 = _ScriptedHidDevice(write_results=[34, 34, 34], read_results=[reply32, [], []])
        self.assertEqual(
            weikav_nut75.Nut75Provider()._query(dev33, {"output_report_length": 33, "product_string": "2.4G Dongle"}),
            (54, False, ""),
        )
        self.assertIsNone(weikav_nut75.Nut75Provider()._pick([
            None, {"vendor_id": 0x0C45, "product_id": [0xFEF9], "usage_page": 0xFF60, "usage": 0x61},
        ]))

    # 8. atk_headset
    def test_atk_headset_none_and_bool_guards(self):
        self.assertIsNone(atk_headset.parse_reply(None))
        self.assertFalse(atk_headset.no_reading_reply(None))
        self.assertIsNone(atk_headset.parse_reply([0x55, 0x65, True, 0x02] + [0] * 18))
        self.assertEqual(atk_headset.parse_reply([0x55, 0x65, 80, 0x03] + [0] * 18), (80, True, ""))
        self.assertFalse(atk_headset._constant_output_proven(None))
        self.assertIsNone(atk_headset.AtkHeadsetProvider()._pick([
            None, {"vendor_id": 0x373B, "product_id": [0x1261]},
        ]))

    # 9. bloody_r72pro
    def test_bloody_r72pro_read_fallback_and_bool_guard(self):
        self.assertIsNone(bloody_r72pro.parse_cached_reply([0x06, 0x56, True]))
        self.assertIsNone(bloody_r72pro.parse_direct_reply([0x8B, True]))
        w_info = {
            "vendor_id": 0x1956, "product_id": 0x3064,
            "usage_page": 0xFF02, "usage": 1, "feature_report_length": 9,
            "path": br"\\?\hid#vid_1956&pid_3064&mi_01#w",
            "physical_id": r"pnp:usb\vid_1956&pid_3064\1",
        }
        r_info = {
            "vendor_id": 0x1956, "product_id": 0x3064,
            "usage_page": 0xFF01, "usage": 1, "input_report_length": 8,
            "path": br"\\?\hid#vid_1956&pid_3064&mi_01#r",
            "physical_id": r"pnp:usb\vid_1956&pid_3064\1",
        }
        opens = []
        w_dev = _ScriptedHidDevice(feature_results=[-1])  # Red Line 1: still reads even on negative feature return
        r_dev = _ScriptedHidDevice(read_results=[[], bytes([0x06, 0x56, 91, 0, 0, 0, 0, 0])])

        def fake_open(name):
            opens.append(name)
            return w_dev if len(opens) == 1 else r_dev

        with patch.object(bloody_r72pro.hid_guard, "open_device", side_effect=fake_open):
            res = bloody_r72pro.BloodyR72ProProvider()._query_pair(w_info, r_info)
        self.assertEqual(res, (91, "cache"))
        self.assertEqual((w_dev.opened_path, r_dev.opened_path), (w_info["path"], r_info["path"]))
        self.assertEqual(bloody_r72pro.MAX_WAIT_READS, 2048)

    # 10 & 11. cherry & eweadn
    def test_cherry_and_eweadn_guards(self):
        self.assertIsNone(eweadn.parse_reply(None))
        bad_bool = [0x30, 0, 0, 11, *b"M156", 0, 0, 0, 0, 0, 50, True]
        self.assertIsNone(eweadn.parse_reply(bad_bool))
        good = [0x30, 0, 0, 11, *b"M156", 0, 0, 0, 0, 0, 50, 1]
        self.assertEqual(eweadn.parse_reply(good), (50, False, ""))

        base_cherry = {
            "vendor_id": 0x046A, "product_id": 0x01E0, "product_string": "MX 2.0S Pro Dongle",
            "interface_number": 1, "usage_page": 0xFF1C, "usage": 0x0092,
            "path": b"ch-ok", "physical_id": r"pnp:usb\vid_046a&pid_01e0\1",
            "input_report_length": 64, "output_report_length": 64,
            "input_report_sizes": {"4": 64}, "output_report_sizes": {"4": 64},
        }
        for bad in (
            dict(base_cherry, physical_id="COLLECTION:bad"),
            dict(base_cherry, path=b"bad\x00path"),
            dict(base_cherry, product_string=123),
        ):
            self.assertIsNone(cherry.CherryProvider()._pick([bad]))


if __name__ == "__main__":
    unittest.main()

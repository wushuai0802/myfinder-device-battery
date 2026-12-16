"""Offline Red-Line-1 padded-write & guard regression tests (Batch I1: 9 modules).

Verifies Windows padded HID write counts (> len(req)) succeed and invalid/short
write returns (<=0, <len, bool, None) fail safely across:
battery_hid, mchose_keyboard_hid, driver_queries, pulsar, razer_v4,
ajazz_ak980, eightbitdo (also open_device provider-name bugfix), asus_azoth, dareu.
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
import battery_hid  # noqa: E402
import mchose_keyboard_hid  # noqa: E402
from providers import (  # noqa: E402
    ajazz_ak980,
    asus_azoth,
    dareu,
    driver_queries,
    eightbitdo,
    pulsar,
    razer_v4,
)


class _ScriptedDev:
    def __init__(self, *, writes=(), features=(), reads=(), get_features=()):
        self.writes = list(writes)
        self.features = list(features)
        self.reads = list(reads)
        self.get_features = list(get_features)
        self.opened = None
        self.closed = False

    def open_path(self, path):
        self.opened = path

    def write(self, data):
        return self.writes.pop(0) if self.writes else len(data)

    def send_feature_report(self, data):
        return self.features.pop(0) if self.features else len(data)

    def read(self, length, timeout_ms=0):
        return self.reads.pop(0) if self.reads else []

    def get_feature_report(self, rid, length):
        return self.get_features.pop(0) if self.get_features else []

    def close(self):
        self.closed = True


class BatchI1RedLine1Tests(unittest.TestCase):
    def test_battery_hid_padded_write_and_unhashable_pick_guard(self):
        class _Dummy(battery_hid.BatteryHidProvider):
            name = "dummy"
            vid = 0x1234
            pids = {0x5678: "Dummy"}
            collection = (0xFF00, 1)
            input_id = output_id = 4
            input_bounds = (64, 64)
            output_bytes = 64
            make_request = staticmethod(lambda: [4] + [0] * 63)
            parse_reply = staticmethod(lambda raw: (77, False, "") if len(raw) == 64 else None)

        prov = _Dummy()
        info = {"input_report_length": 64}
        dev = _ScriptedDev(writes=[65], reads=[[4] + [0] * 63])
        self.assertEqual(prov._query(dev, info), (77, False, ""))
        for bad_w in (-1, 0, 63, True, None):
            self.assertIsNone(prov._query(_ScriptedDev(writes=[bad_w], reads=[[4] + [0] * 63]), info))
        self.assertIsNone(prov._pick([
            None,
            {"vendor_id": 0x1234, "product_id": [0x5678], "usage_page": 0xFF00, "usage": 1},
            {"vendor_id": 0x1234, "product_id": 0x5678, "usage_page": 0xFF00, "usage": 1, "path": b"bad\x00p"},
        ]))

    def test_mchose_keyboard_hid_padded_write_and_unhashable_pick_guard(self):
        class _Kbd(mchose_keyboard_hid.KeyboardProvider):
            name = "dummy_kbd"
            pids = {0x1015: "Kbd"}
            product = "Kbd"
            collection = (0xFF80, 1)
            input_id = output_id = 0x4D
            min_input = min_output = 11
            output_bytes = None

        prov = _Kbd()
        info = {"input_report_ids": [0x4D], "input_report_length": 16, "output_report_length": 16}
        dev = _ScriptedDev(writes=[17], reads=[[0x4D, 1, 2, 3] + [0] * 12])
        self.assertEqual(prov._exchange(dev, info, [1, 2], lambda p: p[:2]), [1, 2])
        for bad_w in (-1, 0, 15, True, None):
            self.assertIsNone(prov._exchange(_ScriptedDev(writes=[bad_w]), info, [1, 2], lambda p: p))
        self.assertIsNone(prov._pick([
            None,
            {"vendor_id": 0x3837, "product_id": [0x1015], "product_string": "Kbd", "usage_page": 0xFF80, "usage": 1},
        ]))

    def test_driver_queries_write_ok_and_padded_feature_write(self):
        self.assertTrue(driver_queries._write_ok(65, 64))
        self.assertTrue(driver_queries._write_ok(64, 64))
        for bad in (-1, 0, 63, True, False, None):
            self.assertFalse(driver_queries._write_ok(bad, 64))
        # Direct _query feature path accepts padded send_feature_report return (len + 1)
        proto = next(iter(driver_queries.FEATURE_PROTOCOLS))
        req = b"\x06" + b"\x00" * 15
        dev = _ScriptedDev(features=[len(req) + 1], get_features=[b""])
        with patch.object(driver_queries, "parse", return_value=(88, False)):
            self.assertEqual(driver_queries._query(dev, proto, [req]), (88, False))

    def test_pulsar_padded_write_on_charging_and_dpi(self):
        # _query_charging accepts padded write (65 > 64)
        prov = pulsar.AtkNanoProvider()
        prov.input_id = 0
        dev_chg = _ScriptedDev(writes=[65], reads=[[0] * 64])
        with patch.object(pulsar, "parse_nano_charging_reply", return_value=True):
            self.assertTrue(prov._query_charging(dev_chg, {"input_report_length": 65}))
        # _dpi_exchange accepts padded write (18 > 17)
        reply = [0x08, 0x08, 0x00, 0x00, 0x00, 2, 0x10, 0x20] + [0] * 8
        reply.append(pulsar.checksum(reply))
        dev_dpi = _ScriptedDev(writes=[18], reads=[[], reply])
        self.assertEqual(pulsar._dpi_exchange(dev_dpi, 0x08, 0, 2), [0x10, 0x20])

    def test_razer_v4_padded_feature_write(self):
        self.assertTrue(razer_v4._write_ok(92, 91))
        for bad in (-1, 0, 90, True, None):
            self.assertFalse(razer_v4._write_ok(bad, 91))
        reply = bytearray(91)
        reply[0:3] = b"\x00\x02\x1f"
        reply[6:9] = b"\x02\x07\x80"
        reply[10] = 204  # ~80%
        dev = _ScriptedDev(features=[92], get_features=[bytes(reply)])
        with patch.object(razer_v4.time, "sleep"):
            lvl = razer_v4.battery_level(dev, lambda t, c, d: bytes(90))
        self.assertEqual(lvl, 80)

    def test_ajazz_ak980_padded_writes(self):
        prov = ajazz_ak980.AjazzAk980Provider()
        dev = _ScriptedDev(writes=[66], reads=[[]])
        self.assertIsNone(prov._query_huafenda(dev, 0x0001, 65))
        self.assertNotIn("short/failed battery query write; no retry", prov.diagnostics())
        prov2 = ajazz_ak980.AjazzAk980Provider()
        status, _ = prov2._query_sonix_33b(_ScriptedDev(writes=[34], reads=[[]]))
        self.assertNotEqual(status, "write_error")

    def test_eightbitdo_passes_provider_name_and_accepts_padded_writes(self):
        captured = {}
        type_reply = bytes([0x52, 0x02, 0x13, 0x60]) + bytes(60)
        bat_reply = bytes([0x52, 0x04, 0x00, 0x01, 76]) + bytes(59)
        dev = _ScriptedDev(writes=[65, 65], reads=[type_reply, bat_reply])

        def fake_open(provider_name, **kwargs):
            captured["provider"] = provider_name
            captured.update(kwargs)
            return dev

        prov = eightbitdo.EightBitDoProvider()
        with patch.object(eightbitdo.hid_guard, "open_device", side_effect=fake_open), \
                patch.object(eightbitdo, "parse_device_type", return_value=eightbitdo.ULTIMATE2_DONGLE_TYPE), \
                patch.object(eightbitdo, "parse_ultimate2_battery", return_value=(76, True)):
            res = prov._read_ultimate2_dongle(b"8bitdo-path", 64, 64)
        self.assertEqual(res, (76, True))
        self.assertEqual(captured.get("provider"), "eightbitdo")
        self.assertEqual(captured.get("allowed_paths"), (b"8bitdo-path",))

    def test_asus_azoth_and_dareu_padded_writes(self):
        pkt = bytes(65)
        reply = b"\x12\x82" + bytes(62)
        self.assertEqual(
            asus_azoth.read_echo(_ScriptedDev(writes=[66], reads=[reply]), pkt, b"\x12\x82"),
            reply,
        )
        self.assertIsNone(asus_azoth.read_echo(_ScriptedDev(writes=[-1], reads=[reply]), pkt, b"\x12\x82"))

        prov = dareu.DareuProvider()
        rx = _ScriptedDev(reads=[[]])
        tx = _ScriptedDev(features=[65])
        self.assertIsNone(prov._read_battery(tx, rx, 17, 17, True))
        self.assertNotIn("short/failed battery feature request; no retry", prov.diagnostics())


if __name__ == "__main__":
    unittest.main()

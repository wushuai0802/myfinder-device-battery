"""Offline Red-Line-1 padded-write regression tests (Batch I2: remaining 9 providers).

Verifies Windows padded HID write returns (> len(req)) succeed and invalid/short
returns (<=0, <len, bool, None) fail safely across:
aula_f99max, aula_sc360se, eweadn_x87, eweadn_x98_8k, flydigi,
langtu_m8led, mchose_by_keyboard, mchose_k99v3, moondrop.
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
    aula_f99max,
    aula_sc360se,
    eweadn_x87,
    eweadn_x98_8k,
    flydigi,
    langtu_m8led,
    mchose_by_keyboard,
    mchose_k99v3,
    moondrop,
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

    def set_nonblocking(self, flag):
        pass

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


class BatchI2RedLine1Tests(unittest.TestCase):
    def test_aula_f99max_padded_write(self):
        prov = aula_f99max.AulaF99MaxProvider()
        dev = _ScriptedDev(writes=[len(aula_f99max.REQUEST_0) + 1], reads=[[]])
        self.assertIsNone(prov._query(dev, {"input_report_length": 33}))
        self.assertNotIn("short/failed battery query write; no retry", prov.diagnostics())
        for bad_w in (-1, 0, len(aula_f99max.REQUEST_0) - 1, True, None):
            prov_b = aula_f99max.AulaF99MaxProvider()
            self.assertIsNone(prov_b._query(_ScriptedDev(writes=[bad_w]), {"input_report_length": 33}))
            self.assertIn("short/failed battery query write; no retry", prov_b.diagnostics())

    def test_aula_sc360se_padded_write(self):
        prov = aula_sc360se.AulaSc360SeProvider()
        info = {"path": b"sc360", "product_id": next(iter(aula_sc360se.PIDS))}
        dev = _ScriptedDev(writes=[aula_sc360se.REPORT_LEN + 1], reads=[[], [0x10, 0x00, 77]])
        with patch.object(aula_sc360se, "open_device", return_value=dev), \
                patch.object(aula_sc360se, "parse_status_reply", return_value=("reading", 77, False)):
            self.assertEqual(prov._query(info), (77, False))
        self.assertNotIn("249A/248A status query write short/failed; no retry", prov.diagnostics())

    def test_eweadn_x87_padded_sonix_write(self):
        prov = eweadn_x87.EweadnX87Provider()
        dev = _ScriptedDev(writes=[34, 34], reads=[bytes(32), bytes(32)])
        with patch.object(eweadn_x87, "_should_try_sonix_fallback", return_value=True), \
                patch.object(eweadn_x87, "parse_sonix_reply", return_value=82):
            self.assertEqual(prov._query(dev, {"output_report_length": 33}), (82, False, ""))

    def test_eweadn_x98_8k_padded_write(self):
        prov = eweadn_x98_8k.EweadnX98Provider()
        dev = _ScriptedDev(writes=[eweadn_x98_8k.REPORT_BYTES + 1] * 8, reads=[[], bytes(64)])
        with patch.object(eweadn_x98_8k.time, "sleep"), \
                patch.object(eweadn_x98_8k, "parse_direct", return_value=(68, True)):
            self.assertEqual(prov._query_session("phys-1", dev), (68, True))

    def test_flydigi_padded_write(self):
        prov = flydigi.FlydigiProvider()
        pid = next(iter(flydigi.UNNUMBERED_PIDS))
        info = {"product_id": pid, "output_report_length": 33, "input_report_length": 33}
        dev = _ScriptedDev(writes=[34], reads=[bytes(32)])
        with patch.object(flydigi, "parse_vader_reply", return_value=(74, False, "")):
            self.assertEqual(prov._query(dev, info), (74, False, ""))

    def test_langtu_m8led_padded_feature_write(self):
        prov = langtu_m8led.LangtuM8LedProvider()
        info = {"path": b"m8led", "product_id": langtu_m8led.SXS_W910_PID}
        reply = [0] * langtu_m8led.REPORT_LEN
        reply[10] = 0x80 | 63
        dev = _ScriptedDev(features=[langtu_m8led.REPORT_LEN + 1], get_features=[reply])
        with patch.object(langtu_m8led.hid_guard, "open_device", return_value=dev), \
                patch.object(langtu_m8led.time, "sleep"), \
                patch.object(langtu_m8led, "parse_reply", return_value=63):
            self.assertEqual(prov._query(info), (63, True))

    def test_mchose_by_keyboard_padded_write(self):
        prov = mchose_by_keyboard.MchoseByKeyboardProvider()
        req = mchose_by_keyboard.make_request()
        dev = _ScriptedDev(writes=[len(req) + 1], reads=[[0x13] * 20])
        self.assertEqual(prov._exchange(dev, req, lambda raw: (90, False, "")), (90, False, ""))
        self.assertNotIn("short/failed read query write; no retry", prov.diagnostics())

    def test_mchose_k99v3_padded_write(self):
        prov = mchose_k99v3.MchoseK99V3Provider()
        dev = _ScriptedDev(writes=[66], reads=[[]])
        info = {"input_report_length": 65}
        self.assertIsNone(prov._read_block(dev, info, 4, 0, 56, mchose_k99v3.time.monotonic() + 0.1))
        self.assertNotIn("short/failed battery query write; no retry", prov.diagnostics())

    def test_moondrop_padded_write(self):
        prov = moondrop.MoondropProvider()
        info = {"output_report_length": 64, "input_report_length": 64}
        dev = _ScriptedDev(writes=[65], reads=[[]])
        self.assertIsNone(prov._query(dev, info))
        self.assertNotIn("short/failed battery query write; no retry", prov.diagnostics())


if __name__ == "__main__":
    unittest.main()

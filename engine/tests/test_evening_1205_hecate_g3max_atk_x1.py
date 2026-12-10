"""Offline regressions for 2026-12-05 evening sweep: HECATE G3 Max (35BB:A226) & ATK X1 (373B:10D8)."""
from __future__ import annotations

import pathlib
import sys
import types
import unittest
from unittest.mock import patch

ENGINE = pathlib.Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

sys.modules.setdefault("hid", types.SimpleNamespace(enumerate=lambda *_a, **_kw: [], device=lambda: None))

import hid_guard as HG
from providers import atk_holtek as HOLTEK
from providers import hecate_g5max as HECATE
from providers import pulsar as PULSAR


class _FakeHidDev:
    def __init__(self, replies):
        self.replies = list(replies)
        self.writes = []
        self.features = []
        self.opened = None
        self.closed = False

    def open_path(self, path):
        self.opened = path

    def set_nonblocking(self, _flag):
        return None

    def write(self, data):
        b = bytes(data)
        self.writes.append(b)
        return len(b)

    def send_feature_report(self, data):
        b = bytes(data)
        self.features.append(b)
        return len(b)

    def read(self, _length, _timeout_ms=0):
        return self.replies.pop(0) if self.replies else []

    def close(self):
        self.closed = True


class Evening1205HecateAndAtkX1Tests(unittest.TestCase):
    def test_hecate_g3_max_35bb_a226_selects_d0_only_and_never_touches_ed(self):
        self.assertIn(0xA226, HECATE.WIRELESS_PIDS)
        self.assertEqual(HECATE.PIDS[0xA226], "HECATE G3 Max")
        parent = r"pnp:usb\vid_35bb&pid_a226\0001"
        ifaces = [
            {
                "vendor_id": 0x35BB, "product_id": 0xA226, "usage_page": 0xFF02, "usage": 0x0002,
                "path": b"\\\\?\\hid#vid_35bb&pid_a226&mi_03&col02", "physical_id": parent,
                "input_report_sizes": {"2": 64}, "output_report_sizes": {"2": 64},
            },
            {
                "vendor_id": 0x35BB, "product_id": 0xA226, "usage_page": 0xFF02, "usage": 0x0002,
                "path": b"\\\\?\\hid#vid_35bb&pid_a226&mi_03&col03", "physical_id": parent,
                "input_report_sizes": {"208": 64}, "output_report_sizes": {"208": 64},
            },
            {
                "vendor_id": 0x35BB, "product_id": 0xA226, "usage_page": 0xFF02, "usage": 0x0002,
                "path": b"\\\\?\\hid#vid_35bb&pid_a226&mi_03&col04", "physical_id": parent,
                "input_report_sizes": {"237": 64}, "output_report_sizes": {"237": 64},
            },
        ]
        reply = bytes([0xD0, 0x35, 0xBB, 0x04, 0x00, 0x01, 78, 1]) + bytes(56)
        fake = _FakeHidDev([reply])
        hid_ns = types.SimpleNamespace(device=lambda: fake)
        with patch.object(HECATE.hidlist, "enumerate", return_value=ifaces), \
                patch.object(HECATE, "hid", hid_ns), \
                patch.dict(sys.modules, {"hid": hid_ns}):
            cards = HECATE.HecateG5MaxProvider().poll()
        self.assertEqual(len(cards), 1)
        self.assertEqual(cards[0].name, "HECATE G3 Max")
        self.assertEqual(cards[0].level, 78)
        self.assertTrue(cards[0].charging)
        self.assertEqual(fake.opened, ifaces[1]["path"])
        self.assertEqual(len(fake.writes), 1)
        self.assertEqual(fake.writes[0][:5], bytes([0xD0, 0x35, 0xBB, 0x01, 0x00]))
        self.assertEqual(len(fake.writes[0]), 64)

    def test_atk_x1_373b_10d8_holtek_reads_battery_and_excluded_from_pulsar(self):
        self.assertIn(0x10D8, HOLTEK.PIDS)
        self.assertIn(0x10D8, PULSAR.ATK_DEDICATED_PIDS)
        parent = r"pnp:usb\vid_373b&pid_10d8&rev_0122\6&1234"
        info = {
            "vendor_id": 0x373B, "product_id": 0x10D8, "usage_page": 0xFF10, "usage": 0x0001,
            "path": b"\\\\?\\hid#vid_373b&pid_10d8&mi_02", "physical_id": parent,
            "feature_report_length": 9, "feature_report_sizes": {"0": 9},
            "input_report_length": 65, "input_report_sizes": {"0": 65},
        }
        # 64-byte payload (expected_input_length - 1): raw[0]=0x82, raw[8]=0x80|64 (64% charging), raw[9]=1 (online)
        reply = bytes([0x82, 0, 0, 0, 0, 0, 0, 0, 0x80 | 64, 1]) + bytes(54)
        fake = _FakeHidDev([[], reply])
        hid_ns = types.SimpleNamespace(device=lambda: fake)
        with patch.object(HOLTEK.hidlist, "enumerate", return_value=[info]), \
                patch.object(HOLTEK, "hid", hid_ns), \
                patch.dict(sys.modules, {"hid": hid_ns}), \
                HG.guard_hid_context("atk_holtek", allowed_paths=(info["path"],)):
            cards = HOLTEK.AtkHoltekProvider().poll()
        self.assertEqual(len(cards), 1)
        self.assertEqual(cards[0].name, "ATK X1")
        self.assertEqual(cards[0].level, 64)
        self.assertTrue(cards[0].charging)
        self.assertEqual(fake.features, [bytes([0x00, 0x82, 0, 0, 0, 0, 0, 0, 0])])


if __name__ == "__main__":
    unittest.main()

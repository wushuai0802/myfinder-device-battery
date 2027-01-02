"""Engine-level registration, SHARED_UNINDEXED, and smoke checks for Batch 11-29 Wave 5."""
from pathlib import Path
import sys
import unittest
from unittest.mock import MagicMock, patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "engine"))
sys.path.insert(0, str(ROOT / "engine" / "tests"))

import _hidstub  # noqa: F401
import device_pack
import diagnostics_projection
import known_ids
import server
from providers import ikf_headset, jbl, pmo_keyboard, pulsar


class Wave5EngineTests(unittest.TestCase):
    def test_ikf_and_pmo_registered_and_36b0_3002_stays_unindexed(self):
        index = known_ids.build_index()
        for name, vid, expected_indexed_pids, no_charge in (
            ("ikf_headset", 0x38B1, {0x3419, 0x341A, 0x3412, 0x3418}, True),
            ("pmo_keyboard", 0x36B0, {0x2018, 0x3004, 0x302B, 0x3009, 0x3012}, True),
        ):
            with self.subTest(provider=name):
                self.assertEqual(server.PROVIDER_VIDS[name], (vid,))
                self.assertIn(name, server.READER_DIAGNOSTICS)
                self.assertEqual(name in server.NO_CHARGING_EVIDENCE, no_charge)
                self.assertIn(name, diagnostics_projection.PROJECTED_DIAGNOSTIC_PROVIDERS)
                self.assertIn(name, diagnostics_projection.FIXED_FIRST_DIAGNOSTIC_PROVIDERS)
                self.assertIn(name, device_pack.BRAND_PROVIDERS)
                self.assertNotIn(name, index["unparsed"])
                self.assertEqual(index["vendors"][name], [vid])
                rows = [r for r in index["devices"] if r["provider"] == name]
                self.assertEqual({(r["vendorId"], r["productId"]) for r in rows},
                                 {(vid, pid) for pid in expected_indexed_pids})
                for r in rows:
                    self.assertFalse(r.get("requiresModelMatch", False))
        # Shared 36B0:3002 and 36B0:2003 must never enter generic known_ids devices list.
        self.assertFalse(any(r["vendorId"] == 0x36B0 and r["productId"] in (0x3002, 0x2003) for r in index["devices"]))

    def test_thunderobot_ml6pro_uses_strict_report8_path(self):
        self.assertIn((0x3554, 0xF54F), pulsar.STRICT_REPORT8_PREFIXES)
        info = {
            "vendor_id": 0x3554, "product_id": 0xF54F,
            "product_string": "2.4G Wireless 8K Receiver",
            "usage_page": 0xFF02, "usage": 0x0002, "interface_number": 1,
            "input_report_length": 17, "output_report_length": 17,
            "input_report_sizes": {"8": 17}, "output_report_sizes": {"8": 17},
            "path": b"ml6pro-ff02",
            "physical_id": r"pnp:usb\vid_3554&pid_f54f\6&ml6&0&1",
        }
        frame = [0x08, 0x04, 0, 0, 0, 2, 88, 0, 0x0F, 0xA0] + [0] * 6
        frame.append((0x55 - sum(frame)) & 0xFF)
        dev = MagicMock()
        dev.write.return_value = 17
        dev.read.side_effect = [[], frame]
        with patch.object(pulsar.hidlist, "enumerate", side_effect=lambda v: [info] if v == 0x3554 else []), \
                patch.object(pulsar.hid, "device", return_value=dev):
            statuses = pulsar.PulsarProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].name, "Thunderobot ML6PRO")
        self.assertEqual(statuses[0].level, 88)

    def test_jbl_quantum_tws_requires_ff13_and_ignores_zero_placeholder(self):
        self.assertEqual(jbl.PIDS[0x208A], "JBL Quantum TWS")
        provider = jbl.JblProvider()
        # Missing FF13:0001 must return None (never fall back to 000C:0001).
        self.assertIsNone(provider._pick([{"usage_page": 0x000C, "usage": 1, "path": b"cc"}], strict_usage=True))
        self.assertIsNotNone(provider._pick([{"usage_page": 0xFF13, "usage": 1, "path": b"ff13"}], strict_usage=True))


if __name__ == "__main__":
    unittest.main()

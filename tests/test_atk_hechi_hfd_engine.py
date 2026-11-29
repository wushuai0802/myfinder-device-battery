"""Engine-level registration, pulsar exclusion, and triage index checks for wave 2."""
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "engine"))
sys.path.insert(0, str(ROOT / "engine" / "tests"))

import _hidstub  # noqa: F401
import device_pack
import diagnostics_projection
import known_ids
import server
from providers import atk_hechi, atk_hfd_keyboard, mchose_glw_keyboard, pulsar


class Wave2EngineTests(unittest.TestCase):
    def test_atk_hechi_and_hfd_registered_everywhere(self):
        index = known_ids.build_index()
        for module, expected_pids in (
            (atk_hechi, {0x1196, 0x1148}),
            (atk_hfd_keyboard, {0x111F, 0x114E}),
        ):
            name = module.AtkHechiProvider.name if module is atk_hechi else module.AtkHfdKeyboardProvider.name
            with self.subTest(provider=name):
                self.assertEqual(server.PROVIDER_VIDS[name], (0x373B,))
                self.assertIn(name, server.READER_DIAGNOSTICS)
                self.assertNotIn(name, server.NO_CHARGING_EVIDENCE)
                self.assertIn(name, diagnostics_projection.PROJECTED_DIAGNOSTIC_PROVIDERS)
                self.assertIn(name, diagnostics_projection.FIXED_FIRST_DIAGNOSTIC_PROVIDERS)
                self.assertIn(name, device_pack.BRAND_PROVIDERS)
                self.assertNotIn(name, index["unparsed"])
                self.assertEqual(index["vendors"][name], [0x373B])
                rows = [row for row in index["devices"] if row["provider"] == name]
                self.assertEqual({(row["vendorId"], row["productId"]) for row in rows},
                                 {(0x373B, pid) for pid in expected_pids})
                for row in rows:
                    self.assertFalse(row.get("requiresModelMatch", False))

    def test_recognized_candidate_count_counts_hechi_and_hfd(self):
        self.assertEqual(
            server.recognized_candidate_count(
                "atk_hechi",
                [{"vendor_id": 0x373B, "product_id": 0x1196, "usage_page": 0xFFA0, "usage": 2}],
            ),
            1,
        )
        self.assertEqual(
            server.recognized_candidate_count(
                "atk_hfd_keyboard",
                [{"vendor_id": 0x373B, "product_id": 0x111F, "usage_page": 0xFF60, "usage": 0x61}],
            ),
            1,
        )

    def test_pulsar_never_probes_hechi_or_hfd_pids(self):
        self.assertTrue({0x1196, 0x1148, 0x1147, 0x111F, 0x114E}.issubset(pulsar.ATK_DEDICATED_PIDS))
        fake_infos = [
            {
                "vendor_id": 0x373B,
                "product_id": pid,
                "usage_page": 0xFF02,
                "usage": 0x0002,
                "output_report_length": 17,
                "path": f"atk-{pid:04x}".encode(),
                "physical_id": rf"pnp:usb\vid_373b&pid_{pid:04x}\1",
            }
            for pid in (0x1196, 0x1148, 0x1147, 0x111F, 0x114E)
        ]

        def fake_enum(vid):
            return fake_infos if vid == 0x373B else []

        with patch.object(pulsar.hidlist, "enumerate", side_effect=fake_enum), \
                patch.object(pulsar.hid, "device") as mock_device:
            provider = pulsar.PulsarProvider()
            self.assertEqual(provider.poll(), [])
            mock_device.assert_not_called()

    def test_mchose_glw_includes_g75_v2_and_keeps_product_match_flag(self):
        self.assertEqual(mchose_glw_keyboard.PRODUCTS["MCHOSE G75 V2 2.4G"], "MCHOSE G75 V2")
        self.assertEqual(mchose_glw_keyboard.PRODUCTS["MCHOSE G87 V2 2.4G"], "MCHOSE G87 V2")
        index = known_ids.build_index()
        rows = [row for row in index["devices"] if row["provider"] == "mchose_glw_keyboard"]
        self.assertEqual(len(rows), 1)
        self.assertTrue(rows[0].get("requiresModelMatch", False))


if __name__ == "__main__":
    unittest.main()

"""Engine-level registration, triage index, and non-overlap checks for sony_gamepad."""
from pathlib import Path
import sys
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "engine"))
sys.path.insert(0, str(ROOT / "engine" / "tests"))

import _hidstub  # noqa: F401
import device_pack
import diagnostics_projection
import known_ids
import server
from providers import sony_gamepad as S, sony_inzone


class SonyGamepadEngineTests(unittest.TestCase):
    def test_registered_everywhere_and_disjoint_from_sony_inzone(self):
        name = S.SonyGamepadProvider.name
        self.assertEqual(server.PROVIDER_VIDS[name], (0x054C,))
        self.assertIn(name, server.READER_DIAGNOSTICS)
        self.assertIn(name, server.IDLE_BACKOFF_EXEMPT)
        self.assertNotIn(name, server.NO_CHARGING_EVIDENCE)
        self.assertIn(name, diagnostics_projection.PROJECTED_DIAGNOSTIC_PROVIDERS)
        self.assertIn(name, diagnostics_projection.FIXED_FIRST_DIAGNOSTIC_PROVIDERS)
        self.assertIn(name, device_pack.BRAND_PROVIDERS)
        self.assertTrue(set(S.PIDS).isdisjoint(set(sony_inzone.PIDS)))

        index = known_ids.build_index()
        self.assertNotIn(name, index["unparsed"])
        self.assertEqual(index["vendors"][name], [0x054C])
        rows = [row for row in index["devices"] if row["provider"] == name]
        self.assertEqual({(row["vendorId"], row["productId"]) for row in rows},
                         {(0x054C, pid) for pid in (0x0CE6, 0x0DF2, 0x05C4, 0x09CC)})
        for row in rows:
            self.assertEqual(row["kind"], "gamepad")
            self.assertFalse(row.get("requiresModelMatch", False))

    def test_recognized_candidate_count(self):
        self.assertEqual(
            server.recognized_candidate_count(
                "sony_gamepad",
                [{"vendor_id": 0x054C, "product_id": 0x0CE6, "usage_page": 0x0001, "usage": 0x0005}],
            ),
            1,
        )


if __name__ == "__main__":
    unittest.main()

"""Unit tests for the ATK AXE gamepad reader's pure helpers."""
from __future__ import annotations

import sys
import unittest
from pathlib import Path

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

from providers.atk_axe_gamepad import (  # noqa: E402
    COLLECTION,
    DEVICES,
    _level_to_percent,
    matches_collection,
)


class AtkAxeGamepadTests(unittest.TestCase):
    def test_level_bucket_mapping(self):
        self.assertEqual(_level_to_percent(1), (0, True))
        self.assertEqual(_level_to_percent(4), (100, True))
        self.assertEqual(_level_to_percent(5), (0, False))
        self.assertEqual(_level_to_percent(7), (67, False))
        self.assertEqual(_level_to_percent(8), (100, False))

    def test_invalid_levels_are_ignored(self):
        self.assertEqual(_level_to_percent(0), (None, None))
        self.assertEqual(_level_to_percent(9), (None, None))

    def test_collection_match_is_strict(self):
        for vendor, product in DEVICES:
            self.assertTrue(
                matches_collection(
                    {
                        "vendor_id": vendor,
                        "product_id": product,
                        "usage_page": COLLECTION[0],
                        "usage": COLLECTION[1],
                    }
                )
            )
        self.assertFalse(
            matches_collection(
                {
                    "vendor_id": 0x413D,
                    "product_id": 0x2131,
                    "usage_page": 0x0001,
                    "usage": 0x0006,
                }
            )
        )


if __name__ == "__main__":
    unittest.main()

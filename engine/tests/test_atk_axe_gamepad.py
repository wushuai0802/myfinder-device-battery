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
    QUERIES,
    REPORT_BYTES,
    _level_to_percent,
    decode_battery_level,
    matches_collection,
    reports_proven,
)
import diagnostics_projection  # noqa: E402
import hid_guard  # noqa: E402
import known_ids  # noqa: E402
from battery_hid import parse_report_descriptor  # noqa: E402


class AtkAxeGamepadTests(unittest.TestCase):
    def test_captured_67_percent_reply_decodes_to_bucket_7(self):
        # USBPcap hub2_battery.pcap packet 16590, reply payload (15 bytes).
        payload = bytes.fromhex("c503af98379a30d41718a25ff71039")
        self.assertEqual(decode_battery_level(payload), 7)
        self.assertEqual(_level_to_percent(7), (67, False))

    def test_bucket_code_table_is_explicit_and_fails_closed(self):
        base = bytearray(bytes.fromhex("c503af98379a30d41718a25ff71039"))
        expected = {0x0: 3, 0x1: 7, 0x2: 1, 0x5: 5, 0x6: 2, 0x7: 6, 0xC: 4, 0xD: 8}
        for code, level in expected.items():
            payload = bytearray(base)
            payload[8] = (code << 4) | 0x07
            self.assertEqual(decode_battery_level(bytes(payload)), level)
        for code in (0x3, 0x4, 0x8, 0x9, 0xA, 0xB, 0xE, 0xF):
            payload = bytearray(base)
            payload[8] = (code << 4) | 0x07
            self.assertIsNone(decode_battery_level(bytes(payload)))

    def test_bad_payload_is_rejected(self):
        self.assertIsNone(decode_battery_level(b""))
        self.assertIsNone(decode_battery_level(bytes(14)))
        self.assertIsNone(decode_battery_level(bytes(16)))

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

    def test_hid_guard_accepts_only_read_only_query(self):
        policy = hid_guard.policy_for("atk_axe_gamepad")
        for query in QUERIES:
            frame = bytes([0x80, 0xF9, 0x01, 0x00, 0x0B]) + query
            frame += bytes(REPORT_BYTES - len(frame))
            self.assertIsNone(policy.write_validator(frame))
        # Arbitrary 11-byte payload must be blocked by hardened allowlist.
        bogus = bytes([0x80, 0xF9, 0x01, 0x00, 0x0B]) + bytes([0xAA] * 11)
        bogus += bytes(REPORT_BYTES - len(bogus))
        self.assertIsNotNone(policy.write_validator(bogus))
        frame = bytes([0x80, 0xF9, 0x01, 0x00, 0x0B]) + QUERIES[0] + bytes(REPORT_BYTES - 16)
        self.assertIsNotNone(policy.write_validator(frame[:3] + b"\x01" + frame[4:]))
        self.assertIsNotNone(policy.feature_validator(frame))

    def test_runtime_descriptor_proves_64_byte_80_81(self):
        descriptor = bytes.fromhex(
            "0610FF0901A10185800901150025FF7508953F9102858109018102C0"
        )
        parsed = parse_report_descriptor(descriptor)
        self.assertEqual(parsed[COLLECTION]["output"], {"128": REPORT_BYTES})
        self.assertEqual(parsed[COLLECTION]["input"], {"129": REPORT_BYTES})
        self.assertTrue(reports_proven({
            "output_report_sizes": parsed[COLLECTION]["output"],
            "input_report_sizes": parsed[COLLECTION]["input"],
            "output_report_length": REPORT_BYTES,
            "input_report_length": REPORT_BYTES,
        }))

    def test_report_proof_requires_exact_64_byte_ids(self):
        good = {
            "output_report_sizes": {"128": REPORT_BYTES},
            "input_report_sizes": {"129": REPORT_BYTES},
            "output_report_length": REPORT_BYTES,
            "input_report_length": REPORT_BYTES,
        }
        self.assertTrue(reports_proven(good))
        for key, value in (
            ("output_report_sizes", {"128": 63}),
            ("input_report_sizes", {"129": 65}),
            ("output_report_length", 63),
            ("input_report_length", 65),
        ):
            bad = dict(good)
            bad[key] = value
            self.assertFalse(reports_proven(bad))

    def test_registration_and_diagnostics(self):
        self.assertEqual(known_ids.TABLES["atk_axe_gamepad"], ("IDENTITIES",))
        index = known_ids.build_index()
        self.assertNotIn("atk_axe_gamepad", index["unparsed"])
        rows = {(row["vendorId"], row["productId"]) for row in index["devices"]
                if row["provider"] == "atk_axe_gamepad"}
        self.assertEqual(rows, {(0x413D, 0x2131), (0x373B, 0x10FC)})
        self.assertIn("atk_axe_gamepad", diagnostics_projection.PROJECTED_DIAGNOSTIC_PROVIDERS)
        self.assertIn("atk_axe_gamepad", diagnostics_projection.FIXED_FIRST_DIAGNOSTIC_PROVIDERS)


if __name__ == "__main__":
    unittest.main()

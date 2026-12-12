"""Regression tests for battery_hid descriptor depth, timeout clamp, summary, and poll guards."""
import math
import sys
import types
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import battery_hid


class _StubProvider(battery_hid.BatteryHidProvider):
    name = "stub"
    kind = "mouse"
    vid = 0x1234
    pids = {0x5678: "Stub Mouse"}
    collection = (0xFF00, 0x0001)
    input_id = 1
    output_id = 1
    input_bounds = (8, 8)
    output_bytes = 8

    def make_request(self):
        return [1, 2, 3, 4, 5, 6, 7, 8]

    def parse_reply(self, reply):
        return (80, False, False) if reply[0] == 1 else None


class BatteryHidGuardsTests(unittest.TestCase):
    def test_clamp_timeout_handles_non_finite_negative_and_bad_max(self):
        self.assertEqual(battery_hid.clamp_timeout_ms(math.nan, 1000), 1)
        self.assertEqual(battery_hid.clamp_timeout_ms(-5.0, 1000), 1)
        self.assertEqual(battery_hid.clamp_timeout_ms(math.inf, 1000), 1000)
        self.assertEqual(battery_hid.clamp_timeout_ms(0.25, 0), 1)
        self.assertEqual(battery_hid.clamp_timeout_ms(0.25, True), 1)
        self.assertEqual(battery_hid.clamp_timeout_ms(True, 1000), 1)

    def test_descriptor_parser_caps_global_stack_and_collection_depth(self):
        # 33 Push (0xA4) items exceed MAX_STACK_DEPTH = 32
        deep_push = bytes([0xA4] * (battery_hid.MAX_STACK_DEPTH + 1) + [0xB4] * (battery_hid.MAX_STACK_DEPTH + 1))
        parsed, reason = battery_hid.report_descriptor_proof(deep_push)
        self.assertIsNone(parsed)
        self.assertEqual(reason, "unbalanced global stack")

        # 33 nested Collections (UsagePage 0xFF00, Usage 1, Collection 1, then 32 nested Collection 0)
        deep_col = bytes([0x06, 0x00, 0xFF, 0x09, 0x01, 0xA1, 0x01]) + bytes([0xA1, 0x00] * battery_hid.MAX_COLLECTION_DEPTH)
        parsed, reason = battery_hid.report_descriptor_proof(deep_col)
        self.assertIsNone(parsed)
        self.assertEqual(reason, "unbalanced collection")

    def test_summaries_guard_non_dict_and_non_canonical_keys(self):
        self.assertIn("out:unknown", battery_hid.declared_report_summary(None))
        self.assertEqual(battery_hid.report_proof_summary("not-a-dict", "input"), "")
        summary = battery_hid.declared_report_summary({"output_report_sizes": {"00": 8, "1": 8}})
        self.assertIn("out:01/8", summary)
        self.assertIn("out:unknown", summary)

    def test_poll_and_query_handle_non_dict_inventory_bad_raw_and_close_value_error(self):
        provider = _StubProvider()
        valid_info = {
            "vendor_id": 0x1234,
            "product_id": 0x5678,
            "usage_page": 0xFF00,
            "usage": 0x0001,
            "path": b"stub-path",
            "physical_id": "pnp:usb\\vid_1234&pid_5678\\1",
            "input_report_length": 8,
            "output_report_length": 8,
            "input_report_sizes": {"1": 8},
            "output_report_sizes": {"1": 8},
        }

        class _FakeHidDevice:
            def __init__(self):
                self.replies = ["not-bytes", [1, 80, 0, 0, 0, 0, 0, 0]]

            def open_path(self, path):
                return None

            def write(self, data):
                return len(data)

            def read(self, length, timeout):
                return self.replies.pop(0) if self.replies else []

            def close(self):
                raise ValueError("already closed")

        with patch.object(battery_hid.hidlist, "enumerate", return_value=[None, "bad", valid_info]), \
                patch.object(battery_hid, "hid", types.SimpleNamespace(device=_FakeHidDevice)):
            statuses = provider.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 80)
        self.assertIn("HID handle close failed", provider.diagnostics())


if __name__ == "__main__":
    unittest.main()

"""Regression tests for IEEE-754 monotonic read-timeout clamping across engine."""
from __future__ import annotations

import os
import sys
import unittest
from unittest.mock import patch

ENGINE_DIR = os.path.abspath(os.path.join(os.path.dirname(__file__), ".."))
if ENGINE_DIR not in sys.path:
    sys.path.insert(0, ENGINE_DIR)

import _hidstub  # noqa: F401
import battery_hid
import mchose_keyboard_hid
from families import runner, spec


class ReadTimeoutClampTests(unittest.TestCase):
    def test_clamp_timeout_ms_prevents_ieee754_one_ms_overflow(self):
        # On long-uptime Windows hosts (e.g. ~115 days -> 10_000_000.0 s),
        # (t0 + timeout_ms / 1000) - t0 can exceed timeout_ms / 1000 by 1 ULP,
        # pushing unclamped math.ceil(remaining * 1000) to timeout_ms + 1.
        for base in (10_000_000.0, 1_000_000.0, 500_000.0):
            for max_ms in (120, 250, 300, 500, 600, 1000, 1500):
                deadline = base + max_ms / 1000.0
                remaining = deadline - base
                clamped = battery_hid.clamp_timeout_ms(remaining, max_ms)
                self.assertGreaterEqual(clamped, 1)
                self.assertLessEqual(clamped, max_ms)

        self.assertEqual(battery_hid.clamp_timeout_ms(0.0001, 500), 1)
        self.assertEqual(battery_hid.clamp_timeout_ms(0.2500000001, 250), 250)

    def test_battery_hid_query_clamps_timeout_at_high_monotonic_uptime(self):
        class _DummyProvider(battery_hid.BatteryHidProvider):
            name = "dummy_timeout"
            vid = 0x1234
            pids = {0x5678: "Dummy"}
            collection = (0xFF00, 0x0001)
            input_id = 0x01
            output_id = 0x01
            output_bytes = 8
            input_bounds = (8, 8)
            kind = "mouse"
            read_timeout_ms = 300
            make_request = staticmethod(lambda: [0x01] + [0] * 7)
            parse_reply = staticmethod(lambda _raw: None)

        seen_timeouts = []

        class _Dev:
            def write(self, data):
                return len(data)

            def read(self, _length, timeout_ms):
                seen_timeouts.append(timeout_ms)
                return []

        prov = _DummyProvider()
        # 10_000_000.0 + 0.3 rounds up in float64 so remaining * 1000 > 300.0
        with patch.object(battery_hid.time, "monotonic", side_effect=[10_000_000.0, 10_000_000.0]):
            self.assertIsNone(prov._query(_Dev(), {"input_report_length": 8}))
        self.assertEqual(seen_timeouts, [300])

    def test_families_runner_clamps_timeout_at_high_monotonic_uptime(self):
        fam = spec.parse_family({
            "schema": 1,
            "id": "timeout_clamp_test",
            "name": "Timeout Clamp Test",
            "kind": "mouse",
            "verificationLevel": "C",
            "source": {
                "project": "test",
                "url": "https://example.com",
                "revision": "1",
                "license": "MIT",
                "origin": "test",
                "evidence": "test",
            },
            "devices": [{"vendorId": "1234", "productId": "5678", "name": "Test"}],
            "collections": [{"usagePage": "FF00", "usage": "0001"}],
            "reports": {
                "input": {"id": "01", "length": 8},
                "output": {"id": "01", "length": 8},
            },
            "reads": [{
                "name": "bat",
                "transport": "output",
                "request": "01 02",
                "timeoutMs": 300,
                "reply": {
                    "length": 8,
                    "match": [{"at": 0, "eq": "01"}],
                    "percent": {"at": 1, "min": 1, "max": 100},
                },
            }],
        })
        seen_timeouts = []

        class _Dev:
            def write(self, data):
                return len(data)

            def read(self, _length, timeout_ms):
                seen_timeouts.append(timeout_ms)
                return []

        ticks = iter([10_000_000.0, 10_000_000.0])
        outcome = runner.run(_Dev(), fam, fam.reads[0], clock=lambda: next(ticks))
        self.assertEqual(outcome.kind, "silent")
        self.assertEqual(seen_timeouts, [300])

    def test_mchose_keyboard_hid_clamps_timeout_at_high_monotonic_uptime(self):
        class _DummyKb(mchose_keyboard_hid.KeyboardProvider):
            name = "dummy_kb"
            pids = {0x1234: "Dummy KB"}
            product = "Dummy KB"
            collection = (0xFF80, 0x0001)
            input_id = 0
            output_id = 0
            output_bytes = 65
            min_input = 65
            min_output = 65

        seen_timeouts = []

        class _Dev:
            def write(self, data):
                return len(data)

            def read(self, _length, timeout_ms):
                seen_timeouts.append(timeout_ms)
                return []

        kb = _DummyKb()
        info = {"output_report_length": 65, "input_report_length": 65, "input_report_ids": (0,)}
        # 10_000_000.0 + 1.0 is exact; test 10_000_000.123 with READ_TIMEOUT_MS=300
        with patch.object(mchose_keyboard_hid, "READ_TIMEOUT_MS", 300), \
             patch.object(mchose_keyboard_hid.time, "monotonic", side_effect=[10_000_000.0, 10_000_000.0]):
            self.assertIsNone(kb._exchange(_Dev(), info, [1, 2], lambda _p: None))
        self.assertEqual(seen_timeouts, [300])


if __name__ == "__main__":
    unittest.main()

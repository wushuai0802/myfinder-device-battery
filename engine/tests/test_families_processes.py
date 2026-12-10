"""Regression tests for families.processes caching, case matching, and snapshot callers."""
from __future__ import annotations

import unittest
from unittest.mock import patch

from families import processes
from providers.razer_kraken_v3pro import RazerKrakenV3ProProvider


class ProcessesCacheAndMatchingTests(unittest.TestCase):
    def setUp(self):
        processes._reset_cache()

    def tearDown(self):
        processes._reset_cache()

    def test_cold_boot_clock_below_cache_ttl_still_populates_snapshot(self):
        calls = 0

        def fake_names():
            nonlocal calls
            calls += 1
            return frozenset({"mhub.exe"})

        with patch.object(processes, "_names", side_effect=fake_names):
            self.assertTrue(processes.running(("mhub.exe",), clock=lambda: 0.0))
            self.assertEqual(calls, 1)
            self.assertTrue(processes.running(("mhub.exe",), clock=lambda: 2.5))
            self.assertEqual(calls, 1)

    def test_cache_refreshes_on_ttl_expiry_and_backwards_clock(self):
        ticks = [100.0]
        batches = [
            frozenset({"vendor_a.exe"}),
            frozenset({"vendor_b.exe"}),
            frozenset({"vendor_c.exe"}),
        ]

        def fake_names():
            return batches.pop(0)

        with patch.object(processes, "_names", side_effect=fake_names):
            self.assertTrue(processes.running(("vendor_a.exe",), clock=lambda: ticks[0]))
            # Within TTL: still cached
            ticks[0] = 109.9
            self.assertTrue(processes.running(("vendor_a.exe",), clock=lambda: ticks[0]))
            self.assertFalse(processes.running(("vendor_b.exe",), clock=lambda: ticks[0]))
            # Exact TTL boundary refreshes
            ticks[0] = 110.0
            self.assertTrue(processes.running(("vendor_b.exe",), clock=lambda: ticks[0]))
            # Non-monotonic / backwards clock refreshes instead of staying stale
            ticks[0] = 50.0
            self.assertTrue(processes.running(("vendor_c.exe",), clock=lambda: ticks[0]))

    def test_case_insensitive_and_whitespace_tolerant_matching(self):
        with patch.object(processes, "_names", return_value=frozenset({"Xiberia Hub.exe", "razerappengine.exe"})):
            self.assertTrue(processes.running(("Xiberia Hub.exe",), clock=lambda: 1.0))
            self.assertTrue(processes.running(("xiberia hub.exe",), clock=lambda: 1.5))
            self.assertTrue(processes.running(("  RazerAppEngine.EXE ",), clock=lambda: 2.0))
            self.assertFalse(processes.running((None, 123, "unrelated.exe"), clock=lambda: 2.5))

    def test_empty_names_short_circuits_without_toolhelp_scan(self):
        with patch.object(processes, "_names", side_effect=AssertionError("must not scan")) as mocked:
            self.assertFalse(processes.running((), clock=lambda: 0.0))
            self.assertFalse(processes.running(None, clock=lambda: 0.0))
            mocked.assert_not_called()

    def test_oserror_falls_back_to_empty_cached_snapshot(self):
        calls = 0

        def boom():
            nonlocal calls
            calls += 1
            raise OSError("Toolhelp32 unavailable")

        with patch.object(processes, "_names", side_effect=boom):
            self.assertFalse(processes.running(("mhub.exe",), clock=lambda: 5.0))
            self.assertEqual(processes.snapshot(clock=lambda: 6.0), frozenset())
            self.assertEqual(calls, 1)

    def test_razer_kraken_v3pro_default_running_processes_uses_snapshot_without_typeerror(self):
        # Previously defaulted to processes.running (1 required arg, returns bool),
        # raising TypeError on every live Windows poll with a Kraken V3 Pro COM port.
        queried = []

        def fake_query(port):
            queried.append(port)
            return ("ok", (78, False))

        provider = RazerKrakenV3ProProvider(
            enumerate_ports=lambda: [("SER123", "COM7")],
            query_port=fake_query,
        )

        with patch.object(processes, "_names", return_value=frozenset({"RazerAppEngine.exe"})):
            self.assertEqual(provider.poll(), [])
            self.assertEqual(queried, [])
            self.assertTrue(any("Razer Synapse" in line for line in provider.diagnostics()))

        processes._reset_cache()
        with patch.object(processes, "_names", return_value=frozenset({"explorer.exe"})):
            statuses = provider.poll()
            self.assertEqual(queried, ["COM7"])
            self.assertEqual(len(statuses), 1)
            self.assertEqual(statuses[0].level, 78)
            self.assertFalse(statuses[0].charging)


if __name__ == "__main__":
    unittest.main()

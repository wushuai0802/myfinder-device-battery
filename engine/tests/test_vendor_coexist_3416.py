"""#3416: read-only battery queries coexist with vendor software; control lanes still stand aside."""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import vendor_coexist as vc


class CoexistPolicyTests(unittest.TestCase):
    def setUp(self):
        vc.reset()
        self.addCleanup(vc.reset)
        self.now = 1000.0

    def clock(self):
        return self.now

    def test_no_vendor_tool_means_no_stand_aside_and_clears_state(self):
        d = vc.decide("x", "unit", True, clock=self.clock)
        vc.record("x", "unit", d, False, clock=self.clock)
        self.assertEqual(vc.decide("x", "unit", False, clock=self.clock), vc.Decision(False, False))
        self.assertFalse(vc.decide("x", "unit", True, clock=self.clock).stand_aside)   # state forgotten

    def test_passive_listener_never_stands_aside_even_with_user_opt_out(self):
        vc.set_overrides({vc.public_id("unit"): False})
        d = vc.decide("x", "unit", True, passive=True, clock=self.clock)
        self.assertFalse(d.stand_aside)
        self.assertFalse(d.contended)

    def test_read_query_runs_then_backs_off_then_quarantines(self):
        d = vc.decide("x", "unit", True, clock=self.clock)
        self.assertEqual((d.stand_aside, d.contended), (False, True))
        vc.record("x", "unit", d, False, clock=self.clock)
        self.assertTrue(vc.decide("x", "unit", True, clock=self.clock).stand_aside)    # backoff 120 s
        self.now += vc.BACKOFF_FIRST_SECONDS + 1
        d = vc.decide("x", "unit", True, clock=self.clock)
        self.assertFalse(d.stand_aside)
        vc.record("x", "unit", d, False, clock=self.clock)
        self.now += 2 * vc.BACKOFF_FIRST_SECONDS + 1
        d = vc.decide("x", "unit", True, clock=self.clock)
        vc.record("x", "unit", d, False, clock=self.clock)                            # third failure
        self.now += vc.BACKOFF_MAX_SECONDS * 10
        q = vc.decide("x", "unit", True, clock=self.clock)
        self.assertTrue(q.stand_aside)
        self.assertIn("quarantined", q.reason)
        self.assertFalse(vc.decide("x", "other-unit", True, clock=self.clock).stand_aside)   # per unit
        vc.decide("x", "unit", False, clock=self.clock)                                # tool exits
        self.assertFalse(vc.decide("x", "unit", True, clock=self.clock).stand_aside)

    def test_success_clears_the_conflict_record(self):
        d = vc.decide("x", "unit", True, clock=self.clock)
        vc.record("x", "unit", d, False, clock=self.clock)
        self.now += vc.BACKOFF_FIRST_SECONDS + 1
        d = vc.decide("x", "unit", True, clock=self.clock)
        vc.record("x", "unit", d, True, clock=self.clock)
        d = vc.decide("x", "unit", True, clock=self.clock)
        vc.record("x", "unit", d, False, clock=self.clock)
        self.now += vc.BACKOFF_FIRST_SECONDS + 1                    # back to the first step, not doubled
        self.assertFalse(vc.decide("x", "unit", True, clock=self.clock).stand_aside)

    def test_user_override_both_directions_and_hazard_default(self):
        self.assertTrue(vc.decide("x", "u", True, hazard=True, clock=self.clock).stand_aside)
        vc.set_overrides({vc.public_id("u"): True, vc.public_id("dev:key"): False, "bogus": True})
        self.assertEqual(vc.overrides(), {vc.public_id("u"): True, vc.public_id("dev:key"): False})
        self.assertFalse(vc.decide("x", "u", True, hazard=True, clock=self.clock).stand_aside)
        self.assertTrue(vc.decide("x", "", True, device_keys=("dev:key",), clock=self.clock).stand_aside)

    def test_overrides_are_bounded_and_typed(self):
        raw = {vc.public_id(i): True for i in range(vc.MAX_OVERRIDES + 10)}
        raw[vc.public_id("n")] = 1
        self.assertEqual(len(vc.sanitize_overrides(raw)), vc.MAX_OVERRIDES)
        self.assertEqual(vc.sanitize_overrides(["x"]), {})


class ProviderIntegrationTests(unittest.TestCase):
    def setUp(self):
        vc.reset()
        self.addCleanup(vc.reset)

    def test_family_dpi_control_lane_still_stands_aside(self):
        from providers import families as fam
        family = type("F", (), {"stand_aside_for": ("vendor.exe",)})()
        with patch.object(fam.families, "builtin_families", return_value={"f": family}), \
                patch.object(fam.dpi_framework, "adapter_for", return_value=object()):
            vc.set_overrides({vc.public_id("p"): True})     # a read override never opens writes
            result = fam.set_device_dpi([], {"family": "f"}, 800, 400, "t", running=lambda names: True)
        self.assertEqual(result["error"], "dpi_vendor_software")

    def test_passive_listen_family_reads_next_to_vendor_tool(self):
        import families
        from families import spec
        from providers import families as fam
        g9 = families.builtin_families()["aula_g9"]
        self.assertTrue(g9.stand_aside_for)
        self.assertTrue(all(r.transport == "listen" for r in g9.reads))
        provider = fam.FamiliesProvider(running=lambda names: True)
        seen = []
        with patch.object(provider, "_read_unit", side_effect=lambda *a: seen.append(a) or None):
            provider._read(g9, g9.devices[0], {"path": b"p"}, "phys")
        self.assertEqual(len(seen), 1)
        self.assertNotIn("stepping aside", " ".join(provider.diagnostics()))
        del spec

    def test_server_forwards_overrides_to_reader_children(self):
        import server
        engine = server.BatteryEngine(process_factory=lambda: None)
        engine.vendor_app_overrides = vc.sanitize_overrides({vc.public_id("p"): True})
        command = engine._reader_command({"action": "query", "provider": "mchose"})
        self.assertEqual(command["vendorAppOverrides"], {vc.public_id("p"): True})


if __name__ == "__main__":
    unittest.main()

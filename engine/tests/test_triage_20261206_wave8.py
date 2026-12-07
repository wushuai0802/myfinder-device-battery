"""Offline regression tests for 2026-12-06 Wave 8:
- #2112 ATK 烈空 魂 Ghost (373B:11D9 named in pulsar.PIDS)
- #2106 XIBERIA K03 超竞版 / K03S (36F9:F016 55 65 01 fallback in xiberia.json)
- Royal Kludge MG6 Pro (2E3C:00A5/00A6/00E5/00E6 in royal_kludge_mg6.json)
"""
from __future__ import annotations

import pathlib
import sys
import unittest

ENGINE = pathlib.Path(__file__).resolve().parents[1]
TESTS = pathlib.Path(__file__).resolve().parent
for p in (str(TESTS), str(ENGINE)):
    if p not in sys.path:
        sys.path.insert(0, p)

import _hidstub  # noqa: F401
import families
from families import runner as family_runner
from providers import pulsar


class Wave8Tests(unittest.TestCase):
    def test_atk_ghost_373b_11d9_named_in_pulsar(self):
        self.assertEqual(pulsar.PIDS[0x373B][0x11D9], "ATK 烈空 F1 V2 / 魂 Ghost")

    def test_xiberia_55_65_01_fallback_parses_k03s_f016_states(self):
        loaded = families.load()
        spec = loaded["xiberia"]
        reads = {r.name: r for r in spec.reads}
        self.assertIn("battery_55_65_01", reads)
        r = reads["battery_55_65_01"].reply

        dis = family_runner.parse(r, bytes([0x55, 0x65, 79, 0x02]) + bytes(60))
        self.assertEqual((dis.kind, dis.level, dis.charging), ("reading", 79, False))
        chg = family_runner.parse(r, bytes([0x55, 0x65, 65, 0x03]) + bytes(60))
        self.assertEqual((chg.kind, chg.level, chg.charging, chg.charging_known), ("reading", 65, True, True))
        full = family_runner.parse(r, bytes([0x55, 0x65, 100, 0x04]) + bytes(60))
        self.assertEqual((full.kind, full.level, full.charging), ("reading", 100, True))
        self.assertEqual(family_runner.parse(r, bytes([0x55, 0x65, 0, 0x1A]) + bytes(60)).kind, "asleep")

    def test_royal_kludge_mg6_pro_declarative_family(self):
        loaded = families.load()
        spec = loaded["royal_kludge_mg6"]
        pids = {(d.vendor_id, d.product_id) for d in spec.devices}
        self.assertEqual(pids, {(0x2E3C, 0x00A5), (0x2E3C, 0x00E5), (0x2E3C, 0x00A6), (0x2E3C, 0x00E6)})
        r = spec.reads[0].reply

        # Online, 83%, USB plugged in (charging)
        ok = bytes([0x01, 0x01, 0x02, 0x10, 0x34, 0x10, 83, 0x00, 0x00, 0x00, 0x01]) + bytes(53)
        out = family_runner.parse(r, ok)
        self.assertEqual((out.kind, out.level, out.charging, out.charging_known), ("reading", 83, True, True))

        # Asleep (byte[3] bit 4 == 0)
        asleep = bytes([0x01, 0x01, 0x02, 0x00, 0x00, 0x00, 83, 0x00, 0x00, 0x00, 0x00]) + bytes(53)
        self.assertEqual(family_runner.parse(r, asleep).kind, "asleep")

        # Out-of-range (>100 or high byte nonzero) rejected
        bad = bytes([0x01, 0x01, 0x02, 0x10, 0x00, 0x00, 50, 0x01, 0x00, 0x00, 0x00]) + bytes(53)
        self.assertEqual(family_runner.parse(r, bad).kind, "rejected")


if __name__ == "__main__":
    unittest.main()

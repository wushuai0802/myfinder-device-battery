"""Tests for per-capability C -> B sanitized evidence promotion aggregator (R-06-C)."""
from __future__ import annotations

import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import evidence_promotion as ep


def _rec(vid="260D", pid="1165", cap="battery", outcome="confirmed", reporter="aabbccdd1122", owner="family:dareu_jm_24g", **extra):
    base = {
        "vendorId": vid,
        "productId": pid,
        "productString": "2.4G Wireless Receiver",
        "familyOrProvider": owner,
        "capability": cap,
        "outcome": outcome,
        "reporterHash": reporter,
        "appVersion": "2.4.8",
    }
    base.update(extra)
    return base


class EvidencePromotionTests(unittest.TestCase):
    def test_two_independent_confirmations_make_read_only_eligible_c_to_b(self):
        res = ep.evaluate_promotions([
            _rec(reporter="11111111aaaa"),
            _rec(reporter="22222222bbbb"),
        ])
        self.assertEqual(res["acceptedRecords"], 2)
        self.assertEqual(res["rejectedRecords"], 0)
        cand = res["candidates"][0]
        self.assertEqual(cand["status"], "eligible_c_to_b")
        self.assertEqual(cand["proposedLevel"], "B")
        self.assertTrue(cand["autoPromotionAllowed"])
        self.assertFalse(cand["requiresMaintainerReview"])
        md = ep.render_markdown_report(res)
        self.assertIn("eligible_c_to_b", md)

    def test_same_reporter_duplicates_do_not_reach_threshold(self):
        recs = [_rec(reporter="deadbeef0001") for _ in range(5)]
        res = ep.evaluate_promotions(recs, min_samples=2)
        cand = res["candidates"][0]
        self.assertEqual(cand["confirmedSamples"], 1)
        self.assertEqual(cand["status"], "insufficient_samples")
        self.assertFalse(cand["autoPromotionAllowed"])

    def test_contradiction_blocks_promotion(self):
        res = ep.evaluate_promotions([
            _rec(reporter="11111111aaaa", outcome="confirmed"),
            _rec(reporter="22222222bbbb", outcome="confirmed"),
            _rec(reporter="33333333cccc", outcome="contradicted"),
        ])
        cand = res["candidates"][0]
        self.assertEqual(cand["status"], "blocked_contradiction")
        self.assertFalse(cand["autoPromotionAllowed"])
        self.assertTrue(cand["requiresMaintainerReview"])

    def test_battery_promotion_never_promotes_write_capabilities(self):
        res = ep.evaluate_promotions([
            _rec(cap="battery", reporter="11111111aaaa"),
            _rec(cap="battery", reporter="22222222bbbb"),
            _rec(cap="dpi_write", reporter="11111111aaaa"),
            _rec(cap="dpi_write", reporter="22222222bbbb"),
            _rec(cap="polling_rate_write", reporter="11111111aaaa"),
            _rec(cap="polling_rate_write", reporter="22222222bbbb"),
        ])
        by_cap = {c["capability"]: c for c in res["candidates"]}
        self.assertEqual(by_cap["battery"]["status"], "eligible_c_to_b")
        self.assertTrue(by_cap["battery"]["autoPromotionAllowed"])
        for wcap in ("dpi_write", "polling_rate_write"):
            self.assertEqual(by_cap[wcap]["status"], "blocked_write_requires_manual_review")
            self.assertFalse(by_cap[wcap]["autoPromotionAllowed"])
            self.assertTrue(by_cap[wcap]["requiresMaintainerReview"])

    def test_grade_b_to_a_always_requires_maintainer_review(self):
        levels = {("260D", "1165", "family:dareu_jm_24g", "battery"): "B"}
        res = ep.evaluate_promotions([
            _rec(reporter="11111111aaaa"),
            _rec(reporter="22222222bbbb"),
            _rec(reporter="33333333cccc"),
        ], catalog_levels=levels)
        cand = res["candidates"][0]
        self.assertEqual(cand["status"], "candidate_a_requires_maintainer_review")
        self.assertEqual(cand["proposedLevel"], "A")
        self.assertFalse(cand["autoPromotionAllowed"])
        self.assertTrue(cand["requiresMaintainerReview"])

    def test_pii_and_local_path_fields_are_rejected(self):
        res = ep.evaluate_promotions([
            _rec(serial="SN-123456"),
            _rec(appVersion=r"C:\Users\Alice\Desktop\log.txt"),
            _rec(reporter="bad"),
        ])
        self.assertEqual(res["acceptedRecords"], 0)
        self.assertEqual(res["rejectedRecords"], 3)


if __name__ == "__main__":
    unittest.main()

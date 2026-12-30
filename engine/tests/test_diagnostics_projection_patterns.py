"""Offline tests for the lazily compiled proof grammars in diagnostics_projection."""
from __future__ import annotations

import subprocess
import sys
import unittest
from pathlib import Path
from unittest.mock import patch

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import _hidstub  # noqa: F401, E402
import diagnostics_projection as dp  # noqa: E402
from battery_hid import DESCRIPTOR_FAILURES  # noqa: E402


def fa6x_line(reason=None):
    if reason is None:
        proof = "; proof=caps"
    else:
        proof = "; proof=caps+descriptor failed; descriptor=" + reason
    return ("input report 03 length unproven" + proof
            + "; declared=out:01/5,in:02/9,feature:03/9; not opened")


def x23_line(reason=None):
    if reason is None:
        proof = "; proof=caps"
    else:
        proof = "; proof=caps+descriptor failed; descriptor=" + reason
    return ("X23 Pro 32-byte input report unproven" + proof
            + "; declared=out:01/5,in:02/9; not opened")


def reset_compiled_patterns():
    dp._FA6X_UNPROVEN = None
    dp._X23_PREFIXES = None
    dp._X23_UNPROVEN = None


class DiagnosticsProjectionPatternTests(unittest.TestCase):
    def tearDown(self):
        reset_compiled_patterns()

    def test_proof_grammars_compile_once_on_first_use(self):
        reset_compiled_patterns()
        calls = []
        real_compile = dp.re.compile

        def counting_compile(pattern, flags=0):
            calls.append(pattern)
            return real_compile(pattern, flags)

        with patch.object(dp.re, "compile", side_effect=counting_compile):
            for _ in range(4):
                dp.fa6x_diagnostic_summary(fa6x_line())
                dp.eweadn_x23_diagnostic_summary(x23_line())
                dp.eweadn_x23_diagnostic_summary(
                    "X23 Pro opened; no battery push in initial window; proof=caps")
        expected = 2 + len(dp._EWEADN_X23_PROOF_PREFIXES)
        self.assertEqual(len(calls), expected)
        self.assertIsNotNone(dp._FA6X_UNPROVEN)
        self.assertIsNotNone(dp._X23_UNPROVEN)

    def test_every_descriptor_failure_reason_is_accepted(self):
        for reason in sorted(DESCRIPTOR_FAILURES | {"unknown"}):
            with self.subTest(reason=reason):
                self.assertIsNotNone(dp.fa6x_diagnostic_summary(fa6x_line(reason)))
                self.assertIsNotNone(dp.eweadn_x23_diagnostic_summary(x23_line(reason)))

    def test_bounded_grammar_still_rejects_unbounded_text(self):
        valid_fa = fa6x_line()
        valid_x23 = x23_line()
        unsafe_fa = [valid_fa + "; PRIVATE-PATH", " " + valid_fa, valid_fa + "\n",
                     valid_fa.replace("proof=caps", "proof=PRIVATE-PROOF"),
                     valid_fa.replace("in:02/9", "in:PRIVATE"),
                     None, {"PRIVATE": "value"}]
        unsafe_x23 = [valid_x23 + "; PRIVATE-PATH", " " + valid_x23, valid_x23 + "\n",
                      valid_x23.replace("in:02/9", "in:PRIVATE"),
                      valid_x23.replace("proof=caps", "proof=PRIVATE-PROOF"),
                      None, {"PRIVATE": "value"}]
        for line in unsafe_fa:
            self.assertIsNone(dp.fa6x_diagnostic_summary(line))
        for line in unsafe_x23:
            self.assertIsNone(dp.eweadn_x23_diagnostic_summary(line))
        self.assertIn(fa6x_line(), dp.filter_provider_diagnostics(
            "fa6x_passive", unsafe_fa + [fa6x_line()]))
        self.assertEqual(dp.filter_provider_diagnostics(
            "eweadn_x23", unsafe_x23 + [valid_x23]), [valid_x23])

    def test_x23_fixed_prefix_and_descriptor_summary(self):
        self.assertEqual(dp.eweadn_x23_diagnostic_summary(
            dp._EWEADN_X23_PROOF_PREFIXES[0][0]), dp._EWEADN_X23_PROOF_PREFIXES[0][1])
        prefixed = dp._EWEADN_X23_PROOF_PREFIXES[0][0] + "; proof=caps"
        self.assertEqual(dp.eweadn_x23_diagnostic_summary(prefixed),
                         dp._EWEADN_X23_PROOF_PREFIXES[0][1] + "; proof=caps")
        desc = dp.eweadn_x23_diagnostic_summary(
            "X23 Pro 32-byte input report unproven; proof=caps+descriptor failed; "
            "descriptor=collection not found; not opened")
        self.assertEqual(desc, "X23 desc: collection not found")
        self.assertEqual(dp.eweadn_x23_diagnostic_summary(x23_line("collection not found")),
                         "X23 in:02/9")
        self.assertEqual(dp.eweadn_x23_diagnostic_summary(
            "X23 Pro 32-byte input report unproven; declared=out:01/5; not opened"),
            "X23 32B input report unproven")

    def test_reader_health_summary_uses_precompiled_patterns(self):
        long_line = ("input report 03 length unproven; declared="
                     + ",".join("out:01/%d" % n for n in range(10, 20))
                     + ",in:02/9,feature:03/9; not opened")
        summary = dp.reader_health_summary(long_line)
        self.assertLessEqual(len(summary), dp.READER_HEALTH_LIMIT)
        self.assertTrue(summary.startswith("in:03 unproven;declared="))
        trimmed = dp.reader_health_summary("x" * 40 + ": nothing sent")
        self.assertEqual(trimmed, "x" * 40)
        clauses = dp.reader_health_summary("alpha; beta; gamma; " + "delta " * 20)
        self.assertLessEqual(len(clauses), dp.READER_HEALTH_LIMIT)

    def test_battery_hid_stays_lazily_imported(self):
        code = (
            "import sys; sys.path.insert(0, %r); "
            "import diagnostics_projection; "
            "assert 'battery_hid' not in sys.modules, 'battery_hid imported eagerly'"
        ) % str(ENGINE_DIR)
        result = subprocess.run([sys.executable, "-I", "-B", "-c", code],
                                capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stderr)


if __name__ == "__main__":
    unittest.main()

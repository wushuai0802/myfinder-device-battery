"""Unit tests verifying privacy-safe diagnosticSummary projection for BatteryHidProvider readers."""
from pathlib import Path
import re
import sys
import unittest

ENGINE = Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import diagnostics_projection as dp  # noqa: E402
import server  # noqa: E402


def _project(provider_name, lines, measured=False):
    health = {}
    dp.apply_reader_diagnostics(health, provider_name, measured, lines, [])
    return health.get("diagnosticSummary", "")


class BatteryHidDiagnosticsProjectionTests(unittest.TestCase):
    def test_xiaomi_mouse_custom_and_base_rules(self):
        cases = (
            ("unexpected interface number; expected MI_02: nothing sent",
             "unexpected interface (expected MI_02)"),
            ("Xiaomi 4 Pro USB parent or path unproven: nothing sent",
             "USB parent or path unproven"),
            ("device asleep/offline; no new reading; connection unknown",
             "device asleep/offline"),
            ("no valid reply within deadline/read limit; connection unknown",
             "no valid battery reply"),
            ("report IDs/lengths unknown or incompatible: nothing sent; proof=caps+descriptor failed",
             "report sizes unproven"),
            ("battery I/O failed; connection unknown",
             "battery I/O failed"),
            ("short/failed battery query write; no retry",
             "battery query write short/failed"),
        )
        for line, expected in cases:
            with self.subTest(line=line):
                self.assertEqual(_project("xiaomi_mouse", [line]), expected)
        self.assertEqual(_project("xiaomi_mouse", ["device asleep/offline; no new reading; connection unknown"], measured=True), "")

    def test_other_battery_hid_providers_project_summaries(self):
        cases = (
            ("vgn_keyboard", "device asleep/offline; no new reading; connection unknown", "device asleep/offline"),
            ("vgn_keyboard_wired", "unlisted keyboard product name: nothing sent", "unlisted keyboard product name"),
            ("vgn_keyboard_wired", "single report 04/64 not proven: nothing sent", "report 04/64 unproven"),
            ("delux", "physical parent unresolved; nothing sent", "physical parent unresolved"),
            ("delux", "report-8 input/output length unproven or incompatible: nothing sent", "report 08 lengths unproven"),
            ("bigbigwon", "ambiguous target collection: nothing sent", "collection ambiguous"),
            ("bigbigwon", "no valid BIGBIG WON power reply", "no valid battery reply"),
            ("bigbigwon", "FF02:0001 unnumbered 64/65B collection missing: nothing sent", "collection missing"),
            ("bigbigwon", "FF02:0001 unnumbered 64/65B collection not proven: nothing sent; proof=failed", "report sizes unproven"),
            ("bigbigwon", "short model write (1/64); name skipped", "model query write short/failed"),
            ("bigbigwon", "short write (0/64)", "battery query write short/failed"),
            ("bigbigwon", "enumeration 3554 failed: nothing sent", "enumeration failed"),
            ("valkyrie", "no eligible Valkyrie collection or HID backend; not opened; nothing sent",
             "collection missing or HID unavailable"),
            ("valkyrie", "missing or ambiguous proven Feature 03 collection; not opened; nothing sent",
             "Feature 03 collection missing or ambiguous"),
            ("valkyrie", "collection path/USB physical parent unresolved; not opened; nothing sent",
             "USB parent or path unproven"),
            ("valkyrie", "FF00:0001 Feature 03 length unproven; proof=caps+descriptor failed; not opened; nothing sent",
             "Feature 03 length unproven"),
            ("valkyrie", "short/failed battery read request; no retry", "battery query write short/failed"),
            ("valkyrie",
             "device answered a status frame instead of the battery block; no valid battery reply; no new reading; connection unknown",
             "status frame received instead of battery"),
            ("valkyrie", "no valid battery reply; no new reading; connection unknown", "no valid battery reply"),
        )
        for provider, line, expected in cases:
            with self.subTest(provider=provider, line=line):
                summary = _project(provider, [line])
                self.assertEqual(summary, expected)
                self.assertNotIn("\\\\?\\", summary)

    def test_no_reader_diagnostics_battery_hid_provider_drops_base_rules(self):
        providers_dir = ENGINE / "providers"
        battery_hid_names = set()
        for path in sorted(providers_dir.glob("*.py")):
            text = path.read_text(encoding="utf-8")
            if "(BatteryHidProvider)" in text:
                for name in re.findall(r'name\s*=\s*"([^"]+)"', text):
                    if name in server.READER_DIAGNOSTICS:
                        battery_hid_names.add(name)
        self.assertTrue({"xiaomi_mouse", "vgn_keyboard", "vgn_keyboard_wired", "delux", "bigbigwon", "valkyrie"}.issubset(battery_hid_names))
        custom_io_line = {
            "zhuaudio": "ZG4 battery I/O failed",
        }
        for name in sorted(battery_hid_names):
            with self.subTest(provider=name):
                line = custom_io_line.get(name, "battery I/O failed; connection unknown")
                summary = _project(name, [line])
                self.assertTrue(bool(summary), f"provider {name} dropped diagnostic summary for {line!r}")


if __name__ == "__main__":
    unittest.main()

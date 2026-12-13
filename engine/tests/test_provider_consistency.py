"""Single-source-of-truth consistency checks for server provider tables and wakeup."""
from __future__ import annotations

import json
import sys
import threading
import time
import unittest
from pathlib import Path

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import diagnostics_projection  # noqa: E402
import isolation  # noqa: E402
import server  # noqa: E402


class ProviderConsistencyTests(unittest.TestCase):
    def test_provider_registration_tables_stay_aligned(self):
        provider_names = [name for name, _ in server.PROVIDERS]
        self.assertEqual(len(provider_names), len(set(provider_names)), "Duplicate entries in server.PROVIDERS")
        all_names = set(provider_names) | {"standard_hid"}

        vid_keys = set(server.PROVIDER_VIDS)
        expected_vid_keys = set(provider_names) - set(server.SYSTEM_PROVIDERS)
        self.assertEqual(vid_keys, expected_vid_keys, "PROVIDER_VIDS drifted from PROVIDERS")

        self.assertTrue(
            server.READER_DIAGNOSTICS.issubset(all_names),
            f"Unknown providers in READER_DIAGNOSTICS: {server.READER_DIAGNOSTICS - all_names}",
        )
        self.assertTrue(
            diagnostics_projection.PROJECTED_DIAGNOSTIC_PROVIDERS.issubset(server.READER_DIAGNOSTICS),
            "Every projected diagnostic provider must also be registered in READER_DIAGNOSTICS",
        )
        self.assertTrue(
            diagnostics_projection.FIXED_FIRST_DIAGNOSTIC_PROVIDERS.issubset(server.READER_DIAGNOSTICS),
            "Every fixed-first diagnostic provider must be registered in READER_DIAGNOSTICS",
        )
        self.assertTrue(
            server.IDLE_BACKOFF_EXEMPT.issubset(all_names),
            f"Unknown providers in IDLE_BACKOFF_EXEMPT: {server.IDLE_BACKOFF_EXEMPT - all_names}",
        )
        self.assertTrue(
            set(server.DPI_PROVIDERS).issubset(all_names),
            f"Unknown providers in DPI_PROVIDERS: {set(server.DPI_PROVIDERS) - all_names}",
        )

    def test_every_reader_diagnostics_provider_implements_diagnostics_hook(self):
        import importlib
        from providers.base import Provider
        missing = []
        for mod_name, cls_name in server.PROVIDERS:
            if mod_name not in server.READER_DIAGNOSTICS:
                continue
            mod = importlib.import_module(f"providers.{mod_name}")
            cls = getattr(mod, cls_name)
            if cls.diagnostics is Provider.diagnostics and not callable(getattr(cls, "reader_diagnostics", None)):
                missing.append(mod_name)
        self.assertEqual(missing, [], f"Providers in READER_DIAGNOSTICS without diagnostics() override: {missing}")

    def test_builtin_family_ids_are_unique(self):
        builtin_dir = ENGINE_DIR / "families" / "builtin"
        seen = set()
        for path in sorted(builtin_dir.glob("*.json")):
            doc = json.loads(path.read_text(encoding="utf-8"))
            family_id = doc.get("id")
            self.assertTrue(family_id, f"Missing family id in {path.name}")
            self.assertNotIn(family_id, seen, f"Duplicate family id {family_id}")
            seen.add(family_id)

    def test_reader_process_event_wakeup_fires_immediately(self):
        wakeup = threading.Event()
        proc = isolation.ReaderProcess(
            command=[sys.executable, "-I", "-B", "-c",
                     "import sys,json; line=sys.stdin.readline(); req=json.loads(line); "
                     "print(json.dumps({'sequence': req['sequence'], 'ok': True}), flush=True)"],
            wakeup=wakeup,
        )
        try:
            wakeup.clear()
            proc.start({"action": "ping"}, 5.0)
            signaled = wakeup.wait(timeout=3.0)
            self.assertTrue(signaled, "ReaderProcess._pump must signal wakeup event when a line arrives")
            deadline = time.monotonic() + 2.0
            result = None
            while result is None and time.monotonic() < deadline:
                result = proc.result()
                if result is None:
                    wakeup.wait(0.05)
            self.assertEqual(result, {"sequence": 1, "ok": True})
        finally:
            proc.close()

    def test_diagnostics_projection_type_measured_priority_and_bidi_guards(self):
        # mchose_headset handles non-string items and filters untrusted lines consistently
        reason = "官方驱动确认该型号（BLK P1）不支持电量读取"
        filtered = diagnostics_projection.filter_provider_diagnostics(
            "mchose_headset", [None, 123, "untrusted line", f"  {reason}  "]
        )
        self.assertEqual(filtered, [reason])
        mh_entry = {}
        diagnostics_projection.apply_reader_diagnostics(
            mh_entry, "mchose_headset", False, [None, "untrusted", f" {reason} "], []
        )
        self.assertEqual(mh_entry["diagnostics"], [reason])
        self.assertEqual(mh_entry.get("diagnosticSummary"), reason)

        # lingbao does not let close failure mask primary battery I/O error and respects measured=True
        lb_fail = {}
        diagnostics_projection.apply_reader_diagnostics(
            lb_fail, "lingbao", False, ["HID handle close failed", "battery I/O failed"], []
        )
        self.assertEqual(lb_fail.get("diagnosticSummary"), "battery I/O failed")
        lb_ok = {}
        diagnostics_projection.apply_reader_diagnostics(
            lb_ok, "lingbao", True, ["battery I/O failed"], []
        )
        self.assertNotIn("diagnosticSummary", lb_ok)
        lb_close = {}
        diagnostics_projection.apply_reader_diagnostics(
            lb_close, "lingbao", True, ["HID handle close failed"], []
        )
        self.assertEqual(lb_close.get("diagnosticSummary"), "HID handle close failed")

        # pulsar ignores None/non-str items, strips Bidi/controls, and respects measured=True
        p_fail = {}
        diagnostics_projection.apply_reader_diagnostics(
            p_fail, "pulsar", False, ["read\u202e failed\x07\x85", None, 42, "valid battery reply"], []
        )
        self.assertEqual(p_fail.get("diagnosticSummary"), "read failed")
        self.assertNotIn("\u202e", p_fail["diagnostics"][0])
        self.assertEqual(len(p_fail["diagnostics"]), 2)
        p_ok = {}
        diagnostics_projection.apply_reader_diagnostics(
            p_ok, "pulsar", True, ["transient error", "valid battery reply"], []
        )
        self.assertNotIn("diagnosticSummary", p_ok)

        # FIXED_FIRST_DIAGNOSTIC_PROVIDERS skips non-string items and strips Bidi/controls
        ff = {}
        diagnostics_projection.apply_reader_diagnostics(
            ff, "rapoo", False, [None, "\x00", "no reply\u2066\x90"], []
        )
        self.assertEqual(ff.get("diagnosticSummary"), "no reply")

        # darkrim_headset & eweadn_s9pro project safe bounded diagnostics (#2878/#2862)
        dr = {}
        diagnostics_projection.apply_reader_diagnostics(
            dr,
            "darkrim_headset",
            False,
            ["DARKRIM.exe running: standing aside to avoid receiver link reset", "untrusted raw path C:\\secret"],
            [],
        )
        self.assertEqual(dr.get("diagnosticSummary"), "DARKRIM.exe running; standing aside")
        self.assertEqual(dr.get("diagnostics"), ["DARKRIM.exe running: standing aside to avoid receiver link reset"])

        s9 = {}
        diagnostics_projection.apply_reader_diagnostics(
            s9,
            "eweadn_s9pro",
            False,
            ["no valid battery reply; no new reading; connection unknown"],
            [],
        )
        self.assertEqual(s9.get("diagnosticSummary"), "no valid battery reply; no new reading; ...")


if __name__ == "__main__":
    unittest.main()

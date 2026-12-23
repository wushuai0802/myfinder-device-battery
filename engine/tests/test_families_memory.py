"""Regression tests for ReadMemory thread safety, bounds, and restore validation."""
import sys
import threading
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from families import memory as mem


class FamiliesMemoryHardeningTests(unittest.TestCase):
    def test_empty_read_names_do_not_consume_trial_rounds(self):
        store = mem.ReadMemory()
        self.assertEqual(store.plan("xiberia", "unit-1", []), [])
        self.assertEqual(store.snapshot(), {})
        self.assertEqual(store.plan("xiberia", "unit-1", ["a", "a", "b"]), ["a", "b"])
        self.assertEqual(store.snapshot()["xiberia|unit-1"]["rounds"], 1)

    def test_restore_rejects_malformed_keys_control_chars_and_oversized_fields(self):
        store = mem.ReadMemory()
        store.restore({
            123: {"working": "a"},
            "nobar": {"working": "a"},
            "bad\nfamily|unit-1": {"working": "a"},
            "xiberia|unit-\x00": {"working": "a"},
            "f" * (mem.MAX_FAMILY_ID_LEN + 1) + "|unit-1": {"working": "a"},
            "xiberia|" + "u" * (mem.MAX_DEVICE_KEY_LEN + 1): {"working": "a"},
            "xiberia|unit-ok": {
                "working": "bad\x07name",
                "retired": ["ok", "bad\n", "x" * (mem.MAX_READ_NAME_LEN + 1)] + [f"r{i}" for i in range(mem.MAX_RETIRED + 20)],
                "rounds": True,
                "silentPolls": -5,
                "disabled": True,
            },
        })
        snap = store.snapshot()
        self.assertEqual(list(snap.keys()), ["xiberia|unit-ok"])
        entry = snap["xiberia|unit-ok"]
        self.assertIsNone(entry["working"])
        self.assertEqual(entry["rounds"], 0)
        self.assertEqual(entry["silentPolls"], 0)
        self.assertLessEqual(len(entry["retired"]), mem.MAX_RETIRED)
        self.assertIn("ok", entry["retired"])
        self.assertTrue(entry["disabled"])

    def test_devices_cache_is_bounded_and_preserves_disabled_entries_first(self):
        store = mem.ReadMemory()
        store.disable("xiberia", "unit-disabled", True)
        for i in range(mem.MAX_DEVICES + 25):
            store.entry("xiberia", f"unit-{i}")
        snap = store.snapshot()
        self.assertLessEqual(len(snap), mem.MAX_DEVICES)
        self.assertIn("xiberia|unit-disabled", snap)

        restored = mem.ReadMemory()
        restored.restore({f"xiberia|unit-{i}": {"rounds": 1} for i in range(mem.MAX_DEVICES + 50)})
        self.assertEqual(len(restored.snapshot()), mem.MAX_DEVICES)

    def test_concurrent_plan_record_snapshot_restore_is_thread_safe(self):
        store = mem.ReadMemory()
        errors = []

        def worker(idx):
            try:
                for step in range(40):
                    dev = f"unit-{idx}-{step % 5}"
                    store.plan("xiberia", dev, ["a", "b"])
                    store.record("xiberia", dev, "a", "reading" if step % 2 == 0 else "silent")
                    _ = store.snapshot()
            except Exception as exc:
                errors.append(exc)

        threads = [threading.Thread(target=worker, args=(i,)) for i in range(6)]
        for t in threads:
            t.start()
        for t in threads:
            t.join()
        self.assertEqual(errors, [])

    def test_working_read_tolerates_transient_anomalies_and_retires_after_limit(self):
        store = mem.ReadMemory()
        self.assertEqual(store.plan("delux_m800_pro", "unit-1", ["battery-feature"]), ["battery-feature"])
        store.record("delux_m800_pro", "unit-1", "battery-feature", "reading")
        for _ in range(mem.MAX_WORKING_ANOMALIES - 1):
            store.record("delux_m800_pro", "unit-1", "battery-feature", "anomaly")
            self.assertEqual(store.plan("delux_m800_pro", "unit-1", ["battery-feature"]), ["battery-feature"])
        # Recovery resets anomaly counter.
        store.record("delux_m800_pro", "unit-1", "battery-feature", "reading")
        for _ in range(mem.MAX_WORKING_ANOMALIES):
            store.record("delux_m800_pro", "unit-1", "battery-feature", "anomaly")
        self.assertEqual(store.plan("delux_m800_pro", "unit-1", ["battery-feature"]), [])
        # Unproven trial read still retires immediately on first anomaly.
        store.plan("f", "unit-trial", ["a", "b"])
        store.record("f", "unit-trial", "a", "anomaly")
        self.assertEqual(store.plan("f", "unit-trial", ["a", "b"]), ["b"])

    def test_force_retire_recovery_requires_explicit_flag_and_respects_disable(self):
        store = mem.ReadMemory()
        store.restore({"delux_m800_pro|unit-1": {"retired": ["battery-feature"], "rounds": mem.MAX_TRIAL_ROUNDS}})
        self.assertEqual(store.plan("delux_m800_pro", "unit-1", ["battery-feature"], force=True), [])
        self.assertEqual(
            store.plan("delux_m800_pro", "unit-1", ["battery-feature"], force=True, allow_retire_recovery=True),
            ["battery-feature"],
        )
        store.disable("delux_m800_pro", "unit-1", True)
        self.assertEqual(
            store.plan("delux_m800_pro", "unit-1", ["battery-feature"], force=True, allow_retire_recovery=True),
            [],
        )


if __name__ == "__main__":
    unittest.main()

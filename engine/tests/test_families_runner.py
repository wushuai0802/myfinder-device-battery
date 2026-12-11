"""Regression tests for family runner boundary, clock, sleep, and DPI guards."""
import dataclasses
import math
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import families
from families import runner, spec


class _FakeDev:
    def __init__(self, replies=()):
        self.replies = list(replies)
        self.writes = []
        self.read_timeouts = []
        self.feature_sets = []
        self.feature_gets = []

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def read(self, length, timeout):
        self.read_timeouts.append(timeout)
        return self.replies.pop(0) if self.replies else []

    def send_feature_report(self, data):
        self.feature_sets.append(bytes(data))
        return len(data)

    def get_feature_report(self, report_id, length):
        self.feature_gets.append((report_id, length))
        return self.replies.pop(0) if self.replies else []


class FamiliesRunnerGuardsTests(unittest.TestCase):
    family = families.load()["xiberia"]

    def test_parse_and_parse_gate_reject_non_byte_frames(self):
        reply = self.family.reads[0].reply
        for bad in (None, "55 65 00 4b", 12345, [999]):
            with self.subTest(bad=bad):
                out = runner.parse(reply, bad)
                self.assertEqual(out.kind, "rejected")
        gate = families.load()["lofree_flow"].reads[0].gate
        for bad in (None, "08 03", 42, [300]):
            with self.subTest(bad=bad):
                self.assertIsNone(runner.parse_gate(gate, bad))

    def test_missing_input_report_and_non_finite_clock_do_not_crash(self):
        no_in = dataclasses.replace(self.family, input_report=None)
        dev = _FakeDev()
        out = runner.run(dev, no_in, no_in.reads[0])
        self.assertEqual(out.kind, "silent")

        out_nan = runner.run(_FakeDev(), self.family, self.family.reads[0], clock=lambda: math.nan)
        self.assertEqual(out_nan.kind, "silent")

    def test_clock_rollback_clamps_deadline_and_timeout(self):
        ticks = iter([100.0, 50.0, 52.0])
        dev = _FakeDev(replies=[[0x55, 0x66, 0x00, 0x01]])
        read = dataclasses.replace(self.family.reads[0], timeout_ms=500, max_reads=4)
        out = runner.run(dev, self.family, read, clock=lambda: next(ticks))
        self.assertEqual(out.kind, "rejected")
        self.assertEqual(dev.read_timeouts, [500])

    def test_output_length_rejects_bool_and_caps_at_max_report(self):
        dev_bool = _FakeDev()
        runner.run(dev_bool, self.family, self.family.reads[0], output_length=True)
        self.assertEqual(len(dev_bool.writes[0]), self.family.output_report.length)

        dev_huge = _FakeDev()
        runner.run(dev_huge, self.family, self.family.reads[0], output_length=spec.MAX_REPORT + 1024)
        self.assertEqual(len(dev_huge.writes[0]), self.family.output_report.length)

    def test_feature_wait_uses_injected_sleep_and_empty_request_is_anomaly(self):
        beiyin = families.load()["eweadn_beiyin"]
        wait_read = dataclasses.replace(beiyin.reads[0], wait_ms=25)
        reply = list(bytes.fromhex("03 50 00 0b 02 01 c9").ljust(64, b"\0"))
        sleeps = []
        out = runner.run(_FakeDev(replies=[reply]), beiyin, wait_read, sleep=sleeps.append)
        self.assertEqual((out.kind, out.level), ("reading", 73))
        self.assertEqual(sleeps, [0.025])

        empty_read = dataclasses.replace(beiyin.reads[0], request=b"")
        out_empty = runner.run(_FakeDev(), beiyin, empty_read)
        self.assertEqual(out_empty.kind, "anomaly")

    def test_run_dpi_guards_missing_dpi_spec(self):
        self.assertEqual(runner.run_dpi(_FakeDev(), None), (None, "dpi unsupported"))
        self.assertEqual(runner.run_dpi(_FakeDev(), self.family), (None, "dpi unsupported"))


if __name__ == "__main__":
    unittest.main()

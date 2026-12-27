"""#4244: charging-state lag after attach/detach and Razer charging "unknown"."""
from __future__ import annotations

from dataclasses import asdict
from pathlib import Path
import sys
import types
import time
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import server
from providers import razer as R
from providers.base import DeviceStatus

from test_devices_beta10_p2 import _FakePool, _receiver
from test_razer import FakeBus, FakeMouse, entry


class _NoChargeReply(FakeMouse):
    """Answers the battery request but fails the 07:84 charging query."""

    def reply(self):
        out = super().reply()
        if self.request[7] == 0x84:
            out[1] = R.STATUS_NOT_SUPPORTED
        return out


class RazerChargingUnknownTests(unittest.TestCase):
    def setUp(self):
        self._saved = (R.hid.device, R.hidlist, R.time)
        R.time = types.SimpleNamespace(time=time.time, sleep=lambda s: None)

    def tearDown(self):
        R.hid.device, R.hidlist, R.time = self._saved

    def _poll(self, mouse):
        R.hid.device = FakeBus({b"if0": mouse}).device_class()
        R.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: [entry(0x00A8, b"if0", "Razer Naga V2 Pro")])
        return R.RazerProvider().poll()

    def test_failed_charging_query_is_unknown_not_discharging(self):
        status, = self._poll(_NoChargeReply(tid=0x1F, raw_level=0x80))
        self.assertEqual(status.level, 50)
        self.assertIs(status.charging_known, False)
        card = server.normalise(status, None, server.utcnow())
        self.assertIsNone(card["charging"])

    def test_valid_charging_reply_is_known_both_ways(self):
        for raw, expected in ((1, True), (0, False)):
            with self.subTest(raw=raw):
                status, = self._poll(FakeMouse(tid=0x1F, raw_level=0x80, charging=raw))
                self.assertIs(status.charging_known, True)
                self.assertIs(status.charging, expected)
                self.assertIs(server.normalise(status, None, server.utcnow())["charging"], expected)


class PmicSettleRepollTests(unittest.TestCase):
    def _engine(self, pool):
        engine = server.BatteryEngine(process_factory=pool.factory)
        engine.providers = ["lofree"]
        engine._hidlist = type("H", (), {
            "interface_paths": staticmethod(lambda: frozenset(d["path"].decode("ascii") for d in pool.inventory)),
        })()
        self.addCleanup(engine.close)
        return engine

    def _pool(self, labels):
        return _FakePool(
            [_receiver(x) for x in labels],
            {("lofree", f"physical-{x}"): [DeviceStatus(x, f"Mouse {x}", 50, False, True, "lofree",
                                                         kind="mouse", physical_id=f"physical-{x}")]
             for x in "abc"},
        )

    def test_detach_schedules_settle_repoll_of_remaining_devices(self):
        pool = self._pool("ab")
        engine = self._engine(pool)
        engine.poll()
        pool.inventory[:] = [_receiver("b")]
        snap = engine.hotplug_sync(request_id=2, generation=1)
        self.assertEqual(snap["hotplug"]["removed"], 1)
        self.assertEqual(snap["settleRepollMs"], 3500)
        self.assertIsNotNone(engine._settle_repoll_at)
        # Engine-side back-off would otherwise hide the settle round.
        engine.idle_until["lofree|physical-b"] = time.monotonic() + 600
        engine._settle_repoll_at = time.monotonic() - 0.01
        pool.calls.clear()
        engine.poll(force=False)
        self.assertIn(("lofree", "physical-b"), pool.calls)
        self.assertIsNone(engine._settle_repoll_at)

    def test_attach_schedules_settle_and_noop_sync_does_not(self):
        pool = self._pool("a")
        engine = self._engine(pool)
        engine.poll()
        pool.calls.clear()
        quiet = engine.hotplug_sync(request_id=2, generation=1)
        self.assertNotIn("settleRepollMs", quiet)
        self.assertIsNone(engine._settle_repoll_at)
        pool.inventory.append(_receiver("c"))
        snap = engine.hotplug_sync(request_id=3, generation=1)
        self.assertEqual(snap["hotplug"]["added"], 1)
        self.assertEqual(snap["settleRepollMs"], 3500)

    def test_settle_does_not_fire_early_or_on_targeted_poll(self):
        pool = self._pool("ab")
        engine = self._engine(pool)
        engine.poll()
        pool.inventory[:] = [_receiver("b")]
        engine.hotplug_sync(request_id=2, generation=1)
        engine.idle_until["lofree|physical-b"] = time.monotonic() + 600
        pool.calls.clear()
        engine.poll(force=False)            # before the 3.5 s window elapses
        self.assertNotIn(("lofree", "physical-b"), pool.calls)
        self.assertIsNotNone(engine._settle_repoll_at)


if __name__ == "__main__":
    unittest.main()

"""#3959: BLE manual refresh, sleeping-card retention, hotplug re-poll and watcher wiring."""
from __future__ import annotations

from pathlib import Path
import sys
import time
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import server
from providers import bluetooth as bt
from providers.base import DeviceStatus


MAC = "CA503713C48F"


def _snap(conn: bool, level=64, kind_cls=0x3C2):
    """A watcher/PowerShell snapshot for one BLE mouse (GAP appearance 0x03C2 = HID mouse)."""
    root = rf"BTHLE\DEV_{MAC}\7&1"
    return {
        "devs": [{"id": root, "name": "BLE Mouse", "status": "OK", "container": "{c0ffee00-0000-0000-0000-000000000001}"}],
        "props": [{"id": root, "key": bt.K_BAT, "data": level}],
        "aep": [{"addr": "CA:50:37:13:C4:8F", "conn": conn, "name": "BLE Mouse", "cls": kind_cls, "le": True}],
        "aep_error": None,
        "roots": [root],
    }


class SleepingRetentionTests(unittest.TestCase):
    def test_paired_mouse_asleep_keeps_a_sleeping_card_instead_of_eviction(self):
        import json
        provider = bt.BluetoothProvider()
        awake, = provider.handle(json.dumps(_snap(True)))
        self.assertTrue(awake.online)
        for _ in range(bt.MISS_LIMIT + 3):           # far past the old 2-miss eviction
            asleep, = provider.handle(json.dumps(_snap(False)))
            self.assertFalse(asleep.online)
            self.assertTrue(asleep.cached)
            self.assertTrue(asleep.wake_on_input)
            self.assertEqual((asleep.key, asleep.level, asleep.kind), (awake.key, 64, "mouse"))

    def test_never_seen_connected_or_headset_stays_hidden(self):
        import json
        provider = bt.BluetoothProvider()
        self.assertEqual(provider.handle(json.dumps(_snap(False))), [])     # never seen connected
        headset = _snap(True, kind_cls=0x0940)                              # LE wearable audio
        provider.handle(json.dumps(headset))
        headset["aep"][0]["conn"] = False
        # Headsets keep the existing MISS_LIMIT smoothing and are then removed - never "sleeping".
        for _ in range(bt.MISS_LIMIT - 1):
            held, = provider.handle(json.dumps(headset))
            self.assertFalse(held.wake_on_input)
        self.assertEqual(provider.handle(json.dumps(headset)), [])

    def test_failed_query_never_evicts_a_sleeping_capable_peripheral(self):
        provider = bt.BluetoothProvider()
        provider.merge([DeviceStatus("bt:" + MAC, "BLE Mouse", 50, source="bluetooth", kind="mouse")])
        for _ in range(bt.MISS_LIMIT + 2):
            kept, = provider.merge(None)
            self.assertTrue(kept.cached)
            self.assertFalse(kept.online)

    def test_sleeping_card_is_published_as_sleeping_and_keeps_its_level(self):
        engine = server.BatteryEngine(providers=[])
        status = DeviceStatus("bt:" + MAC, "BLE Mouse", 64, False, False, "bluetooth", kind="mouse",
                              cached=True, source_quality="system_property", connection_known=False,
                              charging_known=False, wake_on_input=True)
        engine._accept("bluetooth", "bluetooth", [status], server.utcnow(), candidate_count=1)
        device, = engine._snapshot()["devices"]
        self.assertEqual((device["connectionState"], device["online"], device["percent"]), ("sleeping", False, 64))
        self.assertFalse(device["fresh"])


class _InstantChild:
    def __init__(self, statuses=None, delay=0):
        self.statuses, self.delay, self.pending, self.started = statuses, delay, None, []

    def start(self, cmd, budget):
        self.started.append(cmd.get("action") + ":" + cmd.get("provider", ""))
        if cmd.get("action") == "topology":
            self.pending = {"inventory": [], "stalledDevices": []}
        else:
            self.pending = {"statuses": self.statuses or [], "candidateCount": 1, "diagnostics": []}
        self.polls = 0

    def result(self):
        if self.pending is None:
            return None
        self.polls += 1
        if "statuses" in self.pending and self.polls <= self.delay:
            return None
        out, self.pending = self.pending, None
        return out

    def pending_deadline(self):
        return time.monotonic() + 5 if self.pending is not None else None

    def close(self):
        self.pending = None


BT_STATUS = {"key": "bt:" + MAC, "name": "BLE Mouse", "level": 77, "charging": False, "online": True,
             "source": "bluetooth", "kind": "mouse", "cached": False, "source_quality": "system_property",
             "connection_known": True, "charging_known": False}


def _engine(children):
    engine = server.BatteryEngine(process_factory=lambda: None)
    engine.children = children
    engine.providers = ["bluetooth"]
    engine._hidlist = type("H", (), {"interface_paths": staticmethod(lambda: frozenset())})()
    engine.native_mouse = False
    return engine


class ManualRefreshTests(unittest.TestCase):
    def test_manual_refresh_waits_for_bluetooth_even_when_healthy(self):
        children = [_InstantChild(), _InstantChild([BT_STATUS], delay=2)]
        engine = _engine(children)
        engine.health["bluetooth"] = {"provider": "bluetooth", "state": "ok"}
        with patch.object(engine, "_wait_for_readers", lambda _dl: None):
            snap = engine.poll(force=True, manual=True, request_id=1, generation=1)
        self.assertIsNone(engine._bluetooth_slot)
        self.assertEqual([d["percent"] for d in snap["devices"]], [77])

    def test_panel_open_force_round_still_does_not_wait_when_healthy(self):
        children = [_InstantChild(), _InstantChild([BT_STATUS], delay=2)]
        engine = _engine(children)
        engine.health["bluetooth"] = {"provider": "bluetooth", "state": "ok"}
        with patch.object(engine, "_wait_for_readers", lambda _dl: None):
            engine.poll(force=True, request_id=1, generation=1)
        self.assertEqual(engine._bluetooth_slot, 1)        # detached, harvested later

    def test_main_forwards_manual_refresh_flag(self):
        seen = {}

        class _Stub:
            device_pack = type("P", (), {"diagnostic": staticmethod(lambda: {})})()
            paused_physical_ids = frozenset()

            def poll(self, **kwargs):
                seen.update(kwargs)
                return {"schema": 2}

            def close(self):
                pass

        lines = ['{"command":"poll","requestId":1,"generation":1,"force":true,"manualRefresh":true}\n',
                 '{"command":"exit"}\n']
        with patch.object(server, "BatteryEngine", lambda **_k: _Stub()), \
                patch.object(server, "load_pack", lambda _p: None), \
                patch.object(sys, "argv", ["server.py", "--bluetooth-watch", "off"]), \
                patch.object(server, "stdin_lines", lambda *_a: iter(lines)), \
                patch("builtins.print"):
            server.main()
        self.assertIs(seen.get("manual"), True)


class HotplugRepollTests(unittest.TestCase):
    def test_hotplug_cancel_schedules_an_immediate_bluetooth_requery(self):
        children = [_InstantChild(), _InstantChild([BT_STATUS])]
        engine = _engine(children)
        engine._hidlist = type("H", (), {"interface_paths": staticmethod(lambda: frozenset({"p"}))})()
        engine._bluetooth_slot = 1                      # a query is in flight
        engine.last_poll["bluetooth"] = time.monotonic()
        with patch.object(engine, "_fast_bt_pnp_state", return_value=None):
            engine.hotplug_sync(request_id=2, generation=1)
        # The cancelled query was restarted straight away, not after the 60 s cooldown.
        self.assertEqual(engine._bluetooth_slot, 1)
        self.assertEqual(children[1].started[-1], "query:bluetooth")
        self.assertFalse(engine._bluetooth_repoll)


class WatcherWiringTests(unittest.TestCase):
    def test_healthy_watcher_feeds_rounds_and_failed_watcher_falls_back(self):
        class _FakeWatcher:
            def __init__(self, on_update):
                self.on_update, self.alive = on_update, True

            def start(self):
                return self

            def running(self):
                return self.alive

            def stop(self):
                self.alive = False

        holder = {}
        children = [_InstantChild(), _InstantChild([BT_STATUS])]
        engine = _engine(children)
        self.assertTrue(engine.start_bluetooth_watcher(lambda cb: holder.setdefault("w", _FakeWatcher(cb))))
        watcher = holder["w"]
        watcher.on_update([DeviceStatus("bt:" + MAC, "BLE Mouse", 55, False, True, "bluetooth", kind="mouse",
                                        source_quality="system_property", connection_known=True)])
        with patch.object(engine, "_wait_for_readers", lambda _dl: None):
            snap = engine.poll(request_id=1, generation=1)
        self.assertEqual([d["percent"] for d in snap["devices"]], [55])
        self.assertNotIn("query:bluetooth", children[1].started)     # no PowerShell child query
        watcher.alive = False                                        # watcher gave up
        engine.last_poll.pop("bluetooth", None)
        with patch.object(engine, "_wait_for_readers", lambda _dl: None):
            engine.poll(request_id=2, generation=1, wait_bluetooth=True)
        self.assertIn("query:bluetooth", children[1].started)        # fallback polling resumed
        engine.stop_bluetooth_watcher()
        self.assertIsNone(engine._bt_watcher)

    def test_watcher_is_never_started_for_direct_or_smoke_engines(self):
        self.assertFalse(server.BatteryEngine(providers=[]).start_bluetooth_watcher(lambda cb: None))


if __name__ == "__main__":
    unittest.main()

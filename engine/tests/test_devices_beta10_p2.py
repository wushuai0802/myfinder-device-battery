"""Unit tests for PR 2: hotplug_sync, gamepad allowlist fix & charging flag audit."""
from __future__ import annotations

from dataclasses import asdict
import io
import json
from pathlib import Path
import sys
import time
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import server
from providers import astro, bluetooth, pulsar
from providers.base import DeviceStatus


def _receiver(label: str, vid: int = 0x388D, pid: int = 0x1000) -> dict:
    return {
        "vendor_id": vid,
        "product_id": pid,
        "usage_page": 0xFF00,
        "usage": 1,
        "path": f"\\\\?\\hid#{label}".encode("ascii"),
        "physical_id": f"physical-{label}",
    }


class _FakeChild:
    def __init__(self, pool):
        self.pool = pool
        self.pending = None
        self.closed = 0

    def start(self, command, _budget):
        self.pending = command

    def result(self):
        if self.pending is None:
            return None
        cmd, self.pending = self.pending, None
        return self.pool.handle(cmd)

    def close(self):
        self.pending = None
        self.closed += 1


class _FakePool:
    def __init__(self, inventory, responses):
        self.inventory = list(inventory)
        self.responses = dict(responses)
        self.calls = []
        self.children = []

    def factory(self):
        child = _FakeChild(self)
        self.children.append(child)
        return child

    def handle(self, command):
        action = command["action"]
        if action == "topology":
            self.calls.append(("topology", ""))
            return {"inventory": list(self.inventory)}
        provider = command["provider"]
        physical = command.get("physicalId", "")
        self.calls.append((provider, physical))
        statuses = self.responses.get((provider, physical), [])
        return {
            "statuses": [asdict(s) for s in statuses],
            "checkedAtUtc": server.utcnow(),
            "candidateCount": 1 if statuses else 0,
        }


class GamepadAllowlistTests(unittest.TestCase):
    def test_sony_gamepad_and_nintendo_switch_accepted_by_server(self):
        engine = server.BatteryEngine(providers=[])
        now = server.utcnow()
        for provider, name in (
            ("sony_gamepad", "DualSense Wireless Controller"),
            ("nintendo_switch", "Nintendo Switch Pro Controller"),
        ):
            st = DeviceStatus(
                f"{provider}:p1", name, 75, True, True, provider,
                kind="gamepad", physical_id="p1", connection_known=True, charging_known=True,
            )
            engine._accept(f"{provider}|p1", provider, [st], now, physical="p1", candidate_count=1)
        snap = engine._snapshot()
        by_provider = {d["provider"]: d for d in snap["devices"]}
        self.assertIn("sony_gamepad", by_provider)
        self.assertIn("nintendo_switch", by_provider)
        self.assertEqual(by_provider["sony_gamepad"]["percent"], 75)
        self.assertEqual(by_provider["nintendo_switch"]["percent"], 75)

    def test_unlisted_or_mismatched_gamepad_still_rejected(self):
        engine = server.BatteryEngine(providers=[])
        now = server.utcnow()
        spoof = DeviceStatus("rogue:p1", "Rogue Pad", 50, False, True, "rogue", kind="gamepad")
        mismatch = DeviceStatus("sony:p1", "DualSense", 50, False, True, "other", kind="gamepad")
        engine._accept("rogue|p1", "rogue", [spoof], now, physical="p1", candidate_count=1)
        engine._accept("sony_gamepad|p1", "sony_gamepad", [mismatch], now, physical="p1", candidate_count=1)
        self.assertEqual(engine._snapshot()["devices"], [])


class HotplugSyncTests(unittest.TestCase):
    def _engine(self, pool, providers=("lofree", "bluetooth")):
        engine = server.BatteryEngine(process_factory=pool.factory)
        engine.providers = list(providers)
        engine._hidlist = type("H", (), {
            "interface_paths": staticmethod(lambda: frozenset(d["path"].decode("ascii") for d in pool.inventory)),
        })()
        self.addCleanup(engine.close)
        return engine

    def test_usb_unplug_immediately_evicts_without_touching_remaining_device(self):
        pool = _FakePool(
            [_receiver("a"), _receiver("b")],
            {
                ("lofree", "physical-a"): [DeviceStatus("a", "Mouse A", 42, False, True, "lofree", kind="mouse", physical_id="physical-a")],
                ("lofree", "physical-b"): [DeviceStatus("b", "Mouse B", 88, False, True, "lofree", kind="mouse", physical_id="physical-b")],
            },
        )
        engine = self._engine(pool, providers=("lofree",))
        first = engine.poll()
        self.assertEqual({d["name"] for d in first["devices"]}, {"Mouse A", "Mouse B"})

        # Physically unplug A while B remains connected.
        pool.inventory[:] = [_receiver("b")]
        pool.calls.clear()
        partials = []
        second = engine.hotplug_sync(request_id=2, generation=1, progress=partials.append)

        # Must run topology only — NEVER re-query untouched B!
        self.assertEqual(pool.calls, [("topology", "")])
        self.assertEqual([d["name"] for d in second["devices"]], ["Mouse B"])
        self.assertEqual(second["hotplug"], {"removed": 1, "added": 0, "bluetoothRemoved": 0})
        # Immediate partial snapshot emitted with A already gone.
        self.assertEqual(len(partials), 1)
        self.assertEqual([d["name"] for d in partials[0]["devices"]], ["Mouse B"])
        # No zombie cached card for A in engine.previous.
        self.assertNotIn(server.public_id("a"), engine.previous)
        # Removing the second receiver clears ambiguity for the surviving unit.
        self.assertNotIn("lofree", engine._ambiguous_providers)

    def test_interface_paths_none_never_mass_evicts(self):
        pool = _FakePool(
            [_receiver("a")],
            {("lofree", "physical-a"): [DeviceStatus("a", "Mouse A", 42, False, True, "lofree", kind="mouse", physical_id="physical-a")]},
        )
        engine = self._engine(pool, providers=("lofree",))
        first = engine.poll()
        self.assertEqual([d["name"] for d in first["devices"]], ["Mouse A"])
        engine._hidlist = type("H", (), {"interface_paths": staticmethod(lambda: None)})()
        snap = engine.hotplug_sync(request_id=9, generation=1)
        self.assertEqual([d["name"] for d in snap["devices"]], ["Mouse A"])
        self.assertEqual(snap["hotplug"], {"removed": 0, "added": 0, "bluetoothRemoved": 0})

    def test_usb_hotplug_add_queries_only_newly_arrived_physical(self):
        pool = _FakePool(
            [_receiver("b")],
            {
                ("lofree", "physical-b"): [DeviceStatus("b", "Mouse B", 88, False, True, "lofree", kind="mouse", physical_id="physical-b")],
                ("lofree", "physical-c"): [DeviceStatus("c", "Keyboard C", 64, False, True, "lofree", kind="keyboard", physical_id="physical-c")],
            },
        )
        engine = self._engine(pool, providers=("lofree",))
        first = engine.poll()
        self.assertEqual([d["name"] for d in first["devices"]], ["Mouse B"])

        # Plug in C; B stays unchanged.
        pool.inventory.append(_receiver("c"))
        pool.calls.clear()
        second = engine.hotplug_sync(request_id=3, generation=1)
        self.assertEqual(pool.calls, [("topology", ""), ("lofree", "physical-c")])
        self.assertEqual({d["name"]: d["percent"] for d in second["devices"]}, {"Mouse B": 88, "Keyboard C": 64})
        self.assertEqual(second["hotplug"], {"removed": 0, "added": 1, "bluetoothRemoved": 0})

    def test_bluetooth_fast_pnp_eviction_and_headset_flicker_guard(self):
        pool = _FakePool([], {})
        engine = self._engine(pool, providers=("lofree", "bluetooth"))
        now = server.utcnow()
        bt_mouse = DeviceStatus(
            "bt:AABBCCDDEEFF", "BT Mouse", 70, False, True, "bluetooth",
            kind="mouse", source_quality="system_property", connection_known=True, charging_known=False,
        )
        bt_headset = DeviceStatus(
            "bt:112233445566", "BT Headset", 90, False, True, "bluetooth",
            kind="headset", source_quality="system_property", connection_known=True, charging_known=False,
        )
        bt_gone = DeviceStatus(
            "bt:998877665544", "BT Keyboard", 55, False, True, "bluetooth",
            kind="keyboard", source_quality="system_property", connection_known=True, charging_known=False,
        )
        engine._accept("bluetooth", "bluetooth", [bt_mouse, bt_headset, bt_gone], now, candidate_count=3)
        self.assertEqual(len(engine._snapshot()["devices"]), 3)
        self.assertIn("bluetooth", engine.last_poll)

        # Mouse explicitly disconnected (K_CONN=False), Keyboard gone from PnP,
        # Headset has transient K_CONN=False while status=OK (audio flicker guard).
        fake_bt_state = {
            "present_macs": {"AABBCCDDEEFF", "112233445566"},
            "status_ok_macs": {"AABBCCDDEEFF", "112233445566"},
            "conn": {"AABBCCDDEEFF": False, "112233445566": False},
        }
        with patch.object(engine, "_fast_bt_pnp_state", return_value=fake_bt_state):
            snap = engine.hotplug_sync(request_id=4, generation=1)
        # #3959: the still-paired BLE mouse with K_CONN=False is asleep, not gone: its card stays,
        # greyed as sleeping. Only the keyboard that left PnP entirely is evicted.
        by_name = {d["name"]: d for d in snap["devices"]}
        self.assertEqual(sorted(by_name), ["BT Headset", "BT Mouse"])
        self.assertEqual(by_name["BT Mouse"]["connectionState"], "sleeping")
        self.assertFalse(by_name["BT Mouse"]["online"])
        self.assertEqual(by_name["BT Mouse"]["percent"], 70)
        self.assertEqual(snap["hotplug"]["bluetoothRemoved"], 1)
        # Headset audio-flicker safeguard clears last_poll so WinRT verifies promptly.
        self.assertNotIn("bluetooth", engine.last_poll)

    def test_bluetooth_fast_pnp_helper_parses_cfgmgr32_without_powershell(self):
        pnp = {
            "devs": [
                {"id": r"BTHLE\DEV_AABBCCDDEEFF\8&1", "name": "BLE Mouse", "status": "OK"},
                {"id": r"BTHENUM\DEV_112233445566\8&2", "name": "BT Headset", "status": "Error"},
            ],
            "props": [
                {"id": r"BTHLE\DEV_AABBCCDDEEFF\8&1", "key": bluetooth.K_CONN, "data": True},
                {"id": r"BTHENUM\DEV_112233445566\8&2", "key": bluetooth.K_CONN, "data": False},
            ],
            "roots": [],
        }
        with patch.object(bluetooth, "_read_pnp_cfgmgr32", return_value=pnp), \
             patch("providers.bluetooth.subprocess.run") as run_mock:
            state = bluetooth.fast_pnp_connection_state(r"C:\Windows")
        run_mock.assert_not_called()
        self.assertEqual(state["present_macs"], {"AABBCCDDEEFF", "112233445566"})
        self.assertEqual(state["status_ok_macs"], {"AABBCCDDEEFF"})
        self.assertEqual(state["conn"], {"AABBCCDDEEFF": True, "112233445566": False})

    def test_main_dispatches_hotplug_sync_and_rejects_targeted_ids(self):
        buf = io.StringIO(
            json.dumps({"command": "hotplug_sync", "requestId": 7, "generation": 2, "deviceId": "device-" + "a" * 24}) + "\n"
            + json.dumps({"command": "hotplug_sync", "requestId": 8, "generation": 2}) + "\n"
            + json.dumps({"command": "exit"}) + "\n"
        )
        out = io.StringIO()
        called = []

        class _StubEngine:
            def __init__(self, **_kwargs):
                self.device_pack = server.EMPTY_PACK

            def hotplug_sync(self, **kwargs):
                called.append(kwargs)
                return {"schema": 2, "requestId": kwargs["request_id"], "generation": kwargs["generation"],
                        "complete": True, "ready": True, "devices": [], "hotplug": {"removed": 0, "added": 0, "bluetoothRemoved": 0}}

            def close(self):
                pass

        with patch.object(sys, "argv", ["server.py"]), \
             patch.object(sys, "stdin", buf), \
             patch.object(sys, "stdout", out), \
             patch.object(server, "BatteryEngine", _StubEngine):
            server.main()
        self.assertEqual(len(called), 1)
        self.assertEqual((called[0]["request_id"], called[0]["generation"]), (8, 2))
        lines = [json.loads(line) for line in out.getvalue().splitlines() if line.strip()]
        self.assertEqual(len(lines), 1)
        self.assertEqual(lines[0]["requestId"], 8)
        self.assertIn("hotplug", lines[0])


class ChargingAuditTests(unittest.TestCase):
    def test_astro_gen5_dock_charging_preserved_while_gen4_stays_false(self):
        self.assertNotIn("astro", server.NO_CHARGING_EVIDENCE)
        now = server.utcnow()
        gen5 = DeviceStatus("astro:0b1c", "Astro A50 Gen 5", 80, True, True, "astro", kind="headset", charging_known=True)
        gen4 = DeviceStatus("astro:p1", "Astro A50 Gen 4", 82, True, True, "astro", kind="headset", charging_known=False)
        n5 = server.normalise(gen5, None, now)
        n4 = server.normalise(gen4, None, now)
        self.assertEqual((n5["charging"], n5["chargingKnown"]), (True, True))
        self.assertEqual((n4["charging"], n4["chargingKnown"]), (None, False))

    def test_vgn_dragonfly3_master_wired_1005_folds_into_wireless_1a05_end_to_end(self):
        self.assertIn((0x391D, 0x1005), pulsar.STRICT_CHARGING_PROVEN_IDS)
        now = server.utcnow()
        rx_status = DeviceStatus(
            "pulsar:391d1a05:p_rx", "VGN Dragonfly 3 Master", 75, False, True, "pulsar",
            kind="mouse", physical_id="p_rx", charging_known=False,
        )
        cable_status = DeviceStatus(
            "pulsar:391d1005:p_cable", "VGN Dragonfly 3 Master", 77, True, True, "pulsar",
            kind="mouse", physical_id="p_cable", charging_known=True,
        )
        rx_norm = dict(server.normalise(rx_status, None, now), vendorId=0x391D, productId=0x1A05)
        cable_norm = dict(server.normalise(cable_status, None, now), vendorId=0x391D, productId=0x1005)
        self.assertEqual((cable_norm["charging"], cable_norm["chargingKnown"]), (True, True))
        shown, hidden = server.fold_charging_twins([rx_norm, cable_norm])
        self.assertEqual(len(shown), 1)
        self.assertEqual(len(hidden), 1)
        self.assertEqual((shown[0]["percent"], shown[0]["charging"], shown[0]["chargingKnown"]), (77, True, True))


class BluetoothForceRefreshWaitTests(unittest.TestCase):
    def _make_engine(self, pool):
        engine = server.BatteryEngine(process_factory=lambda: None)
        engine.children = pool
        engine.providers = ["bluetooth"]
        engine._hidlist = type("H", (), {"interface_paths": staticmethod(lambda: frozenset())})()
        engine.native_mouse = False
        return engine

    def test_force_poll_waits_for_bluetooth_and_clears_backoff_when_previous_error(self):
        class _BtPool:
            def __init__(self, mode):
                self.mode = mode
                self.pending = None
                self.started = 0
                self.polls = 0

            def start(self, cmd, budget):
                self.started += 1
                self.polls = 0
                if cmd.get("action") == "topology":
                    self.pending = {"inventory": [], "stalledDevices": []}
                else:
                    self.pending = {
                        "statuses": [
                            {
                                "key": "bt:CA503713C48F",
                                "name": "UGREEN BLE Mouse",
                                "level": 100,
                                "charging": False,
                                "online": True,
                                "source": "bluetooth",
                                "kind": "mouse",
                                "cached": False,
                                "source_quality": "system_property",
                                "connection_known": True,
                                "charging_known": False,
                            }
                        ],
                        "candidateCount": 1,
                        "diagnostics": [],
                    }

            def result(self):
                if self.pending is None:
                    return None
                self.polls += 1
                # Delay bluetooth reply one poll to ensure engine actually waits.
                if "statuses" in self.pending and self.polls < 2:
                    return None
                out = self.pending
                self.pending = None
                return out

            def pending_deadline(self):
                return time.monotonic() + 5 if self.pending is not None else None

            def close(self):
                self.pending = None

        pool = [_BtPool("topo"), _BtPool("bt")]
        engine = self._make_engine(pool)
        engine._failure("bluetooth", "bluetooth", "read_failed")
        self.assertIn("bluetooth", engine.retry_after)
        self.assertEqual(engine.health["bluetooth"]["state"], "error")
        with patch.object(engine, "_wait_for_readers", lambda _dl: None):
            snap = engine.poll(force=True, wait_bluetooth=False, request_id=9, generation=1)
        self.assertIsNone(engine._bluetooth_slot)
        self.assertNotIn("bluetooth", engine.retry_after)
        self.assertEqual(len(snap["devices"]), 1)
        self.assertEqual(snap["devices"][0]["percent"], 100)
        bt_health = next(h for h in snap["health"] if h["provider"] == "bluetooth")
        self.assertEqual(bt_health["state"], "ok")

    def test_force_poll_skips_waiting_when_no_bt_devices_and_no_bt_error(self):
        class _InstantTopo:
            def __init__(self):
                self.pending = None

            def start(self, cmd, budget):
                self.pending = {"inventory": [], "stalledDevices": []}

            def result(self):
                out, self.pending = self.pending, None
                return out

            def pending_deadline(self):
                return None

            def close(self):
                self.pending = None

        class _SlowBt:
            def __init__(self):
                self.pending = False

            def start(self, cmd, budget):
                self.pending = True

            def result(self):
                return None

            def pending_deadline(self):
                return time.monotonic() + 5 if self.pending else None

            def close(self):
                self.pending = False

        pool = [_InstantTopo(), _SlowBt()]
        engine = self._make_engine(pool)
        with patch.object(engine, "_wait_for_readers", lambda _dl: None):
            snap = engine.poll(force=True, wait_bluetooth=False, request_id=10, generation=1)
        self.assertEqual(snap["devices"], [])
        self.assertEqual(engine._bluetooth_slot, 1)


if __name__ == "__main__":
    unittest.main()

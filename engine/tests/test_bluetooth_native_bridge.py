"""Offline bridge protocol, scheduling and child supervision. Never enumerate devices."""
from __future__ import annotations

import io
import json
import os
from pathlib import Path
import queue
import subprocess
import sys
import threading
import unittest
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from providers import bluetooth as bt

BRIDGE = "MyFinderBtBridge.exe"
MAC = "001122AABBCC"
NODE = "BTHLE\\DEV_" + MAC + "\\fixture"


def pnp(level=None):
    props = [{"id": NODE, "key": bt.K_CONN, "data": True}]
    if level is not None:
        props.append({"id": NODE, "key": bt.K_BAT, "data": level})
    return {"devs": [{"id": NODE, "name": "Fixture", "status": "OK"}], "props": props,
            "roots": [{"mac": MAC, "le": True, "hasBat": level is not None}]}


def reply(connected=True, level=65):
    return (json.dumps({"aep": [{"addr": MAC, "le": True, "conn": connected, "cls": 962,
                                 "err": None, "gatt": level}], "aep_error": None}) + "\n").encode()


class BridgePathTests(unittest.TestCase):
    def test_override_and_package_search_order(self):
        engine = Path(bt.__file__).resolve().parents[1]
        primary, secondary = engine.parent / "outputs" / BRIDGE, engine / "runtime" / BRIDGE
        override = engine / "custom.exe"
        with patch.dict(os.environ, {"MYFINDER_BT_BRIDGE": ""}), patch.object(os.path, "isfile") as exists:
            exists.side_effect = lambda path: Path(path) in (primary, secondary, override)
            self.assertEqual(bt.bt_bridge_path(), str(primary))
            os.environ["MYFINDER_BT_BRIDGE"] = str(override)
            self.assertEqual(bt.bt_bridge_path(), str(override))
            exists.side_effect = lambda path: Path(path) == secondary
            self.assertIsNone(bt.bt_bridge_path())  # a missing explicit override disables the bridge
            del os.environ["MYFINDER_BT_BRIDGE"]
            self.assertEqual(bt.bt_bridge_path(), str(secondary))
            exists.side_effect = lambda path: False
            self.assertIsNone(bt.bt_bridge_path())


class BridgeFixture(unittest.TestCase):
    def setUp(self):
        for name, value in (("bt_bridge_path", BRIDGE), ("powershell_path", "powershell.exe"),
                            ("_read_pnp_cfgmgr32", pnp())):
            patcher = patch.object(bt, name, return_value=value)
            setattr(self, name, patcher.start())
            self.addCleanup(patcher.stop)
        self.provider = bt.BluetoothProvider()


class OnceTests(BridgeFixture):
    def test_native_uses_environment_and_merges_gatt_without_powershell(self):
        with patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], 0, reply())) as run:
            snapshot = json.loads(self.provider._query())
        run.assert_called_once()
        args, options = run.call_args
        self.assertEqual(args[0], [BRIDGE, "--once"])
        self.assertEqual(json.loads(options["env"]["MYFINDER_BT_ROOTS"]), pnp()["roots"])
        self.assertEqual((options["stdin"], options["creationflags"], options["timeout"]),
                         (subprocess.DEVNULL, 0x08000000, 11))
        self.assertEqual(snapshot["devs"], pnp()["devs"])
        status, = bt.group_devices(snapshot, [], {})
        self.assertEqual((status.level, status.via), (65, "BLE GATT 0x180F"))
        self.powershell_path.assert_not_called()

    def test_timeout_uses_live_pnp_or_retains_cache_without_another_query(self):
        for level in (77, None):
            self._read_pnp_cfgmgr32.return_value = pnp(level)
            with self.subTest(level=level), patch.object(
                    subprocess, "run", side_effect=subprocess.TimeoutExpired(BRIDGE, 11)) as run:
                raw = self.provider._query()
                self.assertTrue(self.provider._query_timed_out)
                self.assertIn(bt.NATIVE_TIMEOUT_DIAGNOSTIC, self.provider.diagnostics())
                if level is None:
                    self.assertIsNone(raw)
                else:
                    self.assertEqual(json.loads(raw)["aep_error"], "winrt_timeout")
                    self.assertEqual(self.provider.parse(raw)[0].level, 77)
                run.assert_called_once()
        self.powershell_path.assert_not_called()

    def test_timeout_without_battery_keeps_a_previous_reading_for_one_poll(self):
        self.provider.merge([bt.DeviceStatus("bt:" + MAC, "Fixture", 74, source="bluetooth")])
        with patch.object(bt.sys, "platform", "win32"), patch.object(
                subprocess, "run", side_effect=subprocess.TimeoutExpired(BRIDGE, 11)):
            cached, = self.provider.poll()
            self.assertTrue(cached.cached)
            self.assertEqual(cached.level, 74)
            with self.assertRaisesRegex(RuntimeError, "Bluetooth query failed"):
                self.provider.poll()
        self.powershell_path.assert_not_called()

    def test_unavailable_or_invalid_bridge_uses_slim_script_with_remaining_budget(self):
        success = subprocess.CompletedProcess([], 0, reply(), b"")
        for failure in (OSError("missing"), subprocess.CompletedProcess([], 1, b""),
                        subprocess.CompletedProcess([], 0, b"bad"),
                        subprocess.CompletedProcess([], 0, b'{"aep":[null]}'),
                        subprocess.CompletedProcess([], 0, b'{"aep":[],"aep_error":"unavailable"}')):
            with self.subTest(failure=failure), patch.object(bt, "_monotonic_now", side_effect=[1, 3]), \
                    patch.object(subprocess, "run", side_effect=[failure, success]) as run:
                self.assertEqual(json.loads(self.provider._query())["aep"][0]["gatt"], 65)
                self.assertEqual(run.call_count, 2)
                self.assertIn(bt.PS_WINRT_ONLY, run.call_args.args[0])
                self.assertEqual(run.call_args.kwargs["timeout"], 9)

    def test_legacy_slim_and_full_scripts(self):
        for bridge, nodes, script in ((None, pnp(), bt.PS_WINRT_ONLY), (BRIDGE, None, bt.PS_SCRIPT)):
            self.bt_bridge_path.return_value = bridge
            self._read_pnp_cfgmgr32.return_value = nodes
            with patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], 0, reply(), b"")) as run:
                self.assertIsNotNone(self.provider._query())
                run.assert_called_once()
                self.assertIn(script, run.call_args.args[0])


class Child:
    """One in-memory duplex pipe. EOF and wedged reads are controlled by the test."""
    def __init__(self, response=reply()):
        self.stdin = io.BytesIO()
        self.stdout = io.BytesIO(response)
        self.returncode = None
        self.exited = threading.Event()
        self.waited = False
        self.killed = False

    def poll(self):
        return self.returncode

    def wait(self, timeout):
        self.waited = True
        return self.returncode

    def terminate(self):
        self.returncode = -1
        self.exited.set()

    def kill(self):
        self.killed = True
        self.terminate()


class WatcherTests(BridgeFixture):
    def setUp(self):
        super().setUp()
        self.updates = []
        self.watcher = bt.BluetoothWatcher(self.provider, self.updates.append)

    def test_heartbeat_then_immediate_followups_and_minute_snapshot(self):
        child = Child()
        output = queue.Queue()
        now = 0
        requests = []

        def advance(seconds):
            nonlocal now
            now += seconds
            return now > 77

        def respond():
            request = json.loads(child.stdin.getvalue().splitlines()[-1])
            self.assertEqual(request["roots"], pnp()["roots"])
            requests.append((now, request["allowGatt"]))
            return reply(now >= 2, 65 if request["allowGatt"] else None)

        with patch.object(bt, "_monotonic_now", side_effect=lambda: now), \
                patch.object(self.watcher._stop, "wait", side_effect=advance), \
                patch.object(child.stdout, "readline", side_effect=respond):
            self.watcher._pump_native(child, output, pnp())
        self.assertEqual(requests[:3], [(0, True), (2, False), (2, True)])
        self.assertEqual([t for t, full in requests if full], [0, 2, 5, 10, 17, 77])
        self.assertIn((4, False), requests)
        self.assertIn((6, False), requests)
        snapshots = [json.loads(line) for line in iter(output.get_nowait, None)]
        self.assertEqual(len(snapshots), 6)
        self.assertFalse(snapshots[0]["aep"][0]["conn"])
        self.assertTrue(all(s["props"] == pnp()["props"] for s in snapshots))
        self.assertTrue(all(s["aep"][0]["conn"] for s in snapshots[1:]))

    def test_serve_parent_pid_stop_and_reap(self):
        child = Child()

        def update(devices):
            self.updates.append(devices)
            self.watcher.stop()

        self.watcher.on_update = update
        with patch.object(subprocess, "Popen", return_value=child) as popen:
            self.watcher.start()
            self.watcher._thread.join(3)
        self.assertFalse(self.watcher.running())
        self.assertFalse(self.watcher.failed)
        self.assertEqual(self.updates[0][0].level, 65)
        popen.assert_called_once()
        self.assertEqual(popen.call_args.args[0], [BRIDGE, "--serve", "--ppid", str(os.getpid())])
        self.assertEqual(popen.call_args.kwargs["stdin"], subprocess.PIPE)
        self.assertTrue(child.waited and child.exited.is_set() and child.stdout.closed and child.stdin.closed)
        self.assertIsNone(self.watcher._proc)
        self.powershell_path.assert_not_called()

    def test_stalls_kill_restart_then_yield_to_polling(self):
        children = [Child() for _ in range(bt.STALL_LIMIT)]
        for child in children:
            child.stdout.readline = Mock(side_effect=lambda child=child: child.exited.wait(5) and b"")
        with patch.object(subprocess, "Popen", side_effect=children) as popen, \
                patch.object(bt, "STALL_TIMEOUT", 0.01), patch.object(self.watcher._stop, "wait", return_value=False):
            self.watcher._run()
        self.assertEqual((self.watcher.stalls, popen.call_count), (bt.STALL_LIMIT, bt.STALL_LIMIT))
        self.assertTrue(self.watcher.failed)
        self.assertTrue(all(c.killed and c.waited and c.stdin.closed and c.stdout.closed for c in children))
        self.powershell_path.assert_not_called()

    def test_three_early_eofs_give_up(self):
        with patch.object(subprocess, "Popen", side_effect=[Child(b"") for _ in range(3)]) as popen, \
                patch.object(self.watcher._stop, "wait", return_value=False):
            self.watcher._run()
        self.assertTrue(self.watcher.failed)
        self.assertEqual(popen.call_count, 3)
        self.powershell_path.assert_not_called()

    def test_missing_bridge_cfgmgr_or_failed_protocol_falls_back_to_legacy_watcher(self):
        for bridge, nodes, first in ((None, pnp(), None), (BRIDGE, None, None),
                                     (BRIDGE, pnp(), Child(b"{}\n")), (BRIDGE, pnp(), OSError())):
            watcher = bt.BluetoothWatcher(self.provider, lambda _: watcher.stop())
            self.bt_bridge_path.return_value = bridge
            self._read_pnp_cfgmgr32.return_value = nodes
            legacy = Child(b'{"devs":[],"props":[],"aep":[]}\n')
            with self.subTest(first=first), patch.object(
                    subprocess, "Popen", side_effect=[first, legacy] if first else [legacy]) as popen:
                watcher._run()
                self.assertEqual(watcher.snapshots, 1)
                self.assertEqual(popen.call_args.args[0], watcher.command())
                self.assertEqual(popen.call_args.kwargs["stdin"], subprocess.DEVNULL)


if __name__ == "__main__":
    unittest.main()

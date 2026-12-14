"""Offline regression tests for engine/isolation.py IPC and process teardown guards."""
from __future__ import annotations

import io
import json
import queue
import sys
import threading
import time
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock, patch

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import isolation  # noqa: E402


class IsolationHardeningTests(unittest.TestCase):
    def test_posix_close_skips_killpg_when_process_already_reaped(self):
        proc = isolation.ReaderProcess()
        fake_process = SimpleNamespace(
            pid=43210,
            returncode=0,
            poll=Mock(return_value=0),
            kill=Mock(),
            wait=Mock(return_value=0),
            stdin=SimpleNamespace(close=Mock()),
            stdout=SimpleNamespace(close=Mock()),
        )
        proc.process = fake_process
        proc.job = None
        proc.reader = None
        killpg = Mock()
        with patch.object(isolation.os, "name", "posix"), \
                patch.object(isolation.os, "killpg", killpg, create=True), \
                patch.object(isolation.signal, "SIGKILL", 9, create=True):
            proc.close()
        killpg.assert_not_called()
        fake_process.kill.assert_not_called()

    def test_posix_close_calls_killpg_when_process_still_live(self):
        proc = isolation.ReaderProcess()
        fake_process = SimpleNamespace(
            pid=43211,
            returncode=None,
            poll=Mock(return_value=None),
            kill=Mock(),
            wait=Mock(return_value=-9),
            stdin=SimpleNamespace(close=Mock()),
            stdout=SimpleNamespace(close=Mock()),
        )
        proc.process = fake_process
        proc.job = None
        proc.reader = None
        killpg = Mock()
        with patch.object(isolation.os, "name", "posix"), \
                patch.object(isolation.os, "killpg", killpg, create=True), \
                patch.object(isolation.signal, "SIGKILL", 9, create=True):
            proc.close()
        killpg.assert_called_once_with(43211, 9)

    def test_result_drains_pump_queue_after_fast_child_exit(self):
        proc = isolation.ReaderProcess()
        q = queue.Queue(maxsize=4)
        proc.queue = q
        proc.pending = (1, time.monotonic() + 2.0)
        proc.process = SimpleNamespace(
            poll=Mock(return_value=0),
            returncode=0,
            kill=Mock(),
            wait=Mock(return_value=0),
            stdin=SimpleNamespace(close=Mock()),
            stdout=SimpleNamespace(close=Mock()),
        )

        def delayed_enqueue():
            time.sleep(0.03)
            q.put(b'{"sequence": 1, "ok": true}\n')

        t = threading.Thread(target=delayed_enqueue, daemon=True)
        t.start()
        try:
            self.assertEqual(proc.result(), {"sequence": 1, "ok": True})
        finally:
            t.join(timeout=1.0)
            proc.close()

    def test_strict_json_rejects_nan_in_request_and_response(self):
        proc = isolation.ReaderProcess()
        proc.process = SimpleNamespace(
            poll=Mock(return_value=None),
            returncode=None,
            stdin=SimpleNamespace(write=Mock(), flush=Mock(), close=Mock()),
            stdout=SimpleNamespace(close=Mock()),
            kill=Mock(),
            wait=Mock(return_value=0),
        )
        proc.queue = queue.Queue(maxsize=4)
        with self.assertRaises(isolation.IsolationError) as ctx:
            proc.start({"value": float("nan")}, 1.0)
        self.assertEqual(ctx.exception.code, "invalid_request")
        self.assertEqual(proc.serial, 0)
        self.assertIsNone(proc.pending)

        proc.pending = (1, time.monotonic() + 2.0)
        proc.queue.put(b'{"sequence": 1, "bad": NaN}\n')
        killpg = Mock()
        with patch.object(isolation.os, "name", "posix"), \
                patch.object(isolation.os, "killpg", killpg, create=True), \
                patch.object(isolation.signal, "SIGKILL", 9, create=True):
            with self.assertRaises(isolation.IsolationError) as resp_ctx:
                proc.result()
        self.assertEqual(resp_ctx.exception.code, "invalid_response")
        killpg.assert_not_called()


class ServerHardeningTests(unittest.TestCase):
    def test_stalled_topology_ttl_is_not_renewed_by_echoed_stalled_skip(self):
        import server

        now = [1000.0]
        seen_cmds = []

        class _FakeChild:
            def __init__(self):
                self.pending = None

            def start(self, cmd, _budget):
                self.pending = cmd

            def result(self):
                if self.pending is None:
                    return None
                cmd, self.pending = self.pending, None
                seen_cmds.append(cmd)
                if cmd["action"] == "topology":
                    # Echo stalledSkip back while active; recover once parent stops skipping.
                    if cmd.get("stalledSkip"):
                        return {"inventory": [], "stalledDevices": list(cmd["stalledSkip"])}
                    if len(seen_cmds) == 1:
                        return {"inventory": [], "stalledDevices": ["36B0:3002"]}
                    return {"inventory": [], "stalledDevices": []}
                return {"statuses": [], "checkedAtUtc": server.utcnow(), "candidateCount": 0}

            def close(self):
                self.pending = None

        paths = [r"\\?\hid#vid_36b0&pid_3002&mi_00#1"]
        engine = server.BatteryEngine(process_factory=_FakeChild)
        engine.providers = []
        engine._hidlist = SimpleNamespace(interface_paths=staticmethod(lambda: frozenset(paths)))
        self.addCleanup(engine.close)

        with patch.object(server.time, "monotonic", side_effect=lambda: now[0]):
            engine.poll()
            initial_until = engine._stalled_topology["36B0:3002"]
            self.assertEqual(initial_until, 1300.0)

            now[0] = 1200.0
            engine.poll(force=True)
            self.assertEqual(engine._stalled_topology["36B0:3002"], initial_until)
            topo_cmd = [c for c in seen_cmds if c["action"] == "topology"][-1]
            self.assertEqual(topo_cmd.get("stalledSkip"), ["36B0:3002"])
            self.assertEqual(topo_cmd.get("stalledSkipAt"), 1200.0)
            self.assertAlmostEqual(topo_cmd.get("stalledSkipTtl", {}).get("36B0:3002"), 100.0, places=2)

            now[0] = 1301.0
            engine.poll(force=True)
            self.assertNotIn("36B0:3002", engine._stalled_topology)
            topo_cmd = [c for c in seen_cmds if c["action"] == "topology"][-1]
            self.assertNotIn("stalledSkip", topo_cmd)

    def test_reader_child_uses_original_deadline_even_after_ipc_delay(self):
        import server
        import topology

        path = "vid_36b0&pid_3002"
        tags = ["36B0:3002", "path:" + path]
        engine = server.BatteryEngine(process_factory=Mock)
        self.addCleanup(engine.close)
        engine.providers = []
        engine._hidlist = SimpleNamespace(interface_paths=lambda: frozenset([path]))
        for remaining, delay in ((5.0, 1.5), (0.02, 0.03)):
            with self.subTest(remaining=remaining), \
                    patch.object(topology, "_stalled_devices", {}), \
                    patch.object(topology, "_stalled_paths", {}), \
                    patch.object(topology, "discover", return_value=[]), \
                    patch.object(server.time, "monotonic") as clock:
                clock.return_value = 1300.0 - remaining
                engine._stalled_topology = dict.fromkeys(tags, 1300.0)
                engine.children[0].result.return_value = {"inventory": []}
                engine.hotplug_sync(check_bluetooth=False)
                command = engine.children[0].start.call_args.args[0]
                self.assertEqual(command["stalledSkipAt"], clock.return_value)
                self.assertAlmostEqual(command["stalledSkipTtl"][tags[0]], remaining)
                clock.return_value += delay
                data = io.BytesIO(json.dumps(command).encode())
                output = io.StringIO()
                with patch.object(server.sys, "stdin", SimpleNamespace(buffer=data)), \
                        patch.object(server.sys, "stdout", output):
                    server.reader_child()
                self.assertEqual(json.loads(output.getvalue())["stalledDevices"],
                                 tags if delay < remaining else [])
                clock.return_value = 1300.0
                self.assertEqual(topology.stalled_device_ids(), [])

    def test_broken_inventory_cannot_evict_known_physical_on_poll_or_hotplug(self):
        import server

        known = {"vendor_id": 1, "product_id": 2, "physical_id": "receiver"}
        engine = server.BatteryEngine(process_factory=Mock)
        self.addCleanup(engine.close)
        engine._hidlist = SimpleNamespace(interface_paths=frozenset)
        engine.providers = []
        engine._inventory_groups = {"receiver": [known]}
        for response in ({}, {"inventory": [None]}, {"inventory": [dict(known, vendor_id=[])]},
                         {"inventory": [known, dict(known, product_id=True)]},
                         {"inventory": [known] * 513}):
            with self.subTest(response=str(response)[:80]):
                for child in engine.children:
                    child.result.return_value = response
                engine.poll(force=True)
                self.assertEqual(engine.health["topology"]["errorCode"], "invalid_response")
                self.assertEqual(engine._inventory_groups, {"receiver": [known]})
                snap = engine.hotplug_sync(check_bluetooth=False)
                self.assertEqual(snap["hotplug"]["removed"], 0)
                self.assertEqual(engine._inventory_groups, {"receiver": [known]})

    def test_progress_error_is_not_classified_as_bad_reader_data(self):
        import server

        engine = server.BatteryEngine(process_factory=Mock)
        self.addCleanup(engine.close)
        engine._hidlist = SimpleNamespace(interface_paths=frozenset)
        engine.providers = []
        engine.children[0].result.return_value = {"inventory": []}
        progress = Mock(side_effect=ValueError("UI closed"))
        engine.poll(progress=progress)
        progress.assert_called_once()
        self.assertNotIn("topology", engine.health)

    def test_single_reader_enforces_deadline_timeout_instead_of_busy_spinning(self):
        import server

        now = [500.0]

        class _NeverReadyChild:
            def __init__(self):
                self.closed = False
                self.polls = 0

            def start(self, cmd, budget):
                pass

            def result(self):
                self.polls += 1
                now[0] += 1.0
                return None

            def close(self):
                self.closed = True

        child = _NeverReadyChild()
        engine = server.BatteryEngine(process_factory=lambda: child)
        self.addCleanup(engine.close)

        with patch.object(server.time, "monotonic", side_effect=lambda: now[0]), \
                patch.object(server.time, "sleep", side_effect=lambda _s: None):
            with self.assertRaises(isolation.IsolationError) as ctx:
                engine._single_reader(0, {"action": "topology", "paths": []}, 2.0)

        self.assertEqual(ctx.exception.code, "timeout")
        self.assertTrue(child.closed)
        self.assertLessEqual(child.polls, 3)

    def test_unadapted_devices_tolerates_none_usage_and_missing_ids(self):
        import server

        inventory = [
            None,
            "not-a-dict",
            {"vendor_id": None, "product_id": 0x1234, "usage_page": 0xFF00, "usage": 1,
             "physical_id": "pnp:usb\\vid_0000&pid_1234\\1"},
            {"vendor_id": 0x1234, "product_id": 0x5678, "usage_page": None, "usage": None,
             "product_string": "Broken Usage", "physical_id": "pnp:usb\\vid_1234&pid_5678\\1"},
            {"vendor_id": 0x1234, "product_id": 0x5678, "usage_page": 0xFF00, "usage": None,
             "product_string": "Valid Vendor", "physical_id": "pnp:usb\\vid_1234&pid_5678\\1"},
        ]
        inventory.append({"vendor_id": [], "product_id": 1, "usage_page": 0xFF00})
        result = server.unadapted_devices(inventory, {"invalid": {"physicalId": []}})
        self.assertEqual(len(result), 1)
        self.assertEqual(result[0]["vendorId"], 0x1234)
        self.assertEqual(result[0]["productId"], 0x5678)
        self.assertEqual(result[0]["collections"], [{"usagePage": 0, "usage": 0}, {"usagePage": 0xFF00, "usage": 0}])

    def test_isolated_poll_isolates_malformed_query_response_without_aborting_round(self):
        import server

        class _MalformedQueryChild:
            def __init__(self):
                self.pending = None

            def start(self, cmd, _budget):
                self.pending = cmd

            def result(self):
                if self.pending is None:
                    return None
                cmd, self.pending = self.pending, None
                if cmd["action"] == "topology":
                    return {"inventory": [], "stalledDevices": []}
                if cmd.get("provider") == "xinput":
                    return malformed
                return {"statuses": [], "checkedAtUtc": server.utcnow(), "candidateCount": 0}

            def close(self):
                self.pending = None

        engine = server.BatteryEngine(process_factory=_MalformedQueryChild)
        engine.providers = ["xinput"]
        engine._hidlist = SimpleNamespace(interface_paths=staticmethod(lambda: frozenset()))
        self.addCleanup(engine.close)

        for malformed in ({"statuses": [{"unexpected_field": 1}], "candidateCount": "bad"},
                          {"statuses": [], "candidateCount": float("inf")}):
            with self.subTest(malformed=malformed):
                engine.health.clear()
                snap = engine.poll(force=True)
                self.assertIsInstance(snap, dict)
                self.assertEqual(engine.health["xinput"]["errorCode"], "invalid_response")


if __name__ == "__main__":
    unittest.main()

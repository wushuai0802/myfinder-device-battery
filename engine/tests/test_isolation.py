"""Offline regression tests for engine/isolation.py IPC and process teardown guards."""
from __future__ import annotations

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
            self.assertAlmostEqual(topo_cmd.get("stalledSkipTtl", {}).get("36B0:3002"), 100.0, places=2)

            now[0] = 1301.0
            engine.poll(force=True)
            self.assertNotIn("36B0:3002", engine._stalled_topology)
            topo_cmd = [c for c in seen_cmds if c["action"] == "topology"][-1]
            self.assertNotIn("stalledSkip", topo_cmd)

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
        result = server.unadapted_devices(inventory, {})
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
                    return {"statuses": [{"unexpected_field": 1}], "candidateCount": "bad"}
                return {"statuses": [], "checkedAtUtc": server.utcnow(), "candidateCount": 0}

            def close(self):
                self.pending = None

        engine = server.BatteryEngine(process_factory=_MalformedQueryChild)
        engine.providers = ["xinput"]
        engine._hidlist = SimpleNamespace(interface_paths=staticmethod(lambda: frozenset()))
        self.addCleanup(engine.close)

        snap = engine.poll()
        self.assertIsInstance(snap, dict)
        self.assertEqual(engine.health["xinput"]["errorCode"], "invalid_response")


if __name__ == "__main__":
    unittest.main()

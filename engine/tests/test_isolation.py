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


if __name__ == "__main__":
    unittest.main()

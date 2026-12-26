"""At most two hidden, kill-bounded reader children; no orphaning timeout threads.

Only pipe pumping uses a thread. A reader timeout terminates the entire child's
Windows Job (including Bluetooth PowerShell) and waits for process exit before
its slot can be reused. A waiting thread is never treated as cancellation.
"""
from __future__ import annotations

import ctypes as c
import json
import os
import queue
import signal
import subprocess
import sys
import threading
import time
from pathlib import Path

MAX_LINE = 1024 * 1024


def wire_encode(value):
    if isinstance(value, bytes):
        return {"$localBytes": value.hex()}
    raise TypeError("unsupported local IPC value")


def wire_decode(value):
    if set(value) == {"$localBytes"} and isinstance(value["$localBytes"], str):
        return bytes.fromhex(value["$localBytes"])
    return value


def _reject_json_constant(token):
    raise ValueError(f"unsupported JSON constant: {token}")


class IsolationError(Exception):
    def __init__(self, code):
        super().__init__(code)
        self.code = code


class _BasicLimit(c.Structure):
    _fields_ = [("perProcess", c.c_int64), ("perJob", c.c_int64), ("flags", c.c_uint32),
                ("minimum", c.c_size_t), ("maximum", c.c_size_t), ("active", c.c_uint32),
                ("affinity", c.c_size_t), ("priority", c.c_uint32), ("scheduling", c.c_uint32)]


class _IoCounters(c.Structure):
    _fields_ = [(name, c.c_uint64) for name in ("readOps", "writeOps", "otherOps", "readBytes", "writeBytes", "otherBytes")]


class _ExtendedLimit(c.Structure):
    _fields_ = [("basic", _BasicLimit), ("io", _IoCounters), ("processMemory", c.c_size_t),
                ("jobMemory", c.c_size_t), ("peakProcess", c.c_size_t), ("peakJob", c.c_size_t)]


class KillJob:
    def __init__(self, process):
        self.handle = None
        if os.name != "nt":
            return
        self.kernel = c.WinDLL("kernel32", winmode=0x00000800, use_last_error=True)
        self.kernel.CreateJobObjectW.argtypes = [c.c_void_p, c.c_wchar_p]
        self.kernel.CreateJobObjectW.restype = c.c_void_p
        self.kernel.SetInformationJobObject.argtypes = [c.c_void_p, c.c_int, c.c_void_p, c.c_uint32]
        self.kernel.AssignProcessToJobObject.argtypes = [c.c_void_p, c.c_void_p]
        self.kernel.CloseHandle.argtypes = [c.c_void_p]
        handle = self.kernel.CreateJobObjectW(None, None)
        if not handle:
            raise IsolationError("job_unavailable")
        limits = _ExtendedLimit()
        limits.basic.flags = 0x00002000  # JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if not self.kernel.SetInformationJobObject(handle, 9, c.byref(limits), c.sizeof(limits)):
            self.kernel.CloseHandle(handle)
            raise IsolationError("job_unavailable")
        if not self.kernel.AssignProcessToJobObject(handle, c.c_void_p(int(process._handle))):
            self.kernel.CloseHandle(handle)
            raise IsolationError("job_unavailable")
        self.handle = handle

    def close(self):
        if self.handle:
            self.kernel.CloseHandle(self.handle)
            self.handle = None


class ReaderProcess:
    def __init__(self, command=None, wakeup=None):
        self.command = command or [sys.executable, "-I", "-B", str(Path(__file__).with_name("server.py")), "--reader-child"]
        self.process = None
        self.job = None
        self.queue = None
        self.reader = None
        self.pending = None
        self.serial = 0
        self.quarantined = False
        self._wakeup = wakeup
        self._lock = threading.RLock()
        self._timer = None
        self._expired = False

    def attach_wakeup(self, event):
        self._wakeup = event

    def pending_deadline(self):
        return self.pending[1] if self.pending is not None else None

    @staticmethod
    def _pump(stream, target, wakeup=None):
        try:
            while True:
                line = stream.readline(MAX_LINE + 1)
                if not line:
                    break
                if len(line) > MAX_LINE:
                    target.put_nowait(IsolationError("invalid_response"))
                    if wakeup is not None:
                        wakeup.set()
                    return
                target.put_nowait((time.monotonic(), line))
                if wakeup is not None:
                    wakeup.set()
        except (OSError, ValueError, queue.Full):
            pass
        finally:
            try:
                target.put_nowait(None)
            except queue.Full:
                pass
            if wakeup is not None:
                wakeup.set()

    def _ensure(self):
        if self.quarantined and self.process is not None and self.process.poll() is None:
            raise IsolationError("termination_pending")
        if self.process is not None and self.process.poll() is None:
            return
        self.close()
        self.quarantined = False
        kwargs = {"creationflags": 0x08000000} if os.name == "nt" else {"start_new_session": True}
        try:
            self.process = subprocess.Popen(self.command, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                            stderr=subprocess.DEVNULL, **kwargs)
            # No query is sent until its lifetime is bound to this private job.
            self.job = KillJob(self.process)
            self.queue = queue.Queue(maxsize=4)
            self.reader = threading.Thread(target=self._pump, args=(self.process.stdout, self.queue, self._wakeup), daemon=True)
            self.reader.start()
        except Exception:
            self.close()
            raise IsolationError("worker_unavailable")

    def start(self, command, budget):
        with self._lock:
            self._start(command, time.monotonic() + budget)

    def _start(self, command, deadline):
        if self.pending is not None:
            raise IsolationError("reader_busy")
        self._ensure()
        next_serial = self.serial + 1
        message = dict(command, sequence=next_serial)
        try:
            data = json.dumps(
                message, ensure_ascii=True, allow_nan=False, default=wire_encode
            ).encode("ascii") + b"\n"
        except (TypeError, ValueError):
            raise IsolationError("invalid_request")
        if len(data) > MAX_LINE:
            raise IsolationError("invalid_request")
        self.serial = next_serial
        if time.monotonic() >= deadline:
            raise IsolationError("timeout")
        self._expired = False
        self.pending = (self.serial, deadline)
        stream, target, wakeup = self.process.stdin, self.queue, self._wakeup

        def send():
            try:
                if time.monotonic() >= deadline:
                    return
                stream.write(data)
                stream.flush()
            except (OSError, ValueError):
                try:
                    target.put_nowait(IsolationError("worker_unavailable"))
                except queue.Full:
                    pass
                if wakeup is not None:
                    wakeup.set()

        threading.Thread(target=send, daemon=True).start()
        if command.get("provider") == "bluetooth":
            # This reader can outlive the poll and the server may be idle on stdin.
            self._timer = threading.Timer(max(0, deadline - time.monotonic()), self._expire, (self.pending,))
            self._timer.daemon = True
            self._timer.start()

    def _expire(self, pending):
        with self._lock:
            if self.pending is pending and self.queue.empty():
                self.close()
                self._expired = True
                if self._wakeup is not None:
                    self._wakeup.set()

    def result(self):
        """None while pending; result dict, or IsolationError on a hard boundary."""
        with self._lock:
            if self._expired:
                self._expired = False
                raise IsolationError("timeout")
            return self._result()

    def _result(self):
        if self.pending is None:
            return None
        sequence, deadline = self.pending
        try:
            item = self.queue.get_nowait()
        except queue.Empty:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                self.close()
                raise IsolationError("timeout")
            if self.process.poll() is None:
                return None
            # Child already exited; let _pump finish delivering any buffered output
            # or its EOF sentinel before declaring worker_exited.
            try:
                item = self.queue.get(timeout=min(0.2, remaining))
            except queue.Empty:
                self.close()
                raise IsolationError("worker_exited")
        arrived, item = item if isinstance(item, tuple) else (time.monotonic(), item)
        if arrived >= deadline:
            self.close()
            raise IsolationError("timeout")
        if item is None or isinstance(item, Exception):
            self.close()
            raise IsolationError("invalid_response" if item else "worker_exited")
        try:
            data = json.loads(item, object_hook=wire_decode, parse_constant=_reject_json_constant)
            if not isinstance(data, dict) or data.get("sequence") != sequence:
                raise ValueError("stale child response")
        except (ValueError, TypeError, AttributeError):
            self.close()
            raise IsolationError("invalid_response")
        self.pending = None
        self._cancel_timer()
        if data.get("errorCode"):
            raise IsolationError(data["errorCode"] if data["errorCode"] in ("read_failed", "invalid_request", "load_failed") else "read_failed")
        return data

    def _cancel_timer(self):
        if self._timer is not None:
            self._timer.cancel()
            self._timer = None

    def close(self):
        with self._lock:
            self._cancel_timer()
            self._expired = False
            self._close()

    def _close(self):
        process, job, reader = self.process, self.job, self.reader
        self.process = self.job = self.reader = self.queue = self.pending = None
        if process is None:
            return
        # Closing the Windows job kills nested PowerShell too. POSIX tests use
        # a private process group for the same descendant-boundary behavior.
        if job is not None:
            job.close()
        pid = getattr(process, "pid", None)
        if os.name != "nt" and process.returncode is None and type(pid) is int and pid > 0:
            try:
                os.killpg(pid, signal.SIGKILL)
            except (ProcessLookupError, PermissionError):
                pass
        if process.returncode is None and process.poll() is None:
            try:
                process.kill()
            except OSError:
                pass
        try:
            process.wait(timeout=2)
        except subprocess.TimeoutExpired:
            # Rare kernel/driver teardown delay: do not spawn another worker
            # or close a pipe underneath its blocking reader. Quarantine this
            # slot until the process is actually gone; the GUI's outer Job is
            # also the final lifetime boundary when the app exits.
            self.process, self.job, self.reader = process, job, reader
            self.quarantined = True
            return
        except OSError:
            pass
        for stream in (process.stdin, process.stdout):
            try:
                stream.close()
            except (OSError, ValueError):
                pass
        if reader is not None:
            reader.join(timeout=2)
        self.quarantined = False

"""Offline regression tests: a failed cfgmgr32 re-read must not drop the native bridge.

The native watcher loop re-reads the Bluetooth PnP snapshot on every 2 s heartbeat.
A single transient cfgmgr32 failure used to end the bridge loop and hand the rest of
the session to the legacy PowerShell watcher. It now keeps the last good snapshot and
retries on the next heartbeat, giving up only after PNP_RETRY_LIMIT failures in a row.
"""
from __future__ import annotations

import io
import json
from pathlib import Path
import queue
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from providers import bluetooth as bt  # noqa: E402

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


class _Child:
    """In-memory pipe stand-in: readline() answers whatever was last written to stdin."""

    def __init__(self):
        self.stdin = io.BytesIO()
        self.stdout = self

    def readline(self):
        raise AssertionError("readline must be patched by the test")

    def poll(self):
        return None


class NativePumpPnpTests(unittest.TestCase):
    def setUp(self):
        self.now = 0
        self.provider = bt.BluetoothProvider()
        self.watcher = bt.BluetoothWatcher(self.provider, lambda _: None)

    def _pump(self, pnp_reader, connected_from=2, stop_after=77):
        child = _Child()
        output = queue.Queue()
        requests = []

        def advance(seconds):
            self.now += seconds
            return self.now > stop_after

        def respond():
            request = json.loads(child.stdin.getvalue().splitlines()[-1])
            self.assertEqual(request["roots"], pnp()["roots"])
            requests.append((self.now, request["allowGatt"]))
            return reply(self.now >= connected_from,
                         65 if request["allowGatt"] else None)

        with patch.object(bt, "_monotonic_now", side_effect=lambda: self.now), \
                patch.object(bt, "_read_pnp_cfgmgr32", side_effect=pnp_reader), \
                patch.object(self.watcher._stop, "wait", side_effect=advance), \
                patch.object(child, "readline", side_effect=respond):
            self.watcher._pump_native(child, output, pnp())
        return requests, list(iter(output.get_nowait, None))

    def test_one_failed_pnp_read_keeps_the_native_bridge_running(self):
        calls = []

        def reader(_root):
            calls.append(self.now)
            return None if len(calls) == 1 else pnp()

        requests, items = self._pump(reader)
        self.assertNotIn(bt._BRIDGE_UNAVAILABLE, items)
        self.assertEqual(calls[0], 2)          # the failed re-read happens on the first heartbeat
        self.assertEqual(calls[-1], 77)        # and the bridge keeps polling until the test stops it
        self.assertEqual(requests[:3], [(0, True), (2, False), (2, True)])
        self.assertEqual([t for t, full in requests if full], [0, 2, 5, 10, 17, 77])
        snapshots = [item for item in items if isinstance(item, (bytes, bytearray))]
        self.assertEqual(len(snapshots), 6)
        self.assertTrue(all(json.loads(line)["props"] == pnp()["props"] for line in snapshots))

    def test_intermittent_pnp_failures_never_drop_the_bridge(self):
        calls = []

        def reader(_root):
            calls.append(self.now)
            return None if len(calls) % 2 else pnp()

        requests, items = self._pump(reader)
        self.assertNotIn(bt._BRIDGE_UNAVAILABLE, items)
        self.assertEqual([t for t, full in requests if full], [0, 2, 5, 10, 17, 77])
        self.assertEqual(len([item for item in items if isinstance(item, (bytes, bytearray))]), 6)

    def test_persistent_pnp_failure_still_yields_to_the_legacy_watcher(self):
        calls = []

        def reader(_root):
            calls.append(self.now)
            return None

        requests, items = self._pump(reader, connected_from=0)
        self.assertEqual(len(calls), bt.PNP_RETRY_LIMIT)
        self.assertEqual(requests, [(0, True), (2, False), (4, False), (6, False), (8, False)])
        # list(iter(get_nowait, None)) consumes the trailing None sentinel (the single
        # snapshot), so the last item seen is the bridge-unavailable signal that makes
        # BluetoothWatcher._run() fall back to the PowerShell watcher.
        self.assertIs(items[-1], bt._BRIDGE_UNAVAILABLE)
        self.assertEqual(len([item for item in items if isinstance(item, (bytes, bytearray))]), 1)


if __name__ == "__main__":
    unittest.main()

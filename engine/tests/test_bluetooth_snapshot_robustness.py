"""Malformed Bluetooth snapshot handling and slow native-bridge cadence.

Both scenarios are offline: no HID/WinRT/PowerShell process is started.
"""
from __future__ import annotations

import json
from pathlib import Path
import queue
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from providers import bluetooth as bt
from test_bluetooth_native_bridge import Child, pnp, reply

MAC = "AABBCCDDEEFF"
ROOT = "BTHLE\\DEV_" + MAC + "\\8&1"


class MalformedSnapshotTests(unittest.TestCase):
    def setUp(self):
        self.provider = bt.BluetoothProvider()

    def test_non_object_json_is_unusable_output_not_an_exception(self):
        for raw in ("null", "[]", "123", '"text"', "true"):
            with self.subTest(raw=raw):
                self.assertIsNone(self.provider.parse(raw))
        self.assertIsNone(self.provider.parse(123))
        self.assertTrue(any("unexpected output shape" in line for line in self.provider.diagnostics()))

    def test_malformed_rows_are_skipped_instead_of_raising(self):
        snapshot = {
            "devs": [
                7,
                "not-a-row",
                {"id": 5, "name": "bad id"},
                {"id": ["unhashable"], "name": "bad id"},
                {"id": ROOT, "name": 42, "status": "OK"},  # non-string name is ignored
            ],
            "props": [
                {"id": ["unhashable"], "key": bt.K_BAT, "data": 55},
                {"id": ROOT, "key": 7, "data": 55},
                {"id": ROOT, "key": bt.K_BAT, "data": 55},
            ],
            "aep": [
                {"addr": 123},
                {"addr": ["unhashable"], "conn": True},
                {"addr": MAC, "conn": True, "le": True, "name": ["bad"], "cls": "bad"},
            ],
            "aep_error": {"nested": "shape"},
        }
        status, = self.provider.parse(json.dumps(snapshot))
        self.assertEqual((status.key, status.name, status.level), ("bt:" + MAC, "Bluetooth device", 55))
        self.assertIn("WinRT unavailable", " ".join(self.provider.diagnostics()))

    def test_non_list_components_do_not_crash_group_devices(self):
        for snapshot in ({"devs": "oops", "props": 1, "aep": "bad"},
                         {"devs": None, "props": None, "aep": None},
                         {"devs": [], "props": [], "aep": []}):
            with self.subTest(snapshot=snapshot):
                self.assertEqual(bt.group_devices(snapshot, [], {}), [])
        self.assertEqual(bt.group_devices(None, [], {}), [])

    def test_valid_snapshot_still_parses(self):
        snapshot = {
            "devs": [{"id": ROOT, "name": "BLE Mouse", "status": "OK"}],
            "props": [{"id": ROOT, "key": bt.K_BAT, "data": 77}],
            "aep": [{"addr": MAC, "conn": True, "le": True, "cls": 0x03C2, "gatt": None}],
            "aep_error": None,
        }
        status, = self.provider.parse(json.dumps(snapshot))
        self.assertEqual((status.name, status.level), ("BLE Mouse", 77))

    def test_speaker_class_and_name_inference(self):
        # Bluetooth SIG Major=4 (Audio/Video), Minor=5/7/10 => speaker; 1/2/6 => headset
        for minor in (5, 7, 10):
            cod = (4 << 8) | (minor << 2)
            self.assertEqual(bt.kind_from_class(cod, False), "speaker")
        for minor in (1, 2, 6):
            cod = (4 << 8) | (minor << 2)
            self.assertEqual(bt.kind_from_class(cod, False), "headset")
        # Name fallback when CoD is missing but audio service UUID is present
        svc = "BTHENUM\\{0000110B-0000-1000-8000-00805F9B34FB}_LOCALMFG&0002\\" + MAC
        for dev_name, expected in (
            ("Living Room Speaker", "speaker"),
            ("桌面蓝牙音箱", "speaker"),
            ("Mini Soundbar", "speaker"),
            ("Speaker Headset Combo", "headset"),
            ("E-3562", "headset"),
        ):
            with self.subTest(dev_name=dev_name):
                snap = {
                    "devs": [{"id": svc, "name": dev_name, "status": "OK"},
                             {"id": "BTHENUM\\DEV_" + MAC + "\\8&1", "name": dev_name, "status": "OK"}],
                    "props": [{"id": "BTHENUM\\DEV_" + MAC + "\\8&1", "key": bt.K_BAT, "data": 80}],
                    "aep": [{"addr": MAC, "conn": True, "le": False, "cls": 0}],
                }
                status, = bt.group_devices(snap, [], {})
                self.assertEqual(status.kind, expected)


class SlowNativeBridgeCadenceTests(unittest.TestCase):
    def test_slow_responses_keep_the_two_second_heartbeat_gap(self):
        provider = bt.BluetoothProvider()
        watcher = bt.BluetoothWatcher(provider, lambda _devices: None)
        child = Child()
        output = queue.Queue()
        state = {"now": 0}
        requests = []

        def advance(seconds):
            state["now"] += seconds
            return state["now"] > 20

        def respond():
            # Every native request blocks the child for 3 s, longer than the 2 s heartbeat.
            request = json.loads(child.stdin.getvalue().splitlines()[-1])
            requests.append((state["now"], request["allowGatt"]))
            state["now"] += 3
            return reply(connected=False, level=65)

        with patch.object(bt, "bt_bridge_path", return_value="MyFinderBtBridge.exe"), \
                patch.object(bt, "_read_pnp_cfgmgr32", return_value=pnp()), \
                patch.object(bt, "_monotonic_now", side_effect=lambda: state["now"]), \
                patch.object(watcher._stop, "wait", side_effect=advance), \
                patch.object(child.stdout, "readline", side_effect=respond):
            watcher._pump_native(child, output, pnp())
        # Start-to-start spacing is the 3 s response plus the 2 s heartbeat rest.
        self.assertEqual([t for t, _allow in requests], [0, 5, 10, 15, 20])
        self.assertEqual([allow for _t, allow in requests], [True, False, False, False, False])


if __name__ == "__main__":
    unittest.main()

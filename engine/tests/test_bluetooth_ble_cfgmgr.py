"""Offline unit tests for Bluetooth cfgmgr32.dll fast path and BLE GATT 0x180F fallback."""
from __future__ import annotations

import json
import os
from pathlib import Path
import subprocess
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from providers import bluetooth as bt


class BluetoothBleGattAndCfgmgrTests(unittest.TestCase):
    def setUp(self):
        # Exercise the legacy branch even after a local Build.ps1 populated outputs/.
        bridge = patch.object(bt, "bt_bridge_path", return_value=None)
        bridge.start()
        self.addCleanup(bridge.stop)

    def test_powershell_timeout_honors_slot_and_ages_cached_readings(self):
        for pnp in (None, {"devs": [], "props": [], "roots": [{}]}):
            provider = bt.BluetoothProvider()
            with self.subTest(pnp=pnp), patch.object(bt.sys, "platform", "win32"), \
                    patch.object(bt, "powershell_path", return_value="powershell.exe"), \
                    patch.object(bt, "_read_pnp_cfgmgr32", return_value=pnp), \
                    patch.object(subprocess, "run", side_effect=subprocess.TimeoutExpired("ps", 11)) as query:
                with self.assertRaisesRegex(RuntimeError, "Bluetooth query failed"):
                    provider.poll()
                sample = bt.DeviceStatus("bt:test", "Mouse", 72, source="bluetooth")
                provider.merge([sample])
                for _ in range(bt.MISS_LIMIT - 1):
                    cached, = provider.poll()
                    self.assertEqual(cached.level, 72)
                    self.assertTrue(cached.cached)
                    self.assertFalse(cached.connection_known)
                with self.assertRaisesRegex(RuntimeError, "Bluetooth query failed"):
                    provider.poll()
                self.assertTrue(all(call.kwargs["timeout"] == 11 for call in query.call_args_list))
                self.assertIn("[Bluetooth] PowerShell query timed out within 11 s; keeping cached devices",
                              provider.diagnostics())

    def test_ble_gatt_fallback_rescues_connected_le_device_missing_pnp_battery(self):
        snap = {
            "devs": [
                {"id": r"BTHLE\DEV_AABBCCDDEEFF\8&1234&0&AABBCCDDEEFF", "name": "BLE Mouse", "status": "OK"},
            ],
            "props": [],
            "aep": [
                {"addr": "AABBCCDDEEFF", "conn": True, "le": True, "err": None, "cls": 0x03C2, "gatt": 73},
            ],
            "aep_error": None,
        }
        diag = []
        last_levels = {}
        out = bt.group_devices(snap, diag, last_levels)
        self.assertEqual(len(out), 1)
        self.assertEqual((out[0].name, out[0].level, out[0].kind, out[0].via), ("BLE Mouse", 73, "mouse", "BLE GATT 0x180F"))
        self.assertFalse(out[0].cached)
        self.assertFalse(out[0].charging_known)
        self.assertEqual(last_levels["AABBCCDDEEFF"], 73)
        self.assertTrue(any("[BLE GATT 0x180F]" in line for line in diag))

        # Subsequent snapshot without GATT reading uses cached last level
        snap2 = {
            "devs": snap["devs"],
            "props": [],
            "aep": [{"addr": "AABBCCDDEEFF", "conn": True, "le": True, "err": None, "cls": 0x03C2, "gatt": None}],
            "aep_error": None,
        }
        out2 = bt.group_devices(snap2, [], last_levels)
        self.assertEqual(len(out2), 1)
        self.assertEqual((out2[0].level, out2[0].cached, out2[0].via), (73, True, ""))

    def test_pnp_battery_takes_precedence_over_gatt_and_disconnected_is_hidden(self):
        snap = {
            "devs": [
                {"id": r"BTHLE\DEV_112233445566\8&1", "name": "Dual Reported", "status": "OK"},
                {"id": r"BTHLE\DEV_665544332211\8&2", "name": "Sleeping BLE", "status": "OK"},
            ],
            "props": [
                {"id": r"BTHLE\DEV_112233445566\8&1", "key": bt.K_BAT, "data": 88},
            ],
            "aep": [
                {"addr": "112233445566", "conn": True, "le": True, "err": None, "cls": 0x03C1, "gatt": 40},
                {"addr": "665544332211", "conn": False, "le": True, "err": None, "cls": 0x03C2, "gatt": 90},
            ],
            "aep_error": None,
        }
        out = bt.group_devices(snap, [], {})
        self.assertEqual(len(out), 1)
        self.assertEqual((out[0].key, out[0].level, out[0].via), ("bt:112233445566", 88, ""))

    def test_invalid_gatt_values_are_rejected(self):
        for bad in (-1, 101, True, False, "50", 12.5):
            snap = {
                "devs": [{"id": r"BTHLE\DEV_AABBCCDDEEFF\8&1", "name": "Bad BLE", "status": "OK"}],
                "props": [],
                "aep": [{"addr": "AABBCCDDEEFF", "conn": True, "le": True, "err": None, "cls": 0x03C2, "gatt": bad}],
            }
            self.assertEqual(bt.group_devices(snap, [], {}), [], f"bad={bad!r}")

    def test_decode_devprop_byte_boolean_and_utf16_string(self):
        self.assertEqual(bt._decode_devprop(bt._DEVPROP_TYPE_BYTE, bytes([87])), 87)
        self.assertIs(bt._decode_devprop(bt._DEVPROP_TYPE_BOOLEAN, bytes([0xFF])), True)
        self.assertIs(bt._decode_devprop(bt._DEVPROP_TYPE_BOOLEAN, bytes([0x00])), False)
        self.assertEqual(bt._decode_devprop(bt._DEVPROP_TYPE_STRING, "MX Master\x00".encode("utf-16-le")), "MX Master")
        self.assertIsNone(bt._decode_devprop(999, b"\x01"))

    def test_query_cfgmgr32_skips_powershell_when_no_bt_devices(self):
        provider = bt.BluetoothProvider()
        empty_pnp = {"devs": [], "props": [], "roots": []}
        with patch.dict(os.environ, {"SystemRoot": r"C:\Windows"}, clear=True), \
             patch.object(bt, "_read_pnp_cfgmgr32", return_value=empty_pnp), \
             patch("providers.bluetooth.subprocess.run") as run_mock:
            raw = provider._query()
        run_mock.assert_not_called()
        data = json.loads(raw)
        self.assertEqual(data["devs"], [])
        self.assertEqual(data["aep"], [])

    def test_query_cfgmgr32_uses_slim_winrt_only_and_merges_aep(self):
        provider = bt.BluetoothProvider()
        pnp = {
            "devs": [{"id": r"BTHLE\DEV_AABBCCDDEEFF\8&1", "name": "BLE Mouse", "status": "OK"}],
            "props": [],
            "roots": [{"le": True, "mac": "AABBCCDDEEFF", "hasBat": False}],
        }
        winrt_stdout = json.dumps({
            "aep": [{"addr": "AABBCCDDEEFF", "conn": True, "le": True, "err": None, "cls": 0x03C2, "gatt": 64}],
            "aep_error": None,
        }).encode("utf-8")
        proc = subprocess.CompletedProcess([], 0, stdout=winrt_stdout, stderr=b"")
        with patch.dict(os.environ, {"SystemRoot": r"C:\Windows"}, clear=True), \
             patch.object(bt, "_read_pnp_cfgmgr32", return_value=pnp), \
             patch("providers.bluetooth.subprocess.run", return_value=proc) as run_mock:
            raw = provider._query()
        run_mock.assert_called_once()
        cmd = run_mock.call_args[0][0]
        self.assertIn(bt.PS_WINRT_ONLY, cmd)
        self.assertNotIn("Get-PnpDevice", bt.PS_WINRT_ONLY)
        env = run_mock.call_args[1]["env"]
        self.assertEqual(json.loads(env["MYFINDER_BT_ROOTS"]), pnp["roots"])
        merged = json.loads(raw)
        out = bt.group_devices(merged, [], {})
        self.assertEqual(len(out), 1)
        self.assertEqual((out[0].level, out[0].via), (64, "BLE GATT 0x180F"))

    def test_watcher_heartbeat_disables_gatt_while_snapshot_enables_it(self):
        self.assertIn("Get-BtConn $roots $false", bt.WATCH_SCRIPT)
        self.assertIn("Get-BtConn $roots $true", bt.PS_COMMON)
        self.assertIn("if ($allowGatt -and $r.le -and $conn -and (-not $r.hasBat))", bt.PS_WINRT_COMMON)
        self.assertIn("GattServiceUuids]::Battery", bt.PS_WINRT_COMMON)
        self.assertIn("GattCharacteristicUuids]::BatteryLevel", bt.PS_WINRT_COMMON)
        self.assertIn("BluetoothCacheMode]::Uncached", bt.PS_WINRT_COMMON)
        self.assertIn("BluetoothCacheMode]::Cached", bt.PS_WINRT_COMMON)

    def test_watcher_stop_during_popen_terminates_and_closes_stdout(self):
        class FakeStdout:
            def __init__(self):
                self.closed = False

            def __iter__(self):
                return iter(())

            def close(self):
                self.closed = True

        class FakeProc:
            def __init__(self):
                self.stdout = FakeStdout()
                self.returncode = None
                self.terminated = 0
                self.waits = []

            def poll(self):
                return self.returncode

            def terminate(self):
                self.terminated += 1
                self.returncode = -15

            def wait(self, timeout=None):
                self.waits.append(timeout)
                self.returncode = -15
                return self.returncode

        proc = FakeProc()
        watcher = bt.BluetoothWatcher(bt.BluetoothProvider(), lambda _: None)

        def fake_popen(*args, **kwargs):
            watcher.stop()  # simulate concurrent stop() before _proc assignment
            return proc

        with patch.dict(os.environ, {"SystemRoot": r"C:\Windows"}, clear=True), \
             patch("providers.bluetooth.subprocess.Popen", side_effect=fake_popen):
            watcher._run()
        self.assertEqual(proc.terminated, 1)
        self.assertTrue(proc.stdout.closed)
        self.assertEqual(proc.waits, [3.0])
        self.assertIsNone(watcher._proc)

    def test_watcher_close_proc_kills_hung_child_on_wait_timeout(self):
        class StubbornProc:
            def __init__(self):
                self.stdout = unittest.mock.MagicMock()
                self.killed = 0
                self.waits = []

            def poll(self):
                return None

            def terminate(self):
                pass

            def kill(self):
                self.killed += 1

            def wait(self, timeout=None):
                self.waits.append(timeout)
                if len(self.waits) == 1:
                    raise subprocess.TimeoutExpired(cmd="ps", timeout=timeout)
                return -9

        proc = StubbornProc()
        bt.BluetoothWatcher._close_proc(proc, force_terminate=True)
        self.assertEqual(proc.killed, 1)
        self.assertEqual(proc.waits, [3.0, 2.0])
        proc.stdout.close.assert_called_once()

    def test_watcher_uses_monotonic_clock_for_quick_failure_detection(self):
        class ShortLivedProc:
            def __init__(self):
                self.stdout = [b'{"devs":[],"props":[],"aep":[]}\n']
                self.returncode = 0

            def poll(self):
                return 0

            def wait(self, timeout=None):
                return 0

        mono_vals = iter([100.0, 100.0, 101.0, 200.0, 200.0, 200.0, 201.0, 300.0, 300.0, 300.0, 301.0, 400.0])
        wall_vals = iter([5000.0, 1000.0, 5000.0, 1000.0, 5000.0, 1000.0])
        spawned = [0]
        watcher = bt.BluetoothWatcher(bt.BluetoothProvider(), lambda _: None)

        def fake_popen(*args, **kwargs):
            spawned[0] += 1
            if spawned[0] > 3:
                watcher.stop()
                raise OSError("stop")
            return ShortLivedProc()

        with patch.dict(os.environ, {"SystemRoot": r"C:\Windows"}, clear=True), \
             patch("providers.bluetooth.subprocess.Popen", side_effect=fake_popen), \
             patch("providers.bluetooth.time.monotonic", side_effect=lambda: next(mono_vals, 500.0)), \
             patch("providers.bluetooth.time.time", side_effect=lambda: next(wall_vals, 0.0)), \
             patch.object(watcher._stop, "wait", side_effect=lambda s=None: watcher._stop.set() if spawned[0] >= 3 else False):
            watcher._run()
        # Because monotonic elapsed was 100s (>= 30s) on every exit, quick_failures stays 0 and watcher.failed stays False!
        self.assertFalse(watcher.failed)
        self.assertEqual(spawned[0], 3)

    def test_cfgmgr32_pnp_battery_survives_winrt_timeout_exit_or_bad_json(self):
        # #3959: When BLE mouse sleeps and WinRT times out / fails / returns bad JSON,
        # cfgmgr32 already returned live DEVPKEY_Bluetooth_Battery + PnP link flag.
        pnp = {
            "devs": [
                {"id": r"BTHLE\DEV_CA503713C48F\8&24A803D0&0&CA503713C48F", "name": "UGREEN BLE Mouse", "status": "OK"},
            ],
            "props": [
                {"id": r"BTHLE\DEV_CA503713C48F\8&24A803D0&0&CA503713C48F", "key": bt.K_BAT, "data": 100},
                {"id": r"BTHLE\DEV_CA503713C48F\8&24A803D0&0&CA503713C48F", "key": bt.K_CONN, "data": True},
            ],
            "roots": [{"le": True, "mac": "CA503713C48F", "hasBat": True}],
        }
        cases = [
            ("timeout", {"side_effect": subprocess.TimeoutExpired("ps", 11)}, "winrt_timeout"),
            ("exit_1", {"return_value": subprocess.CompletedProcess([], 1, stdout=b"", stderr=b"boom")}, "winrt_exit_1"),
            ("bad_json", {"return_value": subprocess.CompletedProcess([], 0, stdout=b"{bad", stderr=b"")}, "winrt_invalid_json"),
            ("empty", {"return_value": subprocess.CompletedProcess([], 0, stdout=b"", stderr=b"")}, "winrt_empty_output"),
        ]
        for label, run_kwargs, expected_reason in cases:
            provider = bt.BluetoothProvider()
            with self.subTest(case=label), patch.object(bt.sys, "platform", "win32"), \
                    patch.object(bt, "powershell_path", return_value="powershell.exe"), \
                    patch.object(bt, "_read_pnp_cfgmgr32", return_value=pnp), \
                    patch.object(subprocess, "run", **run_kwargs):
                statuses = provider.poll()
            self.assertEqual(len(statuses), 1)
            st = statuses[0]
            self.assertEqual((st.key, st.name, st.level, st.online, st.cached), ("bt:CA503713C48F", "UGREEN BLE Mouse", 100, True, False))
            self.assertTrue(any(expected_reason in line for line in provider.diagnostics()))


if __name__ == "__main__":
    unittest.main()

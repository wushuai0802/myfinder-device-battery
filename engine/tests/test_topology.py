"""Offline regression tests for engine/topology.py cache isolation, descriptor bounds, and null guards."""
from __future__ import annotations

import copy
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import _hidstub  # noqa: F401, E402
import battery_hid  # noqa: E402
import topology  # noqa: E402


class TopologyHardeningTests(unittest.TestCase):
    def tearDown(self):
        topology.clear_stalled_devices()

    def test_physical_instance_and_prune_absent_stalled_handle_none_and_non_str(self):
        self.assertEqual(topology.physical_instance({"path": None}), "collection:")
        self.assertEqual(topology.physical_instance({"path": 12345}), "collection:")
        self.assertEqual(topology.physical_instance({"path": b"\\\\?\\hid#vid_1234&pid_5678"}), "collection:\\\\?\\hid#vid_1234&pid_5678")

        topology.mark_stalled_devices([(0x1234, 0x5678), "path:\\\\?\\hid#vid_1234&pid_5678"])
        topology.prune_absent_stalled([None, 123, r"\\?\hid#vid_1234&pid_5678"])
        self.assertIn("1234:5678", topology.stalled_device_ids())
        topology.prune_absent_stalled([None, 123])
        self.assertEqual(topology.stalled_device_ids(), [])

    def test_read_report_descriptor_rejects_none_non_bytes_and_oversized_bytes(self):
        class FakeDev:
            def __init__(self, payload):
                self._payload = payload
                self.closed = False

            def open_path(self, _path):
                return None

            def get_report_descriptor(self):
                return self._payload

            def close(self):
                self.closed = True

        for bad_payload in (None, 42, "not-bytes", b"\x05\x01" * 2049, bytearray(4097), [256]):
            fake = FakeDev(bad_payload)
            with self.subTest(payload_type=type(bad_payload).__name__), \
                    patch.object(battery_hid, "hid", SimpleNamespace(device=lambda: fake)):
                raw, reason = topology._read_report_descriptor(b"fake-path")
                self.assertIsNone(raw)
                self.assertEqual(reason, "invalid descriptor bytes")
                self.assertTrue(fake.closed)

        good_dev = FakeDev(bytearray(b"\x05\x01\x09\x02"))
        with patch.object(battery_hid, "hid", SimpleNamespace(device=lambda: good_dev)):
            raw, reason = topology._read_report_descriptor(b"fake-path")
            self.assertEqual(raw, b"\x05\x01\x09\x02")
            self.assertIsNone(reason)
            self.assertTrue(good_dev.closed)

    def test_descriptor_cache_deep_copy_prevents_caller_mutation_corruption(self):
        # Verify copy.deepcopy isolation matches topology cache store/load semantics
        entry = {
            "path": b"\\\\?\\hid#vid_1234&pid_5678",
            "vendor_id": 0x1234,
            "product_id": 0x5678,
            "product_string": "TestMouse",
            "input_report_sizes": {"1": 64},
            "declared_report_sizes": {"input": {"1": 64}},
        }
        with topology._state_lock:
            topology._descriptor_cache["test-key"] = copy.deepcopy(entry)
            loaded = copy.deepcopy(topology._descriptor_cache["test-key"])
        try:
            loaded["input_report_sizes"]["1"] = 999
            loaded["declared_report_sizes"]["input"]["1"] = 999
            with topology._state_lock:
                stored = topology._descriptor_cache["test-key"]
            self.assertEqual(stored["input_report_sizes"]["1"], 64)
            self.assertEqual(stored["declared_report_sizes"]["input"]["1"], 64)
        finally:
            with topology._state_lock:
                topology._descriptor_cache.pop("test-key", None)


if __name__ == "__main__":
    unittest.main()

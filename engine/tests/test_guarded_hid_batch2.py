"""Unit tests verifying guarded HID handle creation for Batch 2 migrated providers.

Covers `families`, `leobog_gm3`, `delux`, and `hyperx_cloud_flight` direct opens
routing through `hid_guard.open_device(...)` with strict path scoping and active
Tier-0 write validators.
"""
from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import hid_guard
from providers import delux, families as families_mod, hyperx_cloud_flight, leobog_gm3


class _RecordingDevice:
    def __init__(self, *, reads=(), features=()):
        self._reads = list(reads)
        self._features = list(features)
        self.opened = []
        self.writes = []
        self.feature_writes = []
        self.closed = 0

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def read(self, length, timeout_ms=0):
        return self._reads.pop(0) if self._reads else []

    def send_feature_report(self, data):
        self.feature_writes.append(bytes(data))
        return len(data)

    def get_feature_report(self, report_id, length):
        return self._features.pop(0) if self._features else []

    def close(self):
        self.closed += 1


class GuardedHidBatch2Tests(unittest.TestCase):
    def test_leobog_gm3_opens_guarded_handle_with_active_feature_validator(self):
        raw = _RecordingDevice()
        captured = []
        real_open = hid_guard.open_device

        def spy_open(provider=None, **kwargs):
            dev = real_open(provider, **kwargs)
            captured.append((provider, kwargs, dev))
            return dev

        info = {
            "vendor_id": 0x258A,
            "product_id": 0x0138,
            "interface_number": 1,
            "usage_page": 0xFF02,
            "usage": 0x0002,
            "product_string": "Gaming MS",
            "physical_id": r"pnp:usb\vid_258a&pid_0138\unit1",
            "path": rb"\\?\hid#vid_258a&pid_0138&mi_01&col07#unit1",
            "feature_report_length": 520,
            "feature_report_sizes": {"9": 520},
        }
        with patch.object(leobog_gm3.hid, "device", return_value=raw), \
                patch.object(leobog_gm3.hid_guard, "open_device", side_effect=spy_open), \
                patch.object(leobog_gm3.hidlist, "enumerate", return_value=[info]), \
                patch.object(leobog_gm3.time, "sleep"):
            leobog_gm3.LeobogGm3Provider().poll()

        self.assertEqual(len(captured), 1)
        provider_name, kwargs, guarded = captured[0]
        self.assertEqual(provider_name, "leobog_gm3")
        self.assertEqual(kwargs.get("allowed_paths"), (info["path"],))
        self.assertIsInstance(guarded, hid_guard.GuardedHidDevice)
        # Active validator must hard-block 0x04 settings writes and out-of-scope paths.
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            guarded.send_feature_report([0x09, 0x00, 0x04] + [0] * 517)
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            guarded.open_path(rb"\\?\hid#vid_258a&pid_0138&mi_01&col07#other")
        self.assertEqual(raw.closed, 1)

    def test_delux_and_hyperx_cloud_flight_route_through_guarded_open_device(self):
        delux_info = {
            "vendor_id": 0x3554,
            "product_id": 0xFB26,
            "usage_page": 0xFF02,
            "usage": 0x0002,
            "path": b"mock-delux-path",
            "physical_id": r"pnp:usb\vid_3554&pid_fb26\u1",
            "input_report_length": 17,
            "output_report_length": 17,
            "input_report_sizes": {"8": 17},
            "output_report_sizes": {"8": 17},
        }
        raw_delux = _RecordingDevice()
        delux_calls = []
        real_open = hid_guard.open_device

        def spy_delux(provider=None, **kwargs):
            dev = real_open(provider, **kwargs)
            delux_calls.append((provider, kwargs, dev))
            return dev

        with patch.object(delux.hid, "device", return_value=raw_delux), \
                patch.object(delux.hid_guard, "open_device", side_effect=spy_delux), \
                patch.object(delux.hidlist, "enumerate", return_value=[delux_info]):
            delux.DeluxProvider().poll()

        self.assertEqual(len(delux_calls), 1)
        self.assertEqual(delux_calls[0][0], "delux")
        self.assertEqual(delux_calls[0][1].get("allowed_paths"), (delux_info["path"],))
        self.assertIsInstance(delux_calls[0][2], hid_guard.GuardedHidDevice)
        self.assertEqual(raw_delux.closed, 1)

        cf_info = {
            "vendor_id": 0x0951,
            "product_id": 0x1723,
            "usage_page": 0xFF90,
            "usage": 0x0303,
            "path": b"mock-cf-path",
            "physical_id": r"pnp:usb\vid_0951&pid_1723\u1",
            "input_report_length": 20,
            "output_report_length": 20,
            "input_report_sizes": {"33": 20},
            "output_report_sizes": {"33": 20},
        }
        raw_cf = _RecordingDevice()
        cf_calls = []

        def spy_cf(provider=None, **kwargs):
            dev = real_open(provider, **kwargs)
            cf_calls.append((provider, kwargs, dev))
            return dev

        with patch.object(hyperx_cloud_flight.hid, "device", return_value=raw_cf), \
                patch.object(hyperx_cloud_flight.hid_guard, "open_device", side_effect=spy_cf), \
                patch.object(hyperx_cloud_flight.hidlist, "enumerate", return_value=[cf_info]):
            hyperx_cloud_flight.HyperXCloudFlightProvider().poll()

        self.assertEqual(len(cf_calls), 1)
        self.assertEqual(cf_calls[0][0], "hyperx_cloud_flight")
        self.assertEqual(cf_calls[0][1].get("allowed_paths"), (cf_info["path"],))
        self.assertIsInstance(cf_calls[0][2], hid_guard.GuardedHidDevice)
        self.assertEqual(raw_cf.closed, 1)

    def test_families_poll_and_set_device_dpi_use_guarded_open_device(self):
        row = {
            "vendor_id": 0x36F9,
            "product_id": 0xF016,
            "product_string": "XIBERIA K03S",
            "usage_page": 0xFF90,
            "usage": 0x0001,
            "path": b"xiberia-ff90-guarded",
            "physical_id": r"pnp:usb\vid_36f9&pid_f016\rx",
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"85": 64},
            "output_report_sizes": {"85": 64},
        }
        raw = _RecordingDevice(reads=[list(bytes.fromhex("55 65 00 42").ljust(64, b"\0"))])
        calls = []
        real_open = hid_guard.open_device

        def spy(provider=None, **kwargs):
            dev = real_open(provider, **kwargs)
            calls.append((provider, kwargs, dev))
            return dev

        provider = families_mod.FamiliesProvider(running=lambda names: False)
        with patch.object(families_mod.hid, "device", return_value=raw), \
                patch.object(families_mod.hid_guard, "open_device", side_effect=spy), \
                patch.object(families_mod.hidlist, "enumerate",
                             side_effect=lambda vid=0: [row] if vid == 0x36F9 else []):
            statuses = provider.poll()

        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 0x42)
        self.assertEqual(len(calls), 1)
        self.assertEqual(calls[0][0], "families")
        self.assertEqual(calls[0][1].get("allowed_paths"), (row["path"],))
        self.assertFalse(calls[0][1].get("allow_dpi_write", False))
        self.assertIsInstance(calls[0][2], hid_guard.GuardedHidDevice)
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            calls[0][2].open_path(b"unrelated-path")

        # Verify set_device_dpi passes allow_dpi_write=True and exact single path.
        dpi_calls = []

        def spy_dpi(provider=None, **kwargs):
            dev = real_open(provider, **kwargs)
            dpi_calls.append((provider, kwargs, dev))
            return dev

        fake_family = next(
            fam for fam in families_mod.families.builtin_families().values()
            if families_mod.dpi_framework.adapter_for(fam) is not None
        )
        sample_dev = fake_family.devices[0]
        target_info = {
            "vendor_id": sample_dev.vendor_id,
            "product_id": sample_dev.product_id,
            "product_string": sample_dev.product_string or sample_dev.name,
            "usage_page": fake_family.collections[0][0],
            "usage": fake_family.collections[0][1],
            "path": b"dpi-mouse-path",
            "physical_id": f"pnp:usb\\vid_{sample_dev.vendor_id:04x}&pid_{sample_dev.product_id:04x}\\m1",
        }
        target = dict(families_mod.dpi_framework.identity(target_info), family=fake_family.id)
        raw_dpi = _RecordingDevice()
        with patch.object(families_mod.hid, "device", return_value=raw_dpi), \
                patch.object(families_mod.hid_guard, "open_device", side_effect=spy_dpi), \
                patch.object(families_mod.families, "proven", return_value=True), \
                patch.object(families_mod.dpi_framework, "select",
                             return_value={"dpi": None, "success": True, "outcomeUnknown": False, "confirmedDpi": 1600}):
            res = families_mod.set_device_dpi(
                [target_info], target, 1600, 800, "tok", running=lambda names: False,
            )

        self.assertTrue(res["success"])
        self.assertEqual(len(dpi_calls), 1)
        self.assertEqual(dpi_calls[0][0], "families")
        self.assertEqual(dpi_calls[0][1].get("allowed_paths"), (target_info["path"],))
        self.assertTrue(dpi_calls[0][1].get("allow_dpi_write"))
        self.assertEqual(raw_dpi.closed, 1)


if __name__ == "__main__":
    unittest.main()

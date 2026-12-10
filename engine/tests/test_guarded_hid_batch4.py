"""Regression tests verifying the final 10 providers route through hid_guard.open_device().

Covers all 10 remaining providers migrated from raw hid.device() to hid_guard.open_device():
  asus, blackshark_hyperspeed, gwolves, lamzu, mchose, mchose_headset,
  pulsar, rapoo_vt9, razer_v4, wlmouse.
"""
from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import hid_guard
from providers import (
    asus,
    blackshark_hyperspeed,
    gwolves,
    lamzu,
    mchose,
    mchose_headset,
    pulsar,
    rapoo_vt9,
    razer_v4,
    wlmouse,
)


class _RecordingDevice:
    def __init__(self):
        self.opened = []
        self.writes = []
        self.closed = 0

    def open_path(self, path):
        self.opened.append(path)

    def set_nonblocking(self, flag):
        pass

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def send_feature_report(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def get_feature_report(self, rid, length):
        return []

    def read(self, length, timeout_ms=0):
        return []

    def close(self):
        self.closed += 1


class GuardedHidBatch4Tests(unittest.TestCase):
    def _make_spy(self, captured):
        real_open = hid_guard.open_device

        def spy_open(provider=None, **kwargs):
            dev = real_open(provider, **kwargs)
            captured.append((provider, kwargs, dev))
            return dev

        return spy_open

    def test_rapoo_vt9_is_strictly_read_only_and_scoped(self):
        raw = _RecordingDevice()
        captured = []
        info = {
            "path": b"p-vt9",
            "feature_report_sizes": {str(rapoo_vt9.FEATURE_ID): 32},
            "feature_report_length": 32,
        }
        with patch.object(rapoo_vt9.hid, "device", return_value=raw), \
                patch.object(rapoo_vt9.hid_guard, "open_device", side_effect=self._make_spy(captured)):
            rapoo_vt9.RapooVT9Provider()._read_feature(info)
        self.assertEqual(len(captured), 1)
        self.assertEqual(captured[0][0], "rapoo_vt9")
        self.assertEqual(captured[0][1].get("allowed_paths"), (b"p-vt9",))
        dev = captured[0][2]
        self.assertIsInstance(dev, hid_guard.GuardedHidDevice)
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            dev.write(b"\x00\x01")
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            dev.send_feature_report(b"\x00\x01")
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            dev.open_path(b"p-other")
        self.assertEqual(raw.closed, 1)

    def test_blackshark_hyperspeed_and_razer_v4_bind_razer_policy(self):
        raw_bs = _RecordingDevice()
        cap_bs = []
        with patch.object(blackshark_hyperspeed.hid, "device", return_value=raw_bs), \
                patch.object(blackshark_hyperspeed.hid_guard, "open_device", side_effect=self._make_spy(cap_bs)):
            dev = blackshark_hyperspeed._reader_factory(b"p-bs")
            dev.open_path(b"p-bs")
            dev.close()
        self.assertEqual(len(cap_bs), 1)
        self.assertEqual(cap_bs[0][0], "razer")
        self.assertEqual(cap_bs[0][1].get("allowed_paths"), (b"p-bs",))
        self.assertIsInstance(cap_bs[0][2], hid_guard.GuardedHidDevice)
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            cap_bs[0][2].open_path(b"p-other")

        raw_v4 = _RecordingDevice()
        cap_v4 = []
        info = {
            "vendor_id": 0x1532,
            "product_id": next(iter(razer_v4.PIDS)),
            "interface_number": 3,
            "usage_page": 0x000C,
            "usage": 0x0001,
            "feature_report_length": 91,
            "feature_report_sizes": {"0": 91},
            "physical_id": f"pnp:usb\\vid_1532&pid_{next(iter(razer_v4.PIDS)):04x}\\5&test",
            "path": f"\\\\?\\hid#vid_1532&pid_{next(iter(razer_v4.PIDS)):04x}&mi_03#8&test#{{x}}".encode(),
        }
        with patch.object(razer_v4.hid, "device", return_value=raw_v4), \
                patch.object(razer_v4.hid_guard, "open_device", side_effect=self._make_spy(cap_v4)), \
                patch.object(razer_v4.time, "sleep"):
            razer_v4.poll_devices([info], lambda *a: bytes(90))
        self.assertEqual(len(cap_v4), 1)
        self.assertEqual(cap_v4[0][0], "razer")
        self.assertEqual(cap_v4[0][1].get("allowed_paths"), (info["path"],))
        self.assertIsInstance(cap_v4[0][2], hid_guard.GuardedHidDevice)
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            cap_v4[0][2].open_path(b"p-other")
        self.assertEqual(raw_v4.closed, 1)

    def test_peripheral_and_headset_providers_scope_open_path(self):
        cases = (
            ("asus", asus, lambda: asus.AsusProvider()._read(b"p-asus", asus.PERCENT), b"p-asus"),
            ("gwolves", gwolves, lambda: gwolves.GWolvesProvider()._read(b"p-gw", 0x0000), b"p-gw"),
            ("lamzu", lamzu, lambda: lamzu.LamzuProvider()._read(b"p-lz"), b"p-lz"),
            ("mchose", mchose, lambda: mchose.MchoseProvider()._read_collection(b"p-mc"), b"p-mc"),
            ("mchose_headset", mchose_headset, lambda: mchose_headset.MchoseHeadsetProvider()._query(b"p-mh"), b"p-mh"),
            ("pulsar", pulsar, lambda: pulsar.PulsarProvider()._query(b"p-pl"), b"p-pl"),
            ("wlmouse", wlmouse, lambda: wlmouse.WLmouseProvider()._read_feature(b"p-wl"), b"p-wl"),
        )
        for expected_name, mod, invoke, path in cases:
            with self.subTest(provider=expected_name):
                raw = _RecordingDevice()
                captured = []
                with patch.object(mod.hid, "device", return_value=raw), \
                        patch.object(mod.hid_guard, "open_device", side_effect=self._make_spy(captured)), \
                        patch.object(mod.time, "sleep"):
                    invoke()
                self.assertEqual(len(captured), 1)
                self.assertEqual(captured[0][0], expected_name)
                self.assertEqual(captured[0][1].get("allowed_paths"), (path,))
                self.assertIsInstance(captured[0][2], hid_guard.GuardedHidDevice)
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    captured[0][2].open_path(b"p-other")
                if expected_name == "mchose":
                    with self.assertRaises(hid_guard.HidWriteBlockedError):
                        captured[0][2].send_feature_report(bytes([0x11, 0x0B ^ 0xFF] + [0xFF] * 19))
                    with self.assertRaises(hid_guard.HidWriteBlockedError):
                        captured[0][2].send_feature_report(bytes([0x12, 0x57 ^ 0xFF] + [0xFF] * 63))
                self.assertEqual(raw.closed, 1)


if __name__ == "__main__":
    unittest.main()

"""Regression tests verifying headset providers route through hid_guard.open_device().

In particular verifies:
1. `hyperx_flight_s` activates its built-in Tier-0 write validator blocking
   non-0x02 FF13 commands (e.g. 0x18/0x19) even when invoked directly.
2. `blackshark.PASession` scopes under the registered `razer` provider (so
   legitimate writes are allowed within the scoped path while out-of-scope
   paths and raw open(vid, pid) are hard-blocked).
3. Representative headset providers (`barracuda`, `corsair`, `steelseries`,
   `astro`, `sony_inzone`, `ikf_headset`) open strictly path-scoped
   `GuardedHidDevice` handles.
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
    astro,
    barracuda,
    blackshark,
    corsair,
    hyperx_flight_s,
    ikf_headset,
    sony_inzone,
    steelseries,
)


class _RecordingDevice:
    def __init__(self, reads=()):
        self._reads = list(reads)
        self.opened = []
        self.writes = []
        self.closed = 0

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def read(self, length, timeout_ms=0):
        return self._reads.pop(0) if self._reads else []

    def close(self):
        self.closed += 1


class GuardedHidHeadsetTests(unittest.TestCase):
    def _make_spy(self, captured):
        real_open = hid_guard.open_device

        def spy_open(provider=None, **kwargs):
            dev = real_open(provider, **kwargs)
            captured.append((provider, kwargs, dev))
            return dev

        return spy_open

    def test_hyperx_flight_s_activates_tier0_write_validator(self):
        path = rb"\\?\hid#vid_0951&pid_1718&mi_03#unit1"
        info = {
            "vendor_id": 0x0951,
            "product_id": 0x1718,
            "usage_page": 0xFF13,
            "usage": 0x0001,
            "interface_number": 3,
            "path": path,
            "physical_id": r"pnp:usb\vid_0951&pid_1718\unit1",
            "output_report_length": 62,
            "output_report_sizes": {"6": 62},
            "input_report_length": 64,
            "input_report_sizes": {"11": 64},
        }
        reply = [0x0B, 0x00, 0xBB, 0x02, 0x00, 0x00, 0x00, 81] + [0] * 56
        raw = _RecordingDevice(reads=[reply])
        captured = []
        with patch.object(hyperx_flight_s.hid, "device", return_value=raw), \
                patch.object(hyperx_flight_s.hid_guard, "open_device", side_effect=self._make_spy(captured)), \
                patch.object(hyperx_flight_s.hidlist, "enumerate", side_effect=lambda vid=0: [info] if vid == 0x0951 else []):
            cards = hyperx_flight_s.HyperXFlightSProvider().poll()
        self.assertEqual(len(cards), 1)
        self.assertEqual(cards[0].level, 81)
        self.assertEqual(len(captured), 1)
        provider_name, kwargs, guarded = captured[0]
        self.assertEqual(provider_name, "hyperx_flight_s")
        self.assertEqual(kwargs.get("allowed_paths"), (path,))
        self.assertIsInstance(guarded, hid_guard.GuardedHidDevice)
        # Non-battery FF13 command 0x18 must be hard-blocked by _hyperx_flight_s_write_validator.
        bad_cmd = bytearray(62)
        bad_cmd[0] = 0x06
        bad_cmd[14] = 0xBB
        bad_cmd[15] = 0x18
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            guarded.write(bytes(bad_cmd))
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            guarded.open_path(rb"\\?\hid#vid_0951&pid_1718#other")
        self.assertEqual(raw.closed, 1)

    def test_blackshark_session_uses_registered_razer_policy(self):
        path = rb"\\?\hid#vid_1532&pid_0528#unit1"
        raw = _RecordingDevice()
        captured = []
        with patch.object(blackshark.hid, "device", return_value=raw), \
                patch.object(blackshark.hid_guard, "open_device", side_effect=self._make_spy(captured)):
            sess = blackshark.PASession(path, [])
            try:
                self.assertIsInstance(sess.dev, hid_guard.GuardedHidDevice)
                # A scoped path alone is not permission to send an arbitrary frame.
                sess.dev.write(blackshark.frame_query(blackshark.CMD_BATTERY))
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    sess.dev.write(b"\x00\x01")
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    sess.dev.open_path(rb"\\?\hid#vid_1532&pid_0528#other")
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    sess.dev.open(0x1532, 0x0528)
            finally:
                sess.close()
        self.assertEqual(captured[0][0], "razer")
        self.assertEqual(captured[0][1].get("allowed_paths"), (path,))
        self.assertEqual(raw.closed, 1)

    def test_barracuda_session_uses_guarded_handle(self):
        path = rb"\\?\hid#vid_1532&pid_053a#unit1"
        raw = _RecordingDevice()
        captured = []
        with patch.object(barracuda.hid, "device", return_value=raw), \
                patch.object(barracuda.hid_guard, "open_device", side_effect=self._make_spy(captured)):
            sess = barracuda.Session(path, [])
            try:
                self.assertIsInstance(sess.dev, hid_guard.GuardedHidDevice)
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    sess.dev.open_path(rb"\\?\hid#vid_1532&pid_053a#other")
            finally:
                sess.close()
        self.assertEqual(captured[0][0], "barracuda")
        self.assertEqual(captured[0][1].get("allowed_paths"), (path,))
        self.assertEqual(raw.closed, 1)

    def test_corsair_steelseries_astro_ikf_sony_inzone_scope_open_path(self):
        cases = (
            ("corsair", corsair, lambda: corsair.CorsairProvider()._query(b"p-corsair"), b"p-corsair"),
            ("steelseries", steelseries, lambda: steelseries.SteelSeriesProvider()._read(b"p-ss"), b"p-ss"),
            ("astro", astro, lambda: astro.AstroProvider()._query(b"p-astro", 0x01, 0x00), b"p-astro"),
            ("ikf_headset", ikf_headset, lambda: ikf_headset.IkfHeadsetProvider()._read(b"p-ikf", 64), b"p-ikf"),
        )
        for expected_name, mod, invoke, path in cases:
            with self.subTest(provider=expected_name):
                raw = _RecordingDevice()
                captured = []
                with patch.object(mod.hid, "device", return_value=raw), \
                        patch.object(mod.hid_guard, "open_device", side_effect=self._make_spy(captured)):
                    invoke()
                self.assertEqual(len(captured), 1)
                self.assertEqual(captured[0][0], expected_name)
                self.assertEqual(captured[0][1].get("allowed_paths"), (path,))
                self.assertIsInstance(captured[0][2], hid_guard.GuardedHidDevice)
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    captured[0][2].open_path(b"p-other")
                self.assertEqual(raw.closed, 1)

        # Verify sony_inzone via poll()
        s_path = b"p-inzone"
        s_info = {
            "vendor_id": sony_inzone.VID,
            "product_id": 0x0EBF,
            "physical_id": "usb:sony-one",
            "path": s_path,
            "interface_number": 5,
            "usage_page": 0xFF04,
            "usage": 1,
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"2": 64},
            "output_report_sizes": {"2": 64},
        }
        raw = _RecordingDevice()
        captured = []
        with patch.object(sony_inzone.hid, "device", return_value=raw), \
                patch.object(sony_inzone.hid_guard, "open_device", side_effect=self._make_spy(captured)), \
                patch.object(sony_inzone.hidlist, "enumerate", return_value=[s_info]):
            sony_inzone.SonyInzoneProvider().poll()
        self.assertEqual(captured[0][0], "sony_inzone")
        self.assertEqual(captured[0][1].get("allowed_paths"), (s_path,))
        self.assertIsInstance(captured[0][2], hid_guard.GuardedHidDevice)
        self.assertEqual(raw.closed, 1)


if __name__ == "__main__":
    unittest.main()

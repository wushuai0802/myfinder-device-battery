"""Regression tests verifying passive read-only providers route through hid_guard.open_device().

Covers the 7 migrated passive providers:
  eweadn_x23, fa6x_passive, inphic, jbl, rainyrt, rapoo, sony_gamepad.

Every direct open must yield a read-only GuardedHidDevice scoped strictly to
the chosen collection path so write(), send_feature_report(), raw open(), and
out-of-scope open_path() are hard-blocked even outside server.scoped_poll().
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
    eweadn_x23,
    fa6x_passive,
    inphic,
    jbl,
    rainyrt,
    rapoo,
    sony_gamepad,
)


class _RecordingPassiveDevice:
    def __init__(self, reads=(), feature_reports=None, on_get_feature=None):
        self._reads = list(reads)
        self._feature_reports = dict(feature_reports or {})
        self._on_get_feature = on_get_feature
        self.opened = []
        self.feature_gets = []
        self.closed = 0

    def open_path(self, path):
        self.opened.append(path)

    def read(self, length, timeout_ms=0):
        return self._reads.pop(0) if self._reads else b""

    def get_feature_report(self, report_id, length):
        self.feature_gets.append((report_id, length))
        if self._on_get_feature is not None:
            self._on_get_feature(report_id, length, self._reads)
        return self._feature_reports.get(report_id, bytes((report_id,)) + bytes(max(0, length - 1)))

    def write(self, data):
        raise AssertionError("underlying write() must never be reached on passive providers")

    def send_feature_report(self, data):
        raise AssertionError("underlying send_feature_report() must never be reached on passive providers")

    def close(self):
        self.closed += 1


class GuardedHidPassiveProviderTests(unittest.TestCase):
    def _assert_guarded_passive(self, captured, expected_provider, expected_path):
        self.assertEqual(len(captured), 1)
        provider_name, kwargs, guarded = captured[0]
        self.assertEqual(provider_name, expected_provider)
        self.assertEqual(kwargs.get("allowed_paths"), (expected_path,))
        self.assertIsInstance(guarded, hid_guard.GuardedHidDevice)
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            guarded.write(b"\x00\x01\x02\x03")
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            guarded.send_feature_report(b"\x00\x01\x02\x03")
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            guarded.open(0x1234, 0x5678)
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            guarded.open_path(rb"\\?\hid#vid_dead&pid_beef#other")

    def _make_spy(self, captured):
        real_open = hid_guard.open_device

        def spy_open(provider=None, **kwargs):
            dev = real_open(provider, **kwargs)
            captured.append((provider, kwargs, dev))
            return dev

        return spy_open

    def test_eweadn_x23_uses_guarded_read_only_handle(self):
        path = rb"\\?\hid#vid_04f3&pid_026f&mi_01&col04#unit1#{4d1e55b2}"
        info = {
            "vendor_id": 0x04F3,
            "product_id": 0x026F,
            "interface_number": 1,
            "usage_page": 0x000A,
            "usage": 0x0000,
            "product_string": "X23 Pro Receiver",
            "physical_id": r"pnp:usb\vid_04f3&pid_026f\unit1",
            "path": path,
            "input_report_length": 32,
            "input_report_sizes": {"4": 32},
            "input_report_proof": "descriptor",
        }
        raw = _RecordingPassiveDevice(reads=[bytes([0x04, 0x01, 0x02, 0x01, 82]) + bytes(27)])
        captured = []
        prov = eweadn_x23.EweadnX23Provider()
        try:
            with patch.object(eweadn_x23.hid, "device", return_value=raw), \
                    patch.object(eweadn_x23.hid_guard, "open_device", side_effect=self._make_spy(captured)), \
                    patch.object(eweadn_x23.hidlist, "enumerate", return_value=[info]):
                cards = prov.poll()
            self.assertEqual(len(cards), 1)
            self.assertEqual(cards[0].level, 82)
            self._assert_guarded_passive(captured, "eweadn_x23", path)
        finally:
            prov.close()
        self.assertEqual(raw.closed, 1)

    def test_fa6x_passive_uses_guarded_read_only_handle(self):
        path = rb"\\?\hid#vid_1d57&pid_fa60&mi_02&col03#unit1"
        info = {
            "vendor_id": 0x1D57,
            "product_id": 0xFA60,
            "usage_page": 0x000A,
            "usage": 0x0000,
            "path": path,
            "physical_id": r"pnp:usb\vid_1d57&pid_fa60\unit1",
            "input_report_length": 5,
            "input_report_sizes": {"3": 5},
            "input_report_proof": "descriptor",
        }
        raw = _RecordingPassiveDevice(reads=[bytes([0x03, 0x8E, 0x40, 0x01, 77])])
        captured = []
        prov = fa6x_passive.Fa6xPassiveProvider()
        try:
            with patch.object(fa6x_passive.hid, "device", return_value=raw), \
                    patch.object(fa6x_passive.hid_guard, "open_device", side_effect=self._make_spy(captured)), \
                    patch.object(fa6x_passive.hidlist, "enumerate", return_value=[info]):
                cards = prov.poll()
            self.assertEqual(len(cards), 1)
            self.assertEqual(cards[0].level, 77)
            self._assert_guarded_passive(captured, "fa6x_passive", path)
        finally:
            prov.close()
        self.assertEqual(raw.closed, 1)

    def test_inphic_uses_guarded_read_only_handle(self):
        path = rb"\\?\hid#vid_7768&pid_642c&mi_01&col01#unit1"
        info = {
            "vendor_id": 0x7768,
            "product_id": 0x642C,
            "interface_number": 1,
            "usage_page": 0xFFB2,
            "usage": 0x0001,
            "path": path,
            "physical_id": r"pnp:usb\vid_7768&pid_642c\unit1",
            "input_report_length": 64,
            "input_report_sizes": {"6": 64},
            "input_report_proof": "descriptor",
        }
        raw = _RecordingPassiveDevice(reads=[bytes([0x06, 0xFA, 0x03, 0x00, 0x00, 0x03, 91, 0x00]) + bytes(56)])
        captured = []
        prov = inphic.InphicProvider()
        try:
            with patch.object(inphic.hid, "device", return_value=raw), \
                    patch.object(inphic.hid_guard, "open_device", side_effect=self._make_spy(captured)), \
                    patch.object(inphic.hidlist, "enumerate", return_value=[info]):
                cards = prov.poll()
            self.assertEqual(len(cards), 1)
            self.assertEqual(cards[0].level, 91)
            self._assert_guarded_passive(captured, "inphic", path)
        finally:
            prov.close()
        self.assertEqual(raw.closed, 1)

    def test_jbl_listener_uses_guarded_read_only_handle(self):
        path = rb"\\?\hid#vid_0ecb&pid_2088&mi_05#unit1"
        raw = _RecordingPassiveDevice(reads=[[jbl.REPORT_ID_BATTERY, 64]])
        captured = []
        with patch.object(jbl.threading, "Thread"), \
                patch.object(jbl.hid, "device", return_value=raw), \
                patch.object(jbl.hid_guard, "open_device", side_effect=self._make_spy(captured)):
            reader = jbl._Reader(path)
            orig_read = raw.read

            def one_shot_read(n, timeout_ms=0):
                reader.stop()
                return orig_read(n, timeout_ms)

            raw.read = one_shot_read
            reader._run()
        level, _power, _lines = reader.take()
        self.assertEqual(level, 64)
        self._assert_guarded_passive(captured, "jbl", path)
        self.assertEqual(raw.closed, 1)

    def test_rainyrt_uses_guarded_read_only_handle(self):
        path = rb"\\?\hid#vid_36b0&pid_3071&mi_01&col01#unit1"
        info = {
            "vendor_id": 0x36B0,
            "product_id": 0x3071,
            "usage_page": 0xFF60,
            "usage": 0x0061,
            "path": path,
            "physical_id": r"pnp:usb\vid_36b0&pid_3071\unit1",
            "input_report_length": 257,
            "input_report_sizes": {"0": 257},
            "input_report_proof": "descriptor",
        }
        frame = bytes([0xBE, 0xBB, 0x00, 73, 0x00, 0xED]) + bytes(250)
        raw = _RecordingPassiveDevice(reads=[frame])
        captured = []
        prov = rainyrt.RainyRTProvider()
        try:
            with patch.object(rainyrt.hid, "device", return_value=raw), \
                    patch.object(rainyrt.hid_guard, "open_device", side_effect=self._make_spy(captured)), \
                    patch.object(rainyrt.hidlist, "enumerate", return_value=[info]):
                cards = prov.poll()
            self.assertEqual(len(cards), 1)
            self.assertEqual(cards[0].level, 73)
            self._assert_guarded_passive(captured, "rainyrt", path)
        finally:
            prov.close()
        self.assertEqual(raw.closed, 1)

    def test_rapoo_uses_guarded_read_only_handle(self):
        path = rb"\\?\hid#vid_24ae&pid_1411&mi_01&col01#unit1"
        info = {
            "vendor_id": 0x24AE,
            "product_id": 0x1411,
            "usage_page": 0xFF00,
            "usage": 0x0002,
            "path": path,
            "physical_id": r"pnp:usb\vid_24ae&pid_1411\unit1",
            "input_report_length": 64,
            "input_report_sizes": {"7": 64},
            "input_report_proof": "descriptor",
        }
        raw = _RecordingPassiveDevice(reads=[bytes([0x07, 0x00, 0x00, 0x00, 0x01, 0x00, 58]) + bytes(57)])
        captured = []
        prov = rapoo.RapooProvider()
        try:
            with patch.object(rapoo.hid, "device", return_value=raw), \
                    patch.object(rapoo.hid_guard, "open_device", side_effect=self._make_spy(captured)), \
                    patch.object(rapoo.hidlist, "enumerate", return_value=[info]):
                prov.poll()
            self._assert_guarded_passive(captured, "rapoo", path)
        finally:
            prov.close()
        self.assertEqual(raw.closed, 1)

    def test_sony_gamepad_uses_guarded_read_only_handle(self):
        path = rb"\\?\hid#vid_054c&pid_0ce6#unit1"
        info = {
            "vendor_id": 0x054C,
            "product_id": 0x0CE6,
            "usage_page": 0x0001,
            "usage": 0x0005,
            "path": path,
            "physical_id": r"pnp:usb\vid_054c&pid_0ce6\unit1",
            "input_report_length": 64,
            "input_report_sizes": {"1": 64},
        }
        frame = bytearray(64)
        frame[0] = 0x01
        frame[53] = 0x07  # discharging, step 7 -> 75%
        raw = _RecordingPassiveDevice(reads=[bytes(frame)])
        captured = []
        prov = sony_gamepad.SonyGamepadProvider()
        with patch.object(sony_gamepad.hid, "device", return_value=raw), \
                patch.object(sony_gamepad.hid_guard, "open_device", side_effect=self._make_spy(captured)), \
                patch.object(sony_gamepad.hidlist, "enumerate", return_value=[info]):
            cards = prov.poll()
        self.assertEqual(len(cards), 1)
        self.assertEqual(cards[0].level, 75)
        self.assertEqual(raw.feature_gets, [])
        self._assert_guarded_passive(captured, "sony_gamepad", path)
        self.assertEqual(raw.closed, 1)

    def test_sony_gamepad_bt_dualsense_uses_readonly_feature05_when_only_01_received(self):
        import zlib

        body = bytearray(74)
        body[0] = 0x31
        body[54] = 0x06  # discharging step 6 -> 65%
        crc = zlib.crc32(bytes((sony_gamepad.PS_INPUT_CRC32_SEED,)) + bytes(body)) & 0xFFFFFFFF
        bt_31 = bytes(body) + crc.to_bytes(4, "little")

        def unlock_extended(rid, length, reads_queue):
            self.assertEqual((rid, length), (0x05, 41))
            reads_queue.append(bt_31)

        path = rb"\\?\hid#{00001124-0000-1000-8000-00805f9b34fb}_vid&0002054c_pid&0ce6#8&bt&0&0000"
        info = {
            "vendor_id": 0x054C,
            "product_id": 0x0CE6,
            "usage_page": 0x0001,
            "usage": 0x0005,
            "path": path,
            "physical_id": r"pnp:bthenum\{00001124-0000-1000-8000-00805f9b34fb}\bt1",
            "input_report_length": 78,
            "input_report_sizes": {"1": 10, "49": 78},
        }
        raw = _RecordingPassiveDevice(
            reads=[b"\x01" + bytes(77)],
            on_get_feature=unlock_extended,
        )
        captured = []
        prov = sony_gamepad.SonyGamepadProvider()
        with patch.object(sony_gamepad.hid, "device", return_value=raw), \
                patch.object(sony_gamepad.hid_guard, "open_device", side_effect=self._make_spy(captured)), \
                patch.object(sony_gamepad.hidlist, "enumerate", return_value=[info]):
            cards = prov.poll()
        self.assertEqual(len(cards), 1)
        self.assertEqual((cards[0].level, cards[0].via), (65, "bluetooth"))
        self.assertEqual(raw.feature_gets, [(0x05, 41)])
        self._assert_guarded_passive(captured, "sony_gamepad", path)
        self.assertEqual(raw.closed, 1)

        # Already receiving 0x31 directly must NOT call get_feature_report(0x05)
        raw_direct = _RecordingPassiveDevice(reads=[bt_31])
        with patch.object(sony_gamepad.hid, "device", return_value=raw_direct), \
                patch.object(sony_gamepad.hid_guard, "open_device", side_effect=self._make_spy([])), \
                patch.object(sony_gamepad.hidlist, "enumerate", return_value=[info]):
            direct_cards = prov.poll()
        self.assertEqual(len(direct_cards), 1)
        self.assertEqual(raw_direct.feature_gets, [])


if __name__ == "__main__":
    unittest.main()

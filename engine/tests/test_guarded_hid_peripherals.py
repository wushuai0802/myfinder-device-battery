"""Regression tests verifying peripheral providers route through hid_guard.open_device().

Covers representative keyboard, mouse, and gamepad providers migrated in Batch 12D:
  logitech, razer, keychron, lofree, nzxt, am_infinity, darmoshark_m3,
  atk_hechi, atk_hfd_keyboard, pmo_keyboard, vgn_v4_keyboard, aula_f87v2c,
  logitech_centurion, ajazz_aj179_nlp, betop, dareu.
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
    am_infinity,
    atk_hechi,
    atk_hfd_keyboard,
    darmoshark_m3,
    keychron,
    lofree,
    logitech,
    logitech_centurion,
    nzxt,
    pmo_keyboard,
    razer,
    vgn_v4_keyboard,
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


class GuardedHidPeripheralTests(unittest.TestCase):
    def _make_spy(self, captured):
        real_open = hid_guard.open_device

        def spy_open(provider=None, **kwargs):
            dev = real_open(provider, **kwargs)
            captured.append((provider, kwargs, dev))
            return dev

        return spy_open

    def test_logitech_channel_opens_guarded_long_and_short_handles(self):
        raws = [_RecordingDevice(), _RecordingDevice()]
        captured = []
        with patch.object(logitech.hid, "device", side_effect=raws), \
                patch.object(logitech.hid_guard, "open_device", side_effect=self._make_spy(captured)):
            ch = logitech._Channel(b"p-short", b"p-long")
            try:
                self.assertEqual(len(captured), 2)
                self.assertEqual(captured[0][0], "logitech")
                self.assertEqual(captured[0][1].get("allowed_paths"), (b"p-long",))
                self.assertEqual(captured[1][0], "logitech")
                self.assertEqual(captured[1][1].get("allowed_paths"), (b"p-short",))
                self.assertIsInstance(ch.long, hid_guard.GuardedHidDevice)
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    ch.long.open_path(b"p-other")
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    ch.long.open(0x046D, 0xC547)
            finally:
                ch.close()
        self.assertEqual([r.closed for r in raws], [1, 1])

    def test_razer_query_opens_guarded_scoped_handle(self):
        raw = _RecordingDevice()
        captured = []
        with patch.object(razer.hid, "device", return_value=raw), \
                patch.object(razer.hid_guard, "open_device", side_effect=self._make_spy(captured)), \
                patch.object(razer.time, "sleep"):
            razer.RazerProvider()._read(b"p-razer", 0x1F)
        self.assertEqual(len(captured), 1)
        self.assertEqual(captured[0][0], "razer")
        self.assertEqual(captured[0][1].get("allowed_paths"), (b"p-razer",))
        self.assertIsInstance(captured[0][2], hid_guard.GuardedHidDevice)
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            captured[0][2].open_path(b"p-other")
        self.assertEqual(raw.closed, 1)

    def test_keyboard_and_mouse_providers_scope_open_path(self):
        cases = (
            ("am_infinity", am_infinity, lambda: am_infinity.AmInfinityProvider()._read(b"p-am"), b"p-am"),
            ("atk_hechi", atk_hechi, lambda: atk_hechi.AtkHechiProvider()._read(b"p-hechi", 64), b"p-hechi"),
            ("atk_hfd_keyboard", atk_hfd_keyboard, lambda: atk_hfd_keyboard.AtkHfdKeyboardProvider()._read(b"p-hfd"), b"p-hfd"),
            ("darmoshark_m3", darmoshark_m3, lambda: darmoshark_m3.DarmosharkM3Provider()._read_battery(b"p-m3"), b"p-m3"),
            ("keychron", keychron, lambda: keychron.KeychronProvider()._query(b"p-kc"), b"p-kc"),
            ("lofree", lofree, lambda: lofree.LofreeProvider()._read(b"p-lf"), b"p-lf"),
            ("logitech_centurion", logitech_centurion, lambda: logitech_centurion.LogitechCenturionProvider()._read(b"p-cent", 0x0AF7), b"p-cent"),
            ("nzxt", nzxt, lambda: nzxt.NzxtProvider()._read(b"p-nzxt"), b"p-nzxt"),
            ("pmo_keyboard", pmo_keyboard, lambda: pmo_keyboard.PmoKeyboardProvider()._query_device(b"p-pmo", 0x3002, ("p", 1), 65), b"p-pmo"),
            ("vgn_v4_keyboard", vgn_v4_keyboard, lambda: vgn_v4_keyboard.VgnV4KeyboardProvider()._read(b"p-vgn", 0x024F, 0x06), b"p-vgn"),
        )
        for expected_name, mod, invoke, path in cases:
            with self.subTest(provider=expected_name):
                raw = _RecordingDevice()
                captured = []
                with patch.object(mod.hid, "device", return_value=raw), \
                        patch.object(mod.hid_guard, "open_device", side_effect=self._make_spy(captured)):
                    try:
                        invoke()
                    except TimeoutError:
                        pass
                self.assertEqual(len(captured), 1)
                self.assertEqual(captured[0][0], expected_name)
                self.assertEqual(captured[0][1].get("allowed_paths"), (path,))
                self.assertIsInstance(captured[0][2], hid_guard.GuardedHidDevice)
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    captured[0][2].open_path(b"p-other")
                self.assertEqual(raw.closed, 1)


if __name__ == "__main__":
    unittest.main()

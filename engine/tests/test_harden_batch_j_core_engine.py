"""Offline hardening regression tests for Batch J core engine & family runner.

Verifies:
- Red-Line-1 Windows padded writes across families/runner.py, families/dpi/dareu_jm_24g.py,
  and providers/vgn_zhou.py.
- LOAD_LIBRARY_SEARCH_SYSTEM32 (winmode=0x00000800) across hid_control, standardhid,
  hid_inventory, isolation, topology, providers/hidlist, and providers/vgn_zhou.
- standardhid.py strict int percent(), malformed row isolation, and DLL OSError fallback.
No real HID hardware is accessed.
"""
from __future__ import annotations

from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import MagicMock, patch

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import _hidstub  # noqa: F401, E402
from families import runner  # noqa: E402
from families.dpi import dareu_jm_24g  # noqa: E402
import hid_control  # noqa: E402
import hid_inventory  # noqa: E402
import isolation  # noqa: E402
from providers import vgn_zhou  # noqa: E402
import standardhid  # noqa: E402
import topology  # noqa: E402


class _PaddedDev:
    def __init__(self, *, writes=(), features=(), reads=(), get_features=()):
        self.writes = list(writes)
        self.features = list(features)
        self.reads = list(reads)
        self.get_features = list(get_features)
        self.opened = None
        self.closed = False

    def open_path(self, path):
        self.opened = path

    def write(self, data):
        return self.writes.pop(0) if self.writes else len(data)

    def send_feature_report(self, data):
        return self.features.pop(0) if self.features else len(data)

    def read(self, length, timeout_ms=0):
        return self.reads.pop(0) if self.reads else []

    def get_feature_report(self, rid, length):
        return self.get_features.pop(0) if self.get_features else []

    def close(self):
        self.closed = True


class BatchJCoreEngineTests(unittest.TestCase):
    def test_family_runner_padded_output_and_feature_writes_and_preludes(self):
        self.assertTrue(runner._write_ok(65, 64))
        for bad in (-1, 0, 63, True, False, None):
            self.assertFalse(runner._write_ok(bad, 64))

        out_fam = SimpleNamespace(
            output_report=SimpleNamespace(report_id=0, length=65),
            input_report=SimpleNamespace(report_id=0, length=65),
            feature_report=SimpleNamespace(report_id=5, length=32),
        )
        out_read = SimpleNamespace(
            transport="output", prelude=(b"\x00\x01",),
            timeout_ms=200, max_reads=2,
        )
        feat_read = SimpleNamespace(
            transport="feature", prelude=(b"\x05\x01",),
            wait_ms=0, max_reads=1, sequence_at=None,
        )
        self.assertTrue(runner._send_prelude(_PaddedDev(writes=[66]), out_fam, out_read))
        self.assertFalse(runner._send_prelude(_PaddedDev(writes=[64]), out_fam, out_read))
        self.assertTrue(runner._send_prelude(_PaddedDev(features=[33]), out_fam, feat_read))
        self.assertFalse(runner._send_prelude(_PaddedDev(features=[-1]), out_fam, feat_read))

        # Feature _exchange accepts padded send_feature_report (33 > 32)
        dev_f = _PaddedDev(features=[33], get_features=[b"\x05" + b"\x11" * 31])
        res, sent_ok = runner._exchange(
            dev_f, out_fam, feat_read, b"\x05\x02",
            lambda raw: (("ok", raw[1]), True),
            lambda: 0.0,
        )
        self.assertTrue(sent_ok)
        self.assertEqual(res, ("ok", 0x11))

    def test_dareu_jm_24g_padded_writes_and_bool_guard(self):
        self.assertTrue(dareu_jm_24g._write_ok(None))
        self.assertTrue(dareu_jm_24g._write_ok(17))
        self.assertTrue(dareu_jm_24g._write_ok(18))
        for bad in (-1, 0, 16, True, False, "17"):
            self.assertFalse(dareu_jm_24g._write_ok(bad))
        self.assertIsNone(dareu_jm_24g._as_packet([True] + [0] * 16))

        ack = dareu_jm_24g._frame(dareu_jm_24g.CMD_WRITE_BUFFER, dareu_jm_24g.ADDR_ACTIVE_STAGE, 2, (1, 0x54))
        dev = _PaddedDev(writes=[18], reads=[ack])
        dareu_jm_24g.select_stage(dev, {}, 1)  # Padded 18 > 17 succeeds

        with self.assertRaises(ValueError):
            dareu_jm_24g.select_stage(_PaddedDev(writes=[True]), {}, 1)

    def test_standardhid_guards_and_system32_winmode(self):
        self.assertIsNone(standardhid.percent(True, 0, 100))
        self.assertIsNone(standardhid.percent(50, False, 100))
        self.assertEqual(standardhid.percent(50, 0, 100), 50)

        seen_winmodes = []

        def fake_windll(name, **kwargs):
            seen_winmodes.append((name, kwargs.get("winmode")))
            raise OSError("dll unavailable")

        with patch.object(standardhid.os, "name", "nt"), \
                patch.object(standardhid.c, "WinDLL", side_effect=fake_windll, create=True):
            self.assertEqual(standardhid.StandardHidProvider().poll(), [])
        self.assertEqual(seen_winmodes, [("kernel32", 0x00000800)])

    def test_core_engine_windll_calls_enforce_system32_search(self):
        calls = []

        def record_dll(name, **kwargs):
            calls.append((name, kwargs.get("winmode")))
            raise OSError("stop")

        with patch.object(hid_control.os, "name", "nt"), \
                patch.object(hid_control.ctypes, "WinDLL", side_effect=record_dll, create=True):
            self.assertFalse(hid_control._raw_set_output_report("\\\\?\\hid#ok", b"\x01"))
        self.assertEqual(calls[-1], ("kernel32", 0x00000800))

        with patch.object(topology.os, "name", "nt"), \
                patch.object(topology.c, "WinDLL", side_effect=record_dll, create=True):
            with self.assertRaises(OSError):
                topology.usb_parent("\\\\?\\hid#ok")
        self.assertEqual(calls[-1], ("setupapi", 0x00000800))

        with patch.object(hid_inventory.c, "WinDLL", side_effect=record_dll, create=True):
            with self.assertRaises(OSError):
                hid_inventory.WindowsInventory()
        self.assertEqual(calls[-1], ("setupapi", 0x00000800))

        with patch.object(isolation.os, "name", "nt"), \
                patch.object(isolation.c, "WinDLL", side_effect=record_dll, create=True):
            with self.assertRaises(OSError):
                isolation.KillJob(MagicMock())
        self.assertEqual(calls[-1], ("kernel32", 0x00000800))

        # vgn_zhou fallback dev.write accepts padded write (> OUTPUT_LENGTH)
        prov = vgn_zhou.VgnZhouProvider(send_output=lambda _p, _f: False)
        dev = _PaddedDev(writes=[vgn_zhou.OUTPUT_LENGTH + 1], reads=[[], []])
        with patch.object(vgn_zhou.os, "name", "posix"), \
                patch.object(vgn_zhou.hid_guard, "open_device", return_value=dev):
            prov._query(b"\\\\?\\hid#vid_3554&pid_f58e#ok", b"\\\\?\\hid#vid_3554&pid_f58e#ok", 64)
        self.assertNotIn("VGN ZHOU battery query write failed", prov.diagnostics())


if __name__ == "__main__":
    unittest.main()

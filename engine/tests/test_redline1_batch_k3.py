"""Red-Line-1 padded HID write regression tests for Batch K3 (9 gaming mouse/keyboard providers)."""

import os
import sys
import types
import unittest
from unittest import mock

ENGINE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if ENGINE not in sys.path:
    sys.path.insert(0, ENGINE)

if "hid" not in sys.modules:
    _hid_stub = types.ModuleType("hid")
    _hid_stub.enumerate = lambda *a, **kw: []
    sys.modules["hid"] = _hid_stub

from providers import (
    machenike_iton,
    mchose,
    mchose_g3v2,
    pmo_keyboard,
    sony_inzone_mouse,
    vgn_ry_ms,
    vgn_v4_keyboard,
    wlmouse,
    zowie,
)


class _StubDev:
    def __init__(self, *, write_ret=None, feature_ret=None, reads=None, feature_reports=None):
        self._write_ret = write_ret
        self._feature_ret = feature_ret
        self._reads = list(reads or [])
        self._feature_reports = list(feature_reports or [])
        self.writes = []
        self.feature_writes = []

    def open_path(self, _path):
        pass

    def close(self):
        pass

    def set_nonblocking(self, _flag):
        return 0

    def write(self, data):
        self.writes.append(bytes(data))
        return self._write_ret(data) if callable(self._write_ret) else self._write_ret

    def send_feature_report(self, data):
        self.feature_writes.append(bytes(data))
        return self._feature_ret(data) if callable(self._feature_ret) else self._feature_ret

    def read(self, _size, _timeout_ms=0):
        return self._reads.pop(0) if self._reads else []

    def get_feature_report(self, _rid, _size):
        return self._feature_reports.pop(0) if self._feature_reports else []


class BatchK3RedLine1Tests(unittest.TestCase):
    def test_machenike_iton_accepts_padded_write(self):
        p = machenike_iton.MachenikeItonProvider()
        expected = machenike_iton.ItonReply(
            command=machenike_iton.CMD_STATUS,
            online=True,
            level=76,
            charging=False,
            charging_known=True,
            via="2.4g",
        )
        dev = _StubDev(write_ret=machenike_iton.REPORT_BYTES + 8, reads=[b"\x01" * machenike_iton.REPORT_BYTES])
        with mock.patch.object(machenike_iton, "parse_reply", return_value=expected):
            reply, ok = p._query_command(dev, machenike_iton.REPORT_BYTES, machenike_iton.CMD_STATUS)
        self.assertTrue(ok)
        self.assertEqual(reply, expected)

        bad_dev = _StubDev(write_ret=machenike_iton.REPORT_BYTES - 1, reads=[b"\x01" * machenike_iton.REPORT_BYTES])
        with mock.patch.object(machenike_iton, "parse_reply", return_value=expected):
            reply, ok = p._query_command(bad_dev, machenike_iton.REPORT_BYTES, machenike_iton.CMD_STATUS)
        self.assertFalse(ok)
        self.assertIsNone(reply)

    def test_mchose_v2_a5_and_v3_accept_padded_writes(self):
        # 1) _v2_read_config accepts padded feature write & None, rejects short/bool
        parsed_cfg = ([[800, 800]], 0, bytes(63))
        for ok_ret in (mchose.V2_CONFIG_REPORT_LEN + 8, None):
            dev = _StubDev(feature_ret=ok_ret, feature_reports=[bytes(mchose.V2_CONFIG_REPORT_LEN)])
            with mock.patch.object(mchose.time, "sleep"), \
                 mock.patch.object(mchose, "parse_v2_config", return_value=parsed_cfg):
                self.assertEqual(mchose._v2_read_config(dev, 0x1001), parsed_cfg)
        for bad_ret in (0, -1, mchose.V2_CONFIG_REPORT_LEN - 1, True):
            dev = _StubDev(feature_ret=bad_ret, feature_reports=[bytes(mchose.V2_CONFIG_REPORT_LEN)])
            with mock.patch.object(mchose.time, "sleep"), \
                 mock.patch.object(mchose, "parse_v2_config", return_value=parsed_cfg):
                with self.assertRaises(ValueError):
                    mchose._v2_read_config(dev, 0x1001)

        # 2) _a5_exchange accepts padded 128B write
        dev_a5 = _StubDev(feature_ret=128, feature_reports=[bytes(65)])
        with mock.patch.object(mchose.time, "sleep"), \
             mock.patch.object(mchose, "parse_a5_dpi_reply", return_value=b"\x01\x02"):
            self.assertEqual(mchose._a5_exchange(dev_a5, 2, mchose.A5_PAGE_DPI, mchose.A5_CMD_READ_STAGES), b"\x01\x02")

        # 3) _read_v3 accepts padded write (> V3_REPORT_LEN)
        p = mchose.MchoseProvider()
        dev_v3 = _StubDev(write_ret=mchose.V3_REPORT_LEN + 1, reads=[bytes(mchose.V3_REPORT_LEN)])
        with mock.patch.object(mchose.hid_guard, "open_device", return_value=dev_v3):
            res = p._read_v3(b"\\dev\\mchose-v3", parse_power=lambda _r: (84, True))
        self.assertEqual(res, (84, True))

        bad_v3 = _StubDev(write_ret=mchose.V3_REPORT_LEN - 1, reads=[bytes(mchose.V3_REPORT_LEN)])
        with mock.patch.object(mchose.hid_guard, "open_device", return_value=bad_v3):
            self.assertIsNone(p._read_v3(b"\\dev\\mchose-v3", parse_power=lambda _r: (84, True)))

    def test_mchose_g3v2_write_once_accepts_padded_write(self):
        p = mchose_g3v2.MchoseG3V2Provider()
        req = bytes(64)
        self.assertTrue(p._write_once(_StubDev(write_ret=65), req, "battery"))
        for bad_ret in (0, -1, 63, True):
            self.assertFalse(p._write_once(_StubDev(write_ret=bad_ret), req, "battery"))

    def test_pmo_keyboard_exchange_accepts_padded_write(self):
        p = pmo_keyboard.PmoKeyboardProvider()
        reply = bytearray(pmo_keyboard.REPORT_BYTES)
        reply[0] = pmo_keyboard.REPORT_ID
        reply[1] = pmo_keyboard.RDR_MAGIC
        reply[2] = pmo_keyboard.CMD_GET_BATTERY_STATUS
        dev = _StubDev(write_ret=pmo_keyboard.REPORT_BYTES + 1, reads=[bytes(reply)])
        with mock.patch.object(pmo_keyboard, "_valid_rdr_reply", return_value=bytes(reply[1:])):
            got = p._exchange(dev, pmo_keyboard.CMD_GET_BATTERY_STATUS)
        self.assertEqual(got, bytes(reply[1:]))

        bad_dev = _StubDev(write_ret=pmo_keyboard.REPORT_BYTES - 1, reads=[bytes(reply)])
        self.assertIsNone(p._exchange(bad_dev, pmo_keyboard.CMD_GET_BATTERY_STATUS))

    def test_sony_inzone_mouse_exchange_accepts_padded_write(self):
        p = sony_inzone_mouse.SonyInzoneMouseProvider()
        req = sony_inzone_mouse.REQUEST_BATTERY
        dev = _StubDev(write_ret=sony_inzone_mouse.REPORT_BYTES + 1, reads=[bytes(sony_inzone_mouse.REPORT_BYTES)])
        ok, val = p._exchange(dev, req, lambda _r: 92, "battery")
        self.assertTrue(ok)
        self.assertEqual(val, 92)

        bad_dev = _StubDev(write_ret=sony_inzone_mouse.REPORT_BYTES - 1, reads=[bytes(sony_inzone_mouse.REPORT_BYTES)])
        ok, val = p._exchange(bad_dev, req, lambda _r: 92, "battery")
        self.assertFalse(ok)
        self.assertIsNone(val)

    def test_vgn_ry_ms_accepts_padded_feature_write(self):
        p = vgn_ry_ms.VgnRyMsProvider()
        dev = _StubDev(feature_ret=vgn_ry_ms.REPORT_BYTES + 8, feature_reports=[bytes(vgn_ry_ms.REPORT_BYTES)])
        with mock.patch.object(vgn_ry_ms.hid_guard, "open_device", return_value=dev), \
             mock.patch.object(vgn_ry_ms.time, "sleep"), \
             mock.patch.object(vgn_ry_ms, "parse_reply", return_value=(78, False)):
            self.assertEqual(p._read(b"\\dev\\vgn-ry-ms"), (78, False))

        bad_dev = _StubDev(feature_ret=vgn_ry_ms.REPORT_BYTES - 1, feature_reports=[bytes(vgn_ry_ms.REPORT_BYTES)])
        with mock.patch.object(vgn_ry_ms.hid_guard, "open_device", return_value=bad_dev), \
             mock.patch.object(vgn_ry_ms.time, "sleep"), \
             mock.patch.object(vgn_ry_ms, "parse_reply", return_value=(78, False)):
            self.assertIsNone(p._read(b"\\dev\\vgn-ry-ms"))

    def test_vgn_v4_keyboard_wired_direct_and_w8k_accept_padded_writes(self):
        p = vgn_v4_keyboard.VgnV4KeyboardProvider()
        # Wired path
        dev = _StubDev(write_ret=vgn_v4_keyboard.REPORT_BYTES + 1, reads=[bytes(vgn_v4_keyboard.REPORT_BYTES)])
        with mock.patch.object(vgn_v4_keyboard, "parse_reply", return_value=(85, True)):
            self.assertEqual(p._read_wired(dev, 9), (85, True))
        # Direct 2.4G path
        dev_d = _StubDev(write_ret=vgn_v4_keyboard.REPORT_BYTES + 1, reads=[bytes(vgn_v4_keyboard.REPORT_BYTES)])
        with mock.patch.object(vgn_v4_keyboard, "_validated_battery_envelope", return_value=(85, True)):
            self.assertEqual(p._read_direct(dev_d, 9), ("ok", (85, True)))
        # Short write rejected cleanly
        bad_dev = _StubDev(write_ret=vgn_v4_keyboard.REPORT_BYTES - 1, reads=[bytes(vgn_v4_keyboard.REPORT_BYTES)])
        with mock.patch.object(vgn_v4_keyboard, "parse_reply", return_value=(85, True)):
            self.assertIsNone(p._read_wired(bad_dev, 9))
            self.assertEqual(p._read_direct(bad_dev, 9), ("write_error", None))

    def test_wlmouse_compx_w4k_and_feature_accept_padded_writes(self):
        # 1) _compx_exchange accepts padded 128B feature write
        reply = bytes([0xA1, 0x00, wlmouse.COMPX_TARGET_MOUSE, 0x00, 0x02, 0x81, 0xAA]) + bytes(58)
        dev = _StubDev(feature_ret=128, feature_reports=[reply])
        with mock.patch.object(wlmouse.time, "sleep"):
            got = wlmouse._compx_exchange(dev, 0x02, 0x81, 1)
        self.assertTrue(got.startswith(b"\xAA"))

        # 2) _read_w4k_interrupt accepts padded output write
        p = wlmouse.WLmouseProvider()
        w4k_dev = _StubDev(write_ret=wlmouse.W4K_REPORT_LEN + 1, reads=[[], bytes(wlmouse.W4K_REPORT_LEN)])
        with mock.patch.object(wlmouse.hid_guard, "open_device", return_value=w4k_dev), \
             mock.patch.object(wlmouse.time, "sleep"), \
             mock.patch.object(wlmouse, "parse_w4k_battery_reply", return_value=(73, False)):
            self.assertEqual(p._read_w4k_interrupt({"path": b"\\dev\\wl-4k"}), (73, False))

        # 3) _read_feature accepts padded 128B feature write
        feat_dev = _StubDev(feature_ret=128, feature_reports=[bytes(65)])
        with mock.patch.object(wlmouse.hid_guard, "open_device", return_value=feat_dev), \
             mock.patch.object(wlmouse.time, "sleep"), \
             mock.patch.object(wlmouse, "parse_feature", return_value=(64, True)):
            self.assertEqual(p._read_feature(b"\\dev\\wl-feat"), (64, True))

        # Short write (< 64) still fails
        short_feat = _StubDev(feature_ret=63, feature_reports=[bytes(65)])
        with mock.patch.object(wlmouse.hid_guard, "open_device", return_value=short_feat), \
             mock.patch.object(wlmouse.time, "sleep"), \
             mock.patch.object(wlmouse, "parse_feature", return_value=(64, True)):
            self.assertEqual(p._read_feature(b"\\dev\\wl-feat"), (None, None))

    def test_zowie_exchange_accepts_padded_write(self):
        p = zowie.ZowieProvider()
        req = zowie.make_cw_request()
        reply = bytearray(zowie.CW_REPORT_LEN)
        reply[0] = zowie.CW_REPORT_OUT
        reply[1:3] = (4000).to_bytes(2, "little")
        reply[3] = 81
        dev = _StubDev(write_ret=len(req) + 8, reads=[[], bytes(reply)])
        self.assertEqual(p._exchange(dev, dev, req, zowie.CW_REPORT_LEN, zowie.parse_cw_reply), (4000, 81, False))

        bad_dev = _StubDev(write_ret=len(req) - 1, reads=[[], bytes(reply)])
        self.assertIsNone(p._exchange(bad_dev, bad_dev, req, zowie.CW_REPORT_LEN, zowie.parse_cw_reply))


if __name__ == "__main__":
    unittest.main()

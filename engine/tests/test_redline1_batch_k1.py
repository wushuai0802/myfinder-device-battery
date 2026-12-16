"""Red-Line-1 padded HID write regression tests for Batch K1 (9 audio/gamepad providers)."""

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
    astro,
    barracuda_x,
    betop,
    bigbigwon,
    edifier_audio,
    gamesir,
    hyperx_stinger_core,
    vgn_siren_v2,
    zhuaudio,
)


class _StubDev:
    def __init__(self, *, write_ret=None, feature_ret=None, reads=None, input_reports=None, feature_reports=None):
        self._write_ret = write_ret
        self._feature_ret = feature_ret
        self._reads = list(reads or [])
        self._input_reports = list(input_reports or [])
        self._feature_reports = list(feature_reports or [])
        self.writes = []
        self.feature_writes = []

    def open_path(self, _path):
        pass

    def close(self):
        pass

    def write(self, data):
        self.writes.append(bytes(data))
        if callable(self._write_ret):
            return self._write_ret(data)
        return self._write_ret

    def send_feature_report(self, data):
        self.feature_writes.append(bytes(data))
        if callable(self._feature_ret):
            return self._feature_ret(data)
        return self._feature_ret

    def read(self, _size, _timeout_ms=0):
        return self._reads.pop(0) if self._reads else []

    def get_input_report(self, _rid, _size):
        return self._input_reports.pop(0) if self._input_reports else []

    def get_feature_report(self, _rid, _size):
        return self._feature_reports.pop(0) if self._feature_reports else []


class BatchK1RedLine1Tests(unittest.TestCase):
    def test_astro_gen4_accepts_padded_writes_and_rejects_short(self):
        status_reply = bytearray(astro.FRAME_SIZE)
        status_reply[0] = astro.REPORT_ID
        status_reply[1] = astro.GEN4_STATUS_OK
        status_reply[astro.GEN4_PAYLOAD_OFFSET] = astro.GEN4_LINKED_BIT

        batt_reply = bytearray(astro.FRAME_SIZE)
        batt_reply[0] = astro.REPORT_ID
        batt_reply[1] = astro.GEN4_STATUS_OK
        batt_reply[astro.GEN4_PAYLOAD_OFFSET] = 82

        dev = _StubDev(
            write_ret=astro.FRAME_SIZE + 8,
            reads=[[], bytes(status_reply), bytes(batt_reply)],
        )
        p = astro.AstroProvider()
        with mock.patch.object(astro.hid_guard, "open_device", return_value=dev):
            res = p._query_gen4(b"\\dev\\astro-gen4")
        self.assertEqual(res, (82, False))

        for bad in (0, -1, astro.FRAME_SIZE - 1, True):
            bad_dev = _StubDev(write_ret=bad, reads=[[], bytes(status_reply), bytes(batt_reply)])
            with mock.patch.object(astro.hid_guard, "open_device", return_value=bad_dev):
                self.assertIsNone(p._query_gen4(b"\\dev\\astro-gen4"))

    def test_barracuda_x_ys_command_accepts_padded_write(self):
        p = barracuda_x.BarracudaXProvider()
        ok_status = bytes([barracuda_x.REPORT_ID, ord("O")]) + bytes(barracuda_x.REPORT_BYTES - 2)
        dev = _StubDev(
            write_ret=barracuda_x.REPORT_BYTES + 4,
            input_reports=[ok_status],
        )
        self.assertTrue(p._send_ys_command(dev, b"\x01\x02"))

        for bad in (0, -1, barracuda_x.REPORT_BYTES - 1, True):
            bad_dev = _StubDev(write_ret=bad, input_reports=[ok_status])
            self.assertFalse(p._send_ys_command(bad_dev, b"\x01\x02"))

    def test_betop_exchange_accepts_padded_write(self):
        p = betop.BetopProvider()
        reply = bytearray(64)
        reply[0] = betop.REPORT_ID
        reply[1] = betop.COMMAND
        reply[2] = 75
        reply[3] = 0
        reply[4] = 0x50
        dev = _StubDev(write_ret=65, reads=[bytes(reply)])
        reading, fatal = p._exchange(dev, "plain", 64, 64)
        self.assertFalse(fatal)
        self.assertEqual(reading, (75, False))

        bad_dev = _StubDev(write_ret=63, reads=[bytes(reply)])
        reading, fatal = p._exchange(bad_dev, "plain", 64, 64)
        self.assertTrue(fatal)
        self.assertIsNone(reading)

    def test_bigbigwon_query_detail_accepts_padded_power_write(self):
        p = bigbigwon.BigBigWonProvider()
        info = {"vendor_id": 0x2DC8, "product_id": 0x0001, "path": b"\\dev\\bbw", "input_report_length": 64, "output_report_length": 64}
        p._model_names[bigbigwon._model_cache_key(info)] = "BIGBIG WON Test"
        body = bytes([bigbigwon.FRAME_HEADER, 6, bigbigwon.CMD_POWER, 88, 1])
        reply = body + bytes([bigbigwon._checksum(body)]) + bytes(64 - 6)
        dev = _StubDev(write_ret=65, reads=[[], reply])
        self.assertEqual(p._query_detail(dev, info), (88, True, "", True))

        bad_dev = _StubDev(write_ret=63, reads=[[], reply])
        self.assertIsNone(p._query_detail(bad_dev, info))

    def test_edifier_audio_tws_accepts_padded_write(self):
        p = edifier_audio.EdifierAudioProvider()
        info = {"path": b"\\dev\\hecate-tws"}
        reply = bytes([edifier_audio.TWS_REPORT_ID, 0x35, 0xBB, 0x03, 0x00, 0x03, 90, 80]) + bytes(56)
        dev = _StubDev(write_ret=65, reads=[[], reply])
        with mock.patch.object(edifier_audio, "open_hid_device", return_value=dev):
            st = p._poll_tws("phys-tws", info, 64, 64)
        self.assertIsNotNone(st)
        self.assertEqual(st.level, 80)

        bad_dev = _StubDev(write_ret=63, reads=[[], reply])
        with mock.patch.object(edifier_audio, "open_hid_device", return_value=bad_dev):
            self.assertIsNone(p._poll_tws("phys-tws", info, 64, 64))

    def test_gamesir_exchange_accepts_padded_and_none_writes_rejects_short_and_bool(self):
        p = gamesir.GameSirProvider()
        req = gamesir.make_report12_request(0x03)
        reply = bytearray(64)
        reply[0] = 0x12
        reply[35] = 1
        reply[36] = 64

        for ok_ret in (len(req) + 1, None):
            dev = _StubDev(write_ret=ok_ret, reads=[[], bytes(reply)])
            with mock.patch.object(gamesir, "open_hid_device", return_value=dev):
                self.assertEqual(p._exchange(b"\\dev\\gs", req, 64, gamesir.parse_report12_reply), (64, True))

        for bad_ret in (0, -1, len(req) - 1, True):
            dev = _StubDev(write_ret=bad_ret, reads=[[], bytes(reply)])
            with mock.patch.object(gamesir, "open_hid_device", return_value=dev):
                self.assertIsNone(p._exchange(b"\\dev\\gs", req, 64, gamesir.parse_report12_reply))

    def test_hyperx_stinger_core_accepts_padded_feature_writes(self):
        p = hyperx_stinger_core.HyperXStingerCoreProvider()
        feat_len = 32
        conn_reply = bytearray(feat_len)
        conn_reply[0] = hyperx_stinger_core.REPORT_ID
        conn_reply[1] = 0x12
        conn_reply[11] = 0x01

        batt_reply = bytearray(feat_len)
        batt_reply[0] = hyperx_stinger_core.REPORT_ID
        batt_reply[1] = 0x12
        batt_reply[2] = 0x05
        batt_reply[9] = 0x06

        info = {
            "vendor_id": hyperx_stinger_core.HP_VID,
            "product_id": 0x0A8E,
            "feature_report_length": feat_len,
        }
        dev = _StubDev(feature_ret=65, feature_reports=[bytes(conn_reply), bytes(batt_reply)])
        with mock.patch.object(hyperx_stinger_core.time, "sleep"):
            self.assertEqual(p._query(dev, info), (100, False, ""))

        cc_reply = bytearray(feat_len)
        cc_reply[0] = hyperx_stinger_core.REPORT_ID
        cc_reply[1] = 0x12
        cc_reply[2] = 0x05
        cc_reply[9] = 0x06
        cc_info = {
            "vendor_id": hyperx_stinger_core.KINGSTON_VID,
            "product_id": next(iter(hyperx_stinger_core.CLOUD_CORE_PIDS)),
            "feature_report_length": feat_len,
        }
        cc_dev = _StubDev(feature_ret=65, feature_reports=[bytes(cc_reply)])
        with mock.patch.object(hyperx_stinger_core.time, "sleep"), \
             mock.patch.object(hyperx_stinger_core, "parse_cloud_core_reply", return_value=(70, False, "about 70%")):
            self.assertEqual(p._query(cc_dev, cc_info), (70, False, "about 70%"))

        bad_dev = _StubDev(feature_ret=feat_len - 1, feature_reports=[bytes(conn_reply), bytes(batt_reply)])
        with mock.patch.object(hyperx_stinger_core.time, "sleep"):
            self.assertIsNone(p._query(bad_dev, info))

    def test_vgn_siren_v2_accepts_padded_write(self):
        p = vgn_siren_v2.VgnSirenV2Provider()
        reply = bytearray(vgn_siren_v2.INPUT_REPORT_BYTES)
        reply[0] = vgn_siren_v2.REPORT_ID
        reply[1] = vgn_siren_v2.CMD_BATTERY
        reply[2] = vgn_siren_v2.SUBCMD_BATTERY
        reply[4] = 6  # (6 + 1) * 10 = 70%
        dev = _StubDev(write_ret=vgn_siren_v2.OUTPUT_REPORT_BYTES + 1, reads=[[], bytes(reply)])
        with mock.patch.object(vgn_siren_v2.hid_guard, "open_device", return_value=dev):
            self.assertEqual(p._query(b"\\dev\\siren-v2"), 70)

        bad_dev = _StubDev(write_ret=vgn_siren_v2.OUTPUT_REPORT_BYTES - 1, reads=[[], bytes(reply)])
        with mock.patch.object(vgn_siren_v2.hid_guard, "open_device", return_value=bad_dev):
            self.assertIsNone(p._query(b"\\dev\\siren-v2"))

    def test_zhuaudio_accepts_padded_status_and_battery_writes(self):
        p = zhuaudio.ZhuAudioProvider()
        info = {"physical_id": "zg4-pad-test"}
        # Build valid status reply (connected=True) + single-packet FF battery reply for seq=1
        status_body = bytes([0x02, 0x01])
        crc = zhuaudio.crc16(status_body)
        status_payload = b"\xAA\xCC\x00\x02" + crc.to_bytes(2, "little") + status_body
        status_raw = bytes([0xCE]) + status_payload + bytes(63 - len(status_payload))

        batt_frame = bytes([0xFF, 1, 5, 0xFE, 7, 84, 0x00, 0x00, 0xAA])
        batt_raw = bytes([0xCE]) + batt_frame + bytes(63 - len(batt_frame))

        dev = _StubDev(write_ret=65, reads=[status_raw, batt_raw])
        self.assertEqual(p._query(dev, info), (84, False, ""))

        bad_dev = _StubDev(write_ret=63, reads=[status_raw, batt_raw])
        self.assertIsNone(p._query(bad_dev, {"physical_id": "zg4-bad-test"}))


if __name__ == "__main__":
    unittest.main()

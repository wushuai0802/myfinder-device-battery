"""Red-Line-1 padded HID write regression tests for Batch K2 (10 keyboard/mouse providers)."""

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
    akko_yzw,
    asus,
    atk_mercury,
    atk_nearlink,
    aula_f87v2c,
    lamzu,
    leadjoy_zhiwan,
    leobog_gm3,
    logitech,
    lunafury,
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


class BatchK2RedLine1Tests(unittest.TestCase):
    def test_akko_yzw_accepts_padded_feature_write(self):
        p = akko_yzw.AkkoYzwProvider()
        dev = _StubDev(feature_ret=akko_yzw.FEATURE_BYTES + 8, feature_reports=[b"\x01" * akko_yzw.FEATURE_BYTES])
        with mock.patch.object(akko_yzw.time, "sleep"):
            status, parsed = p._send_and_poll_feature(dev, akko_yzw.make_battery_request(), lambda _r: (80, False))
        self.assertEqual((status, parsed), ("ok", (80, False)))

        bad_dev = _StubDev(feature_ret=akko_yzw.FEATURE_BYTES - 1, feature_reports=[b"\x01" * akko_yzw.FEATURE_BYTES])
        with mock.patch.object(akko_yzw.time, "sleep"):
            status, parsed = p._send_and_poll_feature(bad_dev, akko_yzw.make_battery_request(), lambda _r: (80, False))
        self.assertEqual((status, parsed), ("write_failed", None))

    def test_asus_exchange_accepts_padded_and_none_writes_rejects_short_and_bool(self):
        reply = [0x00, 0x12, 0x00, 0x00] + [0] * 61
        for ok_ret in (asus.PACKET_LENGTH + 8, None):
            dev = _StubDev(write_ret=ok_ret, reads=[reply])
            got, offset = asus._asus_exchange(dev, [0x00, 0x12, 0x00], (0x12, 0x00, 0x00))
            self.assertEqual(got, reply)
            self.assertEqual(offset, 1)

        for bad_ret in (0, -1, asus.PACKET_LENGTH - 1, True):
            dev = _StubDev(write_ret=bad_ret, reads=[reply])
            with self.assertRaises(ValueError):
                asus._asus_exchange(dev, [0x00, 0x12, 0x00], (0x12, 0x00, 0x00))

    def test_atk_mercury_mailbox_accepts_padded_feature_write(self):
        p = atk_mercury.AtkMercuryProvider(sleeper=lambda _s: None)
        reply = bytes(atk_mercury.REPORT_LENGTH)
        dev = _StubDev(feature_ret=atk_mercury.REPORT_LENGTH + 8, feature_reports=[reply])
        self.assertEqual(p._mailbox(dev, atk_mercury.VERSION_REQUEST), tuple(reply))

        bad_dev = _StubDev(feature_ret=atk_mercury.REPORT_LENGTH - 1, feature_reports=[reply])
        self.assertIsNone(p._mailbox(bad_dev, atk_mercury.VERSION_REQUEST))

    def test_atk_nearlink_accepts_padded_write_and_uses_valid_hid_guard_open(self):
        p = atk_nearlink.AtkNearlinkProvider()
        info = {"path": b"\\dev\\atk-nl", "product_id": 0x1156}
        dev = _StubDev(write_ret=atk_nearlink.REPORT_LEN + 1, reads=[[], b"\x04\x01"])
        # Exercise real hid_guard.open_device() to prove no TypeError on provider_name/max_writes
        fake_hid = types.SimpleNamespace(device=lambda: dev)
        with mock.patch.dict(sys.modules, {"hid": fake_hid}), \
             mock.patch.object(atk_nearlink, "parse_reply", return_value=(77, False)):
            self.assertEqual(p._query_one(info, 0x04), (77, False))

        bad_dev = _StubDev(write_ret=atk_nearlink.REPORT_LEN - 1, reads=[[], b"\x04\x01"])
        fake_hid_bad = types.SimpleNamespace(device=lambda: bad_dev)
        with mock.patch.dict(sys.modules, {"hid": fake_hid_bad}), \
             mock.patch.object(atk_nearlink, "parse_reply", return_value=(77, False)):
            self.assertIsNone(p._query_one(info, 0x04))

    def test_aula_f87v2c_accepts_padded_write(self):
        p = aula_f87v2c.AulaF87V2CProvider()
        info = {"input_report_length": 33}
        reply = bytearray(32)
        reply[0:4] = bytes([0x55, 0x10, 0x18, 0x00])
        reply[25] = 88
        dev = _StubDev(write_ret=65, reads=[bytes(reply)])
        self.assertEqual(p._query_mode(dev, info, "C"), (88, False, ""))

        bad_dev = _StubDev(write_ret=32, reads=[bytes(reply)])
        self.assertIsNone(p._query_mode(bad_dev, info, "C"))

    def test_lamzu_accepts_padded_feature_write(self):
        p = lamzu.LamzuProvider()
        dev = _StubDev(feature_ret=128, feature_reports=[b"\x00" * 65])
        with mock.patch.object(lamzu.hid_guard, "open_device", return_value=dev), \
             mock.patch.object(lamzu.time, "sleep"), \
             mock.patch.object(lamzu, "parse_feature", return_value=(91, False)):
            self.assertEqual(p._read(b"\\dev\\lamzu"), (91, False))

        bad_dev = _StubDev(feature_ret=63, feature_reports=[b"\x00" * 65])
        with mock.patch.object(lamzu.hid_guard, "open_device", return_value=bad_dev), \
             mock.patch.object(lamzu.time, "sleep"), \
             mock.patch.object(lamzu, "parse_feature", return_value=(91, False)):
            self.assertIsNone(p._read(b"\\dev\\lamzu"))

    def test_leadjoy_zhiwan_accepts_padded_write(self):
        p = leadjoy_zhiwan.LeadJoyZhiwanProvider()
        info = {"path": b"\\dev\\zhiwan"}
        reading = leadjoy_zhiwan.ZhiwanReading(
            master_battery=66,
            slave_battery=66,
            percentage=66,
            charging=True,
            charging_known=True,
            sleeping=False,
        )
        dev = _StubDev(write_ret=leadjoy_zhiwan.REPORT_BYTES + 1, reads=[[], b"\x01"])
        with mock.patch.object(leadjoy_zhiwan.hid_guard, "open_device", return_value=dev), \
             mock.patch.object(leadjoy_zhiwan, "parse_battery_reply", return_value=reading):
            self.assertEqual(p._query(info), reading)

        bad_dev = _StubDev(write_ret=leadjoy_zhiwan.REPORT_BYTES - 1, reads=[[], b"\x01"])
        with mock.patch.object(leadjoy_zhiwan.hid_guard, "open_device", return_value=bad_dev), \
             mock.patch.object(leadjoy_zhiwan, "parse_battery_reply", return_value=reading):
            self.assertIsNone(p._query(info))

    def test_leobog_gm3_accepts_padded_feature_write(self):
        p = leobog_gm3.LeobogGm3Provider()
        reply = bytes([leobog_gm3.REPORT_ID]) + bytes(leobog_gm3.REPORT_LEN - 1)
        dev = _StubDev(feature_ret=leobog_gm3.REPORT_LEN + 8, feature_reports=[reply])
        with mock.patch.object(leobog_gm3.time, "sleep"):
            self.assertEqual(p._exchange(dev, leobog_gm3.CMD_LINK, 0x00, 1), reply)

        bad_dev = _StubDev(feature_ret=leobog_gm3.REPORT_LEN - 1, feature_reports=[reply])
        with mock.patch.object(leobog_gm3.time, "sleep"):
            self.assertIsNone(p._exchange(bad_dev, leobog_gm3.CMD_LINK, 0x00, 1))

    def test_logitech_channel_request_and_register_accept_padded_writes(self):
        swid = logitech.SWIDS[1 % len(logitech.SWIDS)]
        long_reply = [0x11, 1, 0x05, (0x01 << 4) | swid, 85, 0, 0] + [0] * 13
        long_dev = _StubDev(write_ret=64, reads=[long_reply])
        short_reply = [0x10, 1, 0x81, 0x07, 0x03, 0x00, 0x00]
        short_dev = _StubDev(write_ret=20, reads=[short_reply])
        ch = object.__new__(logitech._Channel)
        ch.long = long_dev
        ch.devs = [long_dev, short_dev]
        ch.error = False
        ch.error_code = 0
        ch._swid = 0
        ch.last_reply_length = 0
        ch._feat_cache = {}
        self.assertEqual(ch.request(1, 0x05, 0x01, timeout=0.05)[:1], [85])
        self.assertEqual(ch.read_register(1, 0x07, timeout=0.05)[:3], [0x03, 0x00, 0x00])

        bad_long = _StubDev(write_ret=19, reads=[long_reply])
        bad_short = _StubDev(write_ret=6, reads=[short_reply])
        bad_ch = object.__new__(logitech._Channel)
        bad_ch.long = bad_long
        bad_ch.devs = [bad_long, bad_short]
        bad_ch.error = False
        bad_ch.error_code = 0
        bad_ch._swid = 0
        bad_ch.last_reply_length = 0
        bad_ch._feat_cache = {}
        self.assertIsNone(bad_ch.request(1, 0x05, 0x01, timeout=0.05))
        self.assertIsNone(bad_ch.read_register(1, 0x07, timeout=0.05))

    def test_lunafury_accepts_padded_and_none_writes_on_initial_and_resend(self):
        p = lunafury.LunafuryProvider()
        good_reply = bytearray(lunafury.FEATURE_BYTES)
        good_reply[0] = lunafury.FEATURE_ID
        good_reply[1] = 0xA1
        good_reply[4] = 0x02
        good_reply[6] = 0x83
        good_reply[7] = 1
        good_reply[8] = 63

        busy_reply = bytearray(lunafury.FEATURE_BYTES)
        busy_reply[0] = lunafury.FEATURE_ID
        busy_reply[1] = 0xA2

        # Initial padded write succeeds
        dev = _StubDev(feature_ret=lunafury.FEATURE_BYTES + 8, feature_reports=[bytes(good_reply)])
        with mock.patch.object(lunafury.time, "sleep"):
            self.assertEqual(p._query(dev), (63, True))

        # Resend path padded write also succeeds
        resend_reports = [bytes(busy_reply)] * lunafury.RESEND_AT + [bytes(good_reply)]
        dev_resend = _StubDev(feature_ret=lunafury.FEATURE_BYTES + 8, feature_reports=resend_reports)
        with mock.patch.object(lunafury.time, "sleep"):
            self.assertEqual(p._query(dev_resend), (63, True))
        self.assertEqual(len(dev_resend.feature_writes), 2)

        # Short or bool write rejected
        for bad_ret in (0, -1, lunafury.FEATURE_BYTES - 1, True):
            bad_dev = _StubDev(feature_ret=bad_ret, feature_reports=[bytes(good_reply)])
            with mock.patch.object(lunafury.time, "sleep"):
                self.assertIsNone(p._query(bad_dev))


if __name__ == "__main__":
    unittest.main()

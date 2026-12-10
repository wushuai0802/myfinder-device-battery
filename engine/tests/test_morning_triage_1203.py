"""Offline regression tests for 2026-12-03 morning triage device batch.

Covers:
1. LEOBOG GM3 / AULA SC380 Pro (258A:0138, #1476/#1477/#963):
   - Strict product_string.strip() == "Gaming MS" gate (isolates MCHOSE G3 #1398).
   - Feature 0x09 (520B) descriptor proof, MI_01 FF02:0002, USB parent & path check.
   - Read-only 3-command sequence (05 01 signature -> 07 00 link -> 09 01 battery),
     never sending 0x04 settings write or 0x44 settings read.
   - Unknown signature, unlinked/asleep mouse, and invalid battery values rejected.
2. Rapoo MT760 (24AE:1870, #1463) and MT560 dual-collection disambiguation (#1371):
   - MT760 accepts FF00:0002 Input 0xBB 7B capture (BB B0 01 40 06 01 58 -> 88%),
     strictly rejects FF00:000E, zero writes.
   - MT560 disambiguates FF00:000E (BA/32 only) + FF00:0002 (BB/7) safely, while
     still rejecting dual-BB ambiguity and unproven siblings.
3. MCHOSE V2 (5253:1020 / 3837:100B, #1453/#1449):
   - Keeps strictly report 0x11 cmd 0x06 only (never falls back to 0x12).
   - Uses 65-byte buffer on collections declaring FeatureReportByteLength == 65
     (or when 21-byte HidD_GetFeature raises OSError on Windows).
4. Shared OEM 248A:5B2F/5B2E neutral naming (#1465):
   - No longer hard-labels Inphic IN9 / shared 248A mice as "Delux M800 Pro".
"""
from __future__ import annotations

import types
import unittest
from unittest.mock import patch

from providers import leobog_gm3 as gm3
from providers import mchose as M
from providers import rapoo_mt560 as mt
from test_families import FakeDevice, collection, poll as poll_families
from test_rapoo import descriptor as vt_descriptor, fixture as rapoo_fixture
from test_rapoo_mt560 import descriptor as mt560_descriptor, report as mt_report


def _gm3_info(**overrides):
    info = {
        "vendor_id": 0x258A,
        "product_id": 0x0138,
        "interface_number": 1,
        "usage_page": 0xFF02,
        "usage": 0x0002,
        "product_string": "Gaming MS ",
        "manufacturer_string": "SINOWEALTH",
        "physical_id": r"pnp:usb\vid_258a&pid_0138\7&4375b3&1&4",
        "path": br"\\?\hid#vid_258a&pid_0138&mi_01&col07#sample",
        "feature_report_length": 520,
        "feature_report_sizes": {"9": 520},
    }
    info.update(overrides)
    return info


def _gm3_reply(command, argument, payload):
    frame = [
        0x09,
        0x00,
        command,
        argument,
        0x01,
        0x00,
        len(payload) & 0xFF,
        (len(payload) >> 8) & 0xFF,
    ] + list(payload)
    frame[1] = sum(frame[2:8]) & 0xFF
    return frame + [0] * (520 - len(frame))


class FakeGm3Device:
    def __init__(self, replies):
        self._replies = list(replies)
        self.opened = []
        self.sent = []
        self.gets = []
        self.closed = 0

    def open_path(self, path):
        self.opened.append(path)

    def send_feature_report(self, data):
        self.sent.append(bytes(data))
        return len(data)

    def get_feature_report(self, report_id, length):
        self.gets.append((report_id, length))
        return self._replies.pop(0) if self._replies else []

    def close(self):
        self.closed += 1


class LeobogGm3Tests(unittest.TestCase):
    def _poll(self, inventory, replies):
        dev = FakeGm3Device(replies)
        fake_hid = types.SimpleNamespace(device=lambda: dev)
        fake_hidlist = types.SimpleNamespace(
            enumerate=lambda vid=0: [d for d in inventory if not vid or d.get("vendor_id") == vid]
        )
        with patch.object(gm3.hid, "device", fake_hid.device), \
             patch.object(gm3, "hidlist", fake_hidlist), \
             patch.object(gm3.time, "sleep", lambda *_: None):
            provider = gm3.LeobogGm3Provider()
            statuses = provider.poll()
            return statuses, provider.diagnostics(), dev

    def test_leobog_gm3_hardware_capture_reads_65_percent(self):
        # Exact #1477 hardware capture frames:
        # 05 01 -> 04 00 00 00 00 22; 07 00 -> arg 0x01 val 0x01; 09 01 -> 0x41 (65%)
        replies = [
            _gm3_reply(0x05, 0x01, [0x04, 0x00, 0x00, 0x00, 0x00, 0x22]),
            _gm3_reply(0x07, 0x01, [0x01]),
            _gm3_reply(0x09, 0x01, [0x41]),
        ]
        statuses, _, dev = self._poll([_gm3_info()], replies)
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging, st.charging_known), ("LEOBOG GM3", 65, False, False))
        self.assertEqual((st.kind, st.source, st.verification_level), ("mouse", "leobog_gm3", "C"))
        self.assertEqual(len(dev.sent), 3)
        self.assertTrue(all(len(frame) == 520 and frame[0] == 0x09 for frame in dev.sent))
        # Commands strictly 05 -> 07 -> 09, never 04 or 44.
        self.assertEqual([frame[2] for frame in dev.sent], [0x05, 0x07, 0x09])
        self.assertEqual(dev.closed, 1)

    def test_aula_sc380_pro_signature_identified_distinctly(self):
        replies = [
            _gm3_reply(0x05, 0x01, [0x04, 0x00, 0x00, 0x00, 0x00, 0x2E]),
            _gm3_reply(0x07, 0x00, [0x01]),
            _gm3_reply(0x09, 0x01, [0x50]),
        ]
        statuses, _, dev = self._poll([_gm3_info(product_string="Gaming MS")], replies)
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level), ("AULA SC380 Pro", 80))
        self.assertEqual([frame[2] for frame in dev.sent], [0x05, 0x07, 0x09])

    def test_mchose_g3_shared_pid_never_opened(self):
        # #1398 MCHOSE G3 shares 258A:0138 + FF02:0002 with product_string "Wireless Mouse".
        mchose_g3 = _gm3_info(product_string="Wireless Mouse")
        statuses, diags, dev = self._poll([mchose_g3], [])
        self.assertEqual(statuses, [])
        self.assertEqual(dev.opened, [])
        self.assertEqual(dev.sent, [])
        self.assertTrue(any("Gaming MS" in d for d in diags))

    def test_unknown_signature_stops_after_identify_without_link_or_battery_query(self):
        replies = [_gm3_reply(0x05, 0x01, [0x04, 0x00, 0x00, 0x00, 0x00, 0x99])]
        statuses, diags, dev = self._poll([_gm3_info()], replies)
        self.assertEqual(statuses, [])
        self.assertEqual([frame[2] for frame in dev.sent], [0x05])
        self.assertTrue(any("signature" in d and "040000000099" in d for d in diags))
        self.assertLessEqual(len(diags[0]), 48)

    def test_unlinked_mouse_stops_without_battery_query(self):
        replies = [
            _gm3_reply(0x05, 0x01, [0x04, 0x00, 0x00, 0x00, 0x00, 0x22]),
            _gm3_reply(0x07, 0x00, [0x00]),
        ]
        statuses, _, dev = self._poll([_gm3_info()], replies)
        self.assertEqual(statuses, [])
        self.assertEqual([frame[2] for frame in dev.sent], [0x05, 0x07])

    def test_unproven_feature_length_or_wrong_interface_never_opens(self):
        for bad in (
            _gm3_info(feature_report_length=519, feature_report_sizes={"9": 519}),
            _gm3_info(feature_report_sizes=None),
            _gm3_info(interface_number=0),
            _gm3_info(physical_id="collection:unresolved"),
            _gm3_info(path=br"\\?\hid#vid_258a&pid_0139&mi_01#wrong"),
        ):
            with self.subTest(bad=bad):
                statuses, _, dev = self._poll([bad], [])
                self.assertEqual(statuses, [])
                self.assertEqual(dev.opened, [])
                self.assertEqual(dev.sent, [])

    def test_make_request_refuses_write_command(self):
        with self.assertRaises(ValueError):
            gm3.make_request(0x04, 0x00, 1)
        with self.assertRaises(ValueError):
            gm3.make_request(0x44, 0x00, 400)


class RapooMt760AndMt560Tests(unittest.TestCase):
    def _mt760(self, **changes):
        info = vt_descriptor(
            pid=0x1870,
            physical=r"pnp:usb\vid_24ae&pid_1870\20220811",
            usage=0x0002,
            input_report_length=7,
            input_report_sizes={"187": 7},
        )
        info["path"] = br"\\?\hid#vid_24ae&pid_1870&mi_01&col06#mt760"
        info.update(changes)
        return info

    def test_mt760_live_capture_reads_88_percent_with_zero_writes(self):
        # Exact #1463 live capture: BB B0 01 40 06 01 58 -> 88%
        live_frame = [0xBB, 0xB0, 0x01, 0x40, 0x06, 0x01, 0x58]
        with rapoo_fixture([live_frame], [self._mt760()]) as bus:
            provider = mt.RapooMT560Provider()
            try:
                status, = provider.poll()
                self.assertEqual((status.name, status.level, status.charging_known), ("Rapoo MT760", 88, False))
                self.assertEqual((status.source, status.verification_level), ("rapoo_mt560", "C"))
                self.assertEqual(bus.forbidden, [])
            finally:
                provider.close()

    def test_mt760_rejects_ff00_000e_collection(self):
        with rapoo_fixture([mt_report(88)], [self._mt760(usage=0x000E)]) as bus:
            provider = mt.RapooMT560Provider()
            try:
                self.assertEqual(provider.poll(), [])
                self.assertEqual(bus.opened, [])
                self.assertEqual(bus.forbidden, [])
            finally:
                provider.close()

    def test_mt560_issue_1371_disambiguates_ff00_000e_ba32_and_ff00_0002_bb7(self):
        col_000e = mt560_descriptor(
            path=br"\\?\hid#vid_24ae&pid_1872&mi_01&col05#mt560-000e",
            usage=0x000E,
            input_report_length=32,
            input_report_sizes={"186": 32},
        )
        col_0002 = mt560_descriptor(
            path=br"\\?\hid#vid_24ae&pid_1872&mi_01&col06#mt560-0002",
            usage=0x0002,
            input_report_length=7,
            input_report_sizes={"187": 7},
        )
        with rapoo_fixture([mt_report(77)], [col_000e, col_0002]) as bus:
            provider = mt.RapooMT560Provider()
            try:
                status, = provider.poll()
                self.assertEqual((status.name, status.level), ("Rapoo MT560", 77))
                self.assertEqual(bus.opened, [col_0002["path"]])
                self.assertEqual(bus.forbidden, [])
            finally:
                provider.close()

    def test_mt560_rejects_dual_bb_ambiguity(self):
        col_000e = mt560_descriptor(
            path=br"\\?\hid#vid_24ae&pid_1872&mi_01&col05#mt560-000e",
            usage=0x000E,
            input_report_length=7,
            input_report_sizes={"187": 7},
        )
        col_0002 = mt560_descriptor(
            path=br"\\?\hid#vid_24ae&pid_1872&mi_01&col06#mt560-0002",
            usage=0x0002,
            input_report_length=7,
            input_report_sizes={"187": 7},
        )
        with rapoo_fixture([mt_report(77)], [col_000e, col_0002]) as bus:
            provider = mt.RapooMT560Provider()
            try:
                self.assertEqual(provider.poll(), [])
                self.assertEqual(bus.opened, [])
            finally:
                provider.close()


class MchoseV2FeatureLengthRegressionTests(unittest.TestCase):
    def _reply_0x11(self, level=82, vid=0x5253, buf_len=65):
        pay = bytearray(20)
        pay[0] = M.CMD_STATUS
        pay[1:3] = vid.to_bytes(2, "little")
        pay[3:5] = (0x0020).to_bytes(2, "little")
        pay[9] = 0x09
        pay[10] = level
        pay[11] = 0x00
        inv = bytes(b ^ 0xFF for b in pay)
        return bytes([M.SHORT_REPORT]) + inv + b"\x00" * (buf_len - 21)

    def test_v2_uses_65_byte_buffer_for_report_0x11_when_caps_feature_is_65(self):
        sent = []
        gets = []
        reply = self._reply_0x11(level=82, buf_len=65)

        class Fake65Hid:
            def open_path(self, path):
                pass

            def send_feature_report(self, data):
                sent.append(bytes(data))
                if len(data) != 65:
                    raise OSError("Windows HidD_SetFeature requires 65-byte buffer")
                return len(data)

            def get_feature_report(self, report_id, length):
                gets.append((report_id, length))
                if length != 65:
                    raise OSError("Windows HidD_GetFeature requires 65-byte buffer")
                return list(reply)

            def close(self):
                pass

        cfg = {
            "vendor_id": 0x5253,
            "product_id": 0x1020,
            "path": b"a7pro-ff01",
            "interface_number": 2,
            "usage_page": 0xFF01,
            "usage": 1,
            "product_string": "MCHOSE A7 Pro",
            "feature_report_length": 65,
        }
        with patch.object(M, "hid", types.SimpleNamespace(device=lambda: Fake65Hid())), \
             patch.object(M, "hidlist", types.SimpleNamespace(enumerate=lambda vid=0: [cfg] if vid == 0x5253 else [])), \
             patch.object(M.time, "sleep", lambda *_: None):
            provider = M.MchoseProvider(running=lambda *_: False)
            out = provider.poll()
        self.assertEqual(len(out), 1)
        self.assertEqual((out[0].name, out[0].level), ("MCHOSE A7 Pro", 82))
        self.assertEqual(len(sent), 1)
        self.assertEqual(len(sent[0]), 65)
        self.assertEqual(sent[0][0], M.SHORT_REPORT)
        self.assertEqual(sent[0][1], M.CMD_STATUS ^ 0xFF)
        self.assertEqual(sent[0][21:], b"\x00" * 44)
        self.assertEqual(gets, [(M.SHORT_REPORT, 65)])

    def test_v2_falls_back_from_21b_io_error_to_65b_on_same_report_0x11_only(self):
        sent = []
        gets = []
        reply = self._reply_0x11(level=64, vid=0x3837, buf_len=65)

        class Fake65OnlyHid:
            def open_path(self, path):
                pass

            def send_feature_report(self, data):
                sent.append(bytes(data))
                return len(data)

            def get_feature_report(self, report_id, length):
                gets.append((report_id, length))
                if length < 65:
                    raise OSError("ERROR_INVALID_USER_BUFFER")
                return list(reply)

            def close(self):
                pass

        cfg = {
            "vendor_id": 0x3837,
            "product_id": 0x100B,
            "path": b"a7v2-ff01",
            "interface_number": 2,
            "usage_page": 0xFF01,
            "usage": 1,
            "product_string": "MCHOSE A7 V2 Ultra+",
        }
        with patch.object(M, "hid", types.SimpleNamespace(device=lambda: Fake65OnlyHid())), \
             patch.object(M, "hidlist", types.SimpleNamespace(enumerate=lambda vid=0: [cfg] if vid == 0x3837 else [])), \
             patch.object(M.time, "sleep", lambda *_: None):
            provider = M.MchoseProvider(running=lambda *_: False)
            out = provider.poll()
        self.assertEqual(len(out), 1)
        self.assertEqual((out[0].name, out[0].level), ("MCHOSE A7 V2 Ultra+", 64))
        # Every sent frame is strictly report 0x11, never 0x12.
        self.assertTrue(all(frame[0] == M.SHORT_REPORT for frame in sent))
        self.assertIn((M.SHORT_REPORT, 65), gets)


class Shared248aNamingTests(unittest.TestCase):
    def test_shared_248a_5b2f_uses_neutral_name_not_delux(self):
        from test_battery_hub_batch1 import FeatureDevice
        from families import runner

        row = collection(
            vendor_id=0x248A,
            product_id=0x5B2F,
            product_string="Wireless-Receiver",
            usage_page=0xFF00,
            usage=1,
            path=b"in9-ff00",
            physical_id=r"pnp:usb\vid_248a&pid_5b2f\rx1",
            feature_report_length=33,
            feature_report_sizes={"12": 33},
        )
        reply = bytearray(33)
        reply[0], reply[2], reply[18], reply[19] = 0x0C, 0x20, 86, 0x00
        dev = FeatureDevice(feature_replies=[bytes(reply)])
        with patch.object(runner.time, "sleep", lambda *_: None):
            statuses, _ = poll_families([row], dev)
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 86)
        self.assertEqual(statuses[0].name, "2.4G 无线鼠标（248A）")
        self.assertNotIn("Delux", statuses[0].name)


if __name__ == "__main__":
    unittest.main()

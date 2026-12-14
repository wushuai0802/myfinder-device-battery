"""Offline regression tests for 2026-12-06 Wave 6:
- Gate relaxations: aula_sc360se (249A:5C2F sizes=None), mchose A5V2/K7/A5Ultra/A5 1st-gen,
  mchose_v9pro2 (&rev_xxxx + 00 04 22 async push)
- Official driver disassembly: SAVAGE SG5/SG6/SG7 Pro (38C4:C795/C746..C750),
  AULA 38A6 headsets (0001/001A/0025/0027/0029)
- Open-source fusion: AULA X5 (38A6:28F9), BY-tech 372E (IPI 雾 10F9, PIAO 1014, RK M3, L9 X1),
  SXS W910 (B6A4:4101), Darmoshark M3 PRO (1915:0725/0734/072D)
"""
from __future__ import annotations

import pathlib
import sys
import types
import unittest
from unittest import mock

ENGINE = pathlib.Path(__file__).resolve().parents[1]
TESTS = pathlib.Path(__file__).resolve().parent
for p in (str(TESTS), str(ENGINE)):
    if p not in sys.path:
        sys.path.insert(0, p)

import _hidstub  # noqa: F401
import families
from families import runner as family_runner
from providers import aula_sc360se, eweadn_s9pro, langtu_m8led, mchose, mchose_v9pro2


class _FakeDev:
    def __init__(self, reads=None, features=None):
        self.opened = []
        self.writes = []
        self.feat_sent = []
        self.feat_gets = []
        self.closed = False
        self._reads = list(reads or [])
        self._features = list(features or [])

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        b = bytes(data)
        self.writes.append(b)
        return len(b)

    def read(self, length, timeout_ms=0):
        return self._reads.pop(0) if self._reads else b""

    def send_feature_report(self, data):
        b = bytes(data)
        self.feat_sent.append(b)
        return len(b)

    def get_feature_report(self, report_id, length):
        self.feat_gets.append((report_id, length))
        return self._features.pop(0) if self._features else b""

    def close(self):
        self.closed = True


class Wave6Tests(unittest.TestCase):
    def test_aula_sc360se_accepts_33b_without_per_id_sizes_and_rejects_conflicts(self):
        info_no_sizes = {
            "vendor_id": 0x249A,
            "product_id": 0x5C2F,
            "interface_number": 2,
            "usage_page": 0x0001,
            "usage": 0x0000,
            "product_string": "Wireless-Receiver",
            "physical_id": r"pnp:usb\vid_249a&pid_5c2f&rev_0184\xctech1",
            "path": rb"\\?\hid#vid_249a&pid_5c2f&mi_02#xctech1",
            "input_report_length": 33,
            "output_report_length": 33,
            "input_report_sizes": None,
            "output_report_sizes": None,
        }
        self.assertTrue(aula_sc360se._reports_proven(info_no_sizes))
        self.assertFalse(aula_sc360se._reports_proven(dict(info_no_sizes, input_report_sizes={"1": 33})))
        self.assertFalse(aula_sc360se._reports_proven(dict(info_no_sizes, output_report_length=64)))

        reply = [0] * 32
        reply[0], reply[1], reply[12], reply[13], reply[14] = 0x10, 0x00, 0x01, 82, 0x01
        dev = _FakeDev(reads=[b"", reply])
        fake_hid = types.SimpleNamespace(device=lambda: dev)
        with mock.patch.dict(sys.modules, {"hid": fake_hid}), \
             mock.patch.object(aula_sc360se, "hid", fake_hid), \
             mock.patch.object(aula_sc360se.hidlist, "enumerate", side_effect=lambda vid: [info_no_sizes] if vid == 0x249A else []):
            prov = aula_sc360se.AulaSc360SeProvider(running=lambda _: False)
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging), (82, True))

    def test_mchose_a5v2_unblocked_without_cross_interface_topology_and_a5_f017_f018(self):
        self.assertIn(0xF017, mchose.A5_PIDS)
        self.assertIn(0xF018, mchose.A5_PIDS)
        info = {
            "vendor_id": 0x3837,
            "product_id": 0x100C,
            "usage_page": 0xFF01,
            "usage": 0x0001,
            "product_string": "MCHOSE A5 V2 Ultra",
            "physical_id": r"pnp:usb\vid_3837&pid_100c&rev_0100\a5v2",
            "path": rb"\\?\hid#vid_3837&pid_100c&mi_02&col03#a5v2",
            "feature_report_length": 21,
            "feature_report_sizes": None,
        }
        picked = mchose.MchoseProvider()._pick_a5v2([info])
        self.assertIs(picked, info)
        self.assertIsNone(mchose.MchoseProvider()._pick_a5v2([dict(info, feature_report_proof="failed")]))
        self.assertIsNone(mchose.MchoseProvider()._pick_a5v2([dict(info, feature_report_sizes={"18": 21})]))

    def test_mchose_v9pro2_accepts_rev_parent_and_async_000422_topic(self):
        frame = bytearray(64)
        frame[0:8] = bytes([0x55, 0xAA, 0x01, 0x00, 0x03, 0x00, 0x04, 0x22])
        frame[8] = 0x01   # online
        frame[9] = 0x80 | 67  # 67% charging
        self.assertEqual(mchose_v9pro2.parse_reply(bytes(frame)), (67, True, ""))

        info = {
            "vendor_id": 0x3837,
            "product_id": 0x6013,
            "usage_page": 0xFF07,
            "usage": 0x0222,
            "product_string": "MCHOSE R9",
            "physical_id": r"pnp:usb\vid_3837&pid_6013&rev_0102\r9unit",
            "path": rb"\\?\hid#vid_3837&pid_6013&mi_03#r9unit",
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"85": 64},
            "output_report_sizes": {"85": 64},
        }
        self.assertIs(mchose_v9pro2.MchoseV9Pro2Provider()._pick([info]), info)

    def test_savage_sg_declarative_family_from_esapi_disassembly(self):
        loaded = families.load()
        spec = loaded["savage_sg"]
        pids = {(d.vendor_id, d.product_id) for d in spec.devices}
        self.assertEqual(pids, {(0x38C4, 0xC795), (0x38C4, 0xC746), (0x38C4, 0xC747), (0x38C4, 0xC748), (0x38C4, 0xC750)})
        reply = bytes([0x8B, 76]) + bytes(62)
        out = family_runner.parse(spec.reads[0].reply, reply)
        self.assertEqual((out.kind, out.level, out.charging_known), ("reading", 76, False))
        self.assertEqual(family_runner.parse(spec.reads[0].reply, bytes([0x8B, 0]) + bytes(62)).kind, "rejected")
        self.assertEqual(family_runner.parse(spec.reads[0].reply, bytes([0x8A, 76]) + bytes(62)).kind, "rejected")

    def test_aula_headset_38a6_and_constant_output_proof(self):
        loaded = families.load()
        spec = loaded["aula_headset_38a6"]
        pids = {(d.vendor_id, d.product_id) for d in spec.devices}
        self.assertTrue({(0x38A6, 0x0001), (0x38A6, 0x001A), (0x38A6, 0x0025), (0x38A6, 0x0027), (0x38A6, 0x0029)}.issubset(pids))
        r = spec.reads[0].reply
        self.assertEqual(
            (family_runner.parse(r, bytes([0x55, 0x65, 85, 0x02]) + bytes(60)).level,
             family_runner.parse(r, bytes([0x55, 0x65, 85, 0x02]) + bytes(60)).charging),
            (85, False),
        )
        chg_03 = family_runner.parse(r, bytes([0x55, 0x65, 62, 0x03]) + bytes(60))
        self.assertEqual((chg_03.kind, chg_03.level, chg_03.charging, chg_03.charging_known), ("reading", 62, True, True))
        chg_00 = family_runner.parse(r, bytes([0x55, 0x65, 63, 0x00]) + bytes(60))
        self.assertEqual((chg_00.kind, chg_00.level, chg_00.charging), ("reading", 63, True))
        full_04 = family_runner.parse(r, bytes([0x55, 0x65, 100, 0x04]) + bytes(60))
        self.assertEqual((full_04.kind, full_04.level, full_04.charging), ("reading", 100, True))
        self.assertEqual(family_runner.parse(r, bytes([0x55, 0x65, 0, 0x1A]) + bytes(60)).kind, "asleep")

        const_info = {
            "vendor_id": 0x38A6,
            "product_id": 0x001A,
            "usage_page": 0xFF90,
            "usage": 0x0001,
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"85": 64},
            "output_report_sizes": None,
            "output_constant_only": True,
            "path": rb"\\?\hid#vid_38a6&pid_001a&mi_00#g7",
            "physical_id": r"pnp:usb\vid_38a6&pid_001a\g7",
        }
        self.assertTrue(families.proven(spec, const_info))

    def test_aula_x5_and_darmoshark_m3pro_declarative_families(self):
        loaded = families.load()
        x5 = loaded["aula_x5"]
        self.assertEqual(x5.kind, "mouse")
        self.assertEqual([(d.vendor_id, d.product_id) for d in x5.devices], [(0x38A6, 0x28F9), (0x38A6, 0x28FD), (0x38A6, 0x2F1A)])
        gate_on = bytes([0x0A, 0xD0, 0x00, 0x00, 0x01]) + bytes(59)
        bat = bytearray(64)
        bat[0:4] = bytes([0x0A, 0x81, 0x00, 0x00])
        bat[17] = 0x01
        bat[18] = 91
        dev = _FakeDev(reads=[gate_on, bytes(bat)])
        out = family_runner.run(dev, x5, x5.reads[0])
        self.assertEqual((out.kind, out.level, out.charging, out.charging_known), ("reading", 91, True, True))

        wl = {(d.vendor_id, d.product_id) for d in loaded["waizowl_ogm_8k"].devices}
        self.assertTrue({(0x1915, 0x0725), (0x1915, 0x0734)}.issubset(wl))
        wd = {(d.vendor_id, d.product_id) for d in loaded["darmoshark_n5_wired"].devices}
        self.assertIn((0x1915, 0x072D), wd)

    def test_bytech_372e_ipi_wu_piao_and_seq2_models(self):
        self.assertEqual(eweadn_s9pro.make_request(0)[:7], [0x03, 0x20, 0x50, 0x00, 0x00, 0x4F, 0x81])
        self.assertEqual(eweadn_s9pro.make_request(2)[:7], [0x03, 0x22, 0x50, 0x00, 0x02, 0x4F, 0x81])
        # PIAO reply format: reply[1]==0x50, 1<=reply[3]<=58, reply[5]==0x4F -> reply[7]
        piao_reply = [0] * 64
        piao_reply[0], piao_reply[1], piao_reply[2], piao_reply[3], piao_reply[4], piao_reply[5], piao_reply[7] = (
            0x03, 0x50, 0x00, 0x02, 0x00, 0x4F, 0x80 | 55
        )
        self.assertEqual(eweadn_s9pro.parse_reply(piao_reply), (55, True, ""))

        # IPI PIAO (372E:1014): seq=0 retries up to 4 read-only get_feature_report calls on Feature 03
        info_piao = {"vendor_id": 0x372E, "product_id": 0x1014}
        dev_seq0 = _FakeDev(features=[[0] * 64, [0] * 64, [0] * 64, piao_reply])
        with mock.patch.object(eweadn_s9pro.time, "sleep"):
            reading0 = eweadn_s9pro.EweadnS9ProProvider()._query(dev_seq0, info_piao)
        self.assertEqual(reading0, (55, True, ""))
        self.assertEqual([f[4] for f in dev_seq0.feat_sent], [0])
        self.assertEqual(len(dev_seq0.feat_gets), 4)

        # PIAO also accepts subcommand 0x81/0x01/0x00 echo at byte[5] with short len 1 <= reply[3] < 7
        for sub in (0x81, 0x01, 0x00):
            sub_reply_seq0 = [0] * 64
            sub_reply_seq0[0], sub_reply_seq0[1], sub_reply_seq0[2], sub_reply_seq0[3], sub_reply_seq0[4], sub_reply_seq0[5], sub_reply_seq0[6] = (
                0x03, 0x50, 0x00, 0x02, 0x00, sub, 64
            )
            self.assertIsNone(eweadn_s9pro.parse_reply(sub_reply_seq0))
            self.assertEqual(eweadn_s9pro.parse_reply(sub_reply_seq0, piao_subcmd=True), (64, False, ""))
            dev2 = _FakeDev(features=[[0] * 64, [0] * 64, [0] * 64, sub_reply_seq0])
            with mock.patch.object(eweadn_s9pro.time, "sleep"):
                r2 = eweadn_s9pro.EweadnS9ProProvider()._query(dev2, info_piao)
            self.assertEqual(r2, (64, False, ""))
            self.assertEqual([f[4] for f in dev2.feat_sent], [0])
            self.assertEqual(len(dev2.feat_gets), 4)

        # SEQ2_PIDS (e.g. RK M3 0x1019) sends seq=2 and accepts reply[4] in {0, 2} (beta.1 compatible)
        piao_reply_seq2 = list(piao_reply)
        piao_reply_seq2[4] = 2
        self.assertEqual(eweadn_s9pro.parse_reply(piao_reply, expected_seq=2), (55, True, ""))
        self.assertEqual(eweadn_s9pro.parse_reply(piao_reply_seq2, expected_seq=2), (55, True, ""))
        piao_reply_seq1 = list(piao_reply)
        piao_reply_seq1[4] = 1
        self.assertIsNone(eweadn_s9pro.parse_reply(piao_reply_seq1, expected_seq=2))
        dev_seq2 = _FakeDev(features=[piao_reply_seq2])
        with mock.patch.object(eweadn_s9pro.time, "sleep"):
            reading2 = eweadn_s9pro.EweadnS9ProProvider()._query(dev_seq2, {"vendor_id": 0x372E, "product_id": 0x1019})
        self.assertEqual(reading2, (55, True, ""))
        self.assertEqual([f[4] for f in dev_seq2.feat_sent], [2])

        # IPI 雾 (372E:10F9 & wired 372E:10F8) is now owned by declarative bytech_mouse_uni (FF04:0001 08/64)
        self.assertNotIn(0x10F9, eweadn_s9pro.PIDS)
        wu = families.load()["bytech_mouse_uni"]
        self.assertEqual([(d.vendor_id, d.product_id) for d in wu.devices], [(0x372E, 0x10F9), (0x372E, 0x10F8)])
        cap_hs = bytes.fromhex("08 FD 00 23 00 00 00 00 02 01 10 00 40 84").ljust(64, b"\0")
        cap_bat = bytes.fromhex("08 02 00 00 04 01 01 1F 00 D0").ljust(64, b"\0")
        wu_dev = _FakeDev(reads=[cap_hs, cap_bat])
        out = family_runner.run(wu_dev, wu, wu.reads[0])
        self.assertEqual((out.kind, out.level, out.charging, out.charging_known), ("reading", 31, False, True))

    def test_sxs_w910_in_langtu_m8led_provider(self):
        req = langtu_m8led.make_request(7, pid=0x4101)
        self.assertEqual(req[:9], [0x06, 0x00, 0x01, 0x81, 7, 0, 0, 0, 0x03])
        rep = list(req)
        rep[9] = 0x01
        rep[10] = 0x80 | 64
        self.assertEqual(langtu_m8led.parse_reply(rep, pid=0x4101, seq=7), 64)
        self.assertIsNone(langtu_m8led.parse_reply(rep, pid=0x4101, seq=8))
        info = {
            "vendor_id": 0xB6A4,
            "product_id": 0x4101,
            "usage_page": 0xFF01,
            "usage": 0x0001,
            "path": rb"\\?\hid#vid_b6a4&pid_4101&mi_01#w910",
            "physical_id": r"pnp:usb\vid_b6a4&pid_4101\w910",
            "feature_report_length": 41,
            "feature_report_sizes": None,
        }
        self.assertTrue(langtu_m8led._feature_proven(info))


if __name__ == "__main__":
    unittest.main()

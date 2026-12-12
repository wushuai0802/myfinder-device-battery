"""Offline regression tests for 2026-12-12 evening triage fixes & adaptations:
- #2853 Rapoo VT9 PRO wired (24AE:4405) converged to passive FF00:0002 Input 0xBB
- #2834 ATK Z87 (373B:1012 / 1013) builtin family atk_z87_ff1c (Grade C)
- #2837 ATK A87 Ultra / BYKB 20B (373B:1242/1244/124B) via vgn_v4_keyboard + pulsar exclusion
- #2838 EWEADN X98 Pro (372E:106C product_string="X98") model name disambiguation
- #2846 ATK A87 PRO (373B:111F) transient miss grace & unplug cleanup
- #2850/#2829 HECATE G5 Max diagnostics <= 48 chars in reader_health_summary
- #2830/#2647 1D57:FA65 ver=0016 ("2.4G 8K HS Receiver") zero feature caps fallback
"""
from __future__ import annotations

import pathlib
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch

ENGINE = pathlib.Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import _hidstub  # noqa: F401
import diagnostics_projection as DP
import families
from families.runner import parse as parse_family_reply
from providers import atk_hfd_keyboard as HFD
from providers import eweadn_x98_8k as X98
from providers import fa6x_passive as FA6X
from providers import hecate_g5max as HECATE
from providers import pulsar as PULSAR
from providers import rapoo_vt9 as VT9
from providers import vgn_v4_keyboard as VGN4
from standardhid import Caps
import topology


class Rapoo4405PassiveTests(unittest.TestCase):
    def test_4405_uses_passive_ff00_0002_only_never_reads_feature_0x2a(self):
        self.assertIn(0x4405, VT9.PASSIVE_ONLY_COLLECTIONS)
        phys = r"pnp:usb\vid_24ae&pid_4405\5&2853"
        col_feat = {
            "vendor_id": 0x24AE,
            "product_id": 0x4405,
            "usage_page": 0xFF0B,
            "usage": 0x0104,
            "physical_id": phys,
            "path": rb"\\?\hid#vid_24ae&pid_4405&mi_01&col07#2853",
            "feature_report_length": 61,
            "feature_report_sizes": {"42": 61},
        }
        col_bb = {
            "vendor_id": 0x24AE,
            "product_id": 0x4405,
            "usage_page": 0xFF00,
            "usage": 0x0002,
            "physical_id": phys,
            "path": rb"\\?\hid#vid_24ae&pid_4405&mi_01&col05#2853",
            "input_report_length": 7,
            "input_report_sizes": {"187": 7},
        }
        col_bc = {
            "vendor_id": 0x24AE,
            "product_id": 0x4405,
            "usage_page": 0xFF00,
            "usage": 0x0002,
            "physical_id": phys,
            "path": rb"\\?\hid#vid_24ae&pid_4405&mi_01&col06#2853",
            "input_report_length": 10,
            "input_report_sizes": {"188": 10},
        }
        opened = []
        writes = []

        class _Dev:
            def open_path(self, p):
                opened.append(p)
                self._reads = [[0xBB, 0xB0, 0x43, 0xDC, 0x05, 0x01, 43]] if p == col_bb["path"] else []

            def write(self, data):
                writes.append(data)
                return len(data)

            def get_feature_report(self, _rid, _size):
                raise AssertionError("24AE:4405 must never query Feature 0x2A")

            def read(self, _n, _ms=0):
                return self._reads.pop(0) if self._reads else []

            def close(self):
                pass

        prov = VT9.RapooVT9Provider()
        try:
            with patch.object(VT9.hidlist, "enumerate", return_value=[col_feat, col_bc, col_bb]), \
                 patch.object(VT9.hid, "device", _Dev):
                statuses = prov.poll()
            self.assertEqual(len(statuses), 1)
            self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].charging_known),
                             ("Rapoo VT9 PRO", 43, False))
            self.assertEqual(opened, [col_bb["path"]])
            self.assertEqual(writes, [])
        finally:
            prov.close()


class AtkZ87Family2834Tests(unittest.TestCase):
    def test_builtin_atk_z87_ff1c_parses_live_captures(self):
        fam = families.builtin_families()["atk_z87_ff1c"]
        self.assertEqual(fam.kind, "keyboard")
        self.assertEqual(fam.level, "C")
        self.assertEqual({(d.vendor_id, d.product_id) for d in fam.devices},
                         {(0x373B, 0x1012), (0x373B, 0x1013)})
        self.assertEqual(fam.collections, ((0xFF1C, 0x0092),))
        self.assertEqual(len(fam.reads), 1)
        read_spec = fam.reads[0]
        self.assertEqual(read_spec.request, bytes.fromhex("04 00 00 1A 06"))

        wired_reply = bytes([0x04, 0x00, 0x00, 0x1A, 0x06, 0x00, 0x00, 0x00, 0x64, 0x02]) + bytes(54)
        dongle_reply = bytes([0x04, 0x00, 0x00, 0x1A, 0x06, 0x00, 0x00, 0x00, 0x5A, 0x00]) + bytes(54)
        asleep_reply = bytes([0x04, 0x00, 0x00, 0x1A, 0x06, 0x00, 0x00, 0x00, 0x00, 0x00]) + bytes(54)
        wrong_reply = bytes([0x04, 0x00, 0x00, 0x1A, 0x05, 0x00, 0x00, 0x00, 0x5A, 0x00]) + bytes(54)

        r1 = parse_family_reply(read_spec.reply, wired_reply)
        self.assertEqual((r1.kind, r1.level, r1.charging, r1.charging_known), ("reading", 100, True, True))
        r2 = parse_family_reply(read_spec.reply, dongle_reply)
        self.assertEqual((r2.kind, r2.level, r2.charging, r2.charging_known), ("reading", 90, False, True))
        self.assertEqual(parse_family_reply(read_spec.reply, asleep_reply).kind, "asleep")
        self.assertEqual(parse_family_reply(read_spec.reply, wrong_reply).kind, "rejected")


class AtkBykb20BAndPulsarExclusion2837Tests(unittest.TestCase):
    def test_pulsar_excludes_atk_bykb_and_hfd_pids_with_zero_hid_io(self):
        vgn_atk_pids = {pid for vid, pid in VGN4.ATK_PIDS if vid == 0x373B}
        self.assertTrue(vgn_atk_pids.issubset(PULSAR.ATK_DEDICATED_PIDS))
        for pid in (0x1241, 0x1242, 0x1243, 0x1244, 0x1247, 0x124B, 0x1254, 0x1255):
            with self.subTest(pid=hex(pid)):
                self.assertIn(pid, PULSAR.ATK_DEDICATED_PIDS)
                info = {
                    "vendor_id": 0x373B,
                    "product_id": pid,
                    "product_string": "ATK A87 Ultra",
                    "usage_page": 0xFF02,
                    "usage": 0x0002,
                    "path": rb"\\?\hid#vid_373b&pid_" + f"{pid:04x}".encode() + b"&mi_01#compx",
                    "physical_id": rf"pnp:usb\vid_373b&pid_{pid:04x}\6&1234",
                    "input_report_length": 17,
                    "output_report_length": 17,
                }
                dev_factory = Mock(side_effect=AssertionError("pulsar must never open dedicated ATK keyboard PID"))
                prov = PULSAR.PulsarProvider()
                with patch.object(PULSAR.hidlist, "enumerate", return_value=[info]), \
                     patch.object(PULSAR.hid, "device", dev_factory):
                    self.assertEqual(prov.poll(), [])
                dev_factory.assert_not_called()

    def test_vgn_v4_keyboard_reads_20b_wireless8k_for_1242_1244_124b(self):
        for pid, expected_name in (
            (0x1242, "ATK A87 Ultra"),
            (0x1244, "ATK A98 Ultra"),
            (0x124B, "ATK V75X Ultra"),
        ):
            with self.subTest(pid=hex(pid)):
                physical = rf"pnp:usb\vid_373b&pid_{pid:04x}&rev_0206\7&2837"
                info = {
                    "vendor_id": 0x373B,
                    "product_id": pid,
                    "product_string": expected_name,
                    "usage_page": 0xFF60,
                    "usage": 0x0061,
                    "path": rb"\\?\hid#vid_373b&pid_" + f"{pid:04x}".encode() + b"&mi_02#w8k",
                    "physical_id": physical,
                    "input_report_length": 20,
                    "output_report_length": 20,
                    "input_report_sizes": {"9": 20},
                    "output_report_sizes": {"9": 20},
                }
                inner_reply = bytearray(64)
                inner_reply[0] = 9
                inner_reply[1] = 0x87
                inner_reply[4] = 0x01
                inner_reply[6] = 0x02
                inner_reply[7] = 83
                inner_reply[8] = 0x10
                inner_reply[63] = VGN4.calculate_crc(9, bytes(inner_reply[1:]))
                rx_frames, _ = VGN4.w8k_split_frames(bytes(inner_reply), 9, start_sync=0, report_bytes=20)
                writes = []
                now = [0.0]

                class _FakeW8kDev:
                    def __init__(self):
                        self._q = []

                    def open_path(self, _p):
                        pass

                    def write(self, data):
                        pkt = bytes(data)
                        writes.append(pkt)
                        parsed = VGN4.w8k_parse_frame(pkt, 9, report_bytes=20)
                        if parsed is not None and parsed[3] > 0:
                            self._q.append(VGN4.w8k_make_ack(9, parsed[5], report_bytes=20))
                            if parsed[2] == parsed[1]:
                                self._q.extend(f[3] for f in rx_frames)
                        return len(pkt)

                    def read(self, size, timeout_ms=0):
                        now[0] += 0.005
                        return self._q.pop(0) if self._q else b""

                    def close(self):
                        pass

                prov = VGN4.VgnV4KeyboardProvider()
                with patch.object(VGN4.hidlist, "enumerate", side_effect=lambda v: [info] if v == 0x373B else []), \
                     patch.object(VGN4.hid, "device", _FakeW8kDev), \
                     patch.object(VGN4, "time", SimpleNamespace(monotonic=lambda: now[0])):
                    status, = prov.poll()
                self.assertEqual((status.name, status.level, status.charging, status.charging_known, status.verification_level),
                                 (expected_name, 83, True, False, "C"))
                self.assertEqual(len(writes), 10)
                self.assertTrue(all(len(pkt) == 20 for pkt in writes))


class EweadnX98NameDisambiguation2838Tests(unittest.TestCase):
    def test_106c_exact_x98_product_string_uses_eweadn_x98_pro_only(self):
        for prod, want_name in (
            ("X98", "EWEADN X98 Pro"),
            (" x98 ", "EWEADN X98 Pro"),
            ("8K Wireless Receiver", "EWEADN X98 Pro / IPI 极光65 Pro"),
            ("", "EWEADN X98 Pro / IPI 极光65 Pro"),
        ):
            with self.subTest(prod=prod):
                info = {
                    "vendor_id": 0x372E,
                    "product_id": 0x106C,
                    "product_string": prod,
                    "usage_page": 0xFF60,
                    "usage": 0x0061,
                    "path": rb"\\?\hid#vid_372e&pid_106c&mi_02#x98",
                    "physical_id": r"pnp:usb\vid_372e&pid_106c\7&2838",
                    "input_report_length": 20,
                    "output_report_length": 20,
                    "input_report_sizes": {"9": 20},
                    "output_report_sizes": {"9": 20},
                }
                direct_reply = bytes([0x09, 0x87, 0x00, 0x00, 0x01, 0x00, 0x02, 71, 0x00]) + bytes(11)
                now = [0.0]

                class _DirectDev:
                    def __init__(self):
                        self._q = []

                    def open_path(self, _p):
                        pass

                    def write(self, data):
                        pkt = bytes(data)
                        if len(pkt) == 20 and pkt[0] == 9 and pkt[1] == 0x66 and (pkt[2] & 0x7F) == 5 and (pkt[3] & 0x7F) == 5:
                            self._q.append(direct_reply)
                        return len(pkt)

                    def read(self, _n, _ms=0):
                        now[0] += 0.01
                        return self._q.pop(0) if self._q else b""

                    def close(self):
                        pass

                prov = X98.EweadnX98Provider()
                try:
                    with patch.object(X98.hidlist, "enumerate", return_value=[info]), \
                         patch.object(X98.hid, "device", _DirectDev), \
                         patch.object(X98, "time", SimpleNamespace(monotonic=lambda: now[0], sleep=lambda _s: None)):
                        status, = prov.poll()
                    self.assertEqual((status.name, status.level), (want_name, 71))
                finally:
                    prov.close()


class AtkHfdTransientMissGrace2846Tests(unittest.TestCase):
    def test_two_transient_misses_keep_online_then_third_drops_and_unplug_clears(self):
        info = {
            "vendor_id": 0x373B,
            "product_id": 0x111F,
            "product_string": "ATK A87Pro",
            "usage_page": 0xFF60,
            "usage": 0x0061,
            "path": rb"\\?\hid#vid_373b&pid_111f&mi_03#2846",
            "physical_id": r"pnp:usb\vid_373b&pid_111f\6&2846",
            "input_report_length": 33,
            "output_report_length": 33,
            "input_report_sizes": {"0": 33},
            "output_report_sizes": {"0": 33},
        }
        good_reply = bytes([0x02, 0x96, 0x24, 67, 0]) + bytes(27)
        batches = [[good_reply], [], [], [], []]
        now = [0.0]

        def dev_factory():
            cur = batches.pop(0)

            class _Dev:
                def open_path(self, _p):
                    pass

                def write(self, data):
                    return len(data)

                def read(self, _n, timeout_ms=0):
                    now[0] += (10 if cur else timeout_ms) / 1000.0
                    return cur.pop(0) if cur else b""

                def close(self):
                    pass

            return _Dev()

        prov = HFD.AtkHfdKeyboardProvider()
        with patch.object(HFD.hid, "device", dev_factory), \
             patch.object(HFD, "time", SimpleNamespace(monotonic=lambda: now[0])):
            with patch.object(HFD.hidlist, "enumerate", return_value=[info]):
                s1, = prov.poll()
                self.assertEqual((s1.level, s1.online, s1.wake_on_input), (67, True, True))
                # Miss 1 & Miss 2 stay online under TRANSIENT_MISS_GRACE=2
                s2, = prov.poll()
                self.assertEqual((s2.level, s2.online, s2.wake_on_input), (67, True, True))
                s3, = prov.poll()
                self.assertEqual((s3.level, s3.online, s3.wake_on_input), (67, True, True))
                # Miss 3 exceeds grace -> stops reporting online
                self.assertEqual(prov.poll(), [])
            # Unplug clears cache so immediate replug with miss does not resurrect
            with patch.object(HFD.hidlist, "enumerate", return_value=[]):
                self.assertEqual(prov.poll(), [])
            self.assertEqual(prov._last, {})
            with patch.object(HFD.hidlist, "enumerate", return_value=[info]):
                self.assertEqual(prov.poll(), [])


class HecateDiagnosticsProjection2850Tests(unittest.TestCase):
    def test_hecate_g5max_diag_messages_project_without_generic_fallback(self):
        parent = r"pnp:usb\vid_35bb&pid_a00b\5&2850"
        base = {
            "vendor_id": 0x35BB,
            "product_id": 0xA00B,
            "usage_page": 0xFF02,
            "usage": 0x0002,
            "physical_id": parent,
            "path": rb"\\?\hid#vid_35bb&pid_a00b&mi_03&col02#2850",
        }
        prov = HECATE.HecateG5MaxProvider()
        with patch.object(HECATE.hidlist, "enumerate", return_value=[base]):
            self.assertEqual(prov.poll(), [])
        health_missing = {"state": "unavailable", "reason": "no_measurement"}
        DP.apply_reader_diagnostics(health_missing, "hecate_g5max", False, prov.diagnostics(), [])
        self.assertLessEqual(len(health_missing["diagnosticSummary"]), DP.READER_HEALTH_LIMIT)
        self.assertEqual(health_missing["diagnosticSummary"], "HECATE G5Max 0xD0 collection missing/ambiguous")

        ready = dict(base, input_report_sizes={"208": 64}, output_report_sizes={"208": 64})
        for write_res, expected_summary in (
            (1, "HECATE G5Max battery query write short/failed"),
            (64, "HECATE G5Max no battery reply within timeout"),
        ):
            with self.subTest(expected_summary=expected_summary):
                now = [0.0]

                class _Dev:
                    def open_path(self, _p):
                        pass

                    def write(self, _d, res=write_res):
                        return res

                    def read(self, _n, ms=0):
                        now[0] += ms / 1000.0
                        return b""

                    def close(self):
                        pass

                with patch.object(HECATE.hidlist, "enumerate", return_value=[ready]), \
                     patch.object(HECATE.hid, "device", _Dev), \
                     patch.object(HECATE, "time", SimpleNamespace(monotonic=lambda: now[0])):
                    self.assertEqual(prov.poll(), [])
                entry = {"state": "unavailable", "reason": "no_measurement"}
                DP.apply_reader_diagnostics(entry, "hecate_g5max", False, prov.diagnostics(), [])
                self.assertEqual(entry["diagnosticSummary"], expected_summary)
                self.assertLessEqual(len(entry["diagnosticSummary"]), DP.READER_HEALTH_LIMIT)


class Fa65ZeroFeatureCapsFallback2830Tests(unittest.TestCase):
    # Raw HID descriptor: 000A:0000 unnumbered Input 0 (4B data -> 5B on Windows) + unnumbered Feature 0 (8B data -> 9B)
    RAW_DESC = bytes.fromhex("05 0a 09 00 a1 01 75 08 95 04 81 02 95 08 b1 02 c0")

    def test_descriptor_fallback_ignores_zero_caps_feature_only_when_scoped(self):
        caps = Caps(page=0x000A, usage=0x0000, input=5, output=0, feature=0)
        info_scoped = {"path": b"fa65-8k-hs", "input_report_sizes": None}
        with patch.object(topology, "_read_report_descriptor", return_value=(self.RAW_DESC, None)):
            topology._descriptor_fallback(info_scoped, caps, ("input",), ignore_zero_caps_feature=True)
        self.assertEqual(info_scoped["input_report_sizes"], {"0": 5})
        self.assertEqual(info_scoped["input_report_proof"], "descriptor")
        self.assertNotIn("report_descriptor_error", info_scoped)

        info_strict = {"path": b"other-device", "input_report_sizes": None}
        with patch.object(topology, "_read_report_descriptor", return_value=(self.RAW_DESC, None)):
            topology._descriptor_fallback(info_strict, caps, ("input",))
        self.assertIsNone(info_strict["input_report_sizes"])
        self.assertEqual(info_strict["input_report_proof"], "failed")
        self.assertEqual(info_strict["report_descriptor_error"], "collection maximum mismatch")

    def test_sc680_8k_unnumbered_accepts_caps_proof_and_parses_delux_ver0016(self):
        physical = r"pnp:usb\vid_1d57&pid_fa65\5&2830"
        state = {
            "vendor_id": 0x1D57,
            "product_id": 0xFA65,
            "release_number": 0x0016,
            "product_string": "2.4G 8K HS Receiver",
            "usage_page": 0x000A,
            "usage": 0x0000,
            "path": rb"\\?\hid#vid_1d57&pid_fa65&mi_02&col03#2830",
            "physical_id": physical,
            "input_report_length": 5,
            "input_report_sizes": {"0": 5},
            "input_report_proof": "caps",
        }
        companion = {
            "vendor_id": 0x1D57,
            "product_id": 0xFA65,
            "release_number": 0x0016,
            "product_string": "2.4G 8K HS Receiver",
            "usage_page": 0xFF00,
            "usage": 0x0001,
            "path": rb"\\?\hid#vid_1d57&pid_fa65&mi_02&col04#2830",
            "physical_id": physical,
        }
        writes = []

        class _FakeFa6xDev:
            def __init__(self):
                self._reads = [[0x03, 0x3A, 0x40, 0x01, 88]]

            def open_path(self, _p):
                pass

            def write(self, data):
                writes.append(data)
                return len(data)

            def read(self, _n, _ms=0):
                return self._reads.pop(0) if self._reads else []

            def close(self):
                pass

        prov = FA6X.Fa6xPassiveProvider()
        try:
            with patch.object(FA6X.hidlist, "enumerate", return_value=[companion, state]), \
                 patch.object(FA6X.hid, "device", _FakeFa6xDev):
                status, = prov.poll()
            self.assertEqual((status.level, status.charging_known, status.verification_level), (88, False, "C"))
            self.assertEqual(writes, [])
        finally:
            prov.close()


if __name__ == "__main__":
    unittest.main()

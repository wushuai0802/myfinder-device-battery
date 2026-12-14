"""Offline regression tests for 2026-12-13 evening device triage fixes & adaptations:
- #2924/#2926 Logitech HID++ 0x1004 UNIFIED_BATTERY complete/error charging fix
- #2925 EWEADN A5 Ultra (04000000001D) & Royal Kludge M30 (040000000026) on 258A:0138
- #2928 XIBERIA K05S (36F9:C001 "K05S") via xiberia_k03s_c001
- #2911 AULA G7Pro (4C4A:4155 "AULA-G7Pro") via aula_headset_38a6 (isolated from ZhuAudio ZG2)
- #2935 Royal Kludge RK R87 2.4G (342D:E487 "RK2.4G Dongle") via aula_keyboard RkSonix33Provider
- #2915/#2917 asus_azoth bounded <=48-char diagnostics & server/projection registration
"""
from __future__ import annotations

import pathlib
import sys
import types
import unittest
from unittest.mock import patch

ENGINE = pathlib.Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import _hidstub  # noqa: F401
import battery_hid
import diagnostics_projection as DP
import families
from families.runner import parse as parse_family_reply
import known_ids
from providers import asus_azoth as AZ
from providers import aula_keyboard as AK
from providers import leobog_gm3 as GM3
from providers import logitech as LOGI
import server
from standardhid import Caps
import topology


class _FakeFeatureDev:
    def __init__(self, replies):
        self._replies = list(replies)
        self.sent = []
        self.opened = []
        self.closed = False

    def open_path(self, path):
        self.opened.append(path)

    def send_feature_report(self, data):
        self.sent.append(bytes(data))
        return len(data)

    def get_feature_report(self, _rid, _length):
        return self._replies.pop(0) if self._replies else []

    def close(self):
        self.closed = True


class _FakeHidDev:
    def __init__(self, replies):
        self._replies = list(replies)
        self.writes = []
        self.opened = []
        self.closed = False

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def read(self, _length, _timeout_ms=0):
        return self._replies.pop(0) if self._replies else []

    def close(self):
        self.closed = True


def _gm3_frame(cmd, arg, payload):
    frame = [0x09, 0x00, cmd, arg, 0x01, 0x00, len(payload) & 0xFF, (len(payload) >> 8) & 0xFF] + list(payload)
    frame[1] = sum(frame[2:8]) & 0xFF
    return frame + [0] * (520 - len(frame))


class LogitechUnifiedBatteryTests(unittest.TestCase):
    def test_unified_battery_charging_complete_and_error_cases(self):
        # 0x1004: 1=charging, 2=slow charging, 3=complete (only while extPower==1 at full), 4=error
        self.assertEqual(LOGI.parse_battery(LOGI.F_UNIFIED, [100, 8, 3, 0]), (100, False, ""))
        self.assertEqual(LOGI.parse_battery(LOGI.F_UNIFIED, [100, 8, 3, 1]), (100, True, ""))
        self.assertEqual(LOGI.parse_battery(LOGI.F_UNIFIED, [97, 8, 3, 0]), (97, False, ""))
        self.assertEqual(LOGI.parse_battery(LOGI.F_UNIFIED, [97, 8, 3, 1]), (97, False, ""))
        self.assertEqual(LOGI.parse_battery(LOGI.F_UNIFIED, [55, 4, 1, 1]), (55, True, ""))
        self.assertEqual(LOGI.parse_battery(LOGI.F_UNIFIED, [55, 4, 1, 0]), (55, True, ""))
        self.assertEqual(LOGI.parse_battery(LOGI.F_UNIFIED, [40, 4, 2, 0]), (40, True, ""))
        self.assertEqual(LOGI.parse_battery(LOGI.F_UNIFIED, [40, 4, 4, 0]), (40, False, ""))
        # Legacy 0x1000 BATTERY_STATUS preserves 1..4 on charger semantics
        self.assertEqual(LOGI.parse_battery(LOGI.F_STATUS, [95, 8, 2]), (95, True, ""))
        self.assertEqual(LOGI.parse_battery(LOGI.F_STATUS, [40, 30, 4]), (40, True, ""))


class LeobogGm3A5UltraTests(unittest.TestCase):
    def test_eweadn_a5_ultra_and_rk_m30_signatures_poll_readonly(self):
        info = {
            "vendor_id": 0x258A,
            "product_id": 0x0138,
            "interface_number": 1,
            "usage_page": 0xFF02,
            "usage": 0x0002,
            "product_string": "Gaming MS ",
            "physical_id": r"pnp:usb\vid_258a&pid_0138\7&a5ultra",
            "path": rb"\\?\hid#vid_258a&pid_0138&mi_01&col07#a5ultra",
            "feature_report_length": 520,
            "feature_report_sizes": {"9": 520},
        }
        cases = (
            ([0x04, 0x00, 0x00, 0x00, 0x00, 0x1D], "EWEADN A5 Ultra", 82),
            ([0x04, 0x00, 0x00, 0x00, 0x00, 0x26], "Royal Kludge M30", 64),
        )
        for sig, expected_name, pct in cases:
            with self.subTest(model=expected_name):
                fake = _FakeFeatureDev([
                    _gm3_frame(GM3.CMD_IDENTITY, 0x01, sig),
                    _gm3_frame(GM3.CMD_LINK, 0x00, [0x01]),
                    _gm3_frame(GM3.CMD_BATTERY, 0x01, [pct]),
                ])
                prov = GM3.LeobogGm3Provider()
                with patch.object(GM3.hidlist, "enumerate", return_value=[info]), \
                     patch.object(GM3.hid, "device", return_value=fake), \
                     patch.object(GM3.time, "sleep"):
                    statuses = prov.poll()
                self.assertEqual(len(statuses), 1)
                self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].charging_known),
                                 (expected_name, pct, False))
                self.assertEqual([w[2] for w in fake.sent], [GM3.CMD_IDENTITY, GM3.CMD_LINK, GM3.CMD_BATTERY])
                self.assertTrue(fake.closed)

        # Unverified signature still aborts after CMD_IDENTITY with zero extra writes
        fake_unknown = _FakeFeatureDev([_gm3_frame(GM3.CMD_IDENTITY, 0x01, [0x04, 0, 0, 0, 0, 0x99])])
        prov_unknown = GM3.LeobogGm3Provider()
        with patch.object(GM3.hidlist, "enumerate", return_value=[info]), \
             patch.object(GM3.hid, "device", return_value=fake_unknown), \
             patch.object(GM3.time, "sleep"):
            self.assertEqual(prov_unknown.poll(), [])
        self.assertEqual([w[2] for w in fake_unknown.sent], [GM3.CMD_IDENTITY])

    def test_id_reply_mismatch_checks_command_byte_and_handles_non_int_and_malformed_inventory(self):
        info = {
            "vendor_id": 0x258A,
            "product_id": 0x0138,
            "interface_number": 1,
            "usage_page": 0xFF02,
            "usage": 0x0002,
            "product_string": "Gaming MS ",
            "physical_id": r"pnp:usb\vid_258a&pid_0138\7&diag",
            "path": rb"\\?\hid#vid_258a&pid_0138&mi_01&col07#diag",
            "feature_report_length": 520,
            "feature_report_sizes": {"9": 520},
        }
        # Byte 0 = REPORT_ID (0x09), byte 1 = checksum (0x00), byte 2 = CMD_IDENTITY (0x05), wrong arg 0x99
        mismatch = [GM3.REPORT_ID, 0x00, GM3.CMD_IDENTITY, 0x99, 0x01, 0x00, 0x06, 0x00] + [0] * 10
        fake = _FakeFeatureDev([mismatch])
        prov = GM3.LeobogGm3Provider()
        with patch.object(GM3.hidlist, "enumerate", return_value=[None, "junk", 123, info]), \
             patch.object(GM3.hid, "device", return_value=fake), \
             patch.object(GM3.time, "sleep"):
            self.assertEqual(prov.poll(), [])
        self.assertTrue(any("rid_ok=1 cmd_ok=1" in line for line in prov.diagnostics()))

        # Non-int elements inside id_raw must not raise TypeError
        bad_types = [None, "x", None, 0]
        fake_bad = _FakeFeatureDev([bad_types])
        prov_bad = GM3.LeobogGm3Provider()
        with patch.object(GM3.hidlist, "enumerate", return_value=[info]), \
             patch.object(GM3.hid, "device", return_value=fake_bad), \
             patch.object(GM3.time, "sleep"):
            self.assertEqual(prov_bad.poll(), [])
        self.assertTrue(any("rid_ok=0 cmd_ok=0" in line for line in prov_bad.diagnostics()))


class FamiliesHeadset20261213Tests(unittest.TestCase):
    def test_xiberia_k05s_36f9_c001_matches_and_parses(self):
        fam = families.builtin_families()["xiberia_k03s_c001"]
        info = {
            "vendor_id": 0x36F9,
            "product_id": 0xC001,
            "product_string": "K05S",
            "usage_page": 0xFF90,
            "usage": 0x0001,
            "interface_number": 0,
            "physical_id": r"pnp:usb\vid_36f9&pid_c001\k05s",
            "path": rb"\\?\hid#vid_36f9&pid_c001&mi_00&col05#k05s",
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"85": 64},
            "output_report_sizes": None,
            "output_constant_only": True,
        }
        chosen, _notes = families.select([info])
        self.assertEqual([(f.id, dev.name) for f, dev, _row in chosen], [("xiberia_k03s_c001", "XIBERIA K05S")])
        reply = bytes([0x55, 0x65, 79, 0x02]) + b"\x00" * 60
        outcome = parse_family_reply(fam.reads[0].reply, reply)
        self.assertEqual((outcome.kind, outcome.level), ("reading", 79))

    def test_aula_g7pro_4c4a_4155_matches_and_isolates_zhuaudio_zg2(self):
        fam = families.builtin_families()["aula_headset_38a6"]
        g7pro = {
            "vendor_id": 0x4C4A,
            "product_id": 0x4155,
            "product_string": "AULA-G7Pro",
            "usage_page": 0xFF90,
            "usage": 0x0001,
            "interface_number": 0,
            "physical_id": r"pnp:usb\vid_4c4a&pid_4155\g7pro",
            "path": rb"\\?\hid#vid_4c4a&pid_4155&mi_00&col05#g7pro",
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"85": 64},
            "output_report_sizes": None,
            "output_constant_only": True,
        }
        zg2 = {
            "vendor_id": 0x4C4A,
            "product_id": 0x4155,
            "product_string": "ZhuAudio ZG2",
            "usage_page": 0xFF90,
            "usage": 0x0001,
            "interface_number": 0,
            "physical_id": r"pnp:usb\vid_4c4a&pid_4155\zg2",
            "path": rb"\\?\hid#vid_4c4a&pid_4155&mi_00&col05#zg2",
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"85": 64},
            "output_report_sizes": None,
            "output_constant_only": True,
        }
        chosen, _notes = families.select([g7pro])
        self.assertEqual([(f.id, dev.name) for f, dev, _row in chosen], [("aula_headset_38a6", "AULA G7Pro")])
        chosen_zg2, _ = families.select([zg2])
        self.assertEqual(chosen_zg2, [])
        reply = bytes([0x55, 0x65, 85, 0x02]) + b"\x00" * 60
        outcome = parse_family_reply(fam.reads[0].reply, reply)
        self.assertEqual((outcome.kind, outcome.level), ("reading", 85))


class RkSonix342DE487Tests(unittest.TestCase):
    def test_rk_r87_sonix_33b_poll_and_dfu_isolation(self):
        self.assertIn(0x342D, server.PROVIDER_VIDS["aula_keyboard"])
        phys = r"pnp:usb\vid_342d&pid_e487\5&r87"
        mi1 = {
            "vendor_id": 0x342D,
            "product_id": 0xE487,
            "interface_number": 1,
            "usage_page": 0xFF60,
            "usage": 0x0061,
            "product_string": "RK2.4G Dongle",
            "physical_id": phys,
            "path": rb"\\?\hid#vid_342d&pid_e487&mi_01#r87",
            "input_report_length": 33,
            "output_report_length": 33,
            "input_report_sizes": {"0": 33},
            "output_report_sizes": {"0": 33},
        }
        mi4_dfu = {
            "vendor_id": 0x342D,
            "product_id": 0xE487,
            "interface_number": 4,
            "usage_page": 0xFF00,
            "usage": 0x0001,
            "product_string": "Dongle DFU Interface",
            "physical_id": phys,
            "path": rb"\\?\hid#vid_342d&pid_e487&mi_04#r87",
            "input_report_length": 65,
            "output_report_length": 65,
            "input_report_sizes": {"0": 65},
            "output_report_sizes": {"0": 65},
        }
        self.assertTrue(AK.is_candidate_info(mi1))
        self.assertFalse(AK.is_candidate_info(mi4_dfu))
        self.assertEqual(server.recognized_candidate_count("aula_keyboard", [mi1, mi4_dfu]), 1)

        rep = bytearray(32)
        rep[0], rep[1], rep[2], rep[3] = 0x20, 0x01, 0x00, 88
        rep[31] = sum(rep[:31]) & 0xFF
        fake = _FakeHidDev([bytes(rep)])
        prov = AK.AulaKeyboardProvider()

        def fake_enum(vid=None):
            if vid == AK.VID:
                return []
            if vid == AK.RK_SONIX_VID:
                return [mi1, mi4_dfu]
            return []

        with patch.object(AK.hidlist, "enumerate", side_effect=fake_enum), \
             patch.object(battery_hid.hidlist, "enumerate", side_effect=fake_enum), \
             patch.object(battery_hid.hid, "device", return_value=fake):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].charging_known, statuses[0].source),
                         ("Royal Kludge R87 (2.4G)", 88, False, "aula_keyboard"))
        self.assertEqual(fake.opened, [mi1["path"]])
        self.assertEqual(fake.writes, [bytes(AK.F108_REQUEST)])
        self.assertTrue(fake.closed)

        # Bad checksum rejected; index lists 342D:E487
        bad = bytearray(rep)
        bad[31] ^= 0x01
        self.assertIsNone(AK.parse_f108_reply(bytes(bad)))
        idx = known_ids.build_index()
        rk_rows = [r for r in idx["devices"] if r["provider"] == "aula_keyboard" and (r["vendorId"], r["productId"]) == (0x342D, 0xE487)]
        self.assertEqual(len(rk_rows), 1)

    def test_topology_proves_342d_e487_mi1_33b(self):
        path = r"\\?\hid#vid_342d&pid_e487&mi_01#fixture-r87"

        def _create_file(*_args):
            return 1

        def _close_handle(_handle):
            return 1

        def _get_attrs(_handle, attrs_ref):
            attrs = getattr(attrs_ref, "_obj", attrs_ref)
            attrs.vendor = 0x342D
            attrs.product = 0xE487
            attrs.release = 0x0100
            return 1

        def _get_preparsed(_handle, data_ref):
            getattr(data_ref, "_obj", data_ref).value = 1
            return 1

        def _free_preparsed(_data):
            return None

        def _get_caps(_data, caps_ref):
            caps = getattr(caps_ref, "_obj", caps_ref)
            caps.page = 0xFF60
            caps.usage = 0x0061
            caps.input = 33
            caps.output = 33
            caps.feature = 0
            return 0x00110000

        def _make_str_getter(text):
            def _getter(_handle, buf, _size):
                buf.value = text
                return 1

            return _getter

        kernel = types.SimpleNamespace(CreateFileW=_create_file, CloseHandle=_close_handle)
        hid = types.SimpleNamespace(
            HidD_GetAttributes=_get_attrs,
            HidD_GetPreparsedData=_get_preparsed,
            HidD_FreePreparsedData=_free_preparsed,
            HidP_GetCaps=_get_caps,
            HidD_GetProductString=_make_str_getter("RK2.4G Dongle"),
            HidD_GetManufacturerString=_make_str_getter("Hangsheng"),
            HidD_GetSerialNumberString=_make_str_getter(""),
        )
        dlls = {"kernel32": kernel, "hid": hid}
        with patch.dict(topology._descriptor_cache, clear=True), \
             patch.object(topology, "_descriptor_paths", None), \
             patch.object(topology, "os", types.SimpleNamespace(name="nt")), \
             patch("battery_hid.hid", types.SimpleNamespace()), \
             patch.object(topology.c, "WinDLL", side_effect=lambda name, **_kw: dlls[name], create=True), \
             patch.object(topology, "usb_parent", return_value=r"pnp:usb\vid_342d&pid_e487\5&r87"), \
             patch("battery_hid.battery_caps", return_value={"input_report_sizes": {"0": 33}, "output_report_sizes": {"0": 33}}):
            inv = topology.discover([path], server.NATIVE, full=True)
        self.assertEqual(len(inv), 1)
        self.assertEqual((inv[0]["input_report_sizes"], inv[0]["output_report_sizes"]), ({"0": 33}, {"0": 33}))


class AsusAzothDiagnosticsProjectionTests(unittest.TestCase):
    def test_asus_azoth_logs_safe_bounded_diagnostics_and_projects_summary(self):
        self.assertIn("asus_azoth", server.READER_DIAGNOSTICS)
        self.assertIn("asus_azoth", DP.PROJECTED_DIAGNOSTIC_PROVIDERS)
        self.assertIn("asus_azoth", DP.FIXED_FIRST_DIAGNOSTIC_PROVIDERS)

        frame = bytearray(64)
        frame[0], frame[1] = 0x01, 0xA0
        frame[5], frame[6] = 0x45, 0x1F  # unknown PID 0x1F45
        pid, reason = AZ.omni_pair_inspect(bytes(frame))
        self.assertIsNone(pid)
        self.assertEqual(reason, "unknown_pid:1F45")

        id_row = {
            "vendor_id": 0x0B05,
            "product_id": 0x1ACE,
            "interface_number": 2,
            "usage_page": 0xFF02,
            "usage": 0x0001,
            "product_string": "ROG OMNI RECEIVER",
            "physical_id": r"pnp:usb\vid_0b05&pid_1ace\rx1",
            "path": r"\\?\hid#vid_0b05&pid_1ace&mi_02&col01#7&rx1&0&0000#{hid}",
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"1": 64},
            "output_report_sizes": {"1": 64},
            "input_report_proof": "caps",
            "output_report_proof": "caps",
        }
        kb_row = {
            "vendor_id": 0x0B05,
            "product_id": 0x1ACE,
            "interface_number": 2,
            "usage_page": 0xFF00,
            "usage": 0x0001,
            "product_string": "ROG OMNI RECEIVER",
            "physical_id": r"pnp:usb\vid_0b05&pid_1ace\rx1",
            "path": r"\\?\hid#vid_0b05&pid_1ace&mi_02&col02#7&rx1&0&0001#{hid}",
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"2": 64},
            "output_report_sizes": {"2": 64},
            "input_report_proof": "caps",
            "output_report_proof": "caps",
        }
        prov = AZ.AsusAzothProvider()
        fake = _FakeHidDev([bytes(frame)])
        with patch.object(AZ.battery_hid.hidlist, "enumerate", return_value=[id_row, kb_row]), \
             patch.object(AZ.hid_guard, "open_device", return_value=fake):
            self.assertEqual(prov.poll(), [])
        self.assertEqual(prov.diagnostics(), ["OMNI pair unknown pid=1F45"])
        health = {"provider": "asus_azoth", "state": "unavailable", "reason": "no_measurement"}
        DP.apply_reader_diagnostics(health, "asus_azoth", False, prov.diagnostics(), [])
        self.assertEqual(health["errorCode"] if "errorCode" in health else health["diagnosticSummary"],
                         "OMNI pair unknown pid=1F45")
        self.assertLessEqual(len(health["diagnosticSummary"]), 48)


if __name__ == "__main__":
    unittest.main()

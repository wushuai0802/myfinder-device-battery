"""Offline regressions for v1.4.2-beta.10 PR 1 (real-hardware fixes + families flywheel)."""
import os
import sys
import unittest
from unittest.mock import patch

ENGINE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if ENGINE not in sys.path:
    sys.path.insert(0, ENGINE)
TESTS_DIR = os.path.dirname(os.path.abspath(__file__))
if TESTS_DIR not in sys.path:
    sys.path.insert(0, TESTS_DIR)

import _hidstub  # noqa: E402, F401
import diagnostics_projection as dp
import families
from providers import am_infinity_97, asus_azoth, mchose
from test_families import FakeDevice, collection, poll


class RogAzoth1Ad0Tests(unittest.TestCase):
    def test_1ad0_speednova_8k_enrolled_and_reads_90pct(self):
        self.assertIn(0x1AD0, asus_azoth.PIDS)
        self.assertEqual(asus_azoth._PRODUCTS[0x1AD0], "ROG SPEEDNOVA 8K RECEIVER")

        parent = r"pnp:usb\vid_0b05&pid_1ad0\sn01"
        id_row = {
            "vendor_id": 0x0B05,
            "product_id": 0x1AD0,
            "product_string": "ROG SPEEDNOVA 8K RECEIVER",
            "usage_page": 0xFF02,
            "usage": 0x0001,
            "interface_number": 2,
            "path": rb"\\?\hid#vid_0b05&pid_1ad0&mi_02&col01#inst1#{guid}",
            "physical_id": parent,
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"1": 64},
            "output_report_sizes": {"1": 64},
            "input_report_proof": "caps",
            "output_report_proof": "caps",
        }
        batt_row = {
            "vendor_id": 0x0B05,
            "product_id": 0x1AD0,
            "product_string": "ROG SPEEDNOVA 8K RECEIVER",
            "usage_page": 0xFF00,
            "usage": 0x0001,
            "interface_number": 2,
            "path": rb"\\?\hid#vid_0b05&pid_1ad0&mi_02&col02#inst1#{guid}",
            "physical_id": parent,
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"2": 64},
            "output_report_sizes": {"2": 64},
            "input_report_proof": "caps",
            "output_report_proof": "caps",
        }

        id_reply = bytearray(64)
        id_reply[:9] = bytes.fromhex("01 A0 00 01 00 12 1C 02 04")  # 0x1C12 Azoth 96/98 HE
        batt_reply = bytearray(64)
        batt_reply[:14] = bytes.fromhex("02 12 01 00 00 00 5A 01 01 00 14 5A 51 10")  # 90%

        class _FakeRog:
            def __init__(self):
                self.path = None
                self.writes = []

            def open_path(self, p):
                self.path = p

            def set_nonblocking(self, f):
                pass

            def write(self, data):
                self.writes.append(bytes(data))
                return len(data)

            def read(self, n, timeout_ms=0):
                if timeout_ms == 0:
                    return []
                if self.path == id_row["path"]:
                    return list(id_reply)
                return list(batt_reply)

            def close(self):
                pass

        with patch.object(asus_azoth.battery_hid.hidlist, "enumerate", return_value=[id_row, batt_row]), \
             patch.object(asus_azoth.battery_hid.hid, "device", side_effect=lambda: _FakeRog()):
            statuses = asus_azoth.AsusAzothProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 90)
        self.assertIs(statuses[0].charging_known, False)
        self.assertIn("Azoth 96 HE", statuses[0].name)


class FamiliesFlywheelAndKindTests(unittest.TestCase):
    def test_listed_fallback_directions_includes_langtu_1a2c_8fff(self):
        self.assertEqual(
            families.listed_fallback_directions(0x1A2C, 0x8FFF, 0xFF02, 0x0002),
            ("input", "output"),
        )
        # Unlisted PID must never trigger fallback
        self.assertEqual(
            families.listed_fallback_directions(0x3837, 0x100B, 0xFF01, 0x0001),
            (),
        )

    def test_rongyuan_3151_5045_has_mouse_kind_override(self):
        rongyuan = families.load()["rongyuan"]
        row = collection(
            vendor_id=0x3151, product_id=0x5045, product_string="2.4G Wireless Mouse",
            interface_number=2, usage_page=0xFFFF, usage=0x0002,
            feature_report_length=65, feature_report_sizes={"0": 65},
            input_report_length=0, output_report_length=0,
            input_report_sizes={}, output_report_sizes={},
            physical_id=r"pnp:usb\vid_3151&pid_5045\mouse1", path=b"ry-5045",
        )
        reply = bytearray(65)
        reply[0] = 0x00
        reply[1] = 0x00
        reply[3] = 100
        reply[5] = 0x00
        reply[7] = 0x02
        dev = FakeDevice([])
        dev.get_feature_report = lambda rid, length: list(reply)
        with patch.object(families, "active", return_value=[rongyuan]):
            statuses, _ = poll([row], dev)
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].kind, "mouse")
        self.assertEqual(statuses[0].level, 100)

        # Sibling keyboard 3151:5038 remains keyboard
        listed = {(vid, pid): kind for vid, pid, _, kind, _ in families.builtin_listed_ids()}
        self.assertEqual(listed[(0x3151, 0x5045)], "mouse")
        self.assertEqual(listed[(0x3151, 0x5038)], "keyboard")

    def test_families_diagnostic_projection_is_bounded_and_path_free(self):
        self.assertIn("families", dp.PROJECTED_DIAGNOSTIC_PROVIDERS)
        health = {"status": "unavailable"}
        dp.apply_reader_diagnostics(
            health, "families", False,
            ["langtu_keyboard: 1 candidate collection(s), 0 with report proof; nothing sent"],
            [],
        )
        self.assertEqual(health.get("diagnosticSummary"), "langtu_keyboard: proof unproven")

        health2 = {"status": "unavailable"}
        dp.apply_reader_diagnostics(
            health2, "families", False,
            ["langtu_keyboard.battery-query: silent (no reply within deadline)"],
            [],
        )
        self.assertEqual(health2.get("diagnosticSummary"), "langtu_keyboard: silent")

        # 28-char family ID + longest fixed reason fits within 48-char ReaderHealth bound
        long_id = "a" * 28
        health3 = {"status": "unavailable"}
        dp.apply_reader_diagnostics(
            health3, "families", False,
            [f"{long_id}: vendor software running; standing aside"],
            [],
        )
        self.assertEqual(health3.get("diagnosticSummary"), f"{long_id}: vendor app running")
        self.assertLessEqual(len(health3["diagnosticSummary"]), dp.READER_HEALTH_LIMIT)


class AmInfinity97RelayHeaderTests(unittest.TestCase):
    def test_report_payload_accepts_0x80_dongle_relay_header(self):
        # Real hardware (#912/#1576) returns 07 <len> 80 <RACE>
        race = bytes([0x05, 0x5B, 0x07, 0x00, 0xCF, 0x30, 0x00, 0x01, 88, 0x00, 0x01])
        frame = bytes([0x07, len(race), 0x80]) + race + bytes(62 - 3 - len(race))
        payload = am_infinity_97.report_payload(frame)
        self.assertEqual(payload, race)
        buf = bytearray(payload)
        parsed_frame = am_infinity_97.pop_frame(buf)
        self.assertEqual(am_infinity_97.parse_response(parsed_frame), (88, True, True))

        # Still rejects non-0x00/non-0x80 high byte (e.g. 0x01 -> 0x0105 > 59)
        bad = bytes([0x07, 0x05, 0x01]) + bytes(59)
        self.assertIsNone(am_infinity_97.report_payload(bad))


class MchoseV2FeatureBufferFixTests(unittest.TestCase):
    def test_send_minus_one_or_empty_get_falls_back_cleanly_and_projects_diag(self):
        # Simulate Windows hidapi where 65B works on first attempt when active_feature_len=None
        # AND simulate 21B-only device where 65B send returns -1 (no exception) -> falls back to 21B.
        def _status_reply(level=74, chg=1, buf_len=21):
            body = bytearray(20)
            body[0] = mchose.CMD_STATUS
            body[1:3] = (0x5253).to_bytes(2, "little")
            body[3:5] = (0x0031).to_bytes(2, "little")
            body[9] = 0x09
            body[10] = level
            body[11] = chg
            inv = bytes(b ^ 0xFF for b in body)
            return list(bytes([mchose.SHORT_REPORT]) + inv + bytes(buf_len - 21))

        class _Fake65Windows:
            def __init__(self):
                self.sent_lens = []

            def open_path(self, p): pass
            def close(self): pass

            def send_feature_report(self, data):
                self.sent_lens.append(len(data))
                if len(data) == 21:
                    return -1  # cython-hidapi error return without raising OSError
                return len(data)

            def get_feature_report(self, rid, length):
                if length == 21:
                    return []
                return _status_reply(74, 1, 65)

        fake = _Fake65Windows()
        prov = mchose.MchoseProvider(running=lambda names: False)
        with patch.object(mchose.hid, "device", return_value=fake), \
             patch.object(mchose.time, "sleep"):
            got = prov._read_collection(b"fake-path")
        self.assertIsNotNone(got)
        self.assertEqual(got[0], 74)
        self.assertEqual(got[1], 1)
        self.assertEqual(fake.sent_lens, [21, 65])

        # Direct 65B path when topology.py pre-populates feature_report_length=65
        fake2 = _Fake65Windows()
        prov._active_feature_len = 65
        with patch.object(mchose.hid, "device", return_value=fake2), \
             patch.object(mchose.time, "sleep"):
            got2 = prov._read_collection(b"fake-path")
        prov._active_feature_len = None
        self.assertIsNotNone(got2)
        self.assertEqual(got2[0], 74)
        self.assertEqual(fake2.sent_lens, [65])

        # Also verify M HUB stand-aside projects cleanly in ReaderHealth
        health = {"status": "unavailable"}
        dp.apply_reader_diagnostics(health, "mchose", False, ["M HUB running; stepping aside"], [])
        self.assertEqual(health.get("diagnosticSummary"), "M HUB running; stepping aside")

    def test_v2_65b_io_error_falls_back_to_21b_and_projects_legacy_no_reply_diag(self):
        def _status_reply(level=88, chg=0, buf_len=21):
            body = bytearray(20)
            body[0] = mchose.CMD_STATUS
            body[1:3] = (0x5253).to_bytes(2, "little")
            body[3:5] = (0x0031).to_bytes(2, "little")
            body[9] = 0x09
            body[10] = level
            body[11] = chg
            inv = bytes(b ^ 0xFF for b in body)
            return list(bytes([mchose.SHORT_REPORT]) + inv + bytes(buf_len - 21))

        class _Fake21OnlyWindows:
            def __init__(self):
                self.sent_lens = []

            def open_path(self, p): pass
            def close(self): pass

            def send_feature_report(self, data):
                self.sent_lens.append(len(data))
                if len(data) == 65:
                    return -1
                return len(data)

            def get_feature_report(self, rid, length):
                if length == 65:
                    return []
                return _status_reply(88, 0, 21)

        fake = _Fake21OnlyWindows()
        prov = mchose.MchoseProvider(running=lambda names: False)
        prov._active_feature_len = 65
        with patch.object(mchose.hid, "device", return_value=fake), \
             patch.object(mchose.time, "sleep"):
            got = prov._read_collection(b"m7ultra-ff01")
        prov._active_feature_len = None
        self.assertIsNotNone(got)
        self.assertEqual((got[0], got[1], got[2]), (88, 0, 0x0031))
        self.assertEqual(fake.sent_lens, [65, 21])

        # Verify silent failure surfaces through reader_diagnostics() -> diagnostics_projection
        class _FakeSilent:
            def open_path(self, p): pass
            def close(self): pass
            def send_feature_report(self, data): return len(data)
            def get_feature_report(self, rid, length): return [0] * length

        prov2 = mchose.MchoseProvider(running=lambda names: False)
        prov2._active_feature_len = 65
        with patch.object(mchose.hid, "device", return_value=_FakeSilent()), \
             patch.object(mchose.time, "sleep"):
            got2 = prov2._read_collection(b"m7ultra-ff01")
        prov2._active_feature_len = None
        self.assertIsNone(got2)
        diag_lines = prov2.reader_diagnostics()
        self.assertTrue(any(line.startswith("no fresh reply to 0x06 on report 0x11") for line in diag_lines))
        health2 = {"status": "unavailable"}
        dp.apply_reader_diagnostics(health2, "mchose", False, diag_lines, [])
        self.assertTrue(str(health2.get("diagnosticSummary") or "").startswith("no fresh reply to 0x06 on report 0x11"))


if __name__ == "__main__":
    unittest.main()

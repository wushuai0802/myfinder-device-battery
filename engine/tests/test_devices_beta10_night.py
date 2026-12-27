"""Offline regression tests for 2026-12-03 night triage device adaptations."""
from __future__ import annotations

import pathlib
import sys
from types import SimpleNamespace
import unittest
from unittest import mock

ENGINE = pathlib.Path(__file__).resolve().parents[1]
TESTS = pathlib.Path(__file__).resolve().parent
for p in (str(ENGINE), str(TESTS)):
    if p not in sys.path:
        sys.path.insert(0, p)

import _hidstub  # noqa: E402, F401
import diagnostics_projection as dp
import hid_guard
import server
from providers import atk_mercury, fa6x_passive, logitech_centurion, mchose, vgn_zhou


def _wire64(hex_str: str) -> bytes:
    raw = bytes.fromhex(hex_str)
    return raw + bytes(64 - len(raw))


class _FakeHidDev:
    def __init__(self, *, reads=None, feature_replies=None, write_ret=64, feature_ret=64):
        self.reads = list(reads or [])
        self.feature_replies = list(feature_replies or [])
        self.write_ret = write_ret
        self.feature_ret = feature_ret
        self.opened = []
        self.writes = []
        self.feature_writes = []
        self.closed = False

    def open_path(self, path):
        self.opened.append(path)

    def set_nonblocking(self, _flag):
        return None

    def write(self, data):
        self.writes.append(bytes(data))
        return self.write_ret

    def read(self, _size, _timeout=0):
        return list(self.reads.pop(0)) if self.reads else []

    def send_feature_report(self, data):
        self.feature_writes.append(bytes(data))
        return self.feature_ret

    def get_feature_report(self, _rid, _size):
        return list(self.feature_replies.pop(0)) if self.feature_replies else []

    def close(self):
        self.closed = True


class LogitechProX3Tests(unittest.TestCase):
    def _entry(self, **overrides):
        base = {
            "vendor_id": 0x046D,
            "product_id": 0x0B45,
            "interface_number": 3,
            "usage_page": 0xFFA0,
            "usage": 0x0001,
            "path": br"\\?\hid#vid_046d&pid_0b45&mi_03#abc",
            "physical_id": r"pnp:usb\vid_046d&pid_0b45\serial01",
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"80": 64},
            "output_report_sizes": {"80": 64},
        }
        base.update(overrides)
        return base

    def test_captured_headsetcontrol_78_percent_reads_cleanly(self):
        replies = [
            _wire64("50 23 06 00 00 01 03 00 01"),
            _wire64("50 23 03 00 03 11"),
            _wire64("50 23 0b 00 03 10 00 06 00 00 01 05 00 03"),
            _wire64("50 23 03 00 03 11"),
            _wire64("50 23 0b 00 03 10 00 06 00 05 01 4e 50 00"),
        ]
        # Prepend empty drain read for initial queue flush
        fake = _FakeHidDev(reads=[b""] + replies)
        prov = logitech_centurion.LogitechCenturionProvider()
        with mock.patch.object(logitech_centurion.hid, "device", return_value=fake), \
                mock.patch.object(logitech_centurion.hidlist, "enumerate", return_value=[self._entry()]):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual(st.name, "Logitech PRO X 3 LIGHTSPEED")
        self.assertEqual((st.level, st.charging, st.charging_known, st.kind, st.verification_level),
                         (78, False, True, "headset", "C"))
        self.assertEqual(fake.writes, [
            _wire64("50 23 05 00 00 01 00 03"),
            _wire64("50 23 0a 00 03 11 00 05 00 00 01 01 04"),
            _wire64("50 23 08 00 03 11 00 03 00 05 01"),
        ])

    def test_unknown_charging_state_keeps_level_with_charging_unknown(self):
        self.assertEqual(logitech_centurion.parse_pro_x3_battery([78, 80, 1]), (78, True, True))
        self.assertEqual(logitech_centurion.parse_pro_x3_battery([78, 80, 2]), (78, True, True))
        self.assertEqual(logitech_centurion.parse_pro_x3_battery([78, 80, 3]), (78, False, False))
        self.assertEqual(logitech_centurion.parse_pro_x3_battery([78]), (78, False, False))
        self.assertIsNone(logitech_centurion.parse_pro_x3_battery([101, 80, 0]))

    def test_gates_reject_wrong_interface_or_unproven_report(self):
        fake = _FakeHidDev()
        prov = logitech_centurion.LogitechCenturionProvider()
        bad_entries = [
            self._entry(interface_number=2),
            self._entry(input_report_sizes={"81": 64}),
            self._entry(physical_id="collection:abc"),
        ]
        for entry in bad_entries:
            with mock.patch.object(logitech_centurion.hid, "device", return_value=fake), \
                    mock.patch.object(logitech_centurion.hidlist, "enumerate", return_value=[entry]):
                self.assertEqual(prov.poll(), [])
        self.assertEqual(fake.opened, [])


class AtkMercuryTests(unittest.TestCase):
    def _entry(self, **overrides):
        base = {
            "vendor_id": 0x373B,
            "product_id": 0x107C,
            "product_string": "ATK Mercury I",
            "interface_number": 0,
            "usage_page": 0xFF22,
            "usage": 0x0001,
            "path": br"\\?\hid#vid_373b&pid_107c&mi_00#abc",
            "physical_id": r"pnp:usb\vid_373b&pid_107c\serial01",
            "feature_report_length": 64,
            "feature_report_sizes": {"170": 64},
        }
        base.update(overrides)
        return base

    def test_valid_firmware_pointer_and_battery_read(self):
        fake = _FakeHidDev(feature_replies=[
            _wire64("AA 01 00 00 00 07 12"),
            _wire64("AA 03 04 5C FE 00 01"),
            _wire64("AA 03 04 48 00 00 00"),
        ])
        prov = atk_mercury.AtkMercuryProvider(sleeper=lambda _: None)
        with mock.patch.object(hid_guard, "_resolve_hid_module", return_value=SimpleNamespace(device=lambda: fake)), \
                mock.patch.object(atk_mercury.hidlist, "enumerate", return_value=[self._entry()]):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging, st.charging_known, st.kind, st.verification_level),
                         ("ATK Mercury I", 72, False, False, "headset", "C"))
        self.assertEqual(fake.feature_writes, [
            atk_mercury.VERSION_REQUEST,
            atk_mercury.POWER_POINTER_REQUEST,
            atk_mercury.CAPACITY_REQUEST,
        ])
        self.assertTrue(fake.closed)

    def test_wrong_firmware_stops_and_caches_without_memory_reads(self):
        fake = _FakeHidDev(feature_replies=[_wire64("AA 01 00 00 00 08")])
        prov = atk_mercury.AtkMercuryProvider(sleeper=lambda _: None)
        with mock.patch.object(hid_guard, "_resolve_hid_module", return_value=SimpleNamespace(device=lambda: fake)), \
                mock.patch.object(atk_mercury.hidlist, "enumerate", return_value=[self._entry()]):
            self.assertEqual(prov.poll(), [])
            self.assertEqual(len(fake.feature_writes), 1)
            # Second poll hits cached rejection without issuing another feature write.
            self.assertEqual(prov.poll(), [])
            self.assertEqual(len(fake.feature_writes), 1)

    def test_wrong_pointer_stops_before_capacity_read(self):
        fake = _FakeHidDev(feature_replies=[
            _wire64("AA 01 00 00 00 07"),
            _wire64("AA 03 04 00 00 00 00"),
        ])
        prov = atk_mercury.AtkMercuryProvider(sleeper=lambda _: None)
        with mock.patch.object(hid_guard, "_resolve_hid_module", return_value=SimpleNamespace(device=lambda: fake)), \
                mock.patch.object(atk_mercury.hidlist, "enumerate", return_value=[self._entry()]):
            self.assertEqual(prov.poll(), [])
        self.assertEqual(len(fake.feature_writes), 2)

    def test_hid_guard_enforces_exact_three_feature_frames_and_blocks_write(self):
        pol = hid_guard.policy_for("atk_mercury", allowed_paths=hid_guard.UNRESTRICTED_PATHS)
        dev = hid_guard.GuardedHidDevice(_FakeHidDev(), pol)
        dev.send_feature_report(atk_mercury.VERSION_REQUEST)
        dev.send_feature_report(atk_mercury.POWER_POINTER_REQUEST)
        dev.send_feature_report(atk_mercury.CAPACITY_REQUEST)
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            dev.send_feature_report(_wire64("AA 04 00 00"))
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            dev.write(atk_mercury.VERSION_REQUEST)

    def test_cached_bad_firmware_skips_hid_open_and_hardens_inventory_and_close(self):
        # Cached unsupported firmware must NOT re-open the HID device on subsequent polls.
        fake = _FakeHidDev(feature_replies=[_wire64("AA 01 00 00 00 08")])
        prov = atk_mercury.AtkMercuryProvider(sleeper=lambda _: None)
        with mock.patch.object(hid_guard, "_resolve_hid_module", return_value=SimpleNamespace(device=lambda: fake)), \
                mock.patch.object(atk_mercury.hidlist, "enumerate", return_value=[self._entry()]):
            self.assertEqual(prov.poll(), [])
            self.assertEqual(len(fake.opened), 1)
            self.assertEqual(prov.poll(), [])
            self.assertEqual(len(fake.opened), 1)

        # Bool interface_number=False must NOT match interface_number=0, and unhashable/NUL paths or None inventory are ignored safely.
        self.assertFalse(atk_mercury.matches_collection(self._entry(interface_number=False)))
        self.assertFalse(atk_mercury.matches_collection(self._entry(product_id=[0x107C])))
        self.assertFalse(atk_mercury.matches_collection(None))
        with self.assertRaises(ValueError):
            atk_mercury.make_memory_request(True)
        with self.assertRaises(ValueError):
            atk_mercury.make_memory_request(-1)

        malformed = [
            None,
            "not-a-dict",
            self._entry(interface_number=False),
            self._entry(path=bytearray(b"unhashable")),
            self._entry(path=b"bad\x00path"),
            self._entry(path="   "),
        ]
        for inv in (None, malformed):
            with mock.patch.object(atk_mercury.hidlist, "enumerate", return_value=inv), \
                    mock.patch.object(atk_mercury.hid_guard, "open_device") as mock_open:
                self.assertEqual(prov.poll(), [])
                mock_open.assert_not_called()

        # ValueError on dev.close() preserves valid battery reading.
        class _CloseErrDev(_FakeHidDev):
            def close(self):
                self.closed = True
                raise ValueError("already closed")

        fake_ok = _CloseErrDev(feature_replies=[
            _wire64("AA 01 00 00 00 07 12"),
            _wire64("AA 03 04 5C FE 00 01"),
            _wire64("AA 03 04 55 00 00 00"),
        ])
        prov2 = atk_mercury.AtkMercuryProvider(sleeper=lambda _: None)
        with mock.patch.object(hid_guard, "_resolve_hid_module", return_value=SimpleNamespace(device=lambda: fake_ok)), \
                mock.patch.object(atk_mercury.hidlist, "enumerate", return_value=[self._entry()]):
            statuses = prov2.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 0x55)


class VgnZhouTests(unittest.TestCase):
    def _inventory(self):
        physical = r"pnp:usb\vid_372e&pid_10bb\serial01"
        return [
            # Sibling consumer-key 000C:0001 collection (no Report 0x55) must be ignored.
            {
                "vendor_id": 0x372E,
                "product_id": 0x10BB,
                "product_string": "VGN ZHOU",
                "usage_page": 0x000C,
                "usage": 0x0001,
                "path": br"\\?\hid#vid_372e&pid_10bb&mi_03&col01#keys",
                "physical_id": physical,
                "input_report_length": 3,
                "output_report_length": 0,
            },
            # Target Report 0x55 control collection.
            {
                "vendor_id": 0x372E,
                "product_id": 0x10BB,
                "product_string": "VGN ZHOU",
                "usage_page": 0x000C,
                "usage": 0x0001,
                "path": br"\\?\hid#vid_372e&pid_10bb&mi_03&col02#ctrl",
                "physical_id": physical,
                "input_report_length": 32,
                "output_report_length": 64,
                "input_report_sizes": {"85": 32},
                "output_report_sizes": {"85": 64},
            },
        ]

    def test_selects_unique_report55_collection_and_reads_battery(self):
        sent = []
        fake = _FakeHidDev(reads=[
            b"",  # initial drain empty
            bytes([0x55, 0x65, 0x01]) + bytes(29),  # echoed request ignored
            bytes([0x55, 0x65, 76]) + bytes(29),    # actual 76% reply
        ])
        prov = vgn_zhou.VgnZhouProvider(send_output=lambda p, f: (sent.append((p, f)) or True))
        with mock.patch.object(hid_guard, "_resolve_hid_module", return_value=SimpleNamespace(device=lambda: fake)), \
                mock.patch.object(vgn_zhou.hidlist, "enumerate", return_value=self._inventory()):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging, st.charging_known, st.kind, st.verification_level, st.unconfirmed),
                         ("VGN ZHOU", 76, False, False, "headset", "A", False))
        self.assertEqual(len(sent), 1)
        self.assertEqual(sent[0][1], vgn_zhou.BATTERY_REQUEST)
        self.assertEqual(fake.writes, [])

    def test_parse_reply_rejects_echo_and_out_of_range(self):
        self.assertEqual(vgn_zhou.parse_reply(bytes([0x55, 0x65, 88, 0])), 88)
        self.assertEqual(vgn_zhou.parse_reply(bytes([0x65, 42, 0])), 42)
        self.assertIsNone(vgn_zhou.parse_reply(bytes([0x55, 0x65, 0x01, 0, 0])))
        self.assertIsNone(vgn_zhou.parse_reply(bytes([0x55, 0x65, 101, 0])))
        self.assertIsNone(vgn_zhou.parse_reply(bytes([0x55, 0x66, 50, 0])))

    def test_hid_guard_enforces_exact_vgn_zhou_write_and_blocks_feature(self):
        pol = hid_guard.policy_for("vgn_zhou", allowed_paths=hid_guard.UNRESTRICTED_PATHS)
        dev = hid_guard.GuardedHidDevice(_FakeHidDev(), pol)
        dev.write(vgn_zhou.BATTERY_REQUEST)
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            dev.write(bytes([0x55, 0x65, 0x02]) + bytes(61))
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            dev.send_feature_report(vgn_zhou.BATTERY_REQUEST)


class AulaSc680PassiveTests(unittest.TestCase):
    def _sc680_inventory(self, *, unnumbered: bool):
        physical = r"pnp:usb\vid_1d57&pid_fa65\sc680"
        state = {
            "vendor_id": 0x1D57,
            "product_id": 0xFA65,
            "product_string": "2.4G 8K HS Receiver",
            "usage_page": 0x000A,
            "usage": 0x0000,
            "path": br"\\?\hid#vid_1d57&pid_fa65&mi_01&col05#sc680",
            "physical_id": physical,
            "input_report_length": 5,
            "input_report_sizes": {"0": 5} if unnumbered else {"3": 5},
            "input_report_proof": "descriptor" if unnumbered else "caps",
        }
        companion = {
            "vendor_id": 0x1D57,
            "product_id": 0xFA65,
            "product_string": "2.4G 8K HS Receiver",
            "usage_page": 0xFF00,
            "usage": 0x0001,
            "path": br"\\?\hid#vid_1d57&pid_fa65&mi_01&col06#sc680",
            "physical_id": physical,
        }
        return [companion, state]

    def test_sc680_8k_passive_reads_captured_99_percent_zero_writes(self):
        for unnumbered in (False, True):
            with self.subTest(unnumbered=unnumbered):
                fake = _FakeHidDev(reads=[
                    bytes([0x03, 0x10, 0x40, 0x02, 0x63]),  # charging state 02 ignored
                    bytes([0x03, 0x10, 0x40, 0x01, 0x63]),  # 99% normal telemetry
                ])
                prov = fa6x_passive.Fa6xPassiveProvider()
                with mock.patch.object(fa6x_passive.hid, "device", return_value=fake), \
                        mock.patch.object(fa6x_passive.hidlist, "enumerate", return_value=self._sc680_inventory(unnumbered=unnumbered)):
                    statuses = prov.poll()
                self.assertEqual(len(statuses), 1)
                self.assertEqual((statuses[0].level, statuses[0].charging, statuses[0].charging_known),
                                 (99, False, False))
                self.assertEqual(fake.writes, [])
                self.assertEqual(fake.feature_writes, [])
                prov.close()


class EweadnFreqCAndG9DiagTests(unittest.TestCase):
    def test_eweadn_freq_c_models_disabled_without_opening_or_writing(self):
        for prod in ("EWEADN E11", "EWEADN E9", "EWEADN X23 Pro", "V3Pro 2.4G"):
            with self.subTest(product=prod):
                info = {
                    "vendor_id": 0xA8A5,
                    "product_id": 0x2255,
                    "product_string": prod,
                    "usage_page": 0xFF01,
                    "usage": 0x0010,
                    "path": br"\\?\hid#vid_a8a5&pid_2255&mi_01#eweadn",
                    "input_report_length": 64,
                    "output_report_length": 64,
                    "input_report_sizes": {"240": 64},
                    "output_report_sizes": {"240": 64},
                }
                self.assertTrue(mchose._is_eweadn_freq_c_proven(info))
                fake = _FakeHidDev(reads=[])
                prov = mchose.MchoseProvider(running=lambda *_: False)
                with mock.patch.object(mchose.hidlist, "enumerate", return_value=[info]), \
                        mock.patch.object(mchose.hid, "device", side_effect=AssertionError("must not open EWEADN freq-c")):
                    out = prov.poll()
                self.assertEqual(out, [])
                self.assertEqual(fake.writes, [])
                self.assertTrue(any("disabled" in line and "100%" in line for line in prov.diagnostics()))

    def test_eweadn_x23se_scheme_a_65b_polls_and_parses_offsets_and_rejects_echo(self):
        info = {
            "vendor_id": 0xA8A5,
            "product_id": 0x2255,
            "product_string": "EWEADN X23SE",
            "usage_page": 0xFF01,
            "usage": 0x0010,
            "path": br"\\?\hid#vid_a8a5&pid_2255&mi_02#x23se-a",
            "input_report_length": 65,
            "output_report_length": 65,
            "input_report_sizes": {"0": 65},
            "output_report_sizes": {"0": 65},
        }
        self.assertTrue(mchose._is_eweadn_freq_a_proven(info))
        echo = bytes([0xAA, 0x30, 0x01, 0x0B, 0x2E, 0x01, 0x01, 0x01, 55, 0]).ljust(64, b"\x00")
        reply_off0 = bytes([0xAA, 0x30, 0xA5, 0x0B, 0x0A, 0x01, 0x01, 0x01, 72, 0]).ljust(64, b"\x00")
        reply_off1 = bytes([0x00, 0xAA, 0x30, 0xA5, 0x0B, 0x0A, 0x01, 0x01, 0x01, 81, 1]).ljust(64, b"\x00")
        self.assertIsNone(mchose.parse_g7(echo, allow_freq_a=True))
        self.assertEqual(mchose.parse_g7(reply_off0, allow_freq_a=True), (72, False))
        self.assertEqual(mchose.parse_g7(reply_off1, allow_freq_a=True), (81, True))
        self.assertIsNone(mchose.parse_g7(bytes([0xAA, 0x30, 0xA5, 0, 0, 0, 0, 0, 0, 0]).ljust(64, b"\x00"), allow_freq_a=True))

        fake = _FakeHidDev(reads=[echo, reply_off1])
        prov = mchose.MchoseProvider(running=lambda *_: False)
        with mock.patch.object(mchose.hidlist, "enumerate", return_value=[info]), \
                mock.patch.object(mchose.hid, "device", return_value=fake), \
                mock.patch.object(mchose.time, "sleep", return_value=None):
            out = prov.poll()
        self.assertEqual(len(out), 1)
        self.assertEqual((out[0].level, out[0].charging), (81, True))
        self.assertEqual(fake.writes, [mchose.EWEADN_FREQ_A_REQUEST])

    def test_eweadn_x23se_f0_and_pure_freq_c_with_fake_65b_remain_disabled(self):
        x23se_f0 = {
            "vendor_id": 0xA8A5,
            "product_id": 0x2255,
            "product_string": "EWEADN X23SE",
            "usage_page": 0xFF01,
            "usage": 0x0010,
            "path": br"\\?\hid#vid_a8a5&pid_2255&mi_02#x23se-f0",
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"240": 64},
            "output_report_sizes": {"240": 64},
        }
        self.assertFalse(mchose._is_eweadn_freq_a_proven(x23se_f0))
        self.assertTrue(mchose._is_eweadn_freq_c_proven(x23se_f0))
        with mock.patch.object(mchose.hidlist, "enumerate", return_value=[x23se_f0]), \
                mock.patch.object(mchose.hid, "device", side_effect=AssertionError("must not open x23se2 freq-c")):
            self.assertEqual(mchose.MchoseProvider(running=lambda *_: False).poll(), [])

        for prod in ("EWEADN E9", "EWEADN E11", "EWEADN X23 Pro", "V3Pro 2.4G"):
            fake_65 = {
                "vendor_id": 0xA8A5,
                "product_id": 0x2255,
                "product_string": prod,
                "usage_page": 0xFF01,
                "usage": 0x0010,
                "path": br"\\?\hid#vid_a8a5&pid_2255&mi_02#fake65",
                "input_report_length": 65,
                "output_report_length": 65,
                "input_report_sizes": {"0": 65},
                "output_report_sizes": {"0": 65},
            }
            with self.subTest(product=prod):
                self.assertFalse(mchose._is_eweadn_freq_a_proven(fake_65))
                with mock.patch.object(mchose.hidlist, "enumerate", return_value=[fake_65]), \
                        mock.patch.object(mchose.hid, "device", side_effect=AssertionError("must not open pure freq-c")):
                    self.assertEqual(mchose.MchoseProvider(running=lambda *_: False).poll(), [])

    def test_mchose_g7_aa30_path_remains_active(self):
        g7 = {
            "vendor_id": 0xA8A5,
            "product_id": 0x2255,
            "product_string": "MCHOSE G7",
            "usage_page": 0xFF01,
            "usage": 0x0010,
            "path": br"\\?\hid#vid_a8a5&pid_2255&mi_01#g7",
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"240": 64},
            "output_report_sizes": {"240": 64},
        }
        self.assertFalse(mchose._is_eweadn_freq_c_proven(g7))
        aa_reply = bytes([0xAA, 0x30, 0xA5, 0x0B, 0x0A, 0x01, 0x01, 0x01, 46, 0]).ljust(64, b"\x00")
        fake = _FakeHidDev(reads=[aa_reply])
        prov = mchose.MchoseProvider(running=lambda *_: False)
        with mock.patch.object(mchose.hidlist, "enumerate", return_value=[g7]), \
                mock.patch.object(mchose.hid, "device", return_value=fake), \
                mock.patch.object(mchose.time, "sleep", return_value=None):
            out = prov.poll()
        self.assertEqual(len(out), 1)
        self.assertEqual((out[0].level, out[0].charging), (46, False))
        self.assertEqual(fake.writes, [mchose.G7_REQUEST])

    def test_g9_pro_firmware_0006_reason_projects_to_reader_health(self):
        reason = "接收器固件低于 0006，官方驱动也不支持电量"
        filtered = dp.filter_provider_diagnostics("mchose_headset", [f"  {reason}"])
        self.assertEqual(filtered, [reason])
        entry = {}
        dp.apply_reader_diagnostics(entry, "mchose_headset", False, [reason], [])
        self.assertEqual(entry.get("diagnosticSummary"), reason)

    def test_new_providers_registered_consistently(self):
        names = {name for name, _ in server.PROVIDERS}
        for name in ("atk_mercury", "vgn_zhou"):
            self.assertIn(name, names)
            self.assertIn(name, server.PROVIDER_VIDS)
            self.assertIn(name, server.CANDIDATE_GATED_PROVIDERS)
            self.assertIn(name, server.NO_CHARGING_EVIDENCE)
            self.assertIn(name, server.READER_DIAGNOSTICS)
            self.assertIn(name, dp.PROJECTED_DIAGNOSTIC_PROVIDERS)
            self.assertIn(name, dp.FIXED_FIRST_DIAGNOSTIC_PROVIDERS)


if __name__ == "__main__":
    unittest.main()

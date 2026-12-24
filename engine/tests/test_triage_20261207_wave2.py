"""Offline regression tests for 2026-12-07 Wave 2 devices triage (PR #2200 & #2153-#2220)."""
from __future__ import annotations

import types
import unittest
from unittest.mock import patch

import families
import hid_guard
import known_ids
import server
from families.runner import parse as parse_family_reply
from providers import (
    aula_f87v2c,
    aula_keyboard,
    eweadn_x98_8k,
    leobog_gm3,
    mchose_by_keyboard,
    razer_kraken_v3pro,
    vgn_f1_compx,
    weikav_nut75,
)


class Wave2CoreFixesTests(unittest.TestCase):
    def test_pr2200_x98_64b_request_cleared_ack_and_grade_c_preserved(self):
        body = eweadn_x98_8k.make_body()
        self.assertEqual(len(body), 64)
        self.assertEqual((body[0], body[1], body[4]), (0x09, 0x87, 0x01))
        self.assertEqual(body[63], (255 - (sum(body[:63]) & 0xFF)) & 0xFF)
        self.assertEqual(eweadn_x98_8k.PIDS[0x106C], "EWEADN X98 Pro / IPI 极光65 Pro")

        ack0 = eweadn_x98_8k.w8k_ack(bytes((0x66, 0x05, 0x01, 0x0E)))
        ack1 = eweadn_x98_8k.w8k_ack(bytes((0x66, 0x05, 0x01, 0x8E)))
        self.assertEqual(ack0[4], 0x00)
        self.assertEqual(ack1[4], 0x80)

        pol = hid_guard.policy_for("eweadn_x98_8k", allowed_paths=hid_guard.UNRESTRICTED_PATHS)
        self.assertIsNone(pol.write_validator(ack0))
        self.assertIsNone(pol.write_validator(ack1))
        # Old preserved-length ACK (0x8E) is rejected now.
        bad_ack = bytes((0x09, 0x66, 0x05, 0x01, 0x8E, (0x66 + 0x05 + 0x01 + 0x8E) & 0xFF)) + bytes(14)
        self.assertIsNotNone(pol.write_validator(bad_ack))

        # 63B reply accepted; 100B garbage rejected.
        rep63 = bytearray(63)
        rep63[0], rep63[3], rep63[5], rep63[6], rep63[7] = 0x87, 0x01, 0x02, 81, 0x00
        self.assertEqual(eweadn_x98_8k.parse_body(bytes(rep63)), (81, False))
        self.assertIsNone(eweadn_x98_8k.parse_body(bytes(rep63) + bytes(40)))

    def test_issue2167_leobog_gm3_accepts_short_feature_replies_and_rejects_truncated(self):
        id_short = [0x09, 0x0D, 0x05, 0x01, 0x01, 0x00, 0x06, 0x00, 0x04, 0x00, 0x00, 0x00, 0x00, 0x22]
        link_short = [0x09, 0x09, 0x07, 0x00, 0x01, 0x00, 0x01, 0x00, 0x01]
        bat_short = [0x09, 0x0C, 0x09, 0x01, 0x01, 0x00, 0x01, 0x00, 0x4B]
        self.assertEqual(leobog_gm3.parse_identity(id_short), "LEOBOG GM3")
        self.assertTrue(leobog_gm3.parse_link_online(link_short))
        self.assertEqual(leobog_gm3.parse_battery(bat_short), 75)
        # Too short (< HEADER_LEN + length) or > REPORT_LEN still rejected.
        self.assertIsNone(leobog_gm3.parse_identity(id_short[:-1]))
        self.assertIsNone(leobog_gm3.parse_battery(bat_short + [0] * 520))

    def test_issue2204_ajazz_aj200_proves_input_0a_with_output_0b(self):
        fam = families.builtin_families()["ajazz_aj200"]
        info_0a = {
            "vendor_id": 0x363C,
            "product_id": 0xED05,
            "usage_page": 0xFFA0,
            "usage": 0x0002,
            "path": rb"\\?\hid#vid_363c&pid_ed05&mi_01#sample",
            "physical_id": r"pnp:usb\vid_363c&pid_ed05\rx01",
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"10": 64},
            "output_report_sizes": {"11": 64},
        }
        self.assertTrue(families.proven(fam, info_0a))
        chosen, _notes = families.select([info_0a])
        self.assertEqual(len(chosen), 1)
        self.assertEqual(chosen[0][0].id, "ajazz_aj200")

        # Wrong input ID (0x0C) or wrong output length must still fail.
        self.assertFalse(families.proven(fam, dict(info_0a, input_report_sizes={"12": 64})))
        self.assertFalse(families.proven(fam, dict(info_0a, output_report_sizes={"11": 32}, output_report_length=32)))

    def test_issue2168_mchose_g87v2_3837_201b_ua2004_routing(self):
        self.assertIn((0x3837, 0x201B), mchose_by_keyboard.PIDS)
        self.assertIn(0x3837, server.PROVIDER_VIDS["mchose_by_keyboard"])
        parent = r"pnp:usb\vid_3837&pid_201b\rx01"
        ff02 = {
            "vendor_id": 0x3837,
            "product_id": 0x201B,
            "usage_page": 0xFF02,
            "usage": 0x0002,
            "product_string": "MCHOSE 2.4G Wireless",
            "physical_id": parent,
            "path": rb"\\?\hid#vid_3837&pid_201b&mi_01&col01#sample",
            "input_report_length": 20,
            "output_report_length": 20,
            "input_report_sizes": {"19": 20},
            "output_report_sizes": {"19": 20},
        }
        marker = {
            "vendor_id": 0x3837,
            "product_id": 0x201B,
            "usage_page": 0xFF00,
            "usage": 0x0001,
            "product_string": "MCHOSE 2.4G Wireless",
            "physical_id": parent,
            "path": rb"\\?\hid#vid_3837&pid_201b&mi_01&col06#sample",
        }
        self.assertEqual(server.recognized_candidate_count("mchose_by_keyboard", [ff02, marker]), 1)
        prov = mchose_by_keyboard.MchoseByKeyboardProvider()
        prov.vid = 0x3837
        prov.pids = {0x201B: mchose_by_keyboard.PIDS[(0x3837, 0x201B)]}
        picked = prov._pick([ff02, marker])
        self.assertIsNotNone(picked)
        self.assertEqual(picked["path"], ff02["path"])


class Wave2DeclarativeAndProviderExpansionsTests(unittest.TestCase):
    def test_issue2163_leobog_gm5_se_passive_listen_family(self):
        fam = families.builtin_families()["leobog_gm5_se"]
        self.assertEqual(fam.reads[0].transport, "listen")
        self.assertEqual(fam.interface, 2)
        self.assertIsNone(fam.output_report)
        self.assertIsNone(fam.feature_report)

        out = parse_family_reply(fam.reads[0].reply, bytes((0x09, 89, 0, 0, 0, 0, 0, 0, 0)))
        self.assertEqual((out.kind, out.level), ("reading", 89))
        asleep = parse_family_reply(fam.reads[0].reply, bytes((0x09, 0, 0, 0, 0, 0, 0, 0, 0)))
        self.assertEqual(asleep.kind, "asleep")
        bad = parse_family_reply(fam.reads[0].reply, bytes((0x09, 105, 0, 0, 0, 0, 0, 0, 0)))
        self.assertEqual(bad.kind, "rejected")

    def test_issue2162_2171_aula_f87v2c_mode_c_dongles(self):
        prov = aula_f87v2c.AulaF87V2CProvider()
        for prod, expected in (
            ("MINI60HE MAX Dongle", "AULA MINI60HE MAX"),
            ("AULA NOVA98 Dongle", "AULA NOVA98"),
        ):
            info = {
                "vendor_id": 0x0C45,
                "product_id": 0xFEFC,
                "interface_number": 3,
                "usage_page": 0xFF80,
                "usage": 0x0001,
                "product_string": prod,
                "physical_id": r"pnp:usb\vid_0c45&pid_fefc\rx01",
                "path": rb"\\?\hid#vid_0c45&pid_fefc&mi_03#sample",
                "input_report_length": 33,
                "output_report_length": 33,
                "input_report_sizes": {"0": 33},
                "output_report_sizes": {"0": 33},
            }
            self.assertTrue(aula_f87v2c.is_candidate_info(info))
            self.assertEqual(prov._match(info), "C")
            self.assertIsNotNone(prov._pick([info]))
            self.assertEqual(prov.device_name(info), expected)
            # #3894: only MINI60HE MAX was seen with this collection on MI_02 (rev 0113).
            picked = prov._pick([{**info, "interface_number": 2}])
            self.assertEqual(picked is not None, prod == "MINI60HE MAX Dongle")
            self.assertIsNone(prov._pick([{**info, "interface_number": 4}]))
        self.assertFalse(aula_f87v2c.is_candidate_info({
            "vendor_id": 0x0C45, "product_id": 0xFEFC, "product_string": "Unknown Dongle",
        }))

    def test_issue2156_2199_aula_keyboard_sonix_products(self):
        prov = aula_keyboard.AulaF108ProProvider()
        for prod, expected in (
            ("LT75PRO-2.4G", "狼途 LT75 Pro"),
            ("PD100M 2.4G", "PD100M 2.4G"),
        ):
            self.assertIn(prod, aula_keyboard.F108_PRODUCTS)
            self.assertIn(prod, aula_keyboard.SONIX_AA1018_FALLBACK_PRODUCTS)
            info = {"vendor_id": 0x05AC, "product_id": 0x024F, "product_string": prod}
            self.assertTrue(aula_keyboard.is_candidate_info(info))
            self.assertEqual(prov.device_name(info), expected)

    def test_issue2191_weikav_nut75_t87ultra_variants(self):
        prov = weikav_nut75.Nut75Provider()
        for prod in ("T87UItra-2.4G", "T87Ultra-2.4G"):
            info = {
                "vendor_id": 0x0C45,
                "product_id": 0xFEF9,
                "usage_page": 0xFF60,
                "usage": 0x0061,
                "product_string": prod,
                "physical_id": r"pnp:usb\vid_0c45&pid_fef9\rx01",
                "path": rb"\\?\hid#vid_0c45&pid_fef9&mi_03#sample",
                "input_report_length": 65,
                "output_report_length": 65,
                "input_report_sizes": {"0": 65},
                "output_report_sizes": {"0": 65},
            }
            self.assertIsNotNone(prov._pick([info]))
            self.assertEqual(prov.device_name(info), "狼途 T87 Ultra")

    def test_declarative_family_enrollments_2179_2180_2194_2174(self):
        loaded = families.builtin_families()
        # #2179 XIBERIA WG500S (10D6:4801) retired from active polling to observedUnsupported
        self.assertIsNone(loaded["xiberia_actions_4801"].device_for(0x10D6, 0x4801, "XIBERIA WG500S"))
        # #2180 Dareu 260D:1257
        self.assertIsNotNone(loaded["dareu_jm_24g"].device_for(0x260D, 0x1257, "DAREU Receiver"))
        self.assertIn(("dareu_jm_24g", 0x260D, 0x1257), families._RECEIVER_PARENTS)
        # #2194 CHERRY MX 3.0S Pokemon / MX 8.3 / MX 8.2 Xaga
        for pid in (0x01C3, 0x01CF, 0x01DA, 0x01DB):
            self.assertIsNotNone(loaded["cherry_mx3s_ff1c"].device_for(0x046A, pid, None))
        # #2174 Delux 4K Receive 320F:2260
        self.assertIsNotNone(loaded["akko_ff1c"].device_for(0x320F, 0x2260, "DELUX 4K Receive"))
        self.assertIsNone(loaded["akko_ff1c"].device_for(0x320F, 0x2260, "Other Keyboard"))


class Wave2NewProvidersTests(unittest.TestCase):
    def test_issue2165_razer_kraken_v3pro_serial_parse_and_synapse_stand_aside(self):
        req = razer_kraken_v3pro.make_battery_request()
        self.assertEqual(len(req), 28)
        self.assertEqual(req[:7], bytes((0x01, 0xF3, 0xFF, 0x18, 0x02, 0x20, 0x24)))

        reply_chg = razer_kraken_v3pro.REPLY_HEADER + bytes((0x04, 0x00, 0x00, 77)) + bytes(17)
        self.assertEqual(razer_kraken_v3pro.parse_battery_reply(reply_chg), (77, True))
        reply_dis = razer_kraken_v3pro.REPLY_HEADER + bytes((0x00, 0x00, 0x00, 62)) + bytes(17)
        self.assertEqual(razer_kraken_v3pro.parse_battery_reply(reply_dis), (62, False))
        reply_off = razer_kraken_v3pro.REPLY_HEADER + bytes((0x00, 0x00, 0x00, 0x00)) + bytes(17)
        self.assertEqual(razer_kraken_v3pro.parse_battery_reply(reply_off), (None, False))

        self.assertIsNone(razer_kraken_v3pro.normalize_port_entry("USB\\VID_1532&PID_0528\\1", "", "COM4"))
        self.assertEqual(
            razer_kraken_v3pro.normalize_port_entry("USB\\VID_1532&PID_052C&MI_04\\1", "USB\\VID_1532&PID_052C\\1", "com7"),
            ("pnp:usb\\vid_1532&pid_052c\\1", "COM7"),
        )

        called = []
        prov = razer_kraken_v3pro.RazerKrakenV3ProProvider(
            enumerate_ports=lambda: [("pnp:usb\\vid_1532&pid_052c\\1", "COM7")],
            query_port=lambda port: (called.append(port) or ("ok", (77, True))),
            running_processes=lambda: frozenset({"razerappengine.exe"}),
        )
        self.assertEqual(prov.poll(), [])
        self.assertEqual(called, [])

        prov_ok = razer_kraken_v3pro.RazerKrakenV3ProProvider(
            enumerate_ports=lambda: [("pnp:usb\\vid_1532&pid_052c\\1", "COM7")],
            query_port=lambda _port: ("ok", (77, True)),
            running_processes=lambda: frozenset(),
        )
        statuses = prov_ok.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].charging, statuses[0].verification_level),
                         ("Razer Kraken V3 Pro", 77, True, "C"))

    def test_issue2203_vgn_f1_compx_split_query_guard_and_pulsar_isolation(self):
        pol = hid_guard.policy_for("vgn_f1_compx", allowed_paths=hid_guard.UNRESTRICTED_PATHS)
        self.assertIsNone(pol.feature_validator(vgn_f1_compx.make_request()))
        self.assertIsNotNone(pol.feature_validator(bytes((0x08, 0x05)) + bytes(15)))
        self.assertIsNotNone(pol.write_validator(vgn_f1_compx.make_request()))

        parent = r"pnp:usb\vid_25a7&pid_fa7c\rx01"
        tx_info = {
            "vendor_id": 0x25A7, "product_id": 0xFA7C,
            "manufacturer_string": "Compx", "product_string": "VGN F1",
            "usage_page": 0xFF02, "usage": 0x0002,
            "physical_id": parent, "path": rb"\\?\hid#vid_25a7&pid_fa7c&mi_01&col07#tx",
            "feature_report_length": 17, "feature_report_sizes": {"8": 17},
        }
        rx_info = {
            "vendor_id": 0x25A7, "product_id": 0xFA7C,
            "manufacturer_string": "Compx", "product_string": "VGN F1",
            "usage_page": 0xFF01, "usage": 0x0000,
            "physical_id": parent, "path": rb"\\?\hid#vid_25a7&pid_fa7c&mi_01&col05#rx",
            "input_report_length": 17, "input_report_sizes": {"9": 17},
        }
        # Shared 25A7:FA7C Pulsar mouse must be strictly excluded.
        pulsar_info = dict(tx_info, manufacturer_string="Areson", product_string="Pulsar X2A")
        self.assertEqual(server.recognized_candidate_count("vgn_f1_compx", [pulsar_info]), 0)
        self.assertEqual(server.recognized_candidate_count("vgn_f1_compx", [tx_info, rx_info]), 1)

        reply = bytearray(17)
        reply[0], reply[1], reply[2], reply[6], reply[7] = 0x09, 0x04, 0x00, 84, 0x01
        reply[16] = (0x55 - sum(reply[:16])) & 0xFF
        self.assertEqual(vgn_f1_compx.parse_reply(bytes(reply)), (84, True))

        class _FakeDev:
            def __init__(self, queue):
                self.opened = None
                self.sent = []
                self.queue = list(queue)
                self.closed = False

            def open_path(self, p):
                self.opened = p

            def send_feature_report(self, data):
                self.sent.append(bytes(data))
                return len(data)

            def read(self, _n, _timeout):
                return self.queue.pop(0) if self.queue else b""

            def close(self):
                self.closed = True

        devs = [_FakeDev([]), _FakeDev([b"", bytes(reply)])]
        fake_hid = types.SimpleNamespace(device=lambda: devs.pop(0))
        with patch.object(vgn_f1_compx, "hid", fake_hid), \
             patch.object(hid_guard, "_resolve_hid_module", return_value=fake_hid), \
             patch.object(vgn_f1_compx.hidlist, "enumerate", return_value=[tx_info, rx_info]):
            statuses = vgn_f1_compx.VgnF1CompxProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].charging, statuses[0].verification_level),
                         ("VGN F1", 84, True, "C"))

        idx = known_ids.build_index()
        providers = {d["provider"] for d in idx["devices"]}
        self.assertIn("razer_kraken_v3pro", providers)
        self.assertIn("vgn_f1_compx", providers)

    def test_kraken_v3pro_process_fail_closed_port_isolation_and_win32_timeout_bounds(self):
        # Process snapshot failure must fail closed and never open any COM port
        queried = []
        prov_fail = razer_kraken_v3pro.RazerKrakenV3ProProvider(
            enumerate_ports=lambda: [("pnp:usb\\vid_1532&pid_052c\\1", "COM7")],
            query_port=lambda p: (queried.append(p) or ("ok", (80, False))),
            running_processes=lambda: (_ for _ in ()).throw(OSError("ps failed")),
        )
        self.assertEqual(prov_fail.poll(), [])
        self.assertEqual(queried, [])
        self.assertTrue(any("process check failed" in d for d in prov_fail.diagnostics()))

        # Malformed entries, case-duplicate physical IDs, invalid COM names, and OSError port isolation
        seen_ports = []

        def _query(port):
            seen_ports.append(port)
            if port == "COM7":
                raise OSError("port unplugged")
            if port == "COM8":
                return "ok", (True, False)  # bool level must be rejected
            return "ok", (64, True)

        prov_iso = razer_kraken_v3pro.RazerKrakenV3ProProvider(
            enumerate_ports=lambda: [
                None,
                ("only_one",),
                ("pnp:usb\\vid_1532&pid_052c\\bad", "COM0"),
                ("pnp:usb\\vid_1532&pid_052c\\1", "com7"),
                ("PNP:USB\\VID_1532&PID_052C\\1", "COM9"),  # case-dup of unit 1 -> skipped
                ("pnp:usb\\vid_1532&pid_052c\\2", "COM8"),  # invalid bool level -> skipped
                ("pnp:usb\\vid_1532&pid_052c\\3", "COM10"),
            ],
            query_port=_query,
            running_processes=lambda: frozenset(),
        )
        statuses = prov_iso.poll()
        self.assertEqual(seen_ports, ["COM7", "COM8", "COM10"])
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging), (64, True))

        # Control chars rejected by DEV_ID_RE / normalize_port_entry
        self.assertIsNone(
            razer_kraken_v3pro.normalize_port_entry("USB\\VID_1532&PID_052C\\1\x07", "", "COM7")
        )

        # Win32 query must abort cleanly when SetCommTimeouts fails (preventing blocking ReadFile)
        class _Fn:
            def __init__(self, fn):
                self._fn = fn
                self.argtypes = None
                self.restype = None

            def __call__(self, *args):
                return self._fn(*args)

        class _FakeKernel32:
            def __init__(self, *, timeout_ok=True, read_zero=False):
                self.timeout_ok = timeout_ok
                self.read_zero = read_zero
                self.closed = 0
                self.read_calls = 0
                for name in ("CreateFileW", "CloseHandle", "GetCommState", "SetCommState",
                             "SetCommTimeouts", "PurgeComm", "WriteFile", "ReadFile"):
                    setattr(self, name, _Fn(getattr(self, f"_{name}")))

            def _CreateFileW(self, *_a):
                return 0x1234

            def _CloseHandle(self, _h):
                self.closed += 1
                return 1

            def _GetCommState(self, _h, _dcb):
                return 1

            def _SetCommState(self, _h, _dcb):
                return 1

            def _SetCommTimeouts(self, _h, _t):
                return 1 if self.timeout_ok else 0

            def _PurgeComm(self, _h, _f):
                return 1

            def _WriteFile(self, _h, _buf, n, written_ptr, _ov):
                written_ptr._obj.value = n
                return 1

            def _ReadFile(self, _h, _buf, _n, got_ptr, _ov):
                self.read_calls += 1
                got_ptr._obj.value = 0 if self.read_zero else 0
                return 1

        fk_to = _FakeKernel32(timeout_ok=False)
        with patch.object(razer_kraken_v3pro.sys, "platform", "win32"), \
             patch.object(razer_kraken_v3pro.ctypes, "WinDLL", return_value=fk_to, create=True):
            self.assertEqual(razer_kraken_v3pro._win32_query_port("COM7"), ("io_error", None))
        self.assertEqual(fk_to.read_calls, 0)
        self.assertEqual(fk_to.closed, 1)

        # Read loop must cap iterations even when ReadFile returns 0 bytes repeatedly
        fk_spin = _FakeKernel32(timeout_ok=True, read_zero=True)
        with patch.object(razer_kraken_v3pro.sys, "platform", "win32"), \
             patch.object(razer_kraken_v3pro.ctypes, "WinDLL", return_value=fk_spin, create=True), \
             patch.object(razer_kraken_v3pro.time, "monotonic", return_value=10.0):
            self.assertEqual(razer_kraken_v3pro._win32_query_port("COM7"), ("no_reply", None))
        self.assertEqual(fk_spin.read_calls, razer_kraken_v3pro.MAX_READS)
        self.assertEqual(fk_spin.closed, 1)

    def test_vgn_f1_compx_casefold_strict_types_nonfinite_clock_and_guard_isolation(self):
        def _mk(col, path, parent, **extra):
            d = {
                "vendor_id": 0x25A7,
                "product_id": 0xFA7C,
                "manufacturer_string": "Compx",
                "product_string": "VGN F1",
                "usage_page": col[0],
                "usage": col[1],
                "physical_id": parent,
                "path": path,
                "feature_report_length": 17,
                "feature_report_sizes": {"8": 17},
                "input_report_length": 17,
                "input_report_sizes": {"9": 17},
            }
            d.update(extra)
            return d

        # 1. Non-dict, bool usage=False spoofing RX (0xFF01, 0), control chars in parent, and NUL paths fail closed.
        self.assertFalse(vgn_f1_compx.is_candidate_info(None))
        self.assertIsNone(vgn_f1_compx._reported_sizes(None, "input"))
        self.assertIsNone(vgn_f1_compx.PARENT_RE.fullmatch(r"pnp:usb\vid_25a7&pid_fa7c\1" + "\x07"))
        parent1 = r"pnp:usb\vid_25a7&pid_fa7c\unit1"
        tx1 = _mk((0xFF02, 0x0002), b"tx1", parent1)
        rx_bool = _mk((0xFF01, False), b"rx-bool", parent1)
        self.assertIsNone(vgn_f1_compx.VgnF1CompxProvider()._pick_pair([tx1, rx_bool]))
        self.assertIsNone(vgn_f1_compx.VgnF1CompxProvider()._pick_pair([_mk((0xFF02, 2), b"tx\x001", parent1), _mk((0xFF01, 0), b"rx1", parent1)]))

        # 2. Mixed-case sibling TX/RX parents group together and succeed even with non-finite monotonic clock;
        # HidWriteBlockedError on unit 1 is isolated so unit 2 still reads, and close ValueError is handled.
        reply = bytearray(17)
        reply[0], reply[1], reply[2], reply[6], reply[7] = 0x09, 0x04, 0x00, 74, 1
        reply[16] = (0x55 - sum(reply[:16])) & 0xFF

        class _Dev:
            def __init__(self):
                self.path = None
                self.sent = False

            def open_path(self, path):
                self.path = path

            def send_feature_report(self, data):
                self.sent = True
                return len(data)

            def read(self, n, timeout=0):
                if timeout == 1:
                    return b""
                return bytes(reply)

            def close(self):
                raise ValueError("closed")

        parent2_u = r"PNP:USB\VID_25A7&PID_FA7C\UNIT2"
        parent2_l = r"pnp:usb\vid_25a7&pid_fa7c\unit2"
        inv = [
            None,
            tx1,
            _mk((0xFF01, 0x0000), b"rx1", parent1),
            _mk((0xFF02, 0x0002), b"tx2", parent2_u),
            _mk((0xFF01, 0x0000), b"rx2", parent2_l),
        ]
        orig_open = vgn_f1_compx.hid_guard.open_device

        def _guarded(name, allowed_paths=()):
            if b"tx1" in allowed_paths:
                raise hid_guard.HidWriteBlockedError("blocked unit1")
            return orig_open(name, allowed_paths=allowed_paths)

        with patch.object(vgn_f1_compx.hidlist, "enumerate", return_value=None):
            self.assertEqual(vgn_f1_compx.VgnF1CompxProvider().poll(), [])
        with patch.object(vgn_f1_compx.hidlist, "enumerate", return_value=inv), \
             patch.object(vgn_f1_compx.hid, "device", _Dev), \
             patch.object(vgn_f1_compx.hid_guard, "open_device", side_effect=_guarded), \
             patch.object(vgn_f1_compx.time, "monotonic", return_value=float("nan")):
            statuses = vgn_f1_compx.VgnF1CompxProvider().poll()
        self.assertEqual([(s.level, s.charging) for s in statuses], [(74, True)])

        # 3. Padded hidapi send_feature_report return (> len(request)) still reads normally.
        class _PaddedDev(_Dev):
            def send_feature_report(self, data):
                self.sent = True
                return len(data) + 1

        with patch.object(vgn_f1_compx.hidlist, "enumerate", return_value=[_mk((0xFF02, 0x0002), b"tx2", parent2_u), _mk((0xFF01, 0x0000), b"rx2", parent2_l)]), \
             patch.object(vgn_f1_compx.hid, "device", _PaddedDev):
            padded_statuses = vgn_f1_compx.VgnF1CompxProvider().poll()
        self.assertEqual([(s.level, s.charging) for s in padded_statuses], [(74, True)])


if __name__ == "__main__":
    unittest.main()

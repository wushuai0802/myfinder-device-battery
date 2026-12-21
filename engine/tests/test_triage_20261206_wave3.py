"""Offline regression tests for 2026-12-06 Triage Wave 3 device adaptations."""
from __future__ import annotations

from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ENGINE))
sys.path.insert(0, str(ENGINE / "tests"))
import _hidstub  # noqa: F401,E402

import hid_guard  # noqa: E402
import known_ids  # noqa: E402
import server  # noqa: E402
from providers import atk_nearlink, aula_f87v2c, fa6x_passive, pulsar  # noqa: E402


class _FakeDev:
    def __init__(self, reads=()):
        self.reads = list(reads)
        self.writes = []
        self.feature_writes = []
        self.opened = None
        self.closed = False

    def open_path(self, path):
        self.opened = path

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def send_feature_report(self, data):
        self.feature_writes.append(bytes(data))
        return len(data)

    def read(self, size, timeout_ms=0):
        return list(self.reads.pop(0)) if self.reads else []

    def close(self):
        self.closed = True


class Wave3LangtuT87UltraTests(unittest.TestCase):
    def _t87_info(self, **over):
        base = dict(
            vendor_id=0x0C45,
            product_id=0xFEFC,
            usage_page=0xFF80,
            usage=0x0001,
            interface_number=3,
            input_report_length=33,
            output_report_length=33,
            input_report_sizes={"0": 33},
            output_report_sizes={"0": 33},
            product_string="T87Ultra-2.4G",
            manufacturer_string="HFD",
            physical_id=r"pnp:usb\vid_0c45&pid_fefc\t87ultra",
            path=b"t87ultra-ff80",
        )
        base.update(over)
        return base

    def test_t87ultra_candidate_and_poll_reads_level_without_aula_id_bytes(self):
        info = self._t87_info()
        self.assertTrue(aula_f87v2c.is_candidate_info(info))
        self.assertEqual(server.recognized_candidate_count("aula_f87v2c", [info]), 1)

        reply = bytearray(32)
        reply[0:4] = b"\x55\x10\x18\x00"
        reply[12:16] = b"\x45\x0C\xFC\xFE"  # non-AULA keyboard ID bytes
        reply[25] = 74
        fake = _FakeDev(reads=[bytes(reply)])

        prov = aula_f87v2c.AulaF87V2CProvider()
        with patch.object(aula_f87v2c.hidlist, "enumerate", side_effect=lambda vid: [info] if vid == 0x0C45 else []), \
                patch.object(aula_f87v2c.battery_hid.hid, "device", return_value=fake):
            statuses = prov.poll()

        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging, st.charging_known, st.kind, st.verification_level),
                         ("LANGTU T87 Ultra", 74, False, False, "keyboard", "C"))
        self.assertEqual(fake.writes, [bytes(aula_f87v2c.make_dongle_request())])
        self.assertTrue(fake.closed)

    def test_t87ultra_rejects_wrong_interface_or_zero_level(self):
        # MI_02 is AULA dongle interface, not LANGTU T87 Ultra MI_03.
        bad_iface = self._t87_info(interface_number=2)
        prov = aula_f87v2c.AulaF87V2CProvider()
        with patch.object(aula_f87v2c.hidlist, "enumerate", side_effect=lambda vid: [bad_iface] if vid == 0x0C45 else []), \
                patch.object(aula_f87v2c.battery_hid.hid, "device", return_value=_FakeDev()):
            self.assertEqual(prov.poll(), [])

        zero_reply = bytearray(32)
        zero_reply[0:4] = b"\x55\x10\x18\x00"
        zero_reply[25] = 0
        self.assertIsNone(aula_f87v2c.parse_dongle_reply(bytes(zero_reply), require_aula_id=False))
        # AULA strict mode still requires 38A6:2712 identity bytes.
        non_aula = bytearray(32)
        non_aula[0:4] = b"\x55\x10\x18\x00"
        non_aula[25] = 74
        self.assertIsNone(aula_f87v2c.parse_dongle_reply(bytes(non_aula), require_aula_id=True))


class Wave3Delux8KPassiveTests(unittest.TestCase):
    def _delux_1963_inventory(self):
        physical = r"pnp:usb\vid_1d57&pid_fa65\delux1963"
        state = {
            "vendor_id": 0x1D57,
            "product_id": 0xFA65,
            "product_string": "2.4G 8K HS Receiver",
            "manufacturer_string": "LXDDZ",
            "release_number": 0x0016,  # #1963 carries bcdDevice 0x0016!
            "usage_page": 0x000A,
            "usage": 0x0000,
            "path": br"\\?\hid#vid_1d57&pid_fa65&mi_02&col03#delux1963",
            "physical_id": physical,
            "input_report_length": 5,
            "input_report_sizes": {"0": 5},
            "input_report_proof": "descriptor",
        }
        companion = {
            "vendor_id": 0x1D57,
            "product_id": 0xFA65,
            "product_string": "2.4G 8K HS Receiver",
            "manufacturer_string": "LXDDZ",
            "release_number": 0x0016,
            "usage_page": 0xFF00,
            "usage": 0x0001,
            "path": br"\\?\hid#vid_1d57&pid_fa65&mi_02&col04#delux1963",
            "physical_id": physical,
            "input_report_length": 64,
            "input_report_sizes": {"4": 64},
            "input_report_proof": "caps",
        }
        return [companion, state]

    def test_delux_m900pro_ver_0016_unnumbered_reads_zero_writes_and_rejects_synthetic_states(self):
        for model in (0x21, 0x30, 0x32, 0x56):
            with self.subTest(model=hex(model)):
                fake = _FakeDev(reads=[
                    bytes([0x03, model, 0x40, 0x02, 0x64]),  # synthetic 100% rejected
                    bytes([0x03, model, 0x40, 0x03, 0x55]),  # charging anim rejected
                    bytes([0x03, model, 0x40, 0x01, 0x4E]),  # 78% real reading
                ])
                prov = fa6x_passive.Fa6xPassiveProvider()
                with patch.object(fa6x_passive.hid, "device", return_value=fake), \
                        patch.object(fa6x_passive.hidlist, "enumerate", return_value=self._delux_1963_inventory()):
                    statuses = prov.poll()
                self.assertEqual(len(statuses), 1)
                self.assertEqual((statuses[0].level, statuses[0].charging, statuses[0].charging_known),
                                 (78, False, False))
                self.assertEqual(fake.writes, [])
                self.assertEqual(fake.feature_writes, [])
                prov.close()

    def test_legacy_in10_ver_0016_still_uses_legacy_route(self):
        physical = r"pnp:usb\vid_1d57&pid_fa65\legacyin10"
        state = {
            "vendor_id": 0x1D57,
            "product_id": 0xFA65,
            "product_string": "2.4G Wireless Mouse",
            "release_number": 0x0016,
            "usage_page": 0x000A,
            "usage": 0x0000,
            "path": br"\\?\hid#vid_1d57&pid_fa65&mi_02&col03#legacyin10",
            "physical_id": physical,
            "input_report_length": 5,
            "input_report_sizes": {"3": 5},
            "input_report_proof": "caps",
        }
        companion = {
            "vendor_id": 0x1D57,
            "product_id": 0xFA65,
            "product_string": "2.4G Wireless Mouse",
            "release_number": 0x0016,
            "usage_page": 0xFF00,
            "usage": 0x0001,
            "path": br"\\?\hid#vid_1d57&pid_fa65&mi_02&col04#legacyin10",
            "physical_id": physical,
        }
        fake = _FakeDev(reads=[bytes([0x03, 0x93, 0x40, 0x01, 61])])
        prov = fa6x_passive.Fa6xPassiveProvider()
        with patch.object(fa6x_passive.hid, "device", return_value=fake), \
                patch.object(fa6x_passive.hidlist, "enumerate", return_value=[companion, state]):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 61)
        prov.close()

    def test_mixed_legacy_in10_and_delux_8k_hs_receiver_coexist_per_physical(self):
        legacy_phys = r"pnp:usb\vid_1d57&pid_fa65\legacy_mix"
        legacy_state = {
            "vendor_id": 0x1D57,
            "product_id": 0xFA65,
            "product_string": "2.4G Wireless Mouse",
            "release_number": 0x0016,
            "usage_page": 0x000A,
            "usage": 0x0000,
            "path": br"\\?\hid#vid_1d57&pid_fa65&mi_02&col03#legacy_mix",
            "physical_id": legacy_phys,
            "input_report_length": 5,
            "input_report_sizes": {"3": 5},
            "input_report_proof": "caps",
        }
        legacy_comp = {
            "vendor_id": 0x1D57,
            "product_id": 0xFA65,
            "product_string": "2.4G Wireless Mouse",
            "release_number": 0x0016,
            "usage_page": 0xFF00,
            "usage": 0x0001,
            "path": br"\\?\hid#vid_1d57&pid_fa65&mi_02&col04#legacy_mix",
            "physical_id": legacy_phys,
        }
        delux_inv = self._delux_1963_inventory()
        dev_by_path = {
            legacy_state["path"]: _FakeDev(reads=[bytes([0x03, 0x93, 0x40, 0x01, 52])]),
            delux_inv[1]["path"]: _FakeDev(reads=[bytes([0x03, 0x21, 0x40, 0x01, 88])]),
        }

        class _RoutingFakeDev:
            def __init__(self):
                self._inner = None

            def open_path(self, path):
                self._inner = dev_by_path[path]
                self._inner.open_path(path)

            def read(self, size, timeout_ms=0):
                return self._inner.read(size, timeout_ms)

            def close(self):
                if self._inner is not None:
                    self._inner.close()

        prov = fa6x_passive.Fa6xPassiveProvider()
        with patch.object(fa6x_passive.hid, "device", _RoutingFakeDev), \
                patch.object(fa6x_passive.hidlist, "enumerate", return_value=[legacy_comp, legacy_state, *delux_inv]):
            statuses = prov.poll()
        levels = {st.physical_id: st.level for st in statuses}
        self.assertEqual(levels, {legacy_phys: 52, delux_inv[1]["physical_id"]: 88})
        prov.close()


class Wave3AtkNearlinkTests(unittest.TestCase):
    def _nearlink_info(self, pid=0x108C, rid="5", **over):
        base = dict(
            vendor_id=0x373B,
            product_id=pid,
            usage_page=0xFFB2,
            usage=0x0001,
            input_report_length=64,
            output_report_length=64,
            input_report_sizes={rid: 64},
            output_report_sizes={rid: 64},
            product_string="ATK 8k Dongle Nearlink Version",
            physical_id=rf"pnp:usb\vid_373b&pid_{pid:04x}\nlunit1",
            path=b"atk-nl-ffb2",
        )
        base.update(over)
        return base

    def test_hid_guard_allows_only_exact_power_info_and_blocks_feature_and_pairing(self):
        pol = hid_guard.policy_for("atk_nearlink", allowed_paths=hid_guard.UNRESTRICTED_PATHS)
        self.assertFalse(pol.read_only)
        self.assertIsNone(pol.write_validator(atk_nearlink.make_request(0x05, 1)))
        self.assertIsNone(pol.write_validator(atk_nearlink.make_request(0x04, 254)))
        # Feature writes are permanently forbidden.
        self.assertIsNotNone(pol.feature_validator(atk_nearlink.make_request(0x05, 1)))
        # Pairing (report 9), reset (cmd 13=0x0D), wrong length, trailing bytes all blocked.
        self.assertIsNotNone(pol.write_validator(bytes((0x09, 0x00, 0x00, 0x00)) + bytes(60)))
        self.assertIsNotNone(pol.write_validator(bytes((0x05, 0x01, 0x00, 0x0D)) + bytes(60)))
        self.assertIsNotNone(pol.write_validator(bytes((0x05, 0x00, 0x00, 0x1A)) + bytes(60)))
        self.assertIsNotNone(pol.write_validator(bytes((0x05, 0x01, 0x00, 0x1A, 0x01)) + bytes(59)))

    def test_parse_reply_and_poll_wireless_and_wired_and_rejects_offline_echo_error(self):
        req = atk_nearlink.make_request(0x05, 1)
        # Exact echo rejected.
        self.assertIsNone(atk_nearlink.parse_reply(req, report_id=0x05, req_lo=1))
        # All-zero offline payload rejected.
        self.assertIsNone(atk_nearlink.parse_reply(bytes((0x05,)) + bytes(63), report_id=0x05, req_lo=1))
        # EVISION 0xFF error status rejected.
        err = bytearray(64)
        err[0], err[1], err[2], err[3], err[8], err[9] = 0x05, 1, 0, 0xFF, 80, 0
        self.assertIsNone(atk_nearlink.parse_reply(bytes(err), report_id=0x05, req_lo=1))
        # Zero percent rejected.
        z = bytearray(64)
        z[0], z[1], z[2], z[3], z[8], z[9] = 0x05, 1, 0, 0x1A, 0, 0
        self.assertIsNone(atk_nearlink.parse_reply(bytes(z), report_id=0x05, req_lo=1))

        # Valid reply after pre-write drain finds empty queue (None) and skips unsolicited DPI packet.
        unsolicited = bytearray(64)
        unsolicited[0], unsolicited[1], unsolicited[2] = 0x05, 0x01, 0x04
        ok = bytearray(64)
        ok[0], ok[1], ok[2], ok[3], ok[8], ok[9] = 0x05, 1, 0, 0x1A, 87, 1
        fake = _FakeDev(reads=[[], bytes(unsolicited), bytes(ok)])

        info = self._nearlink_info(pid=0x108C, rid="5")
        prov = atk_nearlink.AtkNearlinkProvider()
        with patch.object(atk_nearlink.hidlist, "enumerate", return_value=[info]), \
                patch.object(atk_nearlink.hid_guard, "open_device", return_value=fake):
            statuses = prov.poll()

        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging, st.charging_known, st.via, st.verification_level),
                         ("ATK X1 NearLink", 87, True, True, "2.4g", "C"))
        self.assertEqual(fake.writes, [atk_nearlink.make_request(0x05, 1)])
        self.assertTrue(fake.closed)

        # Wired 373B:108B requires Report ID 0x04 and rejects missing report 04 proof.
        wired_ok = bytearray(64)
        wired_ok[0], wired_ok[1], wired_ok[2], wired_ok[3], wired_ok[8], wired_ok[9] = 0x04, 2, 0, 0x1A, 64, 0
        fake_w = _FakeDev(reads=[[], bytes(wired_ok)])
        w_info = self._nearlink_info(pid=0x108B, rid="4", product_string="ATK X1 Nearlink 8k")
        with patch.object(atk_nearlink.hidlist, "enumerate", return_value=[w_info]), \
                patch.object(atk_nearlink.hid_guard, "open_device", return_value=fake_w):
            w_statuses = prov.poll()
        self.assertEqual(len(w_statuses), 1)
        self.assertEqual((w_statuses[0].name, w_statuses[0].level, w_statuses[0].charging, w_statuses[0].via),
                         ("ATK X1 NearLink (wired)", 64, False, "usb"))

        bad_proof = self._nearlink_info(pid=0x108C, rid="4")  # 108C requires Report 05
        with patch.object(atk_nearlink.hidlist, "enumerate", return_value=[bad_proof]), \
                patch.object(atk_nearlink.hid_guard, "open_device") as mock_open:
            self.assertEqual(prov.poll(), [])
            mock_open.assert_not_called()

        # 1179 wireless dongle must NOT fall back to Report ID 0x04.
        bad_1179 = self._nearlink_info(pid=0x1179, rid="4")
        with patch.object(atk_nearlink.hidlist, "enumerate", return_value=[bad_1179]), \
                patch.object(atk_nearlink.hid_guard, "open_device") as mock_open:
            self.assertEqual(prov.poll(), [])
            mock_open.assert_not_called()

        # Unrelated command byte in buf[3] (e.g., 0x05) is rejected.
        bad_cmd = bytearray(64)
        bad_cmd[0], bad_cmd[1], bad_cmd[2], bad_cmd[3], bad_cmd[8], bad_cmd[9] = 0x05, 1, 0, 0x05, 80, 0
        self.assertIsNone(atk_nearlink.parse_reply(bytes(bad_cmd), report_id=0x05, req_lo=1))

    def test_atk_nearlink_registration_isolation_and_bitmouse_receivers(self):
        self.assertTrue(set(atk_nearlink.PIDS).issubset(pulsar.ATK_DEDICATED_PIDS))
        self.assertIn("atk_nearlink", server.PROVIDER_VIDS)
        self.assertIn(("atk_nearlink", "AtkNearlinkProvider"), server.PROVIDERS)
        self.assertEqual(server.recognized_candidate_count("atk_nearlink", [self._nearlink_info()]), 1)
        index = known_ids.build_index()
        self.assertNotIn("atk_nearlink", index["unparsed"])
        nl_pids = {r["productId"] for r in index["devices"] if r["provider"] == "atk_nearlink"}
        self.assertEqual(nl_pids, {0x108C, 0x1179, 0x108B, 0x1156, 0x11B5})
        bitmouse_new = {0x1290, 0x1291, 0x12D1, 0x12EA, 0x1302, 0x1315, 0x1332,
                        0x133E, 0x133F, 0x1346, 0x1347, 0x1348, 0x134B, 0x1375}
        for pid in bitmouse_new:
            self.assertIn(pid, pulsar.NANO_PIDS[0x373B])
        self.assertTrue(bitmouse_new.isdisjoint(pulsar.ATK_DEDICATED_PIDS))
        self.assertTrue(bitmouse_new.isdisjoint(atk_nearlink.PIDS))
        # Pulsar must completely ignore ATK NearLink EVISION FFB2:0001 devices.
        nl_info = self._nearlink_info(pid=0x108C, rid="5")
        with patch.object(pulsar.hidlist, "enumerate", side_effect=lambda vid: [nl_info] if vid == 0x373B else []), \
                patch.object(pulsar, "hid", SimpleNamespace(device=lambda: (_ for _ in ()).throw(AssertionError("pulsar must not open atk_nearlink")))):
            self.assertEqual(pulsar.PulsarProvider().poll(), [])

    def test_atk_nearlink_casefold_grouping_clock_inventory_and_close_guards(self):
        prov = atk_nearlink.AtkNearlinkProvider()
        # Case-differing physical_id on the same dongle must collide as ambiguous (zero opens/writes).
        dup_a = self._nearlink_info(physical_id=r"pnp:usb\vid_373b&pid_108c\unit1", path=b"atk-nl-a")
        dup_b = self._nearlink_info(physical_id=r"PNP:USB\VID_373B&PID_108C\UNIT1", path=b"atk-nl-b")
        with patch.object(atk_nearlink.hidlist, "enumerate", return_value=[dup_a, dup_b]), \
                patch.object(atk_nearlink.hid_guard, "open_device") as mock_open:
            self.assertEqual(prov.poll(), [])
            mock_open.assert_not_called()

        # None / non-dict / bool / unhashable / NUL-path inventory entries are ignored safely.
        malformed = [
            None,
            "bad-entry",
            self._nearlink_info(product_id=[0x108C]),
            self._nearlink_info(usage=True),
            self._nearlink_info(path=b"atk-nl\x00bad"),
            self._nearlink_info(path="   "),
        ]
        for inv in (None, malformed):
            with patch.object(atk_nearlink.hidlist, "enumerate", return_value=inv), \
                    patch.object(atk_nearlink.hid_guard, "open_device") as mock_open:
                self.assertEqual(prov.poll(), [])
                mock_open.assert_not_called()

        # Bool elements in list reply must be rejected by parse_reply.
        bool_reply = [0x05, 1, 0, 0x1A, 0, 0, 0, 0, 80, True] + [0] * 54
        self.assertIsNone(atk_nearlink.parse_reply(bool_reply, report_id=0x05, req_lo=1))

        # Non-finite monotonic clock aborts cleanly without ValueError/OverflowError.
        fake_nan = _FakeDev(reads=[[]])
        with patch.object(atk_nearlink.hidlist, "enumerate", return_value=[self._nearlink_info()]), \
                patch.object(atk_nearlink.hid_guard, "open_device", return_value=fake_nan), \
                patch.object(atk_nearlink.time, "monotonic", return_value=float("nan")):
            self.assertEqual(prov.poll(), [])
        self.assertTrue(fake_nan.closed)

        # ValueError on dev.close() preserves valid battery reading.
        ok = bytearray(64)
        ok[0], ok[1], ok[2], ok[3], ok[8], ok[9] = 0x05, 2, 0, 0x1A, 73, 0

        class _CloseErrDev(_FakeDev):
            def close(self):
                self.closed = True
                raise ValueError("already closed")

        fake_close_err = _CloseErrDev(reads=[[], bytes(ok)])
        with patch.object(atk_nearlink.hidlist, "enumerate", return_value=[self._nearlink_info()]), \
                patch.object(atk_nearlink.hid_guard, "open_device", return_value=fake_close_err):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 73)

    def test_atk_nearlink_split_windows_collections_pick_ffb3_and_skip_ffb2_pairing(self):
        # #3683 Windows layout: FFB2:0001 carries pairing report 0x09 (unproven),
        # FFB3:0001 carries wireless battery report 0x05 (proven).
        ffb2_pair = self._nearlink_info(pid=0x108C, rid="9", usage_page=0xFFB2, path=b"atk-nl-ffb2-09")
        ffb3_batt = self._nearlink_info(pid=0x108C, rid="5", usage_page=0xFFB3, path=b"atk-nl-ffb3-05")
        ok = bytearray(64)
        ok[0], ok[1], ok[2], ok[3], ok[8], ok[9] = 0x05, 1, 0, 0x1A, 66, 0
        fake = _FakeDev(reads=[[], bytes(ok)])
        prov = atk_nearlink.AtkNearlinkProvider()
        with patch.object(atk_nearlink.hidlist, "enumerate", return_value=[ffb2_pair, ffb3_batt]), \
                patch.object(atk_nearlink.hid_guard, "open_device", return_value=fake):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging, statuses[0].via), (66, False, "2.4g"))
        self.assertEqual(fake.opened, b"atk-nl-ffb3-05")
        self.assertEqual(fake.writes, [atk_nearlink.make_request(0x05, 1)])

        # Wired 373B:108B picks FFB0:0001 Report 0x04 and skips FFB2/09.
        w_pair = self._nearlink_info(pid=0x108B, rid="9", usage_page=0xFFB2, path=b"atk-nl-w-ffb2-09")
        w_batt = self._nearlink_info(pid=0x108B, rid="4", usage_page=0xFFB0, path=b"atk-nl-w-ffb0-04")
        ok_w = bytearray(64)
        ok_w[0], ok_w[1], ok_w[2], ok_w[3], ok_w[8], ok_w[9] = 0x04, 2, 0, 0x1A, 91, 1
        fake_w = _FakeDev(reads=[[], bytes(ok_w)])
        with patch.object(atk_nearlink.hidlist, "enumerate", return_value=[w_pair, w_batt]), \
                patch.object(atk_nearlink.hid_guard, "open_device", return_value=fake_w):
            w_statuses = prov.poll()
        self.assertEqual(len(w_statuses), 1)
        self.assertEqual((w_statuses[0].level, w_statuses[0].charging, w_statuses[0].via), (91, True, "usb"))
        self.assertEqual(fake_w.opened, b"atk-nl-w-ffb0-04")

        # If BOTH FFB2 and FFB3 claim proven Report 0x05 on the same device, refuse as ambiguous.
        ffb2_dup = self._nearlink_info(pid=0x108C, rid="5", usage_page=0xFFB2, path=b"atk-nl-ffb2-05")
        with patch.object(atk_nearlink.hidlist, "enumerate", return_value=[ffb2_dup, ffb3_batt]), \
                patch.object(atk_nearlink.hid_guard, "open_device") as mock_open:
            self.assertEqual(prov.poll(), [])
            mock_open.assert_not_called()


if __name__ == "__main__":
    unittest.main()

"""Offline regression tests for 2026-12-12 Wave 2 deep-sweep adaptations."""
from __future__ import annotations

from pathlib import Path
import sys
import types
import unittest
from unittest.mock import Mock, patch

ENGINE = Path(__file__).resolve().parent.parent
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))
if str(ENGINE / "tests") not in sys.path:
    sys.path.insert(0, str(ENGINE / "tests"))

import _hidstub  # noqa: F401,E402
import catalog  # noqa: E402
import known_ids  # noqa: E402
import topology  # noqa: E402
from providers import asus_azoth  # noqa: E402
from providers import asus_omni as AO  # noqa: E402
from providers import aula_keyboard as AK  # noqa: E402
from providers import wlmouse as WL  # noqa: E402
from standardhid import Caps  # noqa: E402


class WLmouseBeastX4k2814Tests(unittest.TestCase):
    @staticmethod
    def _w4k_info(pid=0xA888, page=0xFF1C, usage=0x0092, **changes):
        base = {
            "vendor_id": 0x36A7,
            "product_id": pid,
            "interface_number": 1,
            "usage_page": page,
            "usage": usage,
            "product_string": "USB  Gaming Mouse",
            "physical_id": rf"pnp:usb\vid_36a7&pid_{pid:04x}\5&w4k",
            "path": rf"\\?\hid#vid_36a7&pid_{pid:04x}&mi_01&col04#w4k".encode(),
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"4": 64},
            "output_report_sizes": {"4": 64},
            "input_report_proof": "caps",
            "output_report_proof": "caps",
        }
        base.update(changes)
        return base

    def test_w4k_single_query_drains_stale_validates_id_and_cmd_echo(self):
        req = WL.make_w4k_battery_request()
        self.assertEqual(len(req), 64)
        self.assertEqual(req[:4], bytes([0x04, 0x00, 0x00, 0x1A]))

        stale_dpi = [0x04, 0, 0, 0x05, 0, 0, 0, 0, 55] + [0] * 55
        wrong_id_00 = [0x00, 0, 0, 0x1A, 0, 0, 0, 0, 74] + [0] * 55
        wrong_cmd = [0x04, 0, 0, 0x05, 0, 0, 0, 0, 74] + [0] * 55
        short_frame = [0x04, 0, 0, 0x1A, 0, 0, 0, 0, 74]
        valid_74 = [0x04, 0, 0, 0x1A, 0, 0, 0, 0, 74, 0] + [0] * 54

        self.assertIsNone(WL.parse_w4k_battery_reply(req))
        self.assertIsNone(WL.parse_w4k_battery_reply(wrong_id_00))
        self.assertIsNone(WL.parse_w4k_battery_reply(wrong_cmd))
        self.assertIsNone(WL.parse_w4k_battery_reply(short_frame))
        self.assertEqual(WL.parse_w4k_battery_reply(valid_74), 74)

        writes = []
        queue = [stale_dpi]
        post_write = [wrong_id_00, wrong_cmd, valid_74]

        class _DrainAndReadDev:
            def open_path(self, _p):
                pass

            def set_nonblocking(self, _f):
                pass

            def write(self, pkt):
                writes.append(bytes(pkt))
                queue.extend(post_write)
                return len(pkt)

            def read(self, _n):
                return queue.pop(0) if queue else []

            def close(self):
                pass

        prov = WL.WLmouseProvider()
        fake_time = types.SimpleNamespace(time=lambda: 1000.0, sleep=lambda _s: None)
        with patch.object(WL.hidlist, "enumerate", return_value=[self._w4k_info(0xA888)]), \
             patch.object(WL.hid, "device", _DrainAndReadDev), \
             patch.object(WL, "time", fake_time):
            [st] = prov.poll()
        self.assertEqual((st.name, st.level, st.charging, st.charging_known, st.kind, st.verification_level),
                         ("WLmouse Beast X 4K", 74, False, False, "mouse", "C"))
        self.assertIsNone(st.dpi)
        self.assertEqual(writes, [req])

    def test_failed_write_aborts_immediately_and_unexpected_errors_close_handle(self):
        fake_time = types.SimpleNamespace(time=lambda: 1000.0, sleep=lambda _s: None)

        # -1 failed write must drain first and never read after the failed write
        pre_write_reads = []
        post_write_reads = []
        wrote = {"done": False}
        close_mock = Mock()

        class _ShortWriteDev:
            def open_path(self, _p):
                pass

            def set_nonblocking(self, _f):
                pass

            def write(self, _pkt):
                wrote["done"] = True
                return -1

            def read(self, n):
                (post_write_reads if wrote["done"] else pre_write_reads).append(n)
                return []

            def close(self):
                close_mock()

        prov = WL.WLmouseProvider()
        with patch.object(WL.hidlist, "enumerate", return_value=[self._w4k_info(0xA888)]), \
             patch.object(WL.hid, "device", _ShortWriteDev), \
             patch.object(WL, "time", fake_time):
            self.assertEqual(prov.poll(), [])
        self.assertEqual(pre_write_reads, [64])
        self.assertEqual(post_write_reads, [])
        close_mock.assert_called_once()

        # set_nonblocking raising RuntimeError or returning < 0 must abort before write/read and close handle
        for label, nb_result in (("raises", RuntimeError("unexpected nonblocking boom")), ("negative", -1)):
            with self.subTest(nonblocking=label):
                closed_nb = []
                io_calls = []

                class _BadNonblockingDev:
                    def open_path(self, _p):
                        pass

                    def set_nonblocking(self, _f, _res=nb_result):
                        if isinstance(_res, BaseException):
                            raise _res
                        return _res

                    def write(self, data):
                        io_calls.append(("write", data))
                        return len(data)

                    def read(self, n):
                        io_calls.append(("read", n))
                        return []

                    def close(self):
                        closed_nb.append(True)

                prov_nb = WL.WLmouseProvider()
                with patch.object(WL.hidlist, "enumerate", return_value=[self._w4k_info(0xA888)]), \
                     patch.object(WL.hid, "device", _BadNonblockingDev), \
                     patch.object(WL, "time", fake_time):
                    self.assertEqual(prov_nb.poll(), [])
                self.assertEqual(closed_nb, [True])
                self.assertEqual(io_calls, [])

    def test_0xa887_stays_on_legacy_path_and_charging_known_is_not_sticky(self):
        # 0xA887 must never enter FF1C:0092 4K interrupt polling
        self.assertFalse(WL.is_w4k_candidate(self._w4k_info(0xA887)))
        fake_time = types.SimpleNamespace(time=lambda: 1000.0, sleep=lambda _s: None)
        prov = WL.WLmouseProvider()

        valid_74 = [0x04, 0, 0, 0x1A, 0, 0, 0, 0, 74, 0] + [0] * 54

        class _Ok4kDev:
            def open_path(self, _p):
                pass

            def set_nonblocking(self, _f):
                pass

            def write(self, pkt):
                return len(pkt)

            def read(self, _n):
                return valid_74

            def close(self):
                pass

        with patch.object(WL.hidlist, "enumerate", return_value=[self._w4k_info(0xA888)]), \
             patch.object(WL.hid, "device", _Ok4kDev), \
             patch.object(WL, "time", fake_time):
            [st_4k] = prov.poll()
        self.assertFalse(st_4k.charging_known)
        self.assertEqual(st_4k.verification_level, "C")

        # Subsequent poll with a legacy Feature-0 0xA880 mouse must NOT inherit charging_known=False
        legacy_info = {
            "vendor_id": 0x36A7,
            "product_id": 0xA880,
            "interface_number": 0,
            "usage_page": 0xFFFF,
            "usage": 0x0000,
            "product_string": "WLmouse Beast X Max",
            "path": rb"\\?\hid#vid_36a7&pid_a880#legacy",
        }
        feat_reply = [0xA1, 0x00, 0x02, 0x02, 0x00, 0x83, 1, 88] + [0] * 57

        class _LegacyDev:
            def open_path(self, _p):
                pass

            def send_feature_report(self, pkt):
                return len(pkt)

            def get_feature_report(self, _rid, _len):
                return feat_reply

            def close(self):
                pass

        with patch.object(WL.hidlist, "enumerate", return_value=[legacy_info]), \
             patch.object(WL.hid, "device", _LegacyDev), \
             patch.object(WL, "time", fake_time):
            [st_leg] = prov.poll()
        self.assertEqual((st_leg.level, st_leg.charging), (88, True))
        self.assertIsNone(st_leg.charging_known)
        self.assertEqual(st_leg.verification_level, "")

    def test_unproven_0xa888_fails_closed_with_zero_hid_io_and_dpi_excluded(self):
        unproven = [
            [self._w4k_info(0xA888, input_report_sizes=None)],
            [self._w4k_info(0xA888, output_report_proof="failed")],
            [self._w4k_info(0xA888, input_report_sizes={"4": 63})],
            [self._w4k_info(0xA888, input_report_sizes={"4": 64, "5": 65})],
            [self._w4k_info(0xA888, page=0xFF00, usage=0x0001)],
            [self._w4k_info(0xA888), self._w4k_info(0xA888, path=rb"\\?\hid#vid_36a7&pid_a888#dup")],
        ]
        fake_time = types.SimpleNamespace(time=lambda: 1000.0, sleep=lambda _s: None)
        for inv in unproven:
            with self.subTest(inv=inv):
                prov = WL.WLmouseProvider()
                dev_factory = Mock(side_effect=AssertionError("unproven 0xA888 must never open HID device"))
                with patch.object(WL.hidlist, "enumerate", return_value=inv), \
                     patch.object(WL.hid, "device", dev_factory), \
                     patch.object(WL, "time", fake_time):
                    self.assertEqual(prov.poll(), [])
                dev_factory.assert_not_called()

        for pid in (0xA887, 0xA888):
            self.assertFalse(WL._dpi_eligible({
                "vendor_id": 0x36A7,
                "product_id": pid,
                "usage_page": 0xFFFF,
                "physical_id": rf"pnp:usb\vid_36a7&pid_{pid:04x}\1",
                "path": b"p",
            }))
        by_key = {(r["provider"], r["vendorId"], r["productId"]): r for r in known_ids.build_index()["devices"]}
        self.assertEqual(by_key[("wlmouse", 0x36A7, 0xA888)]["name"], "WLmouse Beast X 4K")

    def test_topology_descriptor_fallback_proves_w4k_report_04_64(self):
        raw_desc = bytes.fromhex("06 1c ff 09 92 a1 01 85 04 75 08 95 3f 81 02 91 02 c0")
        caps = Caps()
        caps.page, caps.usage, caps.input, caps.output = 0xFF1C, 0x0092, 64, 64
        caps.ib = caps.ob = 1
        info = self._w4k_info(0xA888, input_report_sizes=None, output_report_sizes=None,
                              input_report_proof="failed", output_report_proof="failed")
        with patch.object(topology, "_read_report_descriptor", return_value=(raw_desc, None)):
            topology._descriptor_fallback(info, caps, ("input", "output"))
        self.assertEqual(info["input_report_sizes"], {"4": 64})
        self.assertEqual(info["output_report_sizes"], {"4": 64})
        self.assertEqual(info["input_report_proof"], "descriptor")
        self.assertEqual(info["output_report_proof"], "descriptor")
        self.assertTrue(WL.is_w4k_candidate(info))


class RogGladiusIvAce2825Tests(unittest.TestCase):
    @staticmethod
    def _rog_info(pid=0x1DBF, iface=3, page=0xFF01, usage=0x0001):
        return {
            "vendor_id": 0x0B05,
            "product_id": pid,
            "interface_number": iface,
            "usage_page": page,
            "usage": usage,
            "product_string": "ROG GLADIUS IV ACE",
            "physical_id": rf"pnp:usb\vid_0b05&pid_{pid:04x}\5&rog",
            "path": rf"\\?\hid#vid_0b05&pid_{pid:04x}&mi_{iface:02x}&col03#7&rog".encode(),
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"3": 64},
            "output_report_sizes": {"3": 64},
            "input_report_proof": "caps",
            "output_report_proof": "caps",
        }

    def test_1dbf_mi03_reads_battery_and_enforces_per_pid_interface_isolation(self):
        reply = [0x03, 0x12, 0x07, 0x00, 0x00, 82, 0, 0, 0, 0, 1] + [0] * 53
        writes = []

        class _Dev:
            def open_path(self, _p):
                pass

            def write(self, pkt):
                writes.append(list(pkt))
                return len(pkt)

            def read(self, _n, _ms=0):
                return reply

            def close(self):
                pass

        prov = AO.AsusOmniProvider()
        with patch.object(AO.hidlist, "enumerate", return_value=[self._rog_info(0x1DBF, iface=3)]), \
             patch.object(AO.hid, "device", _Dev):
            [st] = prov.poll()
        self.assertEqual((st.name, st.level, st.charging, st.kind, st.verification_level),
                         ("ROG Gladius IV Ace", 82, True, "mouse", "C"))
        self.assertEqual(writes, [AO.make_request()])

        # Strict cross-interface isolation: 0x1DBF never opens MI_02; 0x1ACE/0x1AD0 never open MI_03
        for pid, wrong_iface in ((0x1DBF, 2), (0x1ACE, 3), (0x1AD0, 3)):
            with self.subTest(pid=hex(pid), wrong_iface=wrong_iface):
                bad_prov = AO.AsusOmniProvider()
                dev_factory = Mock(side_effect=AssertionError("wrong interface must never open"))
                with patch.object(AO.hidlist, "enumerate", return_value=[self._rog_info(pid, iface=wrong_iface)]), \
                     patch.object(AO.hid, "device", dev_factory):
                    self.assertEqual(bad_prov.poll(), [])
                dev_factory.assert_not_called()
        # asus_azoth lists 0x1DBF in _MOUSE_PIDS but must never double-claim standalone 0B05:1DBF
        self.assertIsNone(asus_azoth.collection_role(self._rog_info(0x1DBF, iface=3)))


class TopologyAndDeferredGuardsWave2Tests(unittest.TestCase):
    def test_05ac_024f_unverified_products_stay_excluded_and_catalog_valid(self):
        self.assertEqual(catalog.validate_catalog()["errors"], [])
        self.assertNotIn("F98Pro V3 Dongle", AK.F108_PRODUCTS)
        self.assertNotIn("Armoury PD75M 2.4G", AK.F108_PRODUCTS)
        topo_src = (ENGINE / "topology.py").read_text(encoding="utf-8")
        for token in ("0x1DBF", "0xA888"):
            self.assertIn(token, topo_src)


if __name__ == "__main__":
    unittest.main()

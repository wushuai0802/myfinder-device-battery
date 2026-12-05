"""Offline regression tests for 2026-12-05 Wave 2 device fixes & adaptations.

Covers:
1. #1919/#1914 Inphic KP 8K / IN10-MAX (1D57:FA65 model 0x74, zero-write passive)
2. #1858 DAREU TM290 2.4G (260D:1261 "DAREU Receiver" / Compx in dareu_jm_24g)
3. #1855 VGN Dragonfly F1 V5 Ultra (391D:1A2B MI_02 collection match in vgn_ry_ms)
4. #1892 Razer BlackShark V3 Pro PS (1532:101B in razer_blackshark_v3 + razer skip)
"""
from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest.mock import patch

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import families  # noqa: E402
from providers import fa6x_passive as F  # noqa: E402
from providers import families as families_provider  # noqa: E402
from providers import razer as razer_provider  # noqa: E402
from providers import vgn_ry_ms as V  # noqa: E402
from test_blackshark_v3_passive import QUERY_REQUEST as BS_QUERY, battery_frame as bs_frame  # noqa: E402
from test_dareu_jm_24g import BATTERY_REQUEST as DAREU_BAT_REQ, GATE_REQUEST as DAREU_GATE_REQ  # noqa: E402
from test_fa6x_passive import descriptor as fa6x_desc, fixture as fa6x_fixture  # noqa: E402
from test_families import FakeDevice, collection, poll as poll_families  # noqa: E402
from test_vgn_ry_ms import entry as vgn_entry, fixture as vgn_fixture, reply as vgn_reply  # noqa: E402


class InphicKp8kPassiveTests(unittest.TestCase):
    def test_fa65_model_0x74_accepts_exact_41_01_prefix_only(self):
        # Real #1919 Windows capture: 03 74 41 01 2A -> 42% (5B Input 03, zero writes)
        sample = [0x03, 0x74, 0x41, 0x01, 0x2A]
        desc = fa6x_desc(0xFA65, input_report_length=5, input_report_sizes={"3": 5})
        self.assertEqual(F.parse_battery(sample, 0xFA65), 42)
        with fa6x_fixture([sample], [desc]) as (bus, provider):
            status, = provider.poll()
            self.assertEqual(status.level, 42)
            self.assertEqual(status.verification_level, "C")
            self.assertFalse(status.charging_known)
            self.assertEqual(bus.opened, [desc["path"]])

    def test_fa65_model_0x74_rejects_other_events_states_pids_and_bounds(self):
        rejected = [
            (0xFA65, [0x03, 0x74, 0x40, 0x01, 0x2A]),  # event 0x40 not captured
            (0xFA65, [0x03, 0x74, 0x41, 0x00, 0x2A]),  # state 0x00
            (0xFA65, [0x03, 0x74, 0x41, 0x02, 0x2A]),  # state 0x02
            (0xFA65, [0x03, 0x74, 0x41, 0x03, 0x2A]),  # state 0x03
            (0xFA65, [0x03, 0x74, 0x41, 0x01, 0x00]),  # 0% rejected
            (0xFA65, [0x03, 0x74, 0x41, 0x01, 0x65]),  # 101% rejected
            (0xFA60, [0x03, 0x74, 0x41, 0x01, 0x2A]),  # FA60 never accepts 0x74
        ]
        for pid, frame in rejected:
            with self.subTest(pid=hex(pid), frame=frame):
                self.assertIsNone(F.parse_battery(frame, pid))


class DareuTm290Tests(unittest.TestCase):
    def _row(self, **changes):
        row = collection(
            vendor_id=0x260D,
            product_id=0x1261,
            product_string="DAREU Receiver",
            manufacturer_string="Compx",
            interface_number=1,
            usage_page=0xFF02,
            usage=0x0002,
            path=b"dareu-1261-mi_01-col05",
            physical_id=r"pnp:usb\vid_260d&pid_1261\7&12345678&0&1",
            input_report_length=17,
            output_report_length=17,
            input_report_sizes={"8": 17},
            output_report_sizes={"8": 17},
        )
        row.update(changes)
        return row

    def test_tm290_real_capture_online_and_30pct_discharging(self):
        # Exact #1858 capture (sum mod 256 == 0x55):
        gate = list(bytes.fromhex("08 03 00 00 00 01 01 52 5D 47 00 00 00 00 00 00 52"))
        bat = list(bytes.fromhex("08 04 00 00 00 02 1E 00 0E A6 00 00 00 00 00 00 75"))
        self.assertEqual(sum(gate) & 0xFF, 0x55)
        self.assertEqual(sum(bat) & 0xFF, 0x55)
        fam = families.load()["dareu_jm_24g"]
        dev = FakeDevice([gate, bat])
        with patch.object(families, "families", return_value={"dareu_jm_24g": fam}):
            items, _ = poll_families([self._row()], dev)
        self.assertEqual(len(items), 1)
        self.assertEqual(items[0].name, "Dareu TM290")
        self.assertEqual(items[0].level, 30)
        self.assertTrue(items[0].online)
        self.assertTrue(items[0].charging_known)
        self.assertFalse(items[0].charging)
        self.assertEqual(items[0].verification_level, "C")
        self.assertEqual(dev.writes, [DAREU_GATE_REQ, DAREU_BAT_REQ])

    def test_tm290_requires_exact_product_string_and_receiver_parent(self):
        fam = families.load()["dareu_jm_24g"]
        for bad in (
            self._row(product_string="2.4G Receiver"),
            self._row(physical_id="collection:unknown"),
            self._row(physical_id=r"pnp:usb\vid_260d&pid_1175\other"),
        ):
            dev = FakeDevice([])
            with self.subTest(bad=bad["product_string"] + "|" + bad["physical_id"]), \
                    patch.object(families, "families", return_value={"dareu_jm_24g": fam}):
                items, _ = poll_families([bad], dev)
                self.assertEqual(items, [])
            self.assertEqual(dev.writes, [])


class Vgn1A2BMi02Tests(unittest.TestCase):
    def test_1a2b_accepts_mi_02_without_col_suffix_and_queries_0xf7(self):
        path = br"\\?\hid#vid_391d&pid_1a2b&mi_02#8&29a1b2c3&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}"
        target = vgn_entry(
            product_id=0x1A2B,
            interface_number=2,
            path=path,
            physical_id=r"pnp:usb\vid_391d&pid_1a2b\7&123456&0&1",
        )
        with vgn_fixture([vgn_reply(78)], [target]) as bus:
            status, = V.VgnRyMsProvider().poll()
            self.assertEqual((status.name, status.level, status.online, status.verification_level),
                             ("VGN Dragonfly F1 V5 Ultra", 78, True, "C"))
            self.assertEqual(bus.writes, [(path, list(V.make_request()))])
            self.assertEqual(bus.opened, bus.closed)

    def test_1a2b_rejects_mismatched_interface_or_sibling_collections_and_keeps_1a25_strict(self):
        cases = [
            vgn_entry(product_id=0x1A2B, interface_number=1,
                      path=br"\\?\hid#vid_391d&pid_1a2b&mi_02#synthetic"),
            vgn_entry(product_id=0x1A2B, interface_number=2,
                      path=br"\\?\hid#vid_391d&pid_1a2b&mi_01&col01#synthetic"),
            vgn_entry(product_id=0x1A2B, interface_number=2,
                      path=br"\\?\hid#vid_391d&pid_1a2b&mi_02&col02#synthetic"),
            vgn_entry(product_id=0x1A2B, interface_number=2,
                      path=br"\\?\hid#vid_391d&pid_1a2b&mi_02#synthetic",
                      feature_report_sizes=None),
            vgn_entry(product_id=0x1A25, interface_number=2,
                      path=br"\\?\hid#vid_391d&pid_1a25&mi_02#synthetic"),
        ]
        for bad in cases:
            with self.subTest(pid=hex(bad["product_id"]), iface=bad["interface_number"], path=bad["path"]), \
                    vgn_fixture([vgn_reply(78)], [bad]) as bus:
                self.assertEqual(V.VgnRyMsProvider().poll(), [])
                self.assertEqual(bus.opened, [])
                self.assertEqual(bus.writes, [])


class RazerBlackSharkV3ProPsTests(unittest.TestCase):
    def _row(self, **changes):
        row = collection(
            vendor_id=0x1532,
            product_id=0x101B,
            product_string="Razer BlackShark V3 Pro PS",
            interface_number=5,
            usage_page=0xFF14,
            usage=0x0001,
            path=b"razer-101b-mi_05-col04",
            physical_id=r"pnp:usb\vid_1532&pid_101b\7&abcdef01&0&2",
            input_report_length=64,
            output_report_length=64,
            input_report_sizes={"2": 64},
            output_report_sizes={"2": 64},
        )
        row.update(changes)
        return row

    def test_101b_passive_listen_first_zero_writes_then_active_fallback(self):
        fam = families.load()["razer_blackshark_v3"]
        self.assertEqual(
            families_provider._ACTIVE_COOLDOWN_SECONDS.get(("razer_blackshark_v3", "battery-query")),
            60.0,
        )
        # Passive push arrives: 0 writes
        dev_passive = FakeDevice([bs_frame(84)])
        with patch.object(families, "families", return_value={"razer_blackshark_v3": fam}):
            items, _ = poll_families([self._row()], dev_passive)
        self.assertEqual(len(items), 1)
        self.assertEqual((items[0].name, items[0].level, items[0].kind, items[0].verification_level),
                         ("Razer BlackShark V3 Pro PS", 84, "headset", "C"))
        self.assertEqual(dev_passive.writes, [])

        # Silent listen -> single read-only 0x21 query
        dev_active = FakeDevice([[], bs_frame(77)])
        with patch.object(families, "families", return_value={"razer_blackshark_v3": fam}):
            items, _ = poll_families([self._row()], dev_active)
        self.assertEqual(len(items), 1)
        self.assertEqual(items[0].level, 77)
        self.assertEqual(dev_active.writes, [BS_QUERY])

    def test_101b_requires_exact_usb_parent_and_legacy_razer_skips_it(self):
        fam = families.load()["razer_blackshark_v3"]
        dev = FakeDevice([bs_frame(80)])
        with patch.object(families, "families", return_value={"razer_blackshark_v3": fam}):
            items, _ = poll_families([self._row(physical_id="collection:unknown")], dev)
            self.assertEqual(items, [])
        self.assertEqual(dev.writes, [])

        # Legacy providers/razer.py must skip 1532:101B without opening HID
        p = razer_provider.RazerProvider()
        with patch.object(razer_provider.hidlist, "enumerate", return_value=[self._row()]), \
                patch.object(razer_provider.hid, "device") as mock_hid:
            self.assertEqual(p.poll(), [])
            mock_hid.assert_not_called()
        self.assertTrue(any("BlackShark V3" in line for line in p.diagnostics()))


if __name__ == "__main__":
    unittest.main()

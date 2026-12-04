"""Focused offline regressions for 2026-12-04 post-v1.4.2 triage fixes (v1.4.3-beta.1)."""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
TESTS = Path(__file__).resolve().parent
for p in (str(ENGINE), str(TESTS)):
    if p not in sys.path:
        sys.path.insert(0, p)

import _hidstub  # noqa: F401,E402

import diagnostics_projection as diag_proj  # noqa: E402
import known_ids  # noqa: E402
import server  # noqa: E402
from providers import (  # noqa: E402
    leobog_gm3,
    logitech,
    mchose,
    mchose_qhw_keyboard,
    sony_gamepad,
    vgn_ry_ms,
    vgn_zhou,
)
from providers.base import DeviceStatus  # noqa: E402


def _mchose_v2_reply(length: int, *, vid: int, pid: int, level: int, charging: int = 0) -> bytes:
    payload = bytearray(20)
    payload[0:2] = vid.to_bytes(2, "little")
    payload[2:4] = pid.to_bytes(2, "little")
    payload[8] = 0x09
    payload[9] = level
    payload[10] = charging
    payload[11] = level
    payload[12] = charging
    inv = bytes(b ^ 0xFF for b in payload)
    frame = bytes([0x11, 0x06 ^ 0xFF]) + inv[:19]
    return frame.ljust(length, b"\x00")


class MchoseV2FallbackAndModelsTests(unittest.TestCase):
    def test_v2_read_collection_tries_alternate_length_after_non_io_zero_reply(self):
        """#1742/#1682/#1730: zero/echo replies on 65B must not stop fallback to 21B."""
        sent_lengths = []
        valid_21 = _mchose_v2_reply(21, vid=0x3837, pid=0x4019, level=83, charging=0)

        class FakeDev:
            def open_path(self, path):
                pass

            def send_feature_report(self, data):
                sent_lengths.append(len(data))
                return len(data)

            def get_feature_report(self, report_id, length):
                if length == 65:
                    return bytes([0x11]) + b"\x00" * 64  # non-IO zero reply
                return valid_21

            def close(self):
                pass

        prov = mchose.MchoseProvider()
        prov._active_feature_len = 65
        with patch.object(mchose.hid, "device", return_value=FakeDev()), \
             patch.object(mchose.time, "sleep"):
            got = prov._read_collection(b"\\?\\hid#vid_3837&pid_100b#test")
        self.assertEqual(got, (83, 0, 0x4019, 0x09))
        self.assertIn(65, sent_lengths)
        self.assertIn(21, sent_lengths)

    def test_mchose_recognized_candidate_count_and_open_failed_projection(self):
        inv_legacy = [
            {"vendor_id": 0x5253, "product_id": 0x1020, "product_string": "MCHOSE M7 Ultra"},
            {"vendor_id": 0x3837, "product_id": 0x100B, "product_string": "MCHOSE A7 Ultra"},
            {"vendor_id": 0x3837, "product_id": 0x100A, "product_string": "MCHOSE BT"},
        ]
        self.assertEqual(server.recognized_candidate_count("mchose", inv_legacy), 3)
        health = {"state": "unavailable"}
        diag_proj.apply_reader_diagnostics(
            health, "mchose", [], ["open failed on report 0x11"], []
        )
        self.assertEqual(health["diagnosticSummary"], "open failed on report 0x11")

    def test_a5v2_41e4_1102_read_and_non_1102_exclusion(self):
        """#1693: official M HUB 41E4:1102 MCHOSE A5 V2 Ultra read-only 0x11/0x06."""
        path = rb"\\?\hid#vid_41e4&pid_1102&mi_02#synthetic"
        parent = r"pnp:usb\vid_41e4&pid_1102\unit1"
        good_info = {
            "vendor_id": 0x41E4,
            "product_id": 0x1102,
            "product_string": "MCHOSE A5 V2 Ultra",
            "physical_id": parent,
            "path": path,
            "usage_page": 0xFF01,
            "usage": 1,
            "feature_report_length": 65,
            "feature_report_sizes": {"17": 21, "18": 65},
            "feature_report_proof": "caps",
        }
        r = _mchose_v2_reply(65, vid=0x41E4, pid=0x1102, level=76, charging=1)

        class FakeDev:
            def __init__(self):
                self.sent = []

            def open_path(self, p):
                pass

            def send_feature_report(self, data):
                self.sent.append(bytes(data))
                return len(data)

            def get_feature_report(self, rid, n):
                return r[:n]

            def close(self):
                pass

        dev = FakeDev()
        provider = mchose.MchoseProvider()
        with patch.object(mchose.hidlist, "enumerate", side_effect=lambda v: [good_info] if v == 0x41E4 else []), \
             patch.object(mchose.hid, "device", return_value=dev), \
             patch.object(mchose.processes, "running", return_value=frozenset()), \
             patch.object(mchose.time, "sleep"):
            statuses = provider.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].charging),
                         ("MCHOSE A5 V2 Ultra", 76, True))
        self.assertEqual(len(dev.sent), 2)
        self.assertTrue(all(frame[0] == 0x11 and len(frame) == 21 for frame in dev.sent))
        self.assertEqual(server.recognized_candidate_count("mchose", [good_info]), 1)

        # Other 41E4 PIDs (e.g. keyboard 41E4:2001 / 41E4:1101) must never be opened or counted.
        other_41e4 = dict(good_info, product_id=0x2001, path=rb"\\?\hid#vid_41e4&pid_2001&mi_02#kbd",
                          physical_id=r"pnp:usb\vid_41e4&pid_2001\kbd")
        self.assertEqual(server.recognized_candidate_count("mchose", [other_41e4]), 0)
        dev2 = FakeDev()
        with patch.object(mchose.hidlist, "enumerate", side_effect=lambda v: [other_41e4] if v == 0x41E4 else []), \
             patch.object(mchose.hid, "device", return_value=dev2), \
             patch.object(mchose.processes, "running", return_value=frozenset()):
            self.assertEqual(mchose.MchoseProvider().poll(), [])
        self.assertEqual(dev2.sent, [])

        # known_ids indexes 41E4:1102 under mchose with requiresModelMatch.
        idx = known_ids.build_index()
        matches = [d for d in idx["devices"] if d["vendorId"] == 0x41E4 and d["productId"] == 0x1102]
        self.assertEqual(len(matches), 1)
        self.assertEqual(matches[0]["provider"], "mchose")
        self.assertTrue(matches[0].get("requiresModelMatch"))

    def test_0bda_4762_g3_ultra_8k_4k_allowed_while_exact_g3_mouse_blocked(self):
        """#1726: G3 Mouse 8K/4K -> MCHOSE G3 Ultra 8K/4K, exact G3 Mouse stays blocked."""
        path = rb"\\?\hid#vid_0bda&pid_4762&mi_02#g3"
        parent = r"pnp:usb\vid_0bda&pid_4762\g3"
        r = _mchose_v2_reply(21, vid=0x0001, pid=0x4762, level=64, charging=0)

        class FakeDev:
            def __init__(self):
                self.opened = 0

            def open_path(self, p):
                self.opened += 1

            def send_feature_report(self, data):
                return len(data)

            def get_feature_report(self, rid, n):
                return r

            def close(self):
                pass

        for raw_name, expected_name in (
            ("G3 Mouse 8K", "MCHOSE G3 Ultra 8K"),
            ("G3 Mouse 4K", "MCHOSE G3 Ultra 4K"),
            ("MCHOSE G3 Ultra 8K", "MCHOSE G3 Ultra 8K"),
            ("MCHOSE G3 Ultra 4K", "MCHOSE G3 Ultra 4K"),
        ):
            info = {
                "vendor_id": 0x0BDA,
                "product_id": 0x4762,
                "product_string": raw_name,
                "physical_id": parent,
                "path": path,
                "usage_page": 0xFF01,
                "usage": 1,
                "feature_report_length": 21,
                "feature_report_sizes": {"17": 21},
                "feature_report_proof": "caps",
            }
            dev = FakeDev()
            with self.subTest(raw_name=raw_name), \
                 patch.object(mchose.hidlist, "enumerate", side_effect=lambda v: [info] if v == 0x0BDA else []), \
                 patch.object(mchose.hid, "device", return_value=dev), \
                 patch.object(mchose.processes, "running", return_value=frozenset()), \
                 patch.object(mchose.time, "sleep"):
                statuses = mchose.MchoseProvider().poll()
                self.assertEqual(len(statuses), 1)
                self.assertEqual((statuses[0].name, statuses[0].level), (expected_name, 64))
                self.assertEqual(server.recognized_candidate_count("mchose", [info]), 1)

        # Exact "G3 Mouse" remains strictly blocked (zero I/O, zero candidates).
        g3_plain = {
            "vendor_id": 0x0BDA,
            "product_id": 0x4762,
            "product_string": "G3 Mouse",
            "physical_id": parent,
            "path": path,
            "usage_page": 0xFF01,
            "usage": 1,
            "feature_report_length": 21,
            "feature_report_sizes": {"17": 21},
            "feature_report_proof": "caps",
        }
        dev = FakeDev()
        with patch.object(mchose.hidlist, "enumerate", side_effect=lambda v: [g3_plain] if v == 0x0BDA else []), \
             patch.object(mchose.hid, "device", return_value=dev), \
             patch.object(mchose.processes, "running", return_value=frozenset()):
            self.assertEqual(mchose.MchoseProvider().poll(), [])
        self.assertEqual(dev.opened, 0)
        self.assertEqual(server.recognized_candidate_count("mchose", [g3_plain]), 0)


class LogitechBluetoothDedupTests(unittest.TestCase):
    def test_bt_hidpp_sets_transport_bluetooth_and_suppresses_duplicate_bas(self):
        """#1723: Logitech BT HID++ maps via='bluetooth' -> transport='Bluetooth' & hides duplicate BAS."""
        status = DeviceStatus(
            key="logitech:046d:b39a:ff",
            name="Signature Mechanical K868",
            level=100,
            charging=False,
            online=True,
            source="logitech",
            kind="keyboard",
            via="bluetooth",
        )
        bt_hidpp = server.normalise(status, {}, "2026-12-04T13:00:00Z")
        self.assertEqual(bt_hidpp["transport"], "Bluetooth")

        bt_bas = {
            "id": "bluetooth:aa:bb:cc:dd:ee:ff",
            "name": "Logi K868",
            "provider": "bluetooth",
            "kind": "keyboard",
            "transport": "Bluetooth",
            "percent": 100,
            "online": True,
            "cached": False,
        }
        unrelated_bt = {
            "id": "bluetooth:11:22:33:44:55:66",
            "name": "Sony WH-1000XM5",
            "provider": "bluetooth",
            "kind": "headset",
            "transport": "Bluetooth",
            "percent": 80,
            "online": True,
            "cached": False,
        }
        kept, suppressed = server.suppress_bluetooth_hidpp_duplicates([bt_hidpp, bt_bas, unrelated_bt])
        self.assertEqual([d["id"] for d in kept], [bt_hidpp["id"], unrelated_bt["id"]])
        self.assertEqual(len(suppressed), 1)
        self.assertEqual(suppressed[0]["id"], bt_bas["id"])
        self.assertEqual(suppressed[0]["reason"], "bluetooth_hidpp_duplicate")

        # Divergent percent (>15%), generic name, or second physical BAS unit must NOT be suppressed.
        divergent = dict(bt_bas, id="bluetooth:div", percent=40)
        generic_bt = dict(bt_bas, id="bluetooth:gen", name="Logitech Wireless Keyboard")
        second_bas = dict(bt_bas, id="bluetooth:second")
        kept2, sup2 = server.suppress_bluetooth_hidpp_duplicates([bt_hidpp, divergent, generic_bt])
        self.assertEqual(len(kept2), 3)
        self.assertEqual(sup2, [])
        kept3, sup3 = server.suppress_bluetooth_hidpp_duplicates([bt_hidpp, bt_bas, second_bas])
        self.assertEqual([d["id"] for d in kept3], [bt_hidpp["id"], second_bas["id"]])
        self.assertEqual(len(sup3), 1)

        # Confirm logitech._is_bt_hidpp_pid covers 0xB39A and rejects USB receiver 0xC548.
        self.assertTrue(logitech._is_bt_hidpp_pid(0xB39A))
        self.assertFalse(logitech._is_bt_hidpp_pid(0xC548))


class MchoseK87V3QhwTests(unittest.TestCase):
    def test_k87_v3_qhw_accepted_and_recognized(self):
        """#1683: MCHOSE K87 V3 2.4G shares QHW protocol with G98 V3 on 3837:1015."""
        prov = mchose_qhw_keyboard.MchoseQhwKeyboardProvider()
        info = {
            "vendor_id": 0x3837,
            "product_id": 0x1015,
            "product_string": "MCHOSE K87 V3 2.4G",
            "usage_page": 0xFF80,
            "usage": 1,
            "physical_id": r"pnp:usb\vid_3837&pid_1015\k87",
            "path": rb"\\?\hid#vid_3837&pid_1015#k87",
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_ids": (0x4D,),
            "output_report_ids": (0x4D,),
        }
        self.assertEqual(server.recognized_candidate_count("mchose_qhw_keyboard", [info]), 1)
        self.assertEqual(prov._allowed_products().get("MCHOSE K87 V3 2.4G"), "MCHOSE K87 V3")
        self.assertIs(prov._pick([info]), info)

        # End-to-end poll with mocked QHW reply publishes "MCHOSE K87 V3".
        qhw_reply = [0x4D, 1, 3, 2, 4, 9, 0, 0, 0, 77, 0] + [0] * 53

        class FakeDev:
            def open_path(self, p):
                pass

            def set_nonblocking(self, v):
                pass

            def read(self, n, timeout=0):
                return qhw_reply

            def write(self, data):
                return len(data)

            def close(self):
                pass

        with patch("mchose_keyboard_hid.hidlist.enumerate", return_value=[info]), \
             patch("mchose_keyboard_hid.hid.device", return_value=FakeDev()):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].charging),
                         ("MCHOSE K87 V3", 77, False))

        # Unknown 3837:1015 product string must remain excluded.
        other = dict(info, product_string="MCHOSE Other 2.4G")
        self.assertEqual(server.recognized_candidate_count("mchose_qhw_keyboard", [other]), 0)
        self.assertIsNone(prov._pick([other]))


class VgnZhouAndRyMsTests(unittest.TestCase):
    def test_vgn_zhou_accepts_output_constant_only_and_formats_unproven_diag(self):
        """#1736/#1737: C-Media constant-only Output 0x55 proof & bounded unproven diag."""
        info_const = {
            "vendor_id": 0x372E,
            "product_id": 0x10BB,
            "usage_page": 0x000C,
            "usage": 0x0001,
            "physical_id": r"pnp:usb\vid_372e&pid_10bb\unit1",
            "path": rb"\\?\hid#vid_372e&pid_10bb&mi_03#u1",
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"85": 64},
            "output_report_sizes": None,
            "output_constant_only": True,
        }
        self.assertEqual(vgn_zhou.reports_proven(info_const), 64)
        # Missing output_constant_only must still fail closed.
        self.assertIsNone(vgn_zhou.reports_proven(dict(info_const, output_constant_only=False)))

        # Unproven case produces reader_health_summary-compatible diagnostic.
        bad = dict(info_const, output_constant_only=False, output_report_proof="failed",
                   report_descriptor_error="no_report_items",
                   input_report_sizes={"1": 4}, output_report_sizes={"2": 8})
        prov = vgn_zhou.VgnZhouProvider()
        with patch.object(vgn_zhou.hidlist, "enumerate", return_value=[bad]):
            self.assertEqual(prov.poll(), [])
        self.assertEqual(len(prov.diagnostics()), 1)
        summary = diag_proj.reader_health_summary(prov.diagnostics()[0])
        self.assertTrue(summary.startswith("55 unproven;declared="), summary)
        self.assertLessEqual(len(summary), diag_proj.READER_HEALTH_LIMIT)

    def test_vgn_ry_ms_wired_col02_accepted_and_projected(self):
        """#1752: 391D:1004 wired FFFF:0002 on mi_01&col02 accepted and diagnostics projected."""
        self.assertIn("vgn_ry_ms", diag_proj.FIXED_FIRST_DIAGNOSTIC_PROVIDERS)
        col02 = {
            "vendor_id": 0x391D,
            "product_id": 0x1004,
            "usage_page": 0xFFFF,
            "usage": 0x0002,
            "interface_number": 1,
            "path": rb"\\?\hid#vid_391d&pid_1004&mi_01&col02#synthetic",
        }
        self.assertTrue(vgn_ry_ms.matches_collection(col02))
        bad_mi = dict(col02, path=rb"\\?\hid#vid_391d&pid_1004&mi_02&col02#synthetic")
        self.assertFalse(vgn_ry_ms.matches_collection(bad_mi))


class SonyAndLeobogDiagnosticsTests(unittest.TestCase):
    def test_sony_gamepad_unproven_compresses_without_generic_fallback(self):
        """#1750: Sony unproven diagnostic compresses to in:01 unproven;declared=..."""
        info = {
            "vendor_id": 0x054C,
            "product_id": 0x0CE6,
            "usage_page": 0x0001,
            "usage": 0x0005,
            "physical_id": r"pnp:usb\vid_054c&pid_0ce6\ds",
            "path": rb"\\?\hid#vid_054c&pid_0ce6#ds",
            "input_report_length": 64,
            "input_report_sizes": {"2": 64},
            "input_report_proof": "caps",
        }
        prov = sony_gamepad.SonyGamepadProvider()
        with patch.object(sony_gamepad.hidlist, "enumerate", return_value=[info]):
            self.assertEqual(prov.poll(), [])
        self.assertEqual(len(prov.diagnostics()), 1)
        summary = diag_proj.reader_health_summary(prov.diagnostics()[0])
        self.assertTrue(summary.startswith("in:01 unproven;declared="), summary)
        self.assertNotIn("details in engine JSON", summary)

    def test_leobog_gm3_nonstandard_id_reply_emits_safe_structural_flags(self):
        """#1732/#1662: non-standard 258A:0138 identity reply logs only len/rid_ok/cmd_ok (no raw bytes)."""
        info = {
            "vendor_id": 0x258A,
            "product_id": 0x0138,
            "product_string": "Gaming MS",
            "usage_page": 0xFF02,
            "usage": 0x0002,
            "interface_number": 1,
            "physical_id": r"pnp:usb\vid_258a&pid_0138\gm3",
            "path": rb"\\?\hid#vid_258a&pid_0138&mi_01#gm3",
            "feature_report_length": 520,
            "feature_report_sizes": {"9": 520},
            "feature_report_proof": "caps",
        }
        weird = bytes([0x09, 0x01, 0x02, 0x03, 0xAA, 0xBB, 0xCC, 0xDD]) + b"\x00" * 512

        class Dev:
            def open_path(self, p):
                pass

            def send_feature_report(self, data):
                return len(data)

            def get_feature_report(self, rid, n):
                return weird

            def close(self):
                pass

        prov = leobog_gm3.LeobogGm3Provider()
        with patch.object(leobog_gm3.hidlist, "enumerate", return_value=[info]), \
             patch.object(leobog_gm3.hid, "device", return_value=Dev()), \
             patch.object(leobog_gm3.time, "sleep"):
            self.assertEqual(prov.poll(), [])
        self.assertEqual(prov.reader_diagnostics(), ["258A:0138 id_reply mismatch len=520 rid_ok=1 cmd_ok=0"])


if __name__ == "__main__":
    unittest.main()

"""Offline regression tests for v2.0.0 hardware additions (#3606, #3626, #3627)."""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ENGINE))
sys.path.insert(0, str(ENGINE / "tests"))

import _hidstub  # noqa: F401
import battery_hid as H
import families
from providers import aula_keyboard as AK
from providers import pulsar as P
from test_devices_wave1_1203 import FakeScDevice
from test_new_brands import FakeHid


class V200DeviceFixesTests(unittest.TestCase):
    def test_mpanda_p1_f5a9_strict_report8_gates_and_no_dpi(self):
        # #3606: 3554:F5A9 ("MpandaMouse") strict MI_01 FF02:0002 17B/17B, no DPI, charging unknown
        self.assertIn((0x3554, 0xF5A9), P.MPANDA_STRICT_IDS)
        self.assertIn((0x3554, 0xF5A9), P.STRICT_REPORT8_PREFIXES)
        self.assertNotIn((0x3554, 0xF5A9), P.DPI_MODELS)
        self.assertNotIn((0x3554, 0xF5A9), P.STRICT_CHARGING_PROVEN_IDS)
        self.assertEqual(P.PIDS[0x3554][0xF5A9], "玄熊猫 P1")

        info = {
            "vendor_id": 0x3554,
            "product_id": 0xF5A9,
            "product_string": "MpandaMouse",
            "interface_number": 1,
            "usage_page": 0xFF02,
            "usage": 0x0002,
            "path": rb"\\?\hid#vid_3554&pid_f5a9&mi_01&col05#sample",
            "physical_id": r"pnp:usb\vid_3554&pid_f5a9\sample",
            "input_report_length": 17,
            "output_report_length": 17,
            "input_report_sizes": {"8": 17},
            "output_report_sizes": {"8": 17},
        }
        frame = bytearray([0x08, 0x04, 0x00, 0x00, 0x00, 0x02, 75, 0x00, 0x0F, 0x64] + [0] * 6)
        frame.append(P.checksum(list(frame)))
        dev = FakeScDevice(reads=[b"", bytes(frame)])
        with patch.object(P.hid, "device", return_value=dev), \
             patch.object(P.hidlist, "enumerate", side_effect=lambda vid=0: [info] if vid in (0, 0x3554) else []):
            statuses = P.PulsarProvider().poll()
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging_known, st.kind), ("MpandaMouse", 75, False, "mouse"))
        self.assertIsNone(st.dpi)
        self.assertEqual(dev.writes, [bytes(P.make_request())])

        for bad in (
            dict(info, input_report_sizes={"8": 64}, input_report_length=64),
            dict(info, interface_number=2),
            dict(info, physical_id="collection:unresolved"),
        ):
            bad_dev = FakeScDevice()
            with patch.object(P.hid, "device", return_value=bad_dev), \
                 patch.object(P.hidlist, "enumerate", side_effect=lambda vid=0: [bad] if vid in (0, 0x3554) else []):
                self.assertEqual(P.PulsarProvider().poll(), [])
            self.assertEqual(bad_dev.opened, [])
            self.assertEqual(bad_dev.writes, [])

    def test_rk_sonix_e487_accepts_mi02_and_rejects_bad_variants(self):
        # #3626/#3627: 342D:E487 ("RK2.4G Dongle") MI_02 FF60:0061 33/33B
        self.assertEqual(AK.RK_SONIX_INTERFACE, 1)
        self.assertEqual(AK.RK_SONIX_INTERFACES, frozenset({1, 2}))

        base = {
            "vendor_id": AK.RK_SONIX_VID,
            "product_id": AK.RK_SONIX_PID,
            "usage_page": 0xFF60,
            "usage": 0x0061,
            "interface_number": 2,
            "product_string": AK.RK_SONIX_PRODUCT,
            "manufacturer_string": "Hangsheng",
            "path": b"rk-mi02",
            "physical_id": r"pnp:usb\vid_342d&pid_e487\rk2",
            "input_report_length": 33,
            "output_report_length": 33,
            "input_report_sizes": {"0": 33},
            "output_report_sizes": {"0": 33},
        }
        payload = [0x20, 0x01, 0x00, 84] + [0] * 27
        payload.append(sum(payload) & 0xFF)
        bus = FakeHid([payload])
        with patch.object(H, "hid", bus), \
             patch.object(H.hidlist, "enumerate", return_value=[base]):
            statuses = AK.RkSonix33Provider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].kind), (AK.RK_SONIX_NAME, 84, "keyboard"))
        self.assertEqual(bus.opened, [b"rk-mi02"])

        for bad in (
            dict(base, interface_number=0),
            dict(base, product_string="Other Keyboard"),
            dict(base, input_report_length=64, input_report_sizes={"0": 64}),
            dict(base, physical_id="collection:unresolved"),
        ):
            bad_bus = FakeHid([payload])
            with patch.object(H, "hid", bad_bus), \
                 patch.object(H.hidlist, "enumerate", return_value=[bad]):
                self.assertEqual(AK.RkSonix33Provider().poll(), [])
            self.assertEqual(bad_bus.opened, [])

    def test_crociris_t7_gt_36f9_f009_selected_and_10d6_4801_s21gs_excluded(self):
        # #3626: 36F9:F009 ("crociris T7 GT") FF90:0001 constant-only 0x55/64B; companion FF82 ignored
        self.assertIn(("xiberia_actions_4801", 0x36F9, 0xF009), families._RECEIVER_PARENTS)
        t7_ff90 = {
            "vendor_id": 0x36F9,
            "product_id": 0xF009,
            "product_string": "crociris T7 GT",
            "manufacturer_string": "Actions",
            "interface_number": 0,
            "usage_page": 0xFF90,
            "usage": 0x0001,
            "path": rb"\\?\hid#vid_36f9&pid_f009&mi_00&col03#sample",
            "physical_id": r"pnp:usb\vid_36f9&pid_f009\sample",
            "input_report_length": 64,
            "output_report_length": 64,
            "feature_report_length": 0,
            "input_report_sizes": {"85": 64},
            "output_report_sizes": None,
            "output_constant_only": True,
        }
        t7_ff82 = dict(
            t7_ff90,
            usage_page=0xFF82,
            path=rb"\\?\hid#vid_36f9&pid_f009&mi_00&col04#sample",
            input_report_sizes={"65": 64},
            output_report_sizes={"65": 64},
            output_constant_only=False,
        )
        chosen, _notes = families.select([t7_ff82, t7_ff90])
        self.assertEqual(len(chosen), 1)
        fam, dev, col = chosen[0]
        self.assertEqual((fam.id, dev.name, col["path"]), ("xiberia_actions_4801", "CROCIRIS T7 GT", t7_ff90["path"]))

        # Wrong product string on 36F9:F009 must be rejected
        bad_t7 = dict(t7_ff90, product_string="Unknown Headset")
        chosen_bad, _ = families.select([bad_t7])
        self.assertEqual(chosen_bad, [])

        # #3628: 10D6:4801 "S21GS" must remain strictly excluded
        s21gs = dict(
            t7_ff90,
            vendor_id=0x10D6,
            product_id=0x4801,
            product_string="S21GS",
            path=rb"\\?\hid#vid_10d6&pid_4801&mi_00&col03#sample",
            physical_id=r"pnp:usb\vid_10d6&pid_4801\sample",
        )
        chosen_s21, _ = families.select([s21gs])
        self.assertEqual(chosen_s21, [])


if __name__ == "__main__":
    unittest.main()

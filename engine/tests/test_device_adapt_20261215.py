"""Offline tests for the 2026-12-15 family adaptations (all Grade C)."""
from __future__ import annotations

import sys
import types
import pathlib
import unittest
from unittest.mock import patch

from test_families import FakeDevice, collection, poll
from test_evening_1205_hecate_g3max_atk_x1 import _FakeHidDev
import hid_guard as HG

ENGINE = pathlib.Path(__file__).resolve().parents[1]
from providers import atk_holtek as HOLTEK
from providers import pulsar as PULSAR


def _rongyuan_4017():
    # #2858: 3151:4017 MI_02 FFFF:0002 with a lone unnumbered 65B Feature report.
    return collection(
        vendor_id=0x3151, product_id=0x4017, product_string="2.4G Wireless Keyboard",
        usage_page=0xFFFF, usage=2, interface_number=2, path=b"3151-4017-mi02",
        physical_id=r"pnp:usb\vid_3151&pid_4017\rx1",
        feature_report_length=65, feature_report_sizes={"0": 65},
    )


class RongyuanChecksumFallbackTests(unittest.TestCase):
    BARE = bytes([0x00, 0xF7]) + bytes(63)
    SUM = bytes([0x00, 0xF7, 0, 0, 0, 0, 0, 0, 0x08]) + bytes(56)

    @staticmethod
    def _status(level):
        reply = bytearray(65)
        reply[2], reply[7] = level, 0x01
        return bytes(reply)

    def test_checksummed_f7_follows_an_unusable_bare_reply(self):
        stale = bytearray(65)
        stale[1] = 0xF7  # firmware that ignores bare F7 hands back the request buffer
        dev = FakeDevice(replies=[bytes(stale), self._status(57)])
        statuses, _ = poll([_rongyuan_4017()], dev)
        self.assertEqual([s.level for s in statuses], [57])
        self.assertEqual(dev.feature_sets, [self.BARE, self.SUM])

    def test_bare_reply_still_wins_without_a_second_query(self):
        dev = FakeDevice(replies=[self._status(80)])
        statuses, _ = poll([_rongyuan_4017()], dev)
        self.assertEqual([s.level for s in statuses], [80])
        self.assertEqual(dev.feature_sets, [self.BARE])


class MadlionsMadGReceiverTests(unittest.TestCase):
    def test_373b_100f_uses_holtek_get_config_and_stays_out_of_pulsar(self):
        # #2879 "MAG 1K DONGLE-PAW": MI_02 FF10:0001 Feature 00 9B / Input 00 65B; ferloom mad_g.rs.
        self.assertIn(0x100F, HOLTEK.PIDS)
        self.assertIn(0x100F, PULSAR.ATK_DEDICATED_PIDS)
        info = {
            "vendor_id": 0x373B, "product_id": 0x100F, "usage_page": 0xFF10, "usage": 0x0001,
            "path": b"\\\\?\\hid#vid_373b&pid_100f&mi_02",
            "physical_id": r"pnp:usb\vid_373b&pid_100f&rev_0113\6&abcd",
            "feature_report_length": 9, "feature_report_sizes": {"0": 9},
            "input_report_length": 65, "input_report_sizes": {"0": 65},
        }
        reply = bytes([0x82, 0, 0, 0, 0, 0, 0, 0, 71, 1]) + bytes(54)
        fake = _FakeHidDev([[], reply])
        hid_ns = types.SimpleNamespace(device=lambda: fake)
        with patch.object(HOLTEK.hidlist, "enumerate", return_value=[info]), \
                patch.object(HOLTEK, "hid", hid_ns), \
                patch.dict(sys.modules, {"hid": hid_ns}), \
                HG.guard_hid_context("atk_holtek", allowed_paths=(info["path"],)):
            cards = HOLTEK.AtkHoltekProvider().poll()
        self.assertEqual([(c.level, c.charging) for c in cards], [(71, False)])
        self.assertEqual(fake.features, [bytes([0x00, 0x82, 0, 0, 0, 0, 0, 0, 0])])


def _model_o(**overrides):
    row = collection(
        vendor_id=0x258A, product_id=0x2022, product_string="Model O Wireless",
        usage_page=0xFFFF, usage=0, interface_number=2, path=b"258a-2022-mi02",
        physical_id=r"pnp:usb\vid_258a&pid_2022\rx1",
        feature_report_length=65, feature_report_sizes={"0": 65},
    )
    row.update(overrides)
    return row


class GloriousModelOWirelessTests(unittest.TestCase):
    REQUEST = bytes([0x00, 0x00, 0x00, 0x02, 0x02, 0x00, 0x83]) + bytes(58)

    @staticmethod
    def _reply(state, charging, level):
        reply = bytearray(65)
        reply[1], reply[2], reply[3], reply[4], reply[6] = state, 0x00, 0x02, 0x02, 0x83
        reply[7], reply[8] = charging, level
        return bytes(reply)

    def test_0x83_exchange_reads_level_and_charging(self):
        dev = FakeDevice(replies=[self._reply(0xA1, 1, 66)])
        statuses, _ = poll([_model_o()], dev)
        self.assertEqual([(s.level, s.charging, s.charging_known) for s in statuses], [(66, True, True)])
        self.assertEqual(dev.feature_sets, [self.REQUEST])

    def test_asleep_reply_and_wrong_identity_give_no_card(self):
        dev = FakeDevice(replies=[self._reply(0xA4, 0, 0)])
        self.assertEqual(poll([_model_o()], dev)[0], [])
        for row in (_model_o(product_string="Model D Wireless"), _model_o(interface_number=1),
                    _model_o(feature_report_sizes={"0": 64}, feature_report_length=64)):
            dev = FakeDevice(replies=[self._reply(0xA1, 0, 50)])
            self.assertEqual(poll([row], dev)[0], [])
            self.assertEqual(dev.feature_sets, [])


class VgnV98ProV3WiredTests(unittest.TestCase):
    def _rows(self):
        base = dict(vendor_id=0x258A, product_id=0x024E, product_string="VGN V98Pro V3",
                    usage_page=0xFF02, usage=1, interface_number=1,
                    physical_id=r"pnp:usb\vid_258a&pid_024e\cable1")
        col04 = collection(**base, path=b"258a-024e-col04", input_report_length=4,
                           input_report_sizes={"4": 4})
        col09 = collection(**base, path=b"258a-024e-col09", feature_report_length=520,
                           feature_report_sizes={"9": 520})
        return [col04, col09]

    def test_brimdeck_capture_reads_100_percent_charging(self):
        reply = bytes.fromhex("09 87 00 00 01 00 02 00 64 11") + bytes(510)
        dev = FakeDevice(replies=[reply])
        statuses, _ = poll(self._rows(), dev)
        self.assertEqual([(s.level, s.charging) for s in statuses], [(100, True)])
        self.assertEqual(dev.opened, [b"258a-024e-col09"])
        self.assertEqual(dev.feature_sets[0][:7], bytes.fromhex("09 87 00 00 01 00 02"))
        self.assertEqual(len(dev.feature_sets[0]), 520)


class WeikavNut21Tests(unittest.TestCase):
    def test_fefa_only_with_exact_nut21_string(self):
        from providers import weikav_nut75 as nut
        base = {
            "vendor_id": 0x0C45, "product_id": 0xFEFA, "usage_page": 0xFF60, "usage": 0x0061,
            "interface_number": 3, "product_string": "NUT21 2.4G Wireless", "path": b"0c45-fefa-mi03",
            "physical_id": r"pnp:usb\vid_0c45&pid_fefa&rev_0124\7&1",
            "input_report_length": 65, "output_report_length": 65,
            "input_report_sizes": {"0": 65}, "output_report_sizes": {"0": 65},
        }
        prov = nut.Nut75Provider()
        self.assertIs(prov._pick([base]), base)
        self.assertEqual(prov.device_name(base), "WEIKAV NUT21")
        self.assertIsNone(nut.Nut75Provider()._pick([dict(base, product_string="NUT75 2.4G")]))
        self.assertIsNone(nut.Nut75Provider()._pick([dict(base, product_string="2.4G Dongle")]))
        self.assertIsNone(nut.Nut75Provider()._pick([dict(base, product_id=0xFEF9)]))
        self.assertIsNone(nut.Nut75Provider()._pick([dict(base, output_report_sizes={"0": 33})]))



class NuphyIoEvo75sTests(unittest.TestCase):
    def _info(self, **kw):
        # #3131 MI_01 row: 0001:0000 len [65,65,0], same as the hardware-confirmed 8F0B (#2680).
        info = {
            "vendor_id": 0x19F5, "product_id": 0x8F17, "usage_page": 0x0001, "usage": 0x0000,
            "product_string": "EVO75s 2.4G", "physical_id": "pnp:usb\\vid_19f5&pid_8f17\\evo",
            "path": b"evo75s-mi01", "input_report_length": 65, "output_report_length": 65,
            "input_report_sizes": {"0": 65}, "output_report_sizes": {"0": 65},
        }
        info.update(kw)
        return info

    def test_evo75s_picked_only_with_exact_product_string(self):
        from providers import nuphy_io
        self.assertIsNotNone(nuphy_io.NuPhyIoProvider()._pick([self._info()]))
        for name in ("EVO75s", "EVO75s 2.4G ", "Other 2.4G", None):
            self.assertIsNone(nuphy_io.NuPhyIoProvider()._pick([self._info(product_string=name)]))



class Raigor0064ControlTransferTests(unittest.TestCase):
    STATUS = bytes([0xB5, 0x01, 0, 0, 0, 0, 0, 0])

    def _row(self, pid):
        from test_families import collection
        return collection(
            vendor_id=0x1EA7, product_id=pid, product_string="2.4G Mouse",
            usage_page=0xFFB5, usage=1, path=b"1ea7-ffb5",
            physical_id=r"pnp:usb\vid_1ea7&pid_%04x\rx1" % pid,
            input_report_length=8, output_report_length=8,
            input_report_sizes={"181": 8}, output_report_sizes={"181": 8},
        )

    def _device(self, after_control):
        from test_families import FakeDevice

        class ControlDevice(FakeDevice):
            def __init__(self):
                super().__init__()
                self.controls = []

            def set_output_report(self, data):
                self.controls.append(bytes(data))
                self.replies.extend(after_control)
                return len(data)

        return ControlDevice()

    def test_1ea7_0064_resends_status_as_control_transfer_only_when_silent(self):
        # #2974 (1.4.4-beta.2): "raigor_1ea7: reads exhausted" on 1EA7:0064; mouse-battery-tray
        # c94144b reads this mouse only via HidD_SetOutputReport.
        from test_families import poll
        dev = self._device([bytes([0xB5, 0x01, 0x01, 0x80 | 72, 0, 0, 0, 0])])
        statuses, _ = poll([self._row(0x0064)], dev)
        self.assertEqual([s.level for s in statuses], [72])
        self.assertEqual((dev.writes, dev.controls), ([self.STATUS], [self.STATUS]))

        answered = self._device([])
        answered.replies.append(bytes([0xB5, 0x01, 0x01, 50, 0, 0, 0, 0]))
        statuses, _ = poll([self._row(0x0064)], answered)
        self.assertEqual([s.level for s in statuses], [50])
        self.assertEqual(answered.controls, [])

    def test_other_raigor_pids_never_use_the_control_transfer(self):
        from test_families import poll
        for pid in (0x0066,):
            dev = self._device([bytes([0xB5, 0x01, 0x01, 72, 0, 0, 0, 0])])
            statuses, _ = poll([self._row(pid)], dev)
            self.assertEqual(statuses, [])
            self.assertEqual((dev.writes, dev.controls), ([self.STATUS], []))

    def test_spec_rejects_unlisted_or_non_output_control_fallback(self):
        import copy, json
        from families import spec
        base = json.loads((ENGINE / "families" / "builtin" / "raigor_1ea7.json").read_text(encoding="utf-8"))
        bad = copy.deepcopy(base)
        bad["reads"][0]["controlFallback"] = ["1EA7:9999"]
        with self.assertRaises(spec.SpecError):
            spec.parse_family(bad)
        bad = copy.deepcopy(base)
        bad["reads"][0]["controlFallback"] = True
        with self.assertRaises(spec.SpecError):
            spec.parse_family(bad)

    def test_guard_validates_control_transfer_like_write(self):
        import hid_guard as HG
        from test_families import FakeDevice

        class Raw(FakeDevice):
            def set_output_report(self, data):
                return len(data)

        dev = HG.GuardedHidDevice(Raw(), HG.policy_for("hecate_g5max", allowed_paths=HG.UNRESTRICTED_PATHS))
        with self.assertRaises(HG.HidWriteBlockedError):
            dev.set_output_report([0xD0, 0x35, 0xBB, 0x01, 0x00])  # not opened yet
        dev.open_path(b"x")
        self.assertEqual(dev.set_output_report([0xD0, 0x35, 0xBB, 0x01, 0x00]), 5)
        with self.assertRaises(HG.HidWriteBlockedError):
            dev.set_output_report([0xD0, 0x35, 0xBB, 0x02, 0x00])


if __name__ == "__main__":
    unittest.main()

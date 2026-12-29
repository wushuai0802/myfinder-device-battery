"""The X23 Pro Win32 report offset and retained passive-handle regressions."""
from pathlib import Path
import sys
import unittest
from unittest.mock import MagicMock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
from providers import eweadn_x23 as x23

PATH = rb"\\?\HID#VID_04F3&PID_026F&MI_01&Col04#fixture#{test}"


def row(**changes):
    info = dict(path=PATH, vendor_id=0x04F3, product_id=0x026F, interface_number=1,
                usage_page=0x0A, usage=0, product_string="X23 Pro Receiver",
                physical_id=r"pnp:usb\vid_04f3&pid_026f\receiver", input_report_length=32,
                input_report_sizes={"4": 32})
    return dict(info, **changes)


class X23Tests(unittest.TestCase):
    def test_mouse_only_listens_and_normalizes_the_windows_offset(self):
        for identifier, level in ((4, 73), (0, 64), (4, 0), (0, 100)):
            with self.subTest(identifier=identifier, level=level):
                dev = MagicMock()
                windows_frame = bytes((identifier, 1, 2, 3, level)) + bytes(27)
                dev.read.side_effect = [list(windows_frame if identifier else windows_frame[1:])]
                target = row(input_report_sizes={str(identifier): 32})
                neighbor = row(path=PATH.replace(b"Col04", b"Col03"))
                provider = x23.EweadnX23Provider()
                try:
                    with patch.object(x23.hidlist, "enumerate", return_value=[neighbor, target]), \
                         patch.object(x23.hid, "device", return_value=dev):
                        card, = provider.poll()
                    self.assertEqual((card.level, card.charging_known, card.kind, card.online, card.cached),
                                     (level, False, "mouse", True, False))
                    dev.open_path.assert_called_once_with(PATH)
                    self.assertEqual(dev.read.call_args.args[0], 32 if identifier else 31)
                    dev.write.assert_not_called()
                    dev.get_feature_report.assert_not_called()
                    dev.send_feature_report.assert_not_called()
                    # Handle stays open for subsequent 5-second pushes
                    dev.close.assert_not_called()
                finally:
                    provider.close()
                dev.close.assert_called_once()

    def test_retained_handle_drains_queued_pushes_and_keeps_history_until_unplug(self):
        dev = MagicMock()
        frame_old = list(bytes((4, 1, 2, 3, 71)) + bytes(27))
        frame_new = list(bytes((4, 1, 2, 3, 68)) + bytes(27))
        # Poll 1 (open + listen): no push during initial 1.2s window -> empty
        # Poll 2 (retained handle + drain): two queued pushes -> takes newest (68%)
        # Poll 3 (retained handle + drain): silence -> historical 68%
        # Poll 4 (unplugged): closes handle and clears card
        dev.read.side_effect = [
            [],
            frame_old, frame_new, [],
            [],
        ]
        provider = x23.EweadnX23Provider()
        inv = [row()]
        with patch.object(x23.hidlist, "enumerate", return_value=inv), \
             patch.object(x23.hid, "device", return_value=dev) as factory:
            self.assertEqual(provider.poll(), [])
            self.assertEqual(factory.call_count, 1)
            dev.open_path.assert_called_once_with(PATH)

            cards2 = provider.poll()
            self.assertEqual(len(cards2), 1)
            self.assertEqual((cards2[0].level, cards2[0].online, cards2[0].cached), (68, True, False))
            self.assertEqual(factory.call_count, 1)  # reused open handle

            cards3 = provider.poll()
            self.assertEqual(len(cards3), 1)
            self.assertEqual((cards3[0].level, cards3[0].online, cards3[0].cached), (68, False, True))
            dev.close.assert_not_called()

        with patch.object(x23.hidlist, "enumerate", return_value=[]):
            self.assertEqual(provider.poll(), [])
        dev.close.assert_called_once()
        dev.write.assert_not_called()

    def test_similar_collections_and_unproven_report_ids_are_never_opened(self):
        for rows in ([row(path=PATH.replace(b"Col04", b"Col040"))], [row(usage_page=1)],
                     [row(product_string="X23 Receiver")], [row(interface_number=2)],
                     [row(physical_id=r"pnp:usb\vid_04f3&pid_ffff\fixture")],
                     [row(input_report_sizes=None)], [row(input_report_sizes={"4": 32, "5": 32})],
                     [row(input_report_sizes={"04": 32})], [row(input_report_length=31)],
                     [row(), row(input_report_sizes=None)]):
            with self.subTest(rows=rows), patch.object(x23.hidlist, "enumerate", return_value=rows), \
                 patch.object(x23.hid, "device") as factory:
                self.assertEqual(x23.EweadnX23Provider().poll(), [])
                factory.assert_not_called()

    def test_invalid_percent_silence_and_other_ids_produce_no_new_reading(self):
        provider = x23.EweadnX23Provider()
        for raw in ([], [4] * 31, [5] * 32, [4, 1, 2, 3, 101] + [0] * 27):
            dev = MagicMock()
            dev.read.return_value = raw
            self.assertIsNone(provider._query(dev, row()))
            dev.write.assert_not_called()
        dev = MagicMock()
        dev.read.return_value = bytes(31)
        self.assertIsNone(provider._query(dev, row(input_report_sizes={"0": 32})))

    def test_diagnostics_projection_enabled_for_eweadn_x23(self):
        import diagnostics_projection
        self.assertIn("eweadn_x23", diagnostics_projection.PROJECTED_DIAGNOSTIC_PROVIDERS)
        self.assertNotIn("eweadn_x23", diagnostics_projection.FIXED_FIRST_DIAGNOSTIC_PROVIDERS)
        cases = (
            ("X23 Pro MI_01 Col04 000A:0000 missing or ambiguous; not opened",
             "X23 MI_01 Col04 000A:0000 missing/ambiguous"),
            ("X23 Pro USB parent unproven; not opened",
             "X23 USB parent unproven"),
            ("X23 Pro 32-byte input report unproven; proof=caps; declared=in:00/16,out:none; not opened",
             "X23 in:00/16"),
            ("X23 Pro 32-byte input report unproven; proof=caps+descriptor failed; descriptor=collection maximum mismatch; declared=out:unknown,in:unknown,feature:unknown; not opened",
             "X23 desc: collection maximum mismatch"),
            ("X23 Pro 32-byte input report unproven; proof=caps+descriptor failed; descriptor=get_report_descriptor unavailable; declared=out:unknown,in:04/33,feature:none; not opened",
             "X23 in:04/33"),
            ("X23 Pro opened; no battery push in initial window",
             "X23 no initial push"),
            ("X23 Pro opened; no battery push in initial window; proof=caps",
             "X23 no initial push; proof=caps"),
            ("X23 Pro opened; no queued battery push; proof=descriptor",
             "X23 no queued push; proof=descriptor"),
            ("X23 Pro input read failed; no new measurement; proof=caps",
             "X23 input read failed; proof=caps"),
        )
        for raw, expected in cases:
            with self.subTest(raw=raw):
                health = {"provider": "eweadn_x23", "state": "unavailable", "reason": "no_measurement"}
                diagnostics_projection.apply_reader_diagnostics(health, "eweadn_x23", False, [raw], [])
                summary = health.get("diagnosticSummary")
                self.assertEqual(summary, expected)
                self.assertLessEqual(len(summary), diagnostics_projection.READER_HEALTH_LIMIT)
                self.assertNotIn("...", summary)

    def test_malformed_inventory_strict_int_and_close_error_guards(self):
        self.assertFalse(x23.matches_collection(None))
        self.assertFalse(x23.matches_collection("bad"))
        self.assertFalse(x23.matches_collection(row(interface_number=True)))
        self.assertFalse(x23.matches_collection(row(usage=False)))
        self.assertFalse(x23.matches_collection(row(vendor_id=float(x23.VID))))
        self.assertFalse(x23.matches_collection(row(path=PATH + b"\x00bad")))
        self.assertIsNone(x23.report_id(None))
        self.assertIsNone(x23.report_id(row(input_report_length=32.0)))
        self.assertIsNone(x23.parse_report(bytes(32), True))
        self.assertIsNone(x23.parse_report(bytes(32), -1))

        provider = x23.EweadnX23Provider()
        bad_rows = [
            None,
            "not-a-dict",
            row(path=["unhashable"], physical_id="COLLECTION:upper"),
            row(physical_id="pnp:usb\\vid_04f3&pid_026f\\bad\nctl"),
            row(physical_id=123),
        ]
        with patch.object(x23.hidlist, "enumerate", return_value=bad_rows), \
             patch.object(x23.hid, "device") as factory:
            self.assertEqual(provider.poll(), [])
            factory.assert_not_called()

        dev = MagicMock()
        dev.open_path.side_effect = OSError("busy")
        dev.close.side_effect = ValueError("already closed")
        with patch.object(x23.hidlist, "enumerate", return_value=[row()]), \
             patch.object(x23.hid, "device", return_value=dev):
            self.assertEqual(provider.poll(), [])
        self.assertIn("X23 Pro HID handle close failed", provider.diagnostics())

    def test_flx_receiver_picks_col05_zero_write_offline_and_wake_settle(self):
        col05 = row(
            path=rb"\\?\HID#VID_04F3&PID_026F&MI_01&Col05#flx#{test}",
            product_string="FLX 2.4G Receiver",
            input_report_length=32,
            input_report_sizes={"4": 32},
        )
        col06 = row(
            path=rb"\\?\HID#VID_04F3&PID_026F&MI_01&Col06#flx#{test}",
            product_string="FLX 2.4G Receiver",
            input_report_length=0,
            input_report_sizes={},
            feature_report_length=136,
        )

        def flx_frame(link, level):
            return list(bytes((4, link, 1, 0x11, level)) + bytes(27))

        self.assertIsNone(x23.parse_flx_report(flx_frame(2, 90), 4))
        self.assertIsNone(x23.parse_flx_report(flx_frame(1, 0), 4))
        self.assertEqual(x23.parse_flx_report(flx_frame(1, 90), 4), (90, True))
        self.assertEqual(x23.parse_flx_report(flx_frame(0, 90), 4), (90, False))

        clock = [10.0]
        dev = MagicMock()
        # Poll 1: initial listen sees online 90%
        # Poll 2: drain sees link=0 (mouse OFF) -> historical 90%, offline
        # Poll 3: drain sees link=1, 100% (t=15s) -> wake settle filters spike -> historical 90%
        # Poll 4: drain sees link=1, 100% (t=20s, <15s since wake) -> still filtered
        # Poll 5: drain sees link=1, 88% (t=22s) -> accepts real <100% immediately
        # Poll 6: link=0 -> link=1, 100% (t=40s) filtered; then t=56s (>=15s) genuine 100% accepted
        dev.read.side_effect = [
            flx_frame(1, 90),
            flx_frame(1, 92), flx_frame(0, 92), [],
            flx_frame(1, 100), [],
            flx_frame(1, 100), [],
            flx_frame(1, 88), [],
            flx_frame(0, 88), flx_frame(1, 100), [],
            flx_frame(1, 100), [],
        ]
        provider = x23.EweadnX23Provider()
        try:
            with patch.object(x23.hidlist, "enumerate", return_value=[col06, col05]), \
                 patch.object(x23.hid, "device", return_value=dev), \
                 patch.object(x23.time, "monotonic", side_effect=lambda: clock[0]):
                c1, = provider.poll()
                self.assertEqual((c1.name, c1.level, c1.online, c1.cached), ("GANSS FLX1.1", 90, True, False))
                dev.open_path.assert_called_once_with(col05["path"])

                clock[0] = 15.0
                c2, = provider.poll()
                self.assertEqual((c2.level, c2.online, c2.cached), (90, False, True))

                clock[0] = 16.0
                c3, = provider.poll()
                self.assertEqual((c3.level, c3.online, c3.cached), (90, False, True))

                clock[0] = 20.0
                c4, = provider.poll()
                self.assertEqual((c4.level, c4.online, c4.cached), (90, False, True))

                clock[0] = 22.0
                c5, = provider.poll()
                self.assertEqual((c5.level, c5.online, c5.cached), (88, True, False))

                clock[0] = 40.0
                c6, = provider.poll()
                self.assertEqual((c6.level, c6.online, c6.cached), (88, False, True))

                clock[0] = 56.0
                c7, = provider.poll()
                self.assertEqual((c7.level, c7.online, c7.cached), (100, True, False))

                dev.write.assert_not_called()
                dev.send_feature_report.assert_not_called()
                dev.get_feature_report.assert_not_called()
        finally:
            provider.close()
        dev.close.assert_called_once()


if __name__ == "__main__":
    unittest.main()

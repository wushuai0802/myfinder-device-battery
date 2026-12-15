"""Offline regression tests for DARKRIM SHADOW (3654:6901) battery reader."""
from pathlib import Path
import sys
import unittest
from unittest.mock import MagicMock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
from providers import darkrim_headset as darkrim
from server import recognized_candidate_count

PARENT = r"pnp:usb\vid_3654&pid_6901\fixture"
PATH = rb"\\?\HID#VID_3654&PID_6901&MI_03#fixture#{test}"


def collection(**changes):
    info = dict(
        vendor_id=darkrim.VID,
        product_id=0x6901,
        interface_number=3,
        usage_page=0xFF02,
        usage=0x0002,
        physical_id=PARENT,
        path=PATH,
        input_report_length=65,
        output_report_length=65,
        input_report_sizes={"0": 65},
        output_report_sizes={"0": 65},
    )
    info.update(changes)
    return info


def make_notice(payload: bytes, seq: int = 0, cmd: int = 0x11, with_zero_prefix: bool = False) -> bytes:
    header = bytes((0xFE, seq, cmd, 0x00, 0x03, 0x00, 0x00, len(payload), 0x00)) + payload
    crc = darkrim.crc16_ccitt_false(header)
    body = (header + crc.to_bytes(2, "big")).ljust(64, b"\x00")
    return (b"\x00" + body) if with_zero_prefix else body


class DarkrimHeadsetTests(unittest.TestCase):
    def test_request_and_measured_capture_crc(self):
        self.assertEqual(darkrim.crc16_ccitt_false(b"123456789"), 0x29B1)
        req = darkrim.build_request()
        self.assertEqual(len(req), 65)
        self.assertEqual(req[:15], bytes.fromhex("00 FE 00 10 00 02 00 00 03 00 09 01 00 E2 3C"))
        self.assertEqual(darkrim.crc16_ccitt_false(req[1:13]), 0xE23C)
        # vigil-watt real capture: FE 00 11 00 03 00 00 03 00 01 01 5A 98 B4 -> 90% discharging
        measured = bytes.fromhex("FE 00 11 00 03 00 00 03 00 01 01 5A 98 B4").ljust(64, b"\x00")
        self.assertEqual(darkrim.parse_battery_reply(measured), ("ok", 90, False))
        # Also accept 65-byte buffer with leading Report ID 0x00
        self.assertEqual(darkrim.parse_battery_reply(b"\x00" + measured), ("ok", 90, False))

    def test_charging_multi_bud_and_asleep_parsing(self):
        # Single cell charging: 0x80 | 64 = 0xC0 -> 64% charging
        self.assertEqual(
            darkrim.parse_battery_reply(make_notice(bytes((0x01, 0x01, 0x80 | 64)))),
            ("ok", 64, True),
        )
        # Dual buds + case: takes min of buds (72 vs 85), charging if any bud charging
        self.assertEqual(
            darkrim.parse_battery_reply(make_notice(bytes((0x01, 0x03, 0x80 | 85, 72, 95)))),
            ("ok", 72, True),
        )
        # All-zero multi-cell -> asleep / unlinked
        self.assertEqual(
            darkrim.parse_battery_reply(make_notice(bytes((0x01, 0x03, 0x00, 0x00, 0x00)))),
            ("asleep", None, False),
        )
        # Request echo (cmd 0x10), unrelated payload type, bad CRC, wrong length rejected
        echo = darkrim.build_request()[1:]
        self.assertIsNone(darkrim.parse_battery_reply(echo))
        self.assertIsNone(darkrim.parse_battery_reply(make_notice(bytes((0x02, 0x01, 50)))))
        bad_crc = bytearray(make_notice(bytes((0x01, 0x01, 50))))
        bad_crc[12] ^= 1
        self.assertIsNone(darkrim.parse_battery_reply(bytes(bad_crc)))
        self.assertIsNone(darkrim.parse_battery_reply(b"\x01" + make_notice(bytes((0x01, 0x01, 50)))))
        self.assertIsNone(darkrim.parse_battery_reply(bytes(63)))

    def test_poll_skips_echo_and_reads_measured_battery(self):
        dev = MagicMock()
        dev.write.return_value = 65
        echo = darkrim.build_request()[1:]
        other = make_notice(bytes((0x02, 0x01, 0x01)))
        measured = bytes.fromhex("FE 00 11 00 03 00 00 03 00 01 01 5A 98 B4").ljust(64, b"\x00")
        dev.read.side_effect = [list(echo), list(other), list(measured)]
        # Also include the second FF02:0002 interface (MI_02) which must be ignored
        other_if = collection(interface_number=2, path=PATH.replace(b"MI_03", b"MI_02"))
        provider = darkrim.DarkrimHeadsetProvider()
        with patch.object(provider, "_client_running", return_value=False), \
             patch.object(darkrim.hidlist, "enumerate", return_value=[other_if, collection()]), \
             patch.object(darkrim.hid, "device", return_value=dev):
            cards = provider.poll()
        self.assertEqual(len(cards), 1)
        self.assertEqual((cards[0].name, cards[0].level, cards[0].charging, cards[0].charging_known, cards[0].kind),
                         ("DARKRIM SHADOW", 90, False, True, "headset"))
        dev.open_path.assert_called_once_with(PATH)
        dev.write.assert_called_once_with(darkrim.build_request())
        dev.close.assert_called_once()
        self.assertEqual(recognized_candidate_count("darkrim_headset", [collection()]), 1)
        self.assertEqual(recognized_candidate_count("darkrim_headset", [collection(product_id=0x5055)]), 0)

    def test_stand_aside_when_darkrim_exe_running(self):
        provider = darkrim.DarkrimHeadsetProvider()
        with patch.object(provider, "_client_running", return_value=True), \
             patch.object(darkrim.hidlist, "enumerate", return_value=[collection()]), \
             patch.object(darkrim.hid, "device") as factory:
            cards = provider.poll()
        self.assertEqual(cards, [])
        factory.assert_not_called()
        self.assertTrue(any("DARKRIM.exe" in d for d in provider.diagnostics()))

    def test_unproven_or_ambiguous_collection_never_opens(self):
        cases = [
            [collection(product_id=0x5055)],
            [collection(interface_number=2)],
            [collection(usage_page=0xFF00)],
            [collection(physical_id="collection:path")],
            [collection(physical_id=r"pnp:usb\vid_3654&pid_9999\other")],
            [collection(input_report_sizes=None)],
            [collection(output_report_sizes={"1": 65})],
            [collection(input_report_length=64, input_report_sizes={"0": 64})],
            [collection(), collection(path=PATH + b"2")],
        ]
        for inv in cases:
            with self.subTest(inv=inv):
                provider = darkrim.DarkrimHeadsetProvider()
                with patch.object(provider, "_client_running", return_value=False), \
                     patch.object(darkrim.hidlist, "enumerate", return_value=inv), \
                     patch.object(darkrim.hid, "device") as factory:
                    self.assertEqual(provider.poll(), [])
                    factory.assert_not_called()

    def test_asleep_reply_yields_no_card_and_closes(self):
        dev = MagicMock()
        dev.write.return_value = 65
        dev.read.side_effect = [list(make_notice(bytes((0x01, 0x03, 0, 0, 0))))]
        provider = darkrim.DarkrimHeadsetProvider()
        with patch.object(provider, "_client_running", return_value=False), \
             patch.object(darkrim.hidlist, "enumerate", return_value=[collection()]), \
             patch.object(darkrim.hid, "device", return_value=dev):
            self.assertEqual(provider.poll(), [])
        dev.write.assert_called_once()
        dev.close.assert_called_once()

    def test_diagnostics_projection_projects_safe_darkrim_reason(self):
        import diagnostics_projection as DP
        self.assertIn("darkrim_headset", DP.PROJECTED_DIAGNOSTIC_PROVIDERS)
        dev = MagicMock()
        dev.write.return_value = 65
        dev.read.side_effect = [list(make_notice(bytes((0x01, 0x03, 0, 0, 0))))]
        provider = darkrim.DarkrimHeadsetProvider()
        with patch.object(provider, "_client_running", return_value=False), \
             patch.object(darkrim.hidlist, "enumerate", return_value=[collection()]), \
             patch.object(darkrim.hid, "device", return_value=dev):
            self.assertEqual(provider.poll(), [])
        entry = {}
        DP.apply_reader_diagnostics(entry, "darkrim_headset", False, provider.diagnostics(), [])
        self.assertEqual(entry.get("diagnosticSummary"), "DARKRIM headset asleep or unlinked")

    def test_guards_non_dict_entries_float_sizes_open_failure_close_and_win_process_fail_closed(self):
        self.assertFalse(darkrim.matches_collection(None))
        self.assertFalse(darkrim.reports_proven(None))
        self.assertFalse(darkrim.reports_proven(collection(input_report_sizes={"0": 65.0})))
        self.assertFalse(darkrim._valid_parent("pnp:usb\\vid_3654&pid_6901\\bad\x00id", 0x6901))
        self.assertFalse(darkrim._valid_parent("pnp:usb\\vid_3654&pid_6901\\ok", True))

        # Non-str/bytes path must be rejected before opening
        provider = darkrim.DarkrimHeadsetProvider()
        with patch.object(provider, "_client_running", return_value=False), \
             patch.object(darkrim.hidlist, "enumerate", return_value=[None, "junk", collection(path=12345)]), \
             patch.object(darkrim.hid, "device") as factory:
            self.assertEqual(provider.poll(), [])
            factory.assert_not_called()

        # open_path failure still closes the opened guard handle; open_device ValueError is caught cleanly
        dev = MagicMock()
        dev.open_path.side_effect = ValueError("bad_open")
        provider2 = darkrim.DarkrimHeadsetProvider()
        with patch.object(provider2, "_client_running", return_value=False), \
             patch.object(darkrim.hidlist, "enumerate", return_value=[collection()]), \
             patch.object(darkrim.hid, "device", return_value=dev):
            self.assertEqual(provider2.poll(), [])
        dev.close.assert_called_once()

        provider3 = darkrim.DarkrimHeadsetProvider()
        with patch.object(provider3, "_client_running", return_value=False), \
             patch.object(darkrim.hidlist, "enumerate", return_value=[collection()]), \
             patch.object(darkrim.hid_guard, "open_device", side_effect=ValueError("blocked_secret")):
            self.assertEqual(provider3.poll(), [])
        self.assertNotIn("blocked_secret", " ".join(provider3.diagnostics()))

        # _windows_process_running fails closed on WinDLL ValueError/AttributeError (cross-platform create=True)
        with patch.object(darkrim.sys, "platform", "win32"), \
             patch.object(darkrim.ctypes, "WinDLL", side_effect=AttributeError("no_windll"), create=True):
            self.assertTrue(darkrim._windows_process_running("darkrim.exe"))


if __name__ == "__main__":
    unittest.main()

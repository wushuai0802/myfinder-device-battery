"""Focused regressions for Batch 11-29 Wave 3 (VGN vgn-y2, GravaStar, MCHOSE G3 A, 05AC:024F BY)."""
from contextlib import contextmanager
from pathlib import Path
import sys
import unittest
from unittest.mock import MagicMock, patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "engine"))
sys.path.insert(0, str(ROOT / "engine" / "tests"))

import _hidstub  # noqa: F401
import battery_hid
import known_ids
import server
from providers import mchose_by_keyboard as BY, mchose_g3v2 as G3, pulsar as P
from test_mchose_by_keyboard import identity as by_identity, reply as by_reply


def _compx_reply(level=82, charging=0, payload_len=2):
    frame = [0x08, 0x04, 0, 0, 0, payload_len, level, charging, 0x0F, 0xA0] + [0] * 6
    frame.append((0x55 - sum(frame)) & 0xFF)
    return frame


def _strict_info(vid, pid, product_string="2.4G Wireless Receiver", **changes):
    info = {
        "vendor_id": vid,
        "product_id": pid,
        "product_string": product_string,
        "usage_page": 0xFF02,
        "usage": 0x0002,
        "interface_number": 1,
        "input_report_length": 17,
        "output_report_length": 17,
        "input_report_sizes": {"8": 17},
        "output_report_sizes": {"8": 17},
        "path": f"strict-{vid:04x}-{pid:04x}".encode(),
        "physical_id": rf"pnp:usb\vid_{vid:04x}&pid_{pid:04x}\6&1234&0&1",
    }
    info.update(changes)
    return info


class Wave3RegressionsTests(unittest.TestCase):
    def test_vgn_y2_and_gravastar_strict_report8_reads_and_blocks_unproven(self):
        self.assertEqual(P.STRICT_REPORT8_PREFIXES[P.FB49_ID], P.FB49_KEY_PREFIX)
        for vid, pid in P.VGN_Y2_STRICT_IDS:
            self.assertIn(pid, P.PIDS.get(vid, {}))
        cases = (
            (0x3554, 0xFB52, "Dragonfly Y2 Master", "Dragonfly Y2 Master"),
            (0x3554, 0xFB58, "VGN USB Receiver", "VGN Dragonfly 3 Master"),
            (0x391D, 0x1A2F, "Dragonfly Y2 V2 MasterGT", "Dragonfly Y2 V2 MasterGT"),
            (0x391D, 0x1A31, "2.4G Wireless Receiver", "VGN Dragonfly F2 Turbo+"),
        )
        for vid, pid, pstr, expected_name in cases:
            info = _strict_info(vid, pid, product_string=pstr)
            dev = MagicMock()
            dev.write.return_value = 17
            dev.read.side_effect = [[], _compx_reply(level=77, payload_len=4)]
            with self.subTest(id=f"{vid:04X}:{pid:04X}"), \
                    patch.object(P.hidlist, "enumerate", side_effect=lambda v: [info] if v == vid else []), \
                    patch.object(P.hid, "device", return_value=dev):
                statuses = P.PulsarProvider().poll()
            self.assertEqual(len(statuses), 1)
            self.assertEqual(statuses[0].name, expected_name)
            self.assertEqual(statuses[0].level, 77)
            self.assertEqual(statuses[0].source, "pulsar")

            # Unproven descriptor must never open or send.
            bad = _strict_info(vid, pid, input_report_sizes={"8": 64})
            with self.subTest(unproven=f"{vid:04X}:{pid:04X}"), \
                    patch.object(P.hidlist, "enumerate", side_effect=lambda v: [bad] if v == vid else []), \
                    patch.object(P.hid, "device") as mock_dev:
                self.assertEqual(P.PulsarProvider().poll(), [])
                mock_dev.assert_not_called()

    def test_mchose_g3a_reads_and_displays_g3a_name(self):
        info = {
            "vendor_id": 0x3837,
            "product_id": 0x4245,
            "product_string": "MCHOSE G3 A",
            "usage_page": 0xFF01,
            "usage": 0x0010,
            "interface_number": 2,
            "input_report_length": 65,
            "output_report_length": 65,
            "input_report_sizes": {"0": 65},
            "output_report_sizes": {"0": 65},
            "path": r"\\?\hid#vid_3837&pid_4245&rev_0100&mi_02&col01#7&abc&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}",
            "physical_id": r"pnp:usb\vid_3837&pid_4245&rev_0100\7&abc&0&1",
        }
        status = bytearray(64)
        status[0:2] = b"\xAA\xED"
        status[8] = 2
        battery = bytearray(64)
        battery[0:2] = b"\xAA\x30"
        battery[8] = 74
        battery[9] = 1
        dev = MagicMock()
        dev.write.return_value = 65
        replies = [list(status), list(battery)]
        # 1 ms reads are the bounded pre-write drain (#4015): nothing queued here.
        dev.read.side_effect = lambda size, timeout: [] if timeout == 1 else replies.pop(0)
        with patch.object(battery_hid.hidlist, "enumerate", return_value=[info]), \
                patch.object(battery_hid.hid, "device", return_value=dev):
            statuses = G3.MchoseG3V2Provider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].name, "MCHOSE G3 A")
        self.assertEqual(statuses[0].level, 70)
        self.assertTrue(statuses[0].charging)

    def test_mchose_by_05ac_024f_k99v2_reads_only_when_model_matches(self):
        self.assertIn(0x05AC, server.PROVIDER_VIDS["mchose_by_keyboard"])
        # Shared 05AC:024F must remain excluded from generic known_ids index.
        idx = known_ids.build_index()
        self.assertFalse(any(d["vendorId"] == 0x05AC and d["productId"] == 0x024F for d in idx["devices"]))

        physical = r"pnp:usb\vid_05ac&pid_024f\6&k99v2&0&1"
        ff04 = {
            "vendor_id": 0x05AC, "product_id": 0x024F,
            "product_string": "2.4G Wireless Receiver",
            "usage_page": 0xFF04, "usage": 0x0002,
            "input_report_length": 0, "output_report_length": 0,
            "path": b"k99v2-ff04", "physical_id": physical,
        }
        ff02 = {
            "vendor_id": 0x05AC, "product_id": 0x024F,
            "product_string": "2.4G Wireless Receiver",
            "usage_page": 0xFF02, "usage": 0x0002,
            "input_report_length": 20, "output_report_length": 20,
            "input_report_sizes": {"19": 20}, "output_report_sizes": {"19": 20},
            "path": b"k99v2-ff02", "physical_id": physical,
        }
        # Valid K99 V2 model code: 03 00 00 00 01 DF
        id_frame = by_identity("0300000001df")
        bat_frame = by_reply(85, 0x10)
        dev = MagicMock()
        dev.write.return_value = 20
        dev.read.side_effect = [id_frame, bat_frame]
        with patch.object(battery_hid.hidlist, "enumerate", side_effect=lambda v: [ff04, ff02] if v == 0x05AC else []), \
                patch.object(battery_hid.hid, "device", return_value=dev):
            statuses = BY.MchoseByKeyboardProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].name, "MCHOSE K99 V2")
        self.assertEqual(statuses[0].level, 85)
        self.assertTrue(statuses[0].charging)

        # Unrecognized model code on 05AC:024F must NEVER send battery query (0x4A).
        unknown_id = by_identity("deadbeef0001")
        dev2 = MagicMock()
        dev2.write.return_value = 20
        dev2.read.side_effect = [unknown_id]
        with patch.object(battery_hid.hidlist, "enumerate", side_effect=lambda v: [ff04, ff02] if v == 0x05AC else []), \
                patch.object(battery_hid.hid, "device", return_value=dev2):
            self.assertEqual(BY.MchoseByKeyboardProvider().poll(), [])
        self.assertEqual(dev2.write.call_count, 1)

        # Unrelated Apple / Keychron product name on 05AC:024F must NEVER open.
        apple = dict(ff02, product_string="Apple Magic Keyboard")
        apple_ff04 = dict(ff04, product_string="Apple Magic Keyboard")
        with patch.object(battery_hid.hidlist, "enumerate", side_effect=lambda v: [apple_ff04, apple] if v == 0x05AC else []), \
                patch.object(battery_hid.hid, "device") as mock_dev:
            self.assertEqual(BY.MchoseByKeyboardProvider().poll(), [])
            mock_dev.assert_not_called()


if __name__ == "__main__":
    unittest.main()

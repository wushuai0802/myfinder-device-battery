"""Offline regression tests for Razer Barracuda X (2022) YS-Tech (1532:0550)."""
from pathlib import Path
import sys
import unittest
from unittest.mock import MagicMock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
from providers import barracuda_x as bx
from server import recognized_candidate_count

PARENT = r"pnp:usb\vid_1532&pid_0550\fixture"
PATH = rb"\\?\HID#VID_1532&PID_0550&MI_03#fixture#{test}"


def collection(**changes):
    info = dict(
        vendor_id=bx.VID,
        product_id=0x0550,
        interface_number=3,
        usage_page=0xFF00,
        usage=0x0001,
        physical_id=PARENT,
        path=PATH,
        input_report_length=64,
        output_report_length=64,
        input_report_sizes={"2": 64},
        output_report_sizes={"2": 64},
    )
    info.update(changes)
    return info


def ys_report(stream: bytes) -> list:
    return list((bytes((0x02, len(stream))) + stream).ljust(64, b"\x00"))


def remote_ack(seq: int, status: int = 0) -> bytes:
    return bytes((0x50, 0x49, 0x01, 0xC0, 0x59, 0x31, 0x29, 0x01, 0x03, 0x00, 0x0E, 0x80 | seq, status))


def customer_reply(cmd: int, value: int, op: int = 0x01) -> bytes:
    return bytes((0x50, 0x49, 0x08, 0xFA, 0xB8, 0xCE, 0x17, 0x01, 0x04, 0x00, cmd, op, 0x01, value))


class BarracudaXTests(unittest.TestCase):
    def test_crc16_xmodem_and_frame_builder(self):
        self.assertEqual(bx.crc16_xmodem(b"123456789"), 0x31C3)
        payload = bx.build_remote_payload(4, True)
        self.assertEqual(payload, bytes.fromhex("50 41 0E 04 02 E1 01"))
        frame = bx.build_ys_frame(payload)
        self.assertEqual(len(frame), 64)
        self.assertEqual(frame[:3], bytes((0x02, 0x80, 7)))
        self.assertEqual(frame[5:12], payload)
        # Recompute CRC with bytes 3..4 zeroed
        zeroed = bytearray(frame)
        zeroed[3] = zeroed[4] = 0
        crc = bx.crc16_xmodem(bytes(zeroed))
        self.assertEqual(frame[3] | (frame[4] << 8), crc)
        with self.assertRaises(ValueError):
            bx.build_get_payload(1, 0x15)  # EQ command forbidden

    def test_real_capture_frame_reassembly_and_parsing(self):
        # Real 1532:0550 capture from nightdevx/barracuda-x-battery _selftest:
        # remote ACK (seq 4, status 0) + battery reply (0x26 = 38%) in one report
        ack = bytes.fromhex("50 49 01 c0 59 31 29 01 03 00 0e 84 00")
        reply = bytes.fromhex("50 49 08 fa b8 ce 17 01 04 00 21 01 01 26")
        asm = bx.FrameAssembler()
        frames = asm.feed(bx.ys_chunk(ys_report(ack + reply)))
        self.assertEqual(frames, [ack, reply])
        self.assertEqual(bx.parse_remote_ack(ack, 4), 0)
        self.assertEqual(bx.parse_customer_get(reply, bx.CMD_BATTERY), bytes((38,)))
        # Unsolicited event (op=0x02) must NOT be accepted as a GET reply
        event = bytes.fromhex("50 49 08 fc 04 2d 67 00 04 00 21 02 01 35")
        self.assertIsNone(bx.parse_customer_get(event, bx.CMD_BATTERY))

    def test_poll_full_symmetric_session_and_busy_retry(self):
        dev = MagicMock()
        dev.write.return_value = 64
        # First command hits 'F' busy once then 'O', next three commands return 'O'
        dev.get_input_report.side_effect = [
            [0x02, ord("F")] + [0] * 62,
            [0x02, ord("O")] + [0] * 62,
            [0x02, ord("O")] + [0] * 62,
            [0x02, ord("O")] + [0] * 62,
            [0x02, ord("O")] + [0] * 62,
        ]
        # seq 1 = remote on, seq 2 = battery, seq 3 = cable, seq 4 = remote off
        dev.read.side_effect = [
            ys_report(remote_ack(1, 0)),
            ys_report(customer_reply(bx.CMD_BATTERY, 67)),
            ys_report(customer_reply(bx.CMD_CABLE, 1)),
            ys_report(remote_ack(4, 0)),
        ]
        provider = bx.BarracudaXProvider()
        with patch.object(bx.hidlist, "enumerate", return_value=[collection()]), \
             patch.object(bx.hid, "device", return_value=dev), \
             patch.object(bx.time, "sleep"):
            cards = provider.poll()
        self.assertEqual(len(cards), 1)
        self.assertEqual(
            (cards[0].name, cards[0].level, cards[0].charging, cards[0].charging_known, cards[0].kind),
            ("Razer Barracuda X (2022)", 67, True, True, "headset"),
        )
        # 5 writes total (remote on busy + retry, battery, cable, remote off)
        self.assertEqual(dev.write.call_count, 5)
        last_written = dev.write.call_args_list[-1].args[0]
        # Verify final write is remote_mode(False) (E1 00)
        self.assertEqual(last_written[5:12], bytes((0x50, 0x41, 0x0E, 4, 0x02, 0xE1, 0x00)))
        dev.close.assert_called_once()
        self.assertEqual(recognized_candidate_count("barracuda_x", [collection()]), 1)
        self.assertEqual(recognized_candidate_count("barracuda_x", [collection(product_id=0x0552)]), 0)
        self.assertEqual(recognized_candidate_count("barracuda_x", [collection(product_id=0x053A)]), 0)

    def test_remote_off_always_sent_even_when_battery_times_out(self):
        dev = MagicMock()
        dev.write.return_value = 64
        dev.get_input_report.return_value = [0x02, ord("O")] + [0] * 62
        # Remote on succeeds, battery times out (empty read), remote off completes
        dev.read.side_effect = [
            ys_report(remote_ack(1, 0)),
            [],
            ys_report(remote_ack(3, 0)),
        ]
        provider = bx.BarracudaXProvider()
        with patch.object(bx.hidlist, "enumerate", return_value=[collection()]), \
             patch.object(bx.hid, "device", return_value=dev):
            self.assertEqual(provider.poll(), [])
        self.assertEqual(dev.write.call_count, 3)
        self.assertEqual(dev.write.call_args_list[-1].args[0][10:12], bytes((0xE1, 0x00)))
        dev.close.assert_called_once()

    def test_remote_off_sent_when_remote_on_accepted_but_ack_times_out(self):
        dev = MagicMock()
        dev.write.return_value = 64
        dev.get_input_report.return_value = [0x02, ord("O")] + [0] * 62
        # Remote on accepted ('O') by bridge, but ACK read times out -> must still send remote off!
        dev.read.side_effect = [[], ys_report(remote_ack(2, 0))]
        provider = bx.BarracudaXProvider()
        with patch.object(bx.hidlist, "enumerate", return_value=[collection()]), \
             patch.object(bx.hid, "device", return_value=dev):
            self.assertEqual(provider.poll(), [])
        self.assertEqual(dev.write.call_count, 2)
        self.assertEqual(dev.write.call_args_list[-1].args[0][10:12], bytes((0xE1, 0x00)))
        dev.close.assert_called_once()

    def test_offline_headset_skips_battery_and_remote_off(self):
        dev = MagicMock()
        dev.write.return_value = 64
        dev.get_input_report.return_value = [0x02, ord("O")] + [0] * 62
        dev.read.side_effect = [ys_report(remote_ack(1, 1))]  # non-zero status = headset away
        provider = bx.BarracudaXProvider()
        with patch.object(bx.hidlist, "enumerate", return_value=[collection()]), \
             patch.object(bx.hid, "device", return_value=dev):
            self.assertEqual(provider.poll(), [])
        dev.write.assert_called_once()
        dev.close.assert_called_once()

    def test_unproven_macronix_or_ambiguous_never_opens(self):
        cases = [
            [collection(product_id=0x0552)],  # Macronix explicitly excluded
            [collection(product_id=0x053A)],  # Barracuda Pro handled by barracuda.py
            [collection(usage_page=0x000C)],
            [collection(usage=0x0002)],
            [collection(physical_id="collection:path")],
            [collection(physical_id=r"pnp:usb\vid_1532&pid_0552\other")],
            [collection(input_report_sizes=None)],
            [collection(output_report_sizes={"1": 64})],
            [collection(input_report_length=65, input_report_sizes={"2": 65})],
            [collection(), collection(path=PATH + b"2")],
        ]
        for inv in cases:
            with self.subTest(inv=inv):
                provider = bx.BarracudaXProvider()
                with patch.object(bx.hidlist, "enumerate", return_value=inv), \
                     patch.object(bx.hid, "device") as factory:
                    self.assertEqual(provider.poll(), [])
                    factory.assert_not_called()


if __name__ == "__main__":
    unittest.main()

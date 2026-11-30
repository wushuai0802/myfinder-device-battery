"""Synthetic AULA F87 Pro V2 C fixtures; no real HID, vendor code or network."""
from pathlib import Path
import sys
import unittest

ENGINE = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ENGINE))
sys.path.insert(0, str(ENGINE / "tests"))
import _hidstub  # noqa: F401,E402 -- keep providers importable without hidapi

from providers.aula_f87v2c import (  # noqa: E402
    AulaF87V2CProvider,
    make_request,
    make_dongle_request,
    parse_reply,
    parse_dongle_reply,
)


def receiver_a_frame(level=16):
    data = bytearray(64)
    data[0:4] = b"\x55\x10\x38\x00"
    data[12:16] = b"\xA6\x38\x12\x27"
    data[25] = level
    return bytes(data)


def dongle_frame(level=100):
    data = bytearray(32)
    data[0:4] = b"\x55\x10\x18\x00"
    data[12:16] = b"\xA6\x38\x12\x27"
    data[25] = level
    return bytes(data)


def info(**over):
    base = dict(
        vendor_id=0x38A6,
        product_id=0x2712,
        usage_page=0xFF68,
        usage=0x0061,
        interface_number=2,
        input_report_length=65,
        output_report_length=65,
        input_report_sizes={"0": 65},
        output_report_sizes={"0": 65},
        product_string="AULA F87ProV2C",
        physical_id="pnp:usb\\vid_38a6&pid_2712\\receiver-a",
        path=b"receiver-a-ff68",
    )
    base.update(over)
    return base


def dongle_info(**over):
    base = info(
        vendor_id=0x0C45,
        product_id=0xFEFC,
        usage_page=0xFF80,
        usage=0x0001,
        input_report_length=33,
        output_report_length=33,
        input_report_sizes={"0": 33},
        output_report_sizes={"0": 33},
        product_string="AULA F87ProV2C Dongle",
        physical_id="pnp:usb\\vid_0c45&pid_fefc\\dongle-b",
        path=b"dongle-b-ff80",
    )
    base.update(over)
    return base


class FrameTests(unittest.TestCase):
    def test_requests_are_exact_read_only_frames(self):
        self.assertEqual(
            make_request(),
            [0x00, 0xAA, 0x10, 0x38, 0x00, 0x00, 0x00, 0x01] + [0] * 57,
        )
        self.assertEqual(
            make_dongle_request(),
            [0x00, 0xAA, 0x10, 0x18, 0x00] + [0] * 28,
        )
        self.assertEqual(len(make_request()), 65)
        self.assertEqual(len(make_dongle_request()), 33)

    def test_receiver_a_reply_levels(self):
        for level in (0, 16, 100):
            with self.subTest(level=level):
                self.assertEqual(parse_reply(receiver_a_frame(level)), (level, False, ""))

    def test_dongle_reply_levels(self):
        for level in (0, 16, 100):
            with self.subTest(level=level):
                self.assertEqual(parse_dongle_reply(dongle_frame(level)), (level, False, ""))

    def test_receiver_a_rejects_malformed_frames(self):
        frames = []
        frames.append(receiver_a_frame()[:-1])
        frames.append(receiver_a_frame() + b"\x00")
        bad = bytearray(receiver_a_frame())
        bad[0] = 0x54
        frames.append(bytes(bad))
        bad = bytearray(receiver_a_frame())
        bad[3] = 0x01
        frames.append(bytes(bad))
        bad = bytearray(receiver_a_frame())
        bad[12:16] = b"\xA6\x38\x12\x28"
        frames.append(bytes(bad))
        for level in (101, 0xFF, -1, "16", 16.0):
            bad = bytearray(receiver_a_frame())
            bad[25] = level if isinstance(level, int) and 0 <= level <= 255 else 0x65
            frames.append(bytes(bad))
        frames += [None, [], receiver_a_frame()[:32]]
        for frame in frames:
            with self.subTest(frame=frame):
                self.assertIsNone(parse_reply(frame))

    def test_list_payloads_are_accepted_like_cython_hidapi(self):
        self.assertEqual(parse_reply(list(receiver_a_frame())), (16, False, ""))
        self.assertEqual(parse_dongle_reply(list(dongle_frame())), (100, False, ""))

    def test_dongle_rejects_malformed_frames(self):
        frames = [
            dongle_frame()[:-1],
            dongle_frame() + b"\x00",
            bytes(dongle_frame()[:4]) + b"\x00" * 28,
            None,
            [],
            dongle_frame()[:16],
        ]
        bad = bytearray(dongle_frame())
        bad[13] = 0x39
        frames.append(bytes(bad))
        for frame in frames:
            with self.subTest(frame=frame):
                self.assertIsNone(parse_dongle_reply(frame))


class ProviderGateTests(unittest.TestCase):
    def setUp(self):
        self.provider = AulaF87V2CProvider()

    def test_identity_constants(self):
        self.assertEqual(self.provider.name, "aula_f87v2c")
        self.assertEqual(self.provider.vid, 0x38A6)
        self.assertEqual(self.provider.pids, {0x2712: "AULA F87 Pro V2 C"})
        self.assertEqual(self.provider.kind, "keyboard")
        self.assertFalse(self.provider.charging_known)

    def test_receiver_a_is_selected(self):
        selected = self.provider._pick([info()])
        self.assertEqual(selected["path"], b"receiver-a-ff68")
        self.assertEqual(self.provider._mode, "A")

    def test_dongle_is_selected(self):
        selected = self.provider._pick([dongle_info()])
        self.assertEqual(selected["path"], b"dongle-b-ff80")
        self.assertEqual(self.provider._mode, "B")

    def test_gate_rejects_unproven_candidates(self):
        defects = [
            info(product_string="Generic 2.4G Receiver"),
            info(product_string="AULA F87ProV2C Dongle"),
            info(product_string=""),
            info(interface_number=3),
            info(interface_number="2"),
            info(input_report_length=64),
            info(output_report_length=64),
            info(input_report_sizes={"0": 64}),
            info(output_report_sizes={"1": 65}),
            info(usage_page=0xFF60),
            info(vendor_id=0x1234),
        ]
        for candidate in defects:
            with self.subTest(candidate=candidate):
                provider = AulaF87V2CProvider()
                self.assertIsNone(provider._pick([candidate]))
                self.assertTrue(provider.diagnostics())
                self.assertNotIn(candidate["physical_id"], " ".join(provider.diagnostics()))

    def test_gate_rejects_dongle_defects(self):
        defects = [
            dongle_info(product_string="AULA F87ProV2C"),
            dongle_info(interface_number=3),
            dongle_info(output_report_length=64),
            dongle_info(usage_page=0xFF68),
            dongle_info(input_report_sizes={"0": 32}),
        ]
        for candidate in defects:
            with self.subTest(candidate=candidate):
                provider = AulaF87V2CProvider()
                self.assertIsNone(provider._pick([candidate]))

    def test_gate_rejects_ambiguity(self):
        provider = AulaF87V2CProvider()
        self.assertIsNone(provider._pick([info(), info(path=b"second")]))


if __name__ == "__main__":
    unittest.main()

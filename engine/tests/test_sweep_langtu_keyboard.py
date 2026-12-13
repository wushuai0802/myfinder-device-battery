"""针对 LANGTU / Semico 1A2C 键盘家族（含 1A2C:A071 有线模式，#2073）的离线单元测试。"""
from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import _hidstub  # noqa: E402, F401
import families  # noqa: E402
from families import runner  # noqa: E402
from providers import families as families_provider  # noqa: E402


EXPECTED_REQUEST = bytes([0x00, 0xAA, 0x55, 0xCC, 0x33, 0x0E]).ljust(65, b"\0")


class _FakeHidDevice:
    def __init__(self, replies=(), fail_write=False):
        self.replies = [list(r) for r in replies]
        self.fail_write = fail_write
        self.opened = []
        self.writes = []
        self.closed = 0

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        if self.fail_write:
            raise OSError("write failed")
        self.writes.append(bytes(data))
        return len(data)

    def read(self, _length, _timeout):
        return self.replies.pop(0) if self.replies else []

    def send_feature_report(self, _data):
        raise AssertionError("langtu_keyboard must never send feature reports")

    def get_feature_report(self, _report_id, _length):
        raise AssertionError("langtu_keyboard must never read feature reports")

    def close(self):
        self.closed += 1


def _row(**overrides):
    entry = {
        "vendor_id": 0x1A2C,
        "product_id": 0xA071,
        "product_string": "LANGTU T75",
        "interface_number": 1,
        "usage_page": 0xFF02,
        "usage": 0x0002,
        "path": b"langtu-a071-ff02",
        "physical_id": r"pnp:usb\vid_1a2c&pid_a071\kbd1",
        "input_report_length": 65,
        "output_report_length": 65,
        "input_report_sizes": {"0": 65},
        "output_report_sizes": {"0": 65},
    }
    entry.update(overrides)
    return entry


def _wired_inventory(product_id=0xA071, product_string="LANGTU T75", *, include_ff02=True):
    rows = [
        _row(
            product_id=product_id,
            product_string=product_string,
            interface_number=0,
            usage_page=0x0001,
            usage=0x0006,
            path=b"langtu-kbd",
            input_report_length=9,
            output_report_length=2,
            input_report_sizes=None,
            output_report_sizes=None,
        ),
        _row(
            product_id=product_id,
            product_string=product_string,
            interface_number=1,
            usage_page=0x000C,
            usage=0x0001,
            path=b"langtu-consumer",
            input_report_length=3,
            output_report_length=0,
            input_report_sizes=None,
            output_report_sizes=None,
        ),
        _row(
            product_id=product_id,
            product_string=product_string,
            interface_number=1,
            usage_page=0x0001,
            usage=0x0080,
            path=b"langtu-sysctrl",
            input_report_length=2,
            output_report_length=0,
            input_report_sizes=None,
            output_report_sizes=None,
        ),
    ]
    if include_ff02:
        rows.append(_row(product_id=product_id, product_string=product_string))
    return rows


def _reply(level, *, cmd=0x0E, conn=0x03, header=(0xAA, 0x55, 0xCC, 0x33), length=64):
    buf = bytearray(length)
    for idx, val in enumerate(header):
        if idx < length:
            buf[idx] = val
    if length > 4:
        buf[4] = cmd
    if length > 5:
        buf[5] = level
    if length > 6:
        buf[6] = conn
    return bytes(buf)


def _poll(rows, device):
    provider = families_provider.FamiliesProvider(running=lambda _names: False)
    with patch.object(
        families_provider.hidlist,
        "enumerate",
        side_effect=lambda vid=0: [r for r in rows if r["vendor_id"] == vid],
    ), patch.object(families_provider.hid, "device", return_value=device):
        return provider.poll(), provider


class LangtuKeyboardSweepTests(unittest.TestCase):
    def test_collection_and_identity_selection_and_zero_writes_on_mismatch(self):
        loaded = families.builtin_families()
        fam = loaded["langtu_keyboard"]
        self.assertEqual(fam.level, "C")
        self.assertEqual(fam.kind, "keyboard")
        self.assertTrue(fam.prefer_product_name)
        self.assertEqual(fam.collections, ((0xFF02, 0x0002),))

        device_names = {(d.vendor_id, d.product_id): d.name for d in fam.devices}
        self.assertEqual(
            device_names,
            {
                (0x1A2C, 0x8FFF): "2.4G 无线键盘（1A2C:8FFF）",
                (0x1A2C, 0xA034): "Attack Shark X98",
                (0x1A2C, 0xA036): "AJAZZ AK820 Max Plus",
                (0x1A2C, 0xA071): "LANGTU T75 (Wired)",
            },
        )
        self.assertIn(0x1A2C, families.vendor_ids())
        self.assertTrue(families.wants_caps(0x1A2C, 0xA071, 0xFF02, 0x0002))
        self.assertFalse(families.wants_caps(0x1A2C, 0xA071, 0x0001, 0x0006))
        self.assertFalse(families.wants_caps(0x1A2C, 0xA071, 0xFF01, 0x0001))
        self.assertEqual(
            families.listed_fallback_directions(0x1A2C, 0xA071, 0xFF02, 0x0002),
            ("input", "output"),
        )

        # Selects solely FF02:0002 out of a multi-interface keyboard inventory.
        inv = _wired_inventory(0xA071, "LANGTU T75")
        chosen, notes = families.select(inv)
        self.assertEqual(notes, [])
        self.assertEqual(len(chosen), 1)
        self.assertEqual(chosen[0][0].id, "langtu_keyboard")
        self.assertEqual((chosen[0][1].vendor_id, chosen[0][1].product_id), (0x1A2C, 0xA071))
        self.assertEqual(chosen[0][2]["path"], b"langtu-a071-ff02")

        unproven_caps = _row()
        unproven_caps["input_report_sizes"] = None
        unproven_caps["output_report_sizes"] = None

        mismatch_cases = [
            ("missing_ff02", _wired_inventory(0xA071, "LANGTU T75", include_ff02=False)),
            ("wrong_usage", [_row(usage_page=0xFF02, usage=0x0001)]),
            ("wrong_page", [_row(usage_page=0xFF01, usage=0x0002)]),
            ("excluded_7fff_pid", [_row(product_id=0x7FFF, product_string="AULA S98")]),
            ("unknown_pid_9902", [_row(product_id=0x9902, product_string="Unknown 1A2C")]),
            ("wrong_input_length_64", [_row(input_report_length=64, input_report_sizes={"0": 64})]),
            ("wrong_output_length_64", [_row(output_report_length=64, output_report_sizes={"0": 64})]),
            ("wrong_report_id_1", [_row(output_report_sizes={"1": 65})]),
            ("extra_report_id", [_row(input_report_sizes={"0": 65, "1": 65})]),
            ("unproven_caps", [unproven_caps]),
            ("unresolved_physical_parent", [_row(physical_id="collection:1a2c:a071")]),
            (
                "duplicate_ff02_ambiguous",
                [
                    _row(path=b"ff02-a"),
                    _row(path=b"ff02-b"),
                ],
            ),
        ]
        for label, bad_inv in mismatch_cases:
            with self.subTest(case=label):
                dev = _FakeHidDevice(replies=[_reply(83, conn=0x03)])
                statuses, _ = _poll(bad_inv, dev)
                self.assertEqual(statuses, [])
                self.assertEqual(dev.opened, [])
                self.assertEqual(dev.writes, [])

    def test_valid_replies_and_charging_remains_unknown(self):
        self.assertEqual(len(EXPECTED_REQUEST), 65)
        self.assertEqual(EXPECTED_REQUEST[:6], bytes([0x00, 0xAA, 0x55, 0xCC, 0x33, 0x0E]))

        cases = [
            # Issue #2073: byte[6] = 0x03 (USB wired) or 0x01 (2.4G) is link mode, never charging.
            ("LANGTU T75", _reply(85, cmd=0x0E, conn=0x03), "LANGTU T75", 85),
            ("LANGTU T75", _reply(1, cmd=0x0E, conn=0x03), "LANGTU T75", 1),
            ("LANGTU T75", _reply(100, cmd=0x0E, conn=0x03), "LANGTU T75", 100),
            ("LANGTU T75", _reply(62, cmd=0x0E, conn=0x01), "LANGTU T75", 62),
            ("LANGTU T75", _reply(47, cmd=0x0E, conn=0x00), "LANGTU T75", 47),
            ("LANGTU T75", _reply(98, cmd=0xFD, conn=0x03), "LANGTU T75", 98),
            ("", _reply(76, cmd=0x0E, conn=0x03), "LANGTU T75 (Wired)", 76),
            ("   ", _reply(54, cmd=0x0E, conn=0x03), "LANGTU T75 (Wired)", 54),
        ]
        for product_string, frame, expected_name, expected_level in cases:
            with self.subTest(product=product_string, level=expected_level, conn=frame[6]):
                dev = _FakeHidDevice(replies=[frame])
                statuses, _ = _poll(_wired_inventory(0xA071, product_string), dev)
                self.assertEqual(dev.writes, [EXPECTED_REQUEST])
                self.assertEqual(len(statuses), 1)
                st = statuses[0]
                self.assertEqual(st.name, expected_name)
                self.assertEqual(st.level, expected_level)
                self.assertIs(st.charging, False)
                self.assertIs(st.charging_known, False)
                self.assertEqual(st.kind, "keyboard")
                self.assertEqual(st.source, "families")
                self.assertEqual(st.model_source, "family:langtu_keyboard")
                self.assertEqual(st.verification_level, "C")
                self.assertEqual(dev.closed, 1)

        # Level == 0x00 with wired connection byte (0x03) reports asleep and produces no card.
        asleep_frame = _reply(0x00, cmd=0x0E, conn=0x03)
        dev_asleep = _FakeHidDevice(replies=[asleep_frame])
        statuses_asleep, _ = _poll(_wired_inventory(0xA071, "LANGTU T75"), dev_asleep)
        self.assertEqual(dev_asleep.writes, [EXPECTED_REQUEST])
        self.assertEqual(statuses_asleep, [])
        fam = families.builtin_families()["langtu_keyboard"]
        self.assertEqual(runner.parse(fam.reads[0].reply, asleep_frame).kind, "asleep")

    def test_rejects_bad_headers_lengths_out_of_range_echo_and_silence(self):
        fam = families.builtin_families()["langtu_keyboard"]
        reply_spec = fam.reads[0].reply

        bad_frames = [
            ("wrong_byte0", _reply(80, header=(0xAB, 0x55, 0xCC, 0x33))),
            ("wrong_byte1", _reply(80, header=(0xAA, 0x56, 0xCC, 0x33))),
            ("wrong_byte2", _reply(80, header=(0xAA, 0x55, 0xCD, 0x33))),
            ("wrong_byte3", _reply(80, header=(0xAA, 0x55, 0xCC, 0x34))),
            ("unknown_variant_byte4_0f", _reply(80, cmd=0x0F, conn=0x03)),
            ("unknown_variant_byte4_ff", _reply(80, cmd=0xFF, conn=0x03)),
            ("unknown_variant_byte4_00", _reply(80, cmd=0x00, conn=0x03)),
            ("percent_over_100", _reply(101, cmd=0x0E, conn=0x03)),
            ("percent_255", _reply(255, cmd=0x0E, conn=0x03)),
            ("short_frame_63B", _reply(80, length=63)),
            ("short_frame_7B", _reply(80, length=7)),
            ("long_frame_65B", _reply(80, length=65)),
        ]
        for label, frame in bad_frames:
            with self.subTest(case=label):
                outcome = runner.parse(reply_spec, frame)
                self.assertEqual(outcome.kind, "rejected")
                self.assertIsNone(outcome.level)

                dev = _FakeHidDevice(replies=[frame])
                statuses, _ = _poll(_wired_inventory(0xA071, "LANGTU T75"), dev)
                self.assertEqual(dev.writes, [EXPECTED_REQUEST])
                self.assertEqual(statuses, [])

        # Request echo (stripped Report ID 00) is ignored and never yields a card.
        echo_payload = EXPECTED_REQUEST[1:]
        dev_echo = _FakeHidDevice(replies=[echo_payload])
        statuses_echo, _ = _poll(_wired_inventory(0xA071, "LANGTU T75"), dev_echo)
        self.assertEqual(dev_echo.writes, [EXPECTED_REQUEST])
        self.assertEqual(statuses_echo, [])

        # Silent device produces no card.
        dev_silent = _FakeHidDevice(replies=[])
        statuses_silent, _ = _poll(_wired_inventory(0xA071, "LANGTU T75"), dev_silent)
        self.assertEqual(dev_silent.writes, [EXPECTED_REQUEST])
        self.assertEqual(statuses_silent, [])


if __name__ == "__main__":
    unittest.main()

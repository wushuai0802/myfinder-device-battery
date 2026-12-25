"""AULA MINI60HE MAX layout and backlight changes; an in-memory receiver, no HID access."""
import sys
import unittest
from dataclasses import replace
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
for entry in (str(ROOT), str(ROOT / "tests")):
    if entry not in sys.path:
        sys.path.insert(0, entry)

import _hidstub  # noqa: E402, F401
import hid_guard  # noqa: E402
from providers import aula_f87v2c, aula_keyboard as A  # noqa: E402


def receiver(**over):
    info = dict(vendor_id=0x0C45, product_id=0xFEFC, usage_page=0xFF80, usage=0x0001, interface_number=2,
                input_report_length=33, output_report_length=33, input_report_sizes={"0": 33},
                output_report_sizes={"0": 33}, product_string="MINI60HE MAX Dongle", serial_number="",
                physical_id="pnp:usb\\vid_0c45&pid_fefc\\dongle-a", path=b"dongle-a")
    info.update(over)
    return info


class Keyboard:
    """Answers the chunked AA/55 block exchange like the receiver documented upstream."""

    def __init__(self):
        self.blocks = {0x11: bytearray(range(100, 156)), 0x13: bytearray(range(200, 216))}
        self.blocks[0x11][6] = 0
        self.blocks[0x13][9] = 2
        self.original = {k: bytes(v) for k, v in self.blocks.items()}
        self.sent, self.queue = [], []
        self.persist, self.answer_writes, self.silent_after_write = True, True, False
        self.opens = 0

    def open_path(self, _path):
        self.opens += 1

    def close(self):
        pass

    def write(self, data):
        frame = bytes(data)
        self.sent.append(frame)
        assert len(frame) == 33 and frame[:2] == b"\x00\xAA"
        cmd, count, addr = frame[2], frame[3], frame[4] | frame[5] << 8
        self.queue.append(b"\xFA" + bytes(31))   # unsolicited notification comes first
        if cmd in self.blocks:
            if self.silent_after_write and self.writes():
                return 33
            data = bytes(self.blocks[cmd][addr:addr + count])
        elif cmd == 0x10:   # device information: battery percentage at reply byte 25
            data = bytes(17) + b"\x50" + bytes(6)
        else:
            data = b""
            if self.persist:
                self.blocks[cmd - 0x10][addr:addr + count] = frame[9:9 + count]
            if not self.answer_writes:
                return 33
        self.queue.append((b"\x55" + frame[2:9] + data).ljust(32, b"\0"))
        return 33

    def read(self, _length, _timeout):
        return list(self.queue.pop(0)) if self.queue else []

    def writes(self):
        return [f for f in self.sent if f[2] in (0x21, 0x23)]


class AulaControlTests(unittest.TestCase):
    def setUp(self):
        self.keyboard, self.info = Keyboard(), receiver()
        lane = replace(hid_guard.PROVIDER_WRITE_CAPABILITIES[A.HFD_PROVIDER],
                       tier=hid_guard.WriteTier.TIER_2_EXPLICIT_USER_CONTROL, supports_explicit_user_control=True)
        self.lane = patch.object(hid_guard, "PROVIDER_WRITE_CAPABILITIES",
                                 {**hid_guard.PROVIDER_WRITE_CAPABILITIES, A.HFD_PROVIDER: lane})
        for patcher in (patch.object(hid_guard._resolve_hid_module(auto_import=True), "device", lambda: self.keyboard),
                        patch.object(A.time, "sleep", lambda _s: None)):
            patcher.start()
            self.addCleanup(patcher.stop)

    def _target(self):
        controls, target = A.read_hfd_controls(self.keyboard, self.info)
        self.keyboard.sent.clear()
        return controls, target

    def _set(self, op, value, target=None, inventory=None):
        target = target or self._target()[1]
        with self.lane:
            return A.set_hfd_control([self.info] if inventory is None else inventory, target, op, value)

    def test_read_reports_layout_and_backlight_without_writing(self):
        controls, target = A.read_hfd_controls(self.keyboard, self.info)
        self.assertEqual((controls["keyLayoutMode"], controls["canSwitchKeyLayout"]), ("win", True))
        self.assertEqual((controls["backlightLevel"], controls["maxBacklightLevel"], controls["canSetBacklight"]),
                         (2, 5, True))
        self.assertFalse(controls["canSetPollingRate"])
        self.assertEqual(target["path"], b"dongle-a")
        self.assertEqual(self.keyboard.writes(), [])
        self.assertEqual(self.keyboard.sent[0][:9], bytes.fromhex("00AA11180000000000"))
        self.assertEqual(self.keyboard.sent[2][:9], bytes.fromhex("00AA11083000000100"))

    def test_layout_change_alters_one_byte_and_is_confirmed(self):
        result = self._set("set_key_layout", "mac")
        self.assertEqual((result["success"], result["confirmedValue"]), (True, "mac"))
        self.assertEqual(len(self.keyboard.writes()), 3)
        expected = bytearray(self.keyboard.original[0x11])
        expected[6] = 1
        self.assertEqual(self.keyboard.blocks[0x11], expected)

    def test_backlight_change_keeps_the_rest_of_the_effect(self):
        result = self._set("set_backlight", 5)
        self.assertEqual((result["success"], result["confirmedValue"]), (True, 5))
        expected = bytearray(self.keyboard.original[0x13])
        expected[9], expected[4], expected[14], expected[15] = 5, 0xFF, 0xAA, 0x55
        self.assertEqual(self.keyboard.blocks[0x13], expected)
        self.assertEqual(len(self.keyboard.writes()), 1)

    def test_same_value_writes_nothing(self):
        self.assertTrue(self._set("set_backlight", 2)["success"])
        self.assertEqual(self.keyboard.writes(), [])

    def test_unconfirmed_changes_are_not_success(self):
        target = self._target()[1]
        for change, error, confirmed in (({"persist": False}, "control_readback_mismatch", 2),
                                         ({"persist": False, "answer_writes": False}, "control_write_unacknowledged", 2),
                                         ({"silent_after_write": True}, "control_readback_unconfirmed", None)):
            with self.subTest(error=error):
                self.keyboard = Keyboard()
                for name, value in change.items():
                    setattr(self.keyboard, name, value)
                result = self._set("set_backlight", 4, target)
                self.assertEqual((result["success"], result["error"], result["confirmedValue"],
                                  result["outcomeUnknown"]), (False, error, confirmed, True))
                self.assertEqual(len(self.keyboard.writes()), 1)

    def test_out_of_range_reading_is_not_offered_or_written(self):
        target = self._target()[1]
        self.keyboard.blocks[0x11][6] = 7
        self.assertFalse(A.read_hfd_controls(self.keyboard, self.info)[0]["canSwitchKeyLayout"])
        self.assertEqual(self._set("set_key_layout", "mac", target)["error"], "control_read_failed")
        self.assertEqual(self.keyboard.writes(), [])

    def test_refusals_open_nothing(self):
        target = self._target()[1]
        f87 = receiver(product_string="AULA F87ProV2C Dongle")
        for op, value, bound, inventory, error in (
                ("set_polling_rate", 1000, target, None, "control_unsupported_op"),
                ("set_key_layout", "linux", target, None, "control_unsupported_value"),
                ("set_backlight", 6, target, None, "control_unsupported_value"),
                ("set_backlight", True, target, None, "control_unsupported_value"),
                ("set_backlight", 1, {"provider": "razer"}, None, "control_invalid_target"),
                ("set_backlight", 1, target, [], "control_target_changed"),
                ("set_backlight", 1, target, [f87], "control_target_changed"),
                ("set_backlight", 1, target, [self.info, dict(self.info)], "control_target_changed")):
            with self.subTest(op=op, value=value, error=error):
                self.assertEqual(self._set(op, value, bound, inventory)["error"], error)
        self.assertEqual(self.keyboard.opens, 0)

    def test_no_control_lane_or_too_small_a_budget_sends_nothing(self):
        target = self._target()[1]
        self.assertEqual(A.set_hfd_control([self.info], target, "set_backlight", 1)["error"],
                         "control_not_authorized")
        with self.lane:
            for budget, op, value, error in ((8, "set_key_layout", "mac", "control_not_authorized"),
                                             (9, "set_key_layout", "mac", None)):
                with self.subTest(budget=budget), hid_guard.explicit_user_control_context(
                        A.HFD_PROVIDER, allowed_paths=(b"dongle-a",), max_writes_per_scope=budget):
                    self.assertEqual(A.set_hfd_control([self.info], target, op, value)["error"], error)
                    if error:
                        self.assertEqual(self.keyboard.sent, [])

    def test_battery_poll_never_writes_a_setting(self):
        with patch.object(aula_f87v2c.hidlist, "enumerate", lambda *_a: [self.info]):
            cards = aula_f87v2c.AulaF87V2CProvider().poll()
        self.assertEqual([c.level for c in cards], [80])
        self.assertEqual(self.keyboard.sent[0][1:5], bytes.fromhex("AA101800"))
        self.assertEqual(self.keyboard.writes(), [])

    def test_poll_lane_blocks_layout_and_backlight_writes(self):
        policy = hid_guard.policy_for(A.HFD_PROVIDER, allowed_paths=(b"dongle-a",))
        raw = Keyboard()
        dev = hid_guard.GuardedHidDevice(raw, policy)
        dev.open_path(b"dongle-a")
        dev.write(aula_f87v2c.make_dongle_request())
        for cmd, size in ((0x11, 56), (0x13, 16)):
            for _addr, _count, read_frame in A._hfd_frames(cmd, size):
                dev.write(list(read_frame))
        for cmd, size in ((0x21, 56), (0x23, 16)):
            for _addr, _count, write_frame in A._hfd_frames(cmd, size, bytes(size)):
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    dev.write(list(write_frame))
        self.assertEqual(raw.writes(), [])

    def test_optional_control_read_error_keeps_battery_reading(self):
        with patch.object(aula_f87v2c.hidlist, "enumerate", lambda *_a: [self.info]), \
                patch.object(A, "read_hfd_controls", side_effect=OSError("busy")):
            cards = aula_f87v2c.AulaF87V2CProvider().poll()
        self.assertEqual([c.level for c in cards], [80])
        self.assertIsNone(cards[0].controls)
        self.assertIsNone(cards[0].control_target)


if __name__ == "__main__":
    unittest.main()

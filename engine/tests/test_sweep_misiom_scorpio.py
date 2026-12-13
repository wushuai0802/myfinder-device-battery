"""Offline regression tests for Misiom Alpha Pro (39A5:3FF1) in misiom_scorpio."""
from __future__ import annotations

import ctypes
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ENGINE_TESTS = Path(__file__).resolve().parent
ENGINE_DIR = ENGINE_TESTS.parent
for path in (ENGINE_TESTS, ENGINE_DIR):
    if str(path) not in sys.path:
        sys.path.insert(0, str(path))

import _hidstub  # noqa: E402, F401
import server  # noqa: E402
from providers import misiom_scorpio as scorpio  # noqa: E402

ALPHA_PHYS = r"pnp:usb\vid_39a5&pid_3ff1\alpha-pro-1"
ALPHA_PREFIX = r"\\?\usb#vid_39a5&pid_3ff1&mi_00#"
ALPHA_XMOSCTL = ALPHA_PREFIX + r"7&1234&0&0000#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\xmosctl"
ALPHA_CONTROL = ALPHA_PREFIX + r"7&1234&0&0000#{50894fa4-9206-4a91-8728-cf6f268f271d}\control"
SCORPIO_PHYS = r"pnp:usb\vid_3206&pid_7015\scorpio-1"
SCORPIO_XMOSCTL = scorpio._USB_PREFIX + r"7&5678&0&0000#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\xmosctl"

EXPECTED_REQUEST = bytes.fromhex(
    "17000000"
    "43000000"
    "17000000"
    "87000000"
    "00000000"
    "00000000"
    "01000000"
) + b"\x00" * 100


def _alpha_inventory(product_string="USB Composite Device", physical_id=ALPHA_PHYS):
    # Matches #1201/#1202 and battery-hub#421 IF 3 HID collections for 39A5:3FF1.
    common = {
        "vendor_id": 0x39A5,
        "product_id": 0x3FF1,
        "interface_number": 3,
        "product_string": product_string,
        "physical_id": physical_id,
    }
    return [
        dict(common, usage_page=0x000C, usage=0x0001, path=b"alpha-col01", input_report_length=3),
        dict(common, usage_page=0xFF02, usage=0x0002, path=b"alpha-col02", input_report_length=64, output_report_length=64),
        dict(common, usage_page=0xFF04, usage=0x0004, path=b"alpha-col03", input_report_length=32, output_report_length=32),
        dict(common, usage_page=0x000B, usage=0x0005, path=b"alpha-col04", input_report_length=3, output_report_length=3),
    ]


class _FakeKernel32:
    def __init__(self, *, handle=0x1234, ioctl_ok=True, reply_bytes=b"", mutate_request=False):
        self.handle = handle
        self.ioctl_ok = ioctl_ok
        self.reply_bytes = reply_bytes
        self.mutate_request = mutate_request
        self.open_calls = []
        self.ioctl_calls = []
        self.closed_handles = []

    def CreateFileW(self, path, access, share, security, disposition, flags, template):
        self.open_calls.append((path, access, share, disposition, flags))
        return self.handle

    def DeviceIoControl(self, handle, code, in_buf, in_size, out_buf, out_size, returned_ref, overlapped):
        req_bytes = bytes(in_buf.raw)
        self.ioctl_calls.append((handle, code, req_bytes, in_size, out_size))
        if self.mutate_request:
            # Simulate a METHOD_NEITHER driver mutating the input buffer in place.
            ctypes.memmove(in_buf, b"\xAA" * min(in_size, 128), min(in_size, 128))
        if not self.ioctl_ok:
            return False
        if self.reply_bytes:
            data = self.reply_bytes[:out_size]
            ctypes.memmove(out_buf, data, len(data))
        return True

    def CloseHandle(self, handle):
        self.closed_handles.append(handle)
        return True


class MisiomAlphaProTests(unittest.TestCase):
    def test_identity_table_and_candidate_gate(self):
        self.assertEqual(scorpio.VIDS, (0x3206, 0x39A5))
        self.assertEqual(scorpio.PIDS[(0x3206, 0x7015)], "Misiom Scorpio")
        self.assertEqual(scorpio.PIDS[(0x39A5, 0x3FF1)], "Misiom Alpha Pro")
        self.assertIn("misiom_scorpio", server.NO_CHARGING_EVIDENCE)

        self.assertTrue(scorpio.is_candidate_info(
            {"vendor_id": 0x39A5, "product_id": 0x3FF1, "product_string": "USB Composite Device"}
        ))
        self.assertTrue(scorpio.is_candidate_info(
            {"vendor_id": 0x3206, "product_id": 0x7015, "product_string": "Misiom-Scorpio"}
        ))
        # 3206:7015 keeps strict product-name requirement; unrelated 39A5:3D21 is rejected.
        self.assertFalse(scorpio.is_candidate_info(
            {"vendor_id": 0x3206, "product_id": 0x7015, "product_string": "USB Composite Device"}
        ))
        self.assertFalse(scorpio.is_candidate_info(
            {"vendor_id": 0x39A5, "product_id": 0x3D21, "product_string": "Misiom Aries Pro"}
        ))
        self.assertFalse(scorpio.is_candidate_info(
            {"vendor_id": 0x39A5, "product_id": 0x7015, "product_string": "Misiom-Scorpio"}
        ))

    def test_selection_and_zero_io_on_missing_driver_wrong_mi_or_ambiguous_paths(self):
        # 1) Driver absent -> windows_interface_paths returns empty -> zero _read_battery / CreateFileW calls.
        with (patch.object(scorpio.hidlist, "enumerate", side_effect=lambda vid=0: _alpha_inventory() if vid == 0x39A5 else []),
              patch.object(scorpio.hidlist, "windows_interface_paths", return_value=frozenset()),
              patch.object(scorpio, "_read_battery") as read_battery):
            self.assertEqual(scorpio.MisiomScorpioProvider().poll(), [])
            read_battery.assert_not_called()

        # 2) Wrong MI (&mi_03#), wrong suffix (\xmosctl2), cross-PID path, or non-pnp:usb parent -> zero I/O.
        bad_paths = {
            scorpio._AUDIO_CONTROL.bytes_le: {
                r"\\?\usb#vid_39a5&pid_3ff1&mi_03#7&1234&0&0000#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\xmosctl",
                ALPHA_PREFIX + r"7&1234&0&0000#{6994ad04-93ef-11d0-a3cc-00a0c9223196}\xmosctl2",
                SCORPIO_XMOSCTL,
            },
            scorpio._MISIOM_CONTROL.bytes_le: {
                ALPHA_PREFIX + r"a-1#{50894fa4-9206-4a91-8728-cf6f268f271d}\control",
                ALPHA_PREFIX + r"a-2#{50894fa4-9206-4a91-8728-cf6f268f271d}\control",
            },
        }
        parents = {path: ALPHA_PHYS for group in bad_paths.values() for path in group}
        with (patch.object(scorpio.hidlist, "enumerate", side_effect=lambda vid=0: _alpha_inventory() if vid == 0x39A5 else []),
              patch.object(scorpio.hidlist, "windows_interface_paths", side_effect=bad_paths.get),
              patch.object(scorpio, "usb_parent", side_effect=parents.get),
              patch.object(scorpio, "_read_battery") as read_battery):
            self.assertEqual(scorpio.MisiomScorpioProvider().poll(), [])
            read_battery.assert_not_called()

        # 3) Non-pnp:usb physical_id (e.g. collection: fallback) -> zero interface lookups or I/O.
        with (patch.object(scorpio.hidlist, "enumerate", side_effect=lambda vid=0: _alpha_inventory(physical_id="collection:alpha") if vid == 0x39A5 else []),
              patch.object(scorpio.hidlist, "windows_interface_paths") as win_paths,
              patch.object(scorpio, "_read_battery") as read_battery):
            self.assertEqual(scorpio.MisiomScorpioProvider().poll(), [])
            win_paths.assert_not_called()
            read_battery.assert_not_called()

    def test_unrelated_vid_39a5_model_never_triggers_driver_probe(self):
        unrelated = [{
            "vendor_id": 0x39A5,
            "product_id": 0x3D21,
            "product_string": "Misiom-Aries Pro",
            "physical_id": r"pnp:usb\vid_39a5&pid_3d21\aries-1",
            "path": b"aries-1",
        }]
        with (patch.object(scorpio.hidlist, "enumerate", return_value=unrelated),
              patch.object(scorpio.hidlist, "windows_interface_paths") as win_paths,
              patch.object(scorpio, "_read_battery") as read_battery):
            self.assertEqual(scorpio.MisiomScorpioProvider().poll(), [])
            win_paths.assert_not_called()
            read_battery.assert_not_called()

    def test_exact_ioctl_frame_bytes_and_valid_reply_parsing(self):
        fake_k32 = _FakeKernel32(reply_bytes=b"\x87\x4E" + b"\x00" * 126, mutate_request=True)
        paths = {
            scorpio._AUDIO_CONTROL.bytes_le: {ALPHA_XMOSCTL.upper()},
            scorpio._MISIOM_CONTROL.bytes_le: {ALPHA_CONTROL},
        }
        original_req = bytes(scorpio._BATTERY_REQUEST)

        with (patch.object(scorpio, "_KERNEL32", fake_k32),
              patch.object(scorpio.sys, "platform", "win32"),
              patch.object(scorpio.hidlist, "enumerate", side_effect=lambda vid=0: _alpha_inventory() if vid == 0x39A5 else []),
              patch.object(scorpio.hidlist, "windows_interface_paths", side_effect=paths.get),
              patch.object(scorpio, "usb_parent", side_effect={ALPHA_XMOSCTL.upper(): ALPHA_PHYS, ALPHA_CONTROL: ALPHA_PHYS}.get)):
            results = scorpio.MisiomScorpioProvider().poll()

        self.assertEqual(len(results), 1)
        status = results[0]
        self.assertEqual(status.key, f"misiom:{ALPHA_PHYS}")
        self.assertEqual(status.name, "Misiom Alpha Pro")
        self.assertEqual(status.level, 78)
        self.assertEqual(status.source, "misiom_scorpio")
        self.assertEqual(status.kind, "headset")
        self.assertIs(status.charging_known, False)
        self.assertIs(status.connection_known, True)
        self.assertEqual(status.verification_level, "C")
        self.assertEqual(status.physical_id, ALPHA_PHYS)

        # Exact byte-for-byte IOCTL 0x002214D3 and 128-byte request verification.
        self.assertEqual(len(fake_k32.open_calls), 1)
        self.assertEqual(fake_k32.open_calls[0][0], ALPHA_XMOSCTL.upper())
        self.assertEqual(len(fake_k32.ioctl_calls), 1)
        _handle, code, req_bytes, in_size, out_size = fake_k32.ioctl_calls[0]
        self.assertEqual(code, 0x002214D3)
        self.assertEqual(in_size, 128)
        self.assertEqual(out_size, 128)
        self.assertEqual(len(req_bytes), 128)
        self.assertEqual(req_bytes, EXPECTED_REQUEST)
        self.assertEqual(scorpio._BATTERY_REQUEST, original_req)
        self.assertEqual(fake_k32.closed_handles, [0x1234])

    def test_control_fallback_and_mixed_scorpio_alpha_isolation(self):
        scorpio_items = [{
            "vendor_id": 0x3206,
            "product_id": 0x7015,
            "product_string": "Misiom-Scorpio",
            "physical_id": SCORPIO_PHYS,
            "path": b"scorpio-1",
        }]
        all_items = _alpha_inventory() + scorpio_items
        paths = {
            scorpio._AUDIO_CONTROL.bytes_le: {SCORPIO_XMOSCTL},
            scorpio._MISIOM_CONTROL.bytes_le: {ALPHA_CONTROL},
        }
        parents = {SCORPIO_XMOSCTL: SCORPIO_PHYS, ALPHA_CONTROL: ALPHA_PHYS}
        fake_k32_by_path = {
            SCORPIO_XMOSCTL: 89,
            ALPHA_CONTROL: 64,
        }
        with (patch.object(scorpio.hidlist, "enumerate", return_value=all_items),
              patch.object(scorpio.hidlist, "windows_interface_paths", side_effect=paths.get),
              patch.object(scorpio, "usb_parent", side_effect=parents.get),
              patch.object(scorpio, "_read_battery", side_effect=fake_k32_by_path.get)):
            results = scorpio.MisiomScorpioProvider().poll()

        by_name = {s.name: s for s in results}
        self.assertEqual(set(by_name), {"Misiom Scorpio", "Misiom Alpha Pro"})
        self.assertEqual(by_name["Misiom Scorpio"].level, 89)
        self.assertEqual(by_name["Misiom Alpha Pro"].level, 64)

    def test_rejects_offline_uninitialized_out_of_range_and_ioctl_failures(self):
        bad_replies = (
            b"\x00\x00" + b"\x00" * 126,  # headset offline
            b"\x87\x00" + b"\x00" * 126,  # not ready placeholder
            b"\x87\x65" + b"\x00" * 126,  # >100%
            b"\x87\xFF" + b"\x00" * 126,  # 255%
            b"\x88\x50" + b"\x00" * 126,  # wrong command echo
            b"\x87",                       # truncated
            b"",                           # empty
        )
        for reply in bad_replies:
            with self.subTest(reply=reply[:4]):
                self.assertIsNone(scorpio.battery_level(reply))

        self.assertIsNone(scorpio.battery_level(None))
        self.assertIsNone(scorpio.battery_level([True, True]))

        # DeviceIoControl failure closes handle and returns None.
        fake_fail = _FakeKernel32(ioctl_ok=False, reply_bytes=b"\x87\x50")
        with patch.object(scorpio, "_KERNEL32", fake_fail):
            self.assertIsNone(scorpio._read_battery(ALPHA_XMOSCTL))
        self.assertEqual(fake_fail.closed_handles, [0x1234])

        # Invalid CreateFileW handle returns None without DeviceIoControl or CloseHandle.
        fake_invalid = _FakeKernel32(handle=ctypes.c_void_p(-1).value)
        with patch.object(scorpio, "_KERNEL32", fake_invalid):
            self.assertIsNone(scorpio._read_battery(ALPHA_XMOSCTL))
        self.assertEqual(fake_invalid.ioctl_calls, [])
        self.assertEqual(fake_invalid.closed_handles, [])

        # Offline reply through full poll emits no status card.
        fake_offline = _FakeKernel32(reply_bytes=b"\x00\x00" + b"\x00" * 126)
        paths = {scorpio._AUDIO_CONTROL.bytes_le: {ALPHA_XMOSCTL}}
        with (patch.object(scorpio, "_KERNEL32", fake_offline),
              patch.object(scorpio.hidlist, "enumerate", side_effect=lambda vid=0: _alpha_inventory() if vid == 0x39A5 else []),
              patch.object(scorpio.hidlist, "windows_interface_paths", side_effect=paths.get),
              patch.object(scorpio, "usb_parent", return_value=ALPHA_PHYS)):
            self.assertEqual(scorpio.MisiomScorpioProvider().poll(), [])

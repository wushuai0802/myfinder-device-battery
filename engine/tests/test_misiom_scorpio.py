import unittest
from unittest.mock import patch

from providers import misiom_scorpio as scorpio


class MisiomScorpioTests(unittest.TestCase):
    def test_only_valid_initialized_percentages_are_read(self):
        for reply, expected in ((b"\x87\x59", 89), (b"\x87\x64", 100),
                                (b"\x87\x01", 1),
                                (b"\x87\x00", None), (b"\x87\x65", None),
                                (b"\x00\x59", None), (b"\x87", None), (b"", None)):
            with self.subTest(reply=reply):
                self.assertEqual(scorpio.battery_level(reply), expected)

    def test_scopes_each_query_to_its_physical_receiver(self):
        paths = {
            scorpio._AUDIO_CONTROL.bytes_le: {
                scorpio._USB_PREFIX + "receiver-a\\xmosctl",
                scorpio._USB_PREFIX + "unrelated\\xmosctl",
            },
            scorpio._MISIOM_CONTROL.bytes_le: {
                scorpio._USB_PREFIX + "receiver-a\\control",
                scorpio._USB_PREFIX + "receiver-b\\control",
            },
        }
        receiver_a = "pnp:usb\\receiver-a"
        receiver_b = "pnp:usb\\receiver-b"
        a_control = scorpio._USB_PREFIX + "receiver-a\\xmosctl"
        b_control = scorpio._USB_PREFIX + "receiver-b\\control"
        parents = {a_control: receiver_a, b_control: receiver_b}
        devices = [
            {"physical_id": receiver, "vendor_id": 0x3206, "product_id": 0x7015,
             "product_string": "Misiom-Scorpio"}
            for receiver in (receiver_a, receiver_b)
        ]

        with (patch.object(scorpio.hidlist, "enumerate", return_value=devices),
              patch.object(scorpio.hidlist, "windows_interface_paths", side_effect=paths.get),
              patch.object(scorpio, "usb_parent", side_effect=parents.get),
              patch.object(scorpio, "_read_battery", side_effect={a_control: 89, b_control: 45}.get)
              as read_battery):
            results = scorpio.MisiomScorpioProvider().poll()

        self.assertEqual({status.physical_id: status.level for status in results},
                         {receiver_a: 89, receiver_b: 45})
        self.assertEqual(read_battery.call_count, 2)
        self.assertTrue(all(status.charging_known is False for status in results))
        self.assertTrue(all(status.verification_level == "C" for status in results))

    def test_ambiguous_paths_wrong_suffix_wrong_pid_and_non_windows_never_read(self):
        receiver_a = "pnp:usb\\receiver-a"
        bad_paths = {
            scorpio._AUDIO_CONTROL.bytes_le: {
                scorpio._USB_PREFIX + "receiver-a\\xmosctl2",
                r"\\?\usb#vid_3206&pid_9999&mi_00#receiver-a\xmosctl",
            },
            scorpio._MISIOM_CONTROL.bytes_le: {
                scorpio._USB_PREFIX + "receiver-a-1\\control",
                scorpio._USB_PREFIX + "receiver-a-2\\control",
            },
        }
        parents = {
            scorpio._USB_PREFIX + "receiver-a-1\\control": receiver_a,
            scorpio._USB_PREFIX + "receiver-a-2\\control": receiver_a,
            scorpio._USB_PREFIX + "receiver-a\\xmosctl2": receiver_a,
        }
        devices = [
            {"physical_id": receiver_a, "vendor_id": 0x3206, "product_id": 0x7015,
             "product_string": "Misiom-Scorpio"},
        ]
        with (patch.object(scorpio.hidlist, "enumerate", return_value=devices),
              patch.object(scorpio.hidlist, "windows_interface_paths", side_effect=bad_paths.get),
              patch.object(scorpio, "usb_parent", side_effect=parents.get),
              patch.object(scorpio, "_read_battery") as read_battery):
            self.assertEqual(scorpio.MisiomScorpioProvider().poll(), [])
            read_battery.assert_not_called()

        with patch.object(scorpio, "_KERNEL32", None), patch.object(scorpio.sys, "platform", "linux"):
            self.assertIsNone(scorpio._read_battery(scorpio._USB_PREFIX + "a\\xmosctl"))

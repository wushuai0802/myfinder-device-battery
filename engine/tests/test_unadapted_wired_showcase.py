import sys
import unittest
from pathlib import Path

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))


class TestUnadaptedWiredShowcase(unittest.TestCase):
    def test_standard_keyboard_gamepad_and_mouse_inferred_kind(self):
        import server

        inventory = [
            {
                "vendor_id": 0x1234,
                "product_id": 0x0001,
                "usage_page": 1,
                "usage": 6,
                "product_string": "Wired Mechanical Keyboard",
                "physical_id": "pnp:usb\\vid_1234&pid_0001\\kbd1",
            },
            {
                "vendor_id": 0x1234,
                "product_id": 0x0002,
                "usage_page": 1,
                "usage": 5,
                "product_string": "Wired Pro Gamepad",
                "physical_id": "pnp:usb\\vid_1234&pid_0002\\pad1",
            },
            {
                "vendor_id": 0x1234,
                "product_id": 0x0003,
                "usage_page": 1,
                "usage": 4,
                "product_string": "Flight Joystick",
                "physical_id": "pnp:usb\\vid_1234&pid_0003\\joy1",
            },
            {
                "vendor_id": 0x1234,
                "product_id": 0x0004,
                "usage_page": 1,
                "usage": 2,
                "product_string": "Wired Optical Mouse",
                "physical_id": "pnp:usb\\vid_1234&pid_0004\\mse1",
            },
            # Noise lighting interface should still be filtered out
            {
                "vendor_id": 0x1234,
                "product_id": 0x0005,
                "usage_page": 1,
                "usage": 6,
                "product_string": "AURA LED Controller",
                "physical_id": "pnp:usb\\vid_1234&pid_0005\\led1",
            },
            # Already known/adapted physical device must be excluded
            {
                "vendor_id": 0x1234,
                "product_id": 0x0006,
                "usage_page": 1,
                "usage": 6,
                "product_string": "Adapted Keyboard",
                "physical_id": "pnp:usb\\vid_1234&pid_0006\\known1",
            },
        ]
        previous = {"dev1": {"physicalId": server.public_id("pnp:usb\\vid_1234&pid_0006\\known1")}}
        rows = server.unadapted_devices(inventory, previous)
        by_pid = {row["productId"]: row for row in rows}
        self.assertEqual(set(by_pid.keys()), {0x0001, 0x0002, 0x0003, 0x0004})
        self.assertEqual(by_pid[0x0001]["inferredKind"], "keyboard")
        self.assertEqual(by_pid[0x0002]["inferredKind"], "gamepad")
        self.assertEqual(by_pid[0x0003]["inferredKind"], "gamepad")
        self.assertEqual(by_pid[0x0004]["inferredKind"], "mouse")

    def test_composite_keyboard_mouse_and_audio_inferred_kind(self):
        import server

        inventory = [
            # Composite keyboard exposing both mouse (1,2) and keyboard (1,6) usages (e.g. INFI75-1.1 / 05AC:024F)
            {
                "vendor_id": 0x05AC,
                "product_id": 0x024F,
                "usage_page": 1,
                "usage": 2,
                "product_string": "INFI75-1.1",
                "physical_id": "pnp:usb\\vid_05ac&pid_024f\\infi1",
            },
            {
                "vendor_id": 0x05AC,
                "product_id": 0x024F,
                "usage_page": 1,
                "usage": 6,
                "product_string": "INFI75-1.1",
                "physical_id": "pnp:usb\\vid_05ac&pid_024f\\infi1",
            },
            # Composite keyboard named 2.4G Wireless Keyboard with both (1,2) and (1,6)
            {
                "vendor_id": 0x25A7,
                "product_id": 0xFA61,
                "usage_page": 1,
                "usage": 2,
                "product_string": "2.4G Wireless Keyboard",
                "physical_id": "pnp:usb\\vid_25a7&pid_fa61\\kbd24g",
            },
            {
                "vendor_id": 0x25A7,
                "product_id": 0xFA61,
                "usage_page": 1,
                "usage": 6,
                "product_string": "2.4G Wireless Keyboard",
                "physical_id": "pnp:usb\\vid_25a7&pid_fa61\\kbd24g",
            },
            # Composite gaming mouse exposing (1,2) and (1,6) macro keys stays mouse
            {
                "vendor_id": 0x1234,
                "product_id": 0x0010,
                "usage_page": 1,
                "usage": 2,
                "product_string": "Pro Wireless Gaming Mouse",
                "physical_id": "pnp:usb\\vid_1234&pid_0010\\gm1",
            },
            {
                "vendor_id": 0x1234,
                "product_id": 0x0010,
                "usage_page": 1,
                "usage": 6,
                "product_string": "Pro Wireless Gaming Mouse",
                "physical_id": "pnp:usb\\vid_1234&pid_0010\\gm1",
            },
            # USB microphone and headset name hints (with vendor HID page 0xFF00 used by real audio peripherals)
            {
                "vendor_id": 0x1234,
                "product_id": 0x0011,
                "usage_page": 0xFF00,
                "usage": 1,
                "product_string": "Studio USB Microphone",
                "physical_id": "pnp:usb\\vid_1234&pid_0011\\mic1",
            },
            {
                "vendor_id": 0x1234,
                "product_id": 0x0012,
                "usage_page": 0xFF00,
                "usage": 1,
                "product_string": "USB Gaming Headset",
                "physical_id": "pnp:usb\\vid_1234&pid_0012\\hs1",
            },
        ]
        rows = server.unadapted_devices(inventory, {})
        by_pid = {row["productId"]: row for row in rows}
        self.assertEqual(by_pid[0x024F]["inferredKind"], "keyboard")
        self.assertEqual(by_pid[0xFA61]["inferredKind"], "keyboard")
        self.assertEqual(by_pid[0x0010]["inferredKind"], "mouse")
        self.assertEqual(by_pid[0x0011]["inferredKind"], "mic")
        self.assertEqual(by_pid[0x0012]["inferredKind"], "headset")


if __name__ == "__main__":
    unittest.main()

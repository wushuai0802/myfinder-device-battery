"""Declarative family tests for Misiom Aries Pro (39A5:3D21, #3464).

Offline only: uses a fake hidapi device and never opens real hardware.
"""
import sys
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import families
from families import runner
from providers import families as provider_module


class FakeDevice:
    def __init__(self, replies=()):
        self.replies = list(replies)
        self.writes, self.opened, self.closed = [], [], 0

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def read(self, length, timeout):
        return self.replies.pop(0) if self.replies else []

    def close(self):
        self.closed += 1


def _frame(hex_data, length=64):
    return list(bytes.fromhex(hex_data).ljust(length, b"\0"))


def _aries_row(**changes):
    row = {
        "vendor_id": 0x39A5,
        "product_id": 0x3D21,
        "product_string": "Misiom-Aries Pro",
        "usage_page": 0xFF90,
        "usage": 0x0001,
        "path": b"misiom-aries-ff90",
        "physical_id": r"pnp:usb\vid_39a5&pid_3d21\receiver",
        "input_report_length": 64,
        "output_report_length": 64,
        "input_report_sizes": {"85": 64},
        "output_report_sizes": None,
        "output_constant_only": True,
    }
    row.update(changes)
    return row


class MisiomAriesProTests(unittest.TestCase):
    def test_family_loads_and_reads_constant_output_ff90(self):
        loaded = families.load()
        self.assertIn("misiom_aries_pro", loaded)
        family = loaded["misiom_aries_pro"]
        self.assertEqual(family.level, "C")
        self.assertEqual(family.kind, "headset")

        device = FakeDevice([_frame("55 70 5a")])
        provider = provider_module.FamiliesProvider(running=lambda names: False)
        with patch.object(provider_module.hidlist, "enumerate",
                          side_effect=lambda vid=0: [_aries_row()] if vid == 0x39A5 else []), \
                patch.object(provider_module.hid, "device", return_value=device):
            statuses = provider.poll()
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging_known, st.verification_level),
                         ("Misiom-Aries Pro", 90, False, "C"))
        self.assertEqual(device.opened, [b"misiom-aries-ff90"])
        self.assertEqual(device.writes, [bytes.fromhex("55 70").ljust(64, b"\0")])

    def test_rejects_wrong_product_name_or_usage_page(self):
        for bad_change in (
            {"product_string": "Misiom-Scorpio"},
            {"product_string": "Other Headset"},
            {"usage_page": 0xFF82, "usage": 0x0001, "input_report_sizes": {"65": 64}},
        ):
            with self.subTest(bad_change=bad_change):
                device = FakeDevice([_frame("55 70 5a")])
                provider = provider_module.FamiliesProvider(running=lambda names: False)
                with patch.object(provider_module.hidlist, "enumerate",
                                  side_effect=lambda vid=0: [_aries_row(**bad_change)] if vid == 0x39A5 else []), \
                        patch.object(provider_module.hid, "device", return_value=device):
                    statuses = provider.poll()
                self.assertEqual(statuses, [])
                self.assertEqual(device.opened, [])
                self.assertEqual(device.writes, [])

    def test_rejects_invalid_reply_frames(self):
        family = families.load()["misiom_aries_pro"]
        for bad_hex in ("55 70 00", "55 70 65", "55 65 5a"):
            with self.subTest(bad_hex=bad_hex):
                device = FakeDevice([_frame(bad_hex)])
                outcome = runner.run(device, family, family.reads[0])
                self.assertNotEqual(outcome.kind, "reading")


if __name__ == "__main__":
    unittest.main()

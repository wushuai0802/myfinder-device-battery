"""Offline unit tests for Mad Catz R.A.T. 9 Saitek SST IOCTL reader (#3347)."""
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import hid_guard
import known_ids
from providers import saitek_rat9 as rat9


def _hid_row(phys=r"pnp:usb\vid_0738&pid_1709\unit1"):
    return {
        "vendor_id": rat9.VID,
        "product_id": 0x1709,
        "product_string": "Mad Catz R.A.T. 9",
        "path": b"fake-rat9-hid",
        "physical_id": phys,
    }


class SaitekRat9Tests(unittest.TestCase):
    def test_parse_battery_reply(self):
        self.assertEqual(rat9.parse_battery_reply(b"\x5c\x00"), 92)
        self.assertEqual(rat9.parse_battery_reply(b"\x5b\x00"), 91)
        self.assertEqual(rat9.parse_battery_reply(b"\x00\x00"), 0)
        self.assertEqual(rat9.parse_battery_reply(b"\x64\x00"), 100)
        for bad in (b"", b"\x5c", b"\x5c\x00\x00", b"\x65\x00", b"\xff\xff", "91"):
            with self.subTest(bad=bad):
                self.assertIsNone(rat9.parse_battery_reply(bad))

    def test_reads_valid_level_and_verifies_parent_binding(self):
        phys = r"pnp:usb\vid_0738&pid_1709\unit1"
        reads = []
        provider = rat9.SaitekRat9Provider(
            hid_probe=lambda vid: [_hid_row(phys)] if vid == rat9.VID else [],
            interface_paths_fn=lambda guid: [r"\\?\saitek#unit1", r"\\?\saitek#other"],
            parent_fn=lambda p: (
                (r"hid\vid_0738&pid_1709\col01", phys)
                if p.endswith("unit1")
                else (r"hid\vid_0738&pid_9999\col01", r"pnp:usb\vid_0738&pid_9999\x")
            ),
            raw_reader=lambda p: reads.append(p) or 91,
        )
        out = provider.poll()
        self.assertEqual(len(out), 1)
        self.assertEqual(reads, [r"\\?\saitek#unit1"])
        st = out[0]
        self.assertEqual((st.name, st.level, st.kind, st.charging_known, st.connection_known, st.verification_level),
                         ("Mad Catz R.A.T. 9", 91, "mouse", False, True, "C"))

    def test_zero_debounce_recovers_or_marks_offline_without_zero_card(self):
        phys = r"pnp:usb\vid_0738&pid_1709\unit1"
        sleeps = []
        seq = [0, 91]
        provider = rat9.SaitekRat9Provider(
            hid_probe=lambda vid: [_hid_row(phys)],
            interface_paths_fn=lambda guid: [r"\\?\saitek#unit1"],
            parent_fn=lambda p: (r"hid\vid_0738&pid_1709\col01", phys),
            raw_reader=lambda p: seq.pop(0),
            sleep_fn=lambda s: sleeps.append(s),
        )
        out = provider.poll()
        self.assertEqual(len(out), 1)
        self.assertEqual(out[0].level, 91)
        self.assertEqual(sleeps, [rat9.ZERO_RECHECK_DELAY_SECONDS])

        sleeps.clear()
        seq2 = [0, 0]
        provider2 = rat9.SaitekRat9Provider(
            hid_probe=lambda vid: [_hid_row(phys)],
            interface_paths_fn=lambda guid: [r"\\?\saitek#unit1"],
            parent_fn=lambda p: (r"hid\vid_0738&pid_1709\col01", phys),
            raw_reader=lambda p: seq2.pop(0),
            sleep_fn=lambda s: sleeps.append(s),
        )
        self.assertEqual(provider2.poll(), [])
        self.assertEqual(sleeps, [rat9.ZERO_RECHECK_DELAY_SECONDS])
        self.assertTrue(any("consecutive 0" in d for d in provider2.diagnostics()))

    def test_missing_or_ambiguous_interfaces_never_query(self):
        phys = r"pnp:usb\vid_0738&pid_1709\unit1"
        for paths in ([], [r"\\?\saitek#a", r"\\?\saitek#b"]):
            with self.subTest(paths=paths):
                reads = []
                provider = rat9.SaitekRat9Provider(
                    hid_probe=lambda vid: [_hid_row(phys)],
                    interface_paths_fn=lambda guid: paths,
                    parent_fn=lambda p: (r"hid\vid_0738&pid_1709\col01", phys),
                    raw_reader=lambda p: reads.append(p) or 80,
                )
                self.assertEqual(provider.poll(), [])
                self.assertEqual(reads, [])

    def test_no_device_skips_interface_enum(self):
        enum_calls = []
        provider = rat9.SaitekRat9Provider(
            hid_probe=lambda vid: [],
            interface_paths_fn=lambda guid: enum_calls.append(1) or [],
        )
        self.assertEqual(provider.poll(), [])
        self.assertEqual(enum_calls, [])

    def test_contract_and_known_ids(self):
        self.assertIn("saitek_rat9", hid_guard.SYSTEM_NON_HID_PROVIDERS)
        idx = known_ids.build_index()
        self.assertNotIn("saitek_rat9", idx["unparsed"])
        self.assertTrue(any(d["vendorId"] == rat9.VID and d["productId"] == 0x1709 for d in idx["devices"]))


if __name__ == "__main__":
    unittest.main()

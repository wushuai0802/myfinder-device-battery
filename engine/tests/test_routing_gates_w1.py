"""Wave 1 routing / secondary gates: Razer families ownership, razer_v4 &rev_ parents,
report-size gates keyed by report id instead of exact dict equality."""
from __future__ import annotations

import json
from pathlib import Path
import sys
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))
sys.path.insert(0, str(ROOT / "tests"))
import _hidstub  # noqa: F401
from providers import pulsar, razer, razer_v4 as v4

SEP = "\\"


class RazerFamiliesOwnershipTests(unittest.TestCase):
    def test_blackshark_v3x_pids_are_owned_by_families_reader(self):
        family = json.loads((ROOT / "families" / "builtin" / "razer_blackshark_v3x.json").read_text(encoding="utf-8"))
        declared = {int(d["productId"], 16) for d in family["devices"] if d["vendorId"].lower() == "1532"}
        self.assertEqual(declared, {0x057D, 0x057C})
        self.assertTrue(declared <= razer.FAMILIES_OWNED_PIDS)

    def test_blackshark_v3x_gets_no_legacy_frame(self):
        sent = []

        class Dev:
            def open_path(self, path):
                sent.append(("open", path))

            def send_feature_report(self, data):
                sent.append(("send", bytes(data)))
                return len(data)

            def get_feature_report(self, rid, size):
                return [0] * size

            def close(self):
                pass

        entries = [{"vendor_id": 0x1532, "product_id": pid, "interface_number": 3, "usage_page": 0xFF82,
                    "usage": 1, "path": f"bs-{pid:04x}".encode(), "product_string": "Razer BlackShark V3 X HyperSpeed",
                    "serial_number": ""} for pid in (0x057D, 0x057C)]
        saved = (razer.hid.device, razer.hidlist)
        try:
            razer.hid.device = Dev
            razer.hidlist = type("L", (), {"enumerate": staticmethod(lambda vid=0: list(entries))})
            self.assertEqual(razer.RazerProvider().poll(), [])
        finally:
            razer.hid.device, razer.hidlist = saved
        self.assertEqual(sent, [])


class RazerV4RevParentTests(unittest.TestCase):
    def test_rev_suffix_parent_is_accepted(self):
        pid = 0x00E6
        for parent in (f"pnp:usb{SEP}vid_1532&pid_00e6{SEP}5&fake&0&1",
                       f"pnp:usb{SEP}vid_1532&pid_00e6&rev_0200{SEP}5&fake&0&1"):
            with self.subTest(parent=parent):
                self.assertEqual(v4.physical_id({"physical_id": parent}, pid), parent.lower())

    def test_malformed_parents_stay_rejected(self):
        pid = 0x00E6
        for parent in (f"pnp:usb{SEP}vid_1532&pid_00e6&rev_02{SEP}5&fake",       # short revision
                       f"pnp:usb{SEP}vid_1532&pid_00e6&rev_0200&x{SEP}5&fake",    # trailing junk
                       f"pnp:usb{SEP}vid_1532&pid_00e5&rev_0200{SEP}5&fake",      # borrowed pid
                       f"pnp:usb{SEP}vid_1532&pid_00e6{SEP}5&fake{SEP}child",     # nested instance
                       f"pnp:usb{SEP}vid_1532&pid_00e6{SEP}"):                     # empty instance
            with self.subTest(parent=parent):
                self.assertIsNone(v4.physical_id({"physical_id": parent}, pid))

    def test_usable_keys_on_report_zero(self):
        self.assertTrue(v4.usable({"feature_report_length": 91, "feature_report_sizes": {"0": 91}}))
        self.assertTrue(v4.usable({"feature_report_length": 91, "feature_report_sizes": {"0": 91, "5": 8}}))
        for sizes in ({"0": 90}, {"5": 91}, {}, None, {"0": "91"}, {"0": True}):
            with self.subTest(sizes=sizes):
                self.assertFalse(v4.usable({"feature_report_length": 91, "feature_report_sizes": sizes}))


class PulsarReport8GateTests(unittest.TestCase):
    def _info(self, **sizes):
        parent = f"pnp:usb{SEP}vid_3554&pid_fb3e{SEP}5&fake&0&1"
        info = {"vendor_id": 0x3554, "product_id": 0xFB3E, "usage_page": 0xFF02, "usage": 0x0002,
                "interface_number": pulsar.CONTROL_INTERFACE, "path": b"fb3e", "physical_id": parent,
                "input_report_length": pulsar.PAYLOAD_LEN, "output_report_length": pulsar.PAYLOAD_LEN,
                "input_report_sizes": {"8": pulsar.PAYLOAD_LEN}, "output_report_sizes": {"8": pulsar.PAYLOAD_LEN}}
        info.update(sizes)
        return info

    def test_extra_report_ids_do_not_disqualify_report8(self):
        info = self._info(input_report_sizes={"8": pulsar.PAYLOAD_LEN, "6": 4})
        self.assertIs(pulsar.pick_fb3e([info]), info)

    def test_report8_must_still_match_exactly(self):
        for sizes in ({"8": 16}, {"6": pulsar.PAYLOAD_LEN}, {}, {"8": True}):
            with self.subTest(sizes=sizes):
                self.assertIsNone(pulsar.pick_fb3e([self._info(output_report_sizes=sizes)]))

    def test_rev_parent_and_grouping_still_enforced(self):
        rev = self._info(physical_id=f"pnp:usb{SEP}vid_3554&pid_fb3e&rev_0100{SEP}5&fake&0&1")
        self.assertIs(pulsar.pick_fb3e([rev]), rev)
        other = dict(self._info(), usage=1, physical_id=f"pnp:usb{SEP}vid_3554&pid_fb3e{SEP}9&other")
        self.assertIsNone(pulsar.pick_fb3e([self._info(), other]))


if __name__ == "__main__":
    unittest.main()

"""Offline regression tests for Wave 5 devices (#3557 ROG Azoth 96 HE 0B05:1C10, #3558 EXX Alpha 6 3554:FB63)."""
import types
import unittest
from unittest.mock import patch

from test_families import FakeDevice as FamiliesFakeDevice, collection as fam_collection, poll as fam_poll
import families
from providers import pulsar
import topology


class FakeHidDevice:
    def __init__(self, replies):
        self.replies = list(replies)
        self.writes = []
        self.closed = False

    def open_path(self, _path):
        return None

    def set_nonblocking(self, _flag):
        return None

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def read(self, _length, *args, **kwargs):
        if not self.writes:
            return b""
        return self.replies.pop(0) if self.replies else b""

    def close(self):
        self.closed = True


class Wave5DevicesTest(unittest.TestCase):
    def test_rog_azoth_96_he_wired_matches_asus_rog_keyboard_family(self):
        loaded = families.load()
        fam = loaded["asus_rog_keyboard"]
        pids = {(d.vendor_id, d.product_id): d.name for d in fam.devices}
        self.assertEqual(pids.get((0x0B05, 0x1C10)), "ROG Azoth 96 HE")

        def run_poll(replies, input_sizes=None, output_sizes=None):
            row = fam_collection(
                vendor_id=0x0B05,
                product_id=0x1C10,
                interface_number=1,
                product_string="ROG AZOTH 96 HE",
                usage_page=0xFF00,
                usage=0x0001,
                path=b"rog-1c10-ff00",
                physical_id=r"pnp:usb\vid_0b05&pid_1c10\kbd1",
                input_report_length=65,
                output_report_length=65,
                input_report_sizes={"0": 65} if input_sizes is None else input_sizes,
                output_report_sizes={"0": 65} if output_sizes is None else output_sizes,
            )
            dev = FamiliesFakeDevice(replies=replies)
            statuses, _ = fam_poll([row], dev)
            return statuses, dev

        # Valid battery reply (84%, charging=1)
        rep = bytearray(64)
        rep[0], rep[1], rep[5], rep[8] = 0x12, 0x01, 84, 0x01
        statuses, dev = run_poll([bytes(rep)])
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging, statuses[0].kind), (84, True, "keyboard"))
        self.assertEqual(statuses[0].name, "ROG Azoth 96 HE")
        self.assertEqual(dev.writes[0][:3], b"\x00\x12\x01")

        # Asleep markers (0x00 / 0xFF) produce no reading
        for asleep in (0x00, 0xFF):
            with self.subTest(asleep=hex(asleep)):
                s_rep = bytearray(64)
                s_rep[0], s_rep[1], s_rep[5] = 0x12, 0x01, asleep
                statuses, _ = run_poll([bytes(s_rep)])
                self.assertEqual(statuses, [])

        # Missing descriptor proof -> zero I/O
        statuses, dev = run_poll([bytes(rep)], input_sizes={})
        self.assertEqual(statuses, [])
        self.assertEqual(dev.writes, [])

    def test_exx_alpha_6_fb63_strict_compx_and_zero_io_without_proof(self):
        self.assertEqual(pulsar.PIDS[0x3554].get(0xFB63), "EXX Alpha 6")
        self.assertIn((0x3554, 0xFB63), pulsar.STRICT_COMPX_IDS)

        # Ensure topology.py includes both strict descriptor tuples for 3554:FB63
        with open(topology.__file__, "r", encoding="utf-8") as f:
            topo_src = f.read()
        self.assertIn("(0x3554, 0xFB63, 0xFF02, 0x0002)", topo_src)
        self.assertIn("(0x3554, 0xFB63),", topo_src)

        row = {
            "vendor_id": 0x3554,
            "product_id": 0xFB63,
            "interface_number": 1,
            "product_string": "EXX Alpha 6",
            "usage_page": 0xFF02,
            "usage": 0x0002,
            "path": b"exx-fb63-ff02",
            "physical_id": r"pnp:usb\vid_3554&pid_fb63\rx1",
            "input_report_length": 17,
            "output_report_length": 17,
            "input_report_sizes": {"8": 17},
            "output_report_sizes": {"8": 17},
        }
        frame = bytearray(17)
        frame[0], frame[1], frame[6], frame[7] = 0x08, 0x04, 67, 0x00
        frame[16] = pulsar.checksum(frame[:16])

        dev = FakeHidDevice([bytes(frame)])
        fake_hid = types.SimpleNamespace(device=lambda: dev)
        fake_hidlist = types.SimpleNamespace(enumerate=lambda vid=None: [row] if vid in (None, 0x3554) else [])
        with patch.object(pulsar, "hid", fake_hid), \
                patch.object(pulsar, "hidlist", fake_hidlist), \
                patch.object(pulsar, "output_length", lambda _p: 17), \
                patch("hid_guard.open_device", lambda _name, allowed_paths=(): dev):
            statuses = pulsar.PulsarProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 67)
        self.assertEqual(statuses[0].name, "EXX Alpha 6")
        self.assertEqual(dev.writes[0], bytes(pulsar.make_request()))

        # Without 17B output proof -> zero I/O
        dev_unproven = FakeHidDevice([bytes(frame)])
        fake_hid_unproven = types.SimpleNamespace(device=lambda: dev_unproven)
        with patch.object(pulsar, "hid", fake_hid_unproven), \
                patch.object(pulsar, "hidlist", fake_hidlist), \
                patch.object(pulsar, "output_length", lambda _p: None), \
                patch("hid_guard.open_device", lambda _name, allowed_paths=(): dev_unproven):
            statuses = pulsar.PulsarProvider().poll()
        self.assertEqual(statuses, [])
        self.assertEqual(dev_unproven.writes, [])


if __name__ == "__main__":
    unittest.main()

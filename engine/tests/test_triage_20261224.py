"""Offline topology gates for the 2026-12-24 triage (#3894, #4000); no real hardware."""
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import MagicMock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import battery_hid
import topology


def descriptor(page, usage):
    """One unnumbered 32-byte input and output report, 33 bytes in Windows terms."""
    return bytes((0x06, page & 0xFF, page >> 8, 0x09, usage, 0xA1, 0x01, 0x15, 0x00, 0x26, 0xFF, 0x00,
                  0x75, 0x08, 0x95, 0x20, 0x09, 0x62, 0x81, 0x02, 0x09, 0x63, 0x91, 0x02, 0xC0))


def discover(pid, page, usage, product, interface, length=33):
    kernel, hid = MagicMock(), MagicMock()
    kernel.CreateFileW.return_value = 1

    def attributes(_handle, pointer):
        pointer._obj.vendor, pointer._obj.product = 0x0C45, pid
        return 1

    def capabilities(_data, pointer):
        caps = pointer._obj
        caps.page, caps.usage, caps.input, caps.output = page, usage, length, length
        return 0x00110000

    def name(_handle, buffer, _size):
        buffer.value = product
        return 1

    hid.HidD_GetAttributes.side_effect = attributes
    hid.HidD_GetPreparsedData.return_value = 1
    hid.HidP_GetCaps.side_effect = capabilities
    hid.HidD_GetProductString.side_effect = name
    dlls = {"kernel32": kernel, "hid": hid}
    unproven = {"input_report_sizes": None, "output_report_sizes": None}
    path = rf"\\?\hid#vid_0c45&pid_{pid:04x}&mi_{interface:02x}#fixture"
    with patch.object(topology, "os", SimpleNamespace(name="nt")), \
         patch.object(topology.c, "WinDLL", side_effect=lambda key, **_: dlls[key], create=True), \
         patch.object(topology, "usb_parent", return_value=rf"pnp:usb\vid_0c45&pid_{pid:04x}\fixture"), \
         patch.object(topology, "_descriptor_cache", {}), patch.object(topology, "_descriptor_paths", None), \
         patch.object(battery_hid, "battery_caps", side_effect=lambda *_: dict(unproven)), \
         patch.object(topology, "_read_report_descriptor", return_value=(descriptor(page, usage), None)):
        rows = topology.discover([path])
    return rows[0].get("input_report_sizes") if rows else None


class TopologyGateTests(unittest.TestCase):
    def test_issue3894_mini60he_max_descriptor_proof_covers_mi02_and_mi03(self):
        for product, interface, proven in (
            ("MINI60HE MAX Dongle", 2, True), ("MINI60HE MAX Dongle", 3, True),
            ("MINI60HE MAX Dongle", 4, False),
            ("T87Ultra-2.4G", 3, True), ("T87Ultra-2.4G", 2, False),
            ("AULA NOVA98 Dongle", 3, True), ("AULA NOVA98 Dongle", 2, False),
        ):
            with self.subTest(product=product, interface=interface):
                sizes = discover(0xFEFC, 0xFF80, 0x01, product, interface)
                self.assertEqual(sizes == {"0": 33}, proven)

    def test_issue4000_langtu_t87_descriptor_proof_is_exact(self):
        for product, interface, length, proven in (
            ("Langtu T87-2.4G", 3, 33, True), ("Langtu T87-2.4G", 4, 33, False),
            ("Langtu T88-2.4G", 3, 33, False),
        ):
            with self.subTest(product=product, interface=interface):
                sizes = discover(0xFEFE, 0xFF60, 0x61, product, interface, length)
                self.assertEqual(sizes == {"0": 33}, proven)


if __name__ == "__main__":
    unittest.main()

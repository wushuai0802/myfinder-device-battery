"""Keychron M6 / Link-KM: status over a proven output report only. Also the web configurator map."""
import sys
import unittest
from pathlib import Path
from unittest.mock import patch
from urllib.parse import urlsplit

ROOT = Path(__file__).resolve().parents[1]
for entry in (str(ROOT), str(ROOT / "tests")):
    if entry not in sys.path:
        sys.path.insert(0, entry)

import _hidstub  # noqa: E402, F401
import catalog  # noqa: E402
from providers import keychron  # noqa: E402


def collection(pid, **over):
    info = dict(vendor_id=0x3434, product_id=pid, usage_page=0xFFC1, usage=0x0001, interface_number=4,
                path=b"keychron", input_report_length=64, output_report_length=64,
                input_report_sizes={"180": 64}, output_report_sizes={"179": 64})
    info.update(over)
    return info


class FakeDevice:
    def __init__(self):
        self.outputs, self.features = [], []

    def open_path(self, _path):
        pass

    def set_nonblocking(self, _value):
        pass

    def write(self, data):
        self.outputs.append(bytes(data))
        return len(data)

    def send_feature_report(self, data):
        self.features.append(bytes(data))
        return len(data)

    def read(self, *_args):
        return [0xB4, 0x06] + [0] * 18 + [0x80 | 61] + [0] * 43

    def close(self):
        pass


class KeychronOutputOnlyTests(unittest.TestCase):
    def _poll(self, info):
        device = FakeDevice()
        with patch.object(keychron.hid, "device", lambda: device), \
                patch.object(keychron.hidlist, "enumerate", lambda *_a: [info]):
            return keychron.KeychronProvider().poll(), device

    def test_proven_collection_is_read_with_the_status_output_report(self):
        for pid in (0xD060, 0xD029):
            with self.subTest(pid=hex(pid)):
                cards, device = self._poll(collection(pid))
                self.assertEqual([(c.level, c.charging) for c in cards], [(61, True)])
                self.assertEqual({frame[:2] for frame in device.outputs}, {b"\xB3\x06"})
                self.assertEqual(device.features, [])

    def test_unproven_or_other_collections_get_nothing(self):
        for pid in (0xD060, 0xD029):
            for over in ({"output_report_sizes": None}, {"input_report_sizes": {}}, {"input_report_length": 65},
                         {"usage_page": 0x0001, "usage": 0x0002}, {"usage_page": 0xFF60, "usage": 0x0061}):
                with self.subTest(pid=hex(pid), over=over):
                    _, device = self._poll(collection(pid, **over))
                    self.assertEqual((device.outputs, device.features), ([], []))


class WebDriverMapTests(unittest.TestCase):
    def test_portals_are_plain_https_on_known_hosts(self):
        for vendor_id, rows in catalog.WEB_DRIVER_MAP.items():
            seen = [pid for pids, _ in rows for pid in pids]
            self.assertEqual(len(seen), len(set(seen)), hex(vendor_id))
            for _, (url, label) in rows:
                parts = urlsplit(url)
                self.assertEqual((parts.scheme, parts.path, parts.query), ("https", "/", ""))
                self.assertIn(parts.netloc, ("control.openmouse.app", "launcher.keychron.com"))
                self.assertTrue(label)

    def test_only_listed_products_get_a_portal(self):
        self.assertEqual(catalog.web_driver_for(0x1532, 0x00E6), ("https://control.openmouse.app/", "OpenMouse"))
        self.assertEqual(catalog.web_driver_for(0x3434, 0xD060)[1], "Keychron Launcher")
        for unknown in ((0x1532, 0xFFFF), (0x093A, 0xEB02), (None, None)):
            self.assertIsNone(catalog.web_driver_for(*unknown))


if __name__ == "__main__":
    unittest.main()

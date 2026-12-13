"""Tests for 2026-12-13 midday device adaptations (#2898, #2894, #2895)."""
from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest.mock import Mock, patch

ENGINE = Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import _hidstub  # noqa: E402, F401
import battery_hid  # noqa: E402
import catalog  # noqa: E402
import families  # noqa: E402
import known_ids  # noqa: E402
import server  # noqa: E402
from providers import aula_keyboard as AK  # noqa: E402
from providers import families as families_provider  # noqa: E402


class _FakeRongyuanDevice:
    def __init__(self, reply):
        self._reply = list(reply)
        self.feature_sets = []

    def open_path(self, _path):
        pass

    def send_feature_report(self, data):
        self.feature_sets.append(bytes(data))
        return len(data)

    def get_feature_report(self, _report_id, _length):
        return list(self._reply)

    def close(self):
        pass


class TestTriage20261213MiddayDevices(unittest.TestCase):
    def test_rongyuan_3151_502d_and_brimdeck_additions(self):
        ry = families.load()["rongyuan"]
        expected = [
            (0x3151, 0x502D, "MonsGeek Keyboard"),
            (0x3151, 0x5072, "2.4G Receiver"),
            (0x374A, 0xA355, "2.4G Receiver"),
            (0x374A, 0xA364, "2.4G Receiver"),
            (0x38EE, 0x0039, "2.4G Receiver"),
            (0x145F, 0x03B5, "2.4G Receiver"),
            (0x145F, 0x03B6, "2.4G Receiver"),
            (0x14A5, 0xC045, "2.4G Receiver"),
            (0x046A, 0x012F, "2.4G Receiver"),
        ]
        reply = list(bytes.fromhex("00 01 4A 00 00 01 01 01 00 00").ljust(65, b"\0"))
        for vid, pid, prod in expected:
            with self.subTest(vid=hex(vid), pid=hex(pid)):
                row = dict(
                    vendor_id=vid, product_id=pid, product_string=prod,
                    interface_number=2, usage_page=0xFFFF, usage=0x0002,
                    path=f"ry-{vid:04x}-{pid:04x}".encode(),
                    physical_id=f"pnp:usb\\vid_{vid:04x}&pid_{pid:04x}\\rx",
                    feature_report_length=65, feature_report_sizes={"0": 65},
                )
                self.assertIsNotNone(ry.device_for(vid, pid, prod))
                fake = _FakeRongyuanDevice(reply)
                prov = families_provider.FamiliesProvider(running=lambda _names: False)
                with patch.object(families_provider.hidlist, "enumerate",
                                  side_effect=lambda qvid=0, r=row: [r] if qvid == r["vendor_id"] else []), \
                     patch.object(families_provider.hid, "device", return_value=fake), \
                     patch.object(families, "active", return_value=[ry]):
                    statuses = prov.poll()
                self.assertEqual(len(statuses), 1)
                self.assertEqual((statuses[0].level, statuses[0].kind), (74, "keyboard"))
                self.assertTrue(fake.feature_sets and fake.feature_sets[0][:2] == bytes([0x00, 0xF7]))

    def _infi100_entries(self, *, with_mi4=True, mi4_len=65, page=0xFF60, usage=0x0061,
                         prod="2.4G Wireless Keyboard", physical=r"pnp:usb\vid_05ac&pid_024f\infi100"):
        mi3 = {
            "vendor_id": 0x05AC, "product_id": 0x024F, "product_string": prod,
            "interface_number": 3, "usage_page": page, "usage": usage,
            "path": b"infi100-mi3", "physical_id": physical,
            "input_report_length": 33, "output_report_length": 33,
            "input_report_sizes": {"0": 33}, "output_report_sizes": {"0": 33},
        }
        if not with_mi4:
            return [mi3]
        mi4 = {
            "vendor_id": 0x05AC, "product_id": 0x024F, "product_string": prod,
            "interface_number": 4, "usage_page": page, "usage": usage,
            "path": b"infi100-mi4", "physical_id": physical,
            "input_report_length": mi4_len, "output_report_length": mi4_len,
        }
        return [mi3, mi4]

    def test_infi100_05ac_024f_reads_via_2001_and_aa1018_fallback(self):
        entries = self._infi100_entries(with_mi4=True)
        self.assertTrue(AK.is_candidate_info(entries[0]))

        # Case 1: primary 20 01 reply (64% -> 0x40, checksum over first 31 bytes)
        reply_2001 = [0x20, 0x01, 0x00, 64] + [0] * 27
        reply_2001.append(sum(reply_2001) & 0xFF)
        sent_2001 = []

        class _Dev2001:
            def open_path(self, p):
                self.path = p

            def set_nonblocking(self, _):
                pass

            def write(self, data):
                sent_2001.append((self.path, list(data)))
                return len(data)

            def read(self, _n, _t=None):
                return reply_2001

            def close(self):
                pass

        prov = AK.AulaKeyboardProvider()
        with patch.object(AK.hidlist, "enumerate", side_effect=lambda vid=0: entries if vid == 0x05AC else []), \
             patch.object(battery_hid.hidlist, "enumerate", side_effect=lambda vid=0: entries if vid == 0x05AC else []), \
             patch.object(battery_hid.hid, "device", _Dev2001):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level), ("2.4G 无线键盘（05AC:024F）", 64))
        self.assertTrue(all(p == b"infi100-mi3" for p, _ in sent_2001))

        # Case 2: 20 01 rejected/empty -> read-only AA 10 18 00 fallback returns 73%
        reply_aa = [0x55, 0x10, 0x18, 0x00] + [0] * 21 + [73] + [0] * 6
        sent_aa = []

        class _DevAA:
            def open_path(self, _p):
                pass

            def set_nonblocking(self, _):
                pass

            def write(self, data):
                sent_aa.append(list(data[:5]))
                return len(data)

            def read(self, _n, _t=None):
                if sent_aa and sent_aa[-1][:4] == [0x00, 0xAA, 0x10, 0x18]:
                    return reply_aa
                return []

            def close(self):
                pass

        prov2 = AK.AulaKeyboardProvider()
        with patch.object(AK.hidlist, "enumerate", side_effect=lambda vid=0: entries if vid == 0x05AC else []), \
             patch.object(battery_hid.hidlist, "enumerate", side_effect=lambda vid=0: entries if vid == 0x05AC else []), \
             patch.object(battery_hid.hid, "device", _DevAA):
            statuses2 = prov2.poll()
        self.assertEqual(len(statuses2), 1)
        self.assertEqual(statuses2[0].level, 73)
        self.assertEqual(sent_aa, [[0x00, 0x20, 0x01, 0x00, 0x00], [0x00, 0xAA, 0x10, 0x18, 0x00]])

    def test_generic_05ac_without_mi4_65b_or_infi75_fails_closed_zero_writes(self):
        cases = [
            ("single-mi3-no-mi4", self._infi100_entries(with_mi4=False)),
            ("wrong-mi4-len", self._infi100_entries(with_mi4=True, mi4_len=33)),
            ("infi75-ffb5-8b", [
                {"vendor_id": 0x05AC, "product_id": 0x024F, "product_string": "2.4G Wireless Keyboard",
                 "interface_number": 2, "usage_page": 0xFFB5, "usage": 0x0001,
                 "path": b"infi75-ffb5", "physical_id": r"pnp:usb\vid_05ac&pid_024f\infi75",
                 "input_report_length": 8, "output_report_length": 8,
                 "input_report_sizes": {"0": 8}, "output_report_sizes": {"0": 8}}
            ]),
        ]
        for label, inv in cases:
            with self.subTest(label=label):
                dev_factory = Mock(side_effect=AssertionError("unproven 05AC:024F must never open HID"))
                prov = AK.AulaKeyboardProvider()
                with patch.object(AK.hidlist, "enumerate", side_effect=lambda vid=0: inv if vid == 0x05AC else []), \
                     patch.object(battery_hid.hidlist, "enumerate", side_effect=lambda vid=0: inv if vid == 0x05AC else []), \
                     patch.object(battery_hid.hid, "device", dev_factory):
                    self.assertEqual(prov.poll(), [])
                dev_factory.assert_not_called()

    def test_known_ids_server_and_catalog_integrity(self):
        self.assertIn(0x37B0, server.PROVIDER_VIDS["lamzu"])
        self.assertEqual(server.DPI_PROVIDERS["lamzu"], (0x373E,))
        idx = known_ids.build_index()
        rows = {(d["provider"], d["vendorId"], d["productId"]): d for d in idx["devices"]}
        self.assertEqual(rows[("lamzu", 0x373E, 0x001E)]["name"], "LAMZU Maya X")
        self.assertEqual(rows[("lamzu", 0x37B0, 0x0015)]["name"], "LAMZU Maya")
        self.assertEqual(rows[("families", 0x3151, 0x502D)]["kind"], "keyboard")
        self.assertNotIn(("lamzu", 0x37B0, 0x0002), rows)
        self.assertEqual(catalog.validate_catalog()["errors"], [])
        topo_src = (ENGINE / "topology.py").read_text(encoding="utf-8")
        self.assertIn('"2.4G Wireless Keyboard"', topo_src)


if __name__ == "__main__":
    unittest.main()

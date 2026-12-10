"""Offline regression tests for 2026-12-10 Triage Wave 2:
- #2576 MCHOSE AX5 2.4G (2023:F024): Grade C battery-only in providers/mchose.py
  - device_key isolates 2023:F024 as "mchose:2023:f024" while legacy 2023:F013..F019 stay "mchose:2023"
  - _a5_dpi_eligible stays False for 2023:F024 (no speculative DPI reads/writes)
  - #2576 live descriptor opens only 0xFFFF collections (never 0xFFA0), falls back past MI_01 col05 to MI_02
- #2571 XIBERIA K01S (10D6:4801): xiberia_actions_4801 origin includes #2557 and stays isolated from Baseus AeQur G10
"""
from __future__ import annotations

import json
import pathlib
import sys
import types
import unittest
from unittest.mock import patch

ENGINE = pathlib.Path(__file__).resolve().parents[1]
TESTS = pathlib.Path(__file__).resolve().parent
for p in (str(TESTS), str(ENGINE)):
    if p not in sys.path:
        sys.path.insert(0, p)

import _hidstub  # noqa: F401
import families
import known_ids
from providers import mchose as M


class _FakeMchoseBus:
    """Fake HID bus routing open_path calls to per-interface handlers."""

    def __init__(self, handlers):
        # path -> callable(req) -> list[int] | None (raise OSError if configured)
        self.handlers = dict(handlers)
        self.opened = []
        self.sent = []
        self.closed = 0

    def device_class(self):
        bus = self

        class FakeDevice:
            def __init__(self):
                self._path = None

            def open_path(self, path):
                if path not in bus.handlers:
                    raise OSError(f"unexpected open_path: {path!r}")
                self._path = path
                bus.opened.append(path)

            def send_feature_report(self, data):
                req = list(data)
                bus.sent.append((self._path, req))
                handler = bus.handlers[self._path]
                if isinstance(handler, BaseException):
                    raise handler
                return len(req)

            def get_feature_report(self, report_id, length):
                handler = bus.handlers[self._path]
                if callable(handler):
                    return list(handler(report_id, length))
                return [0x00] * length

            def close(self):
                bus.closed += 1

        return FakeDevice


def _ax5_ifaces(pid=0xF024, product_string="MCHOSE AX5 2.4G"):
    """Exact #2576 interface shape: MI_01 FFA0:0001, MI_01 FFFF:0001, MI_02 FFFF:0000."""
    phys = rf"pnp:usb\vid_2023&pid_{pid:04x}\5&ax5_unit1"
    return [
        {
            "vendor_id": M.A5_VID,
            "product_id": pid,
            "interface_number": 1,
            "usage_page": 0xFFA0,
            "usage": 0x0001,
            "product_string": product_string,
            "physical_id": phys,
            "path": rb"\\?\hid#vid_2023&pid_f024&mi_01&col04#8&ax5_ffa0",
            "input_report_length": 9,
            "output_report_length": 9,
            "feature_report_length": 0,
        },
        {
            "vendor_id": M.A5_VID,
            "product_id": pid,
            "interface_number": 1,
            "usage_page": 0xFFFF,
            "usage": 0x0001,
            "product_string": product_string,
            "physical_id": phys,
            "path": rb"\\?\hid#vid_2023&pid_f024&mi_01&col05#8&ax5_ffff",
            "input_report_length": 9,
            "output_report_length": 9,
            "feature_report_length": 0,
        },
        {
            "vendor_id": M.A5_VID,
            "product_id": pid,
            "interface_number": 2,
            "usage_page": 0xFFFF,
            "usage": 0x0000,
            "product_string": product_string,
            "physical_id": phys,
            "path": rb"\\?\hid#vid_2023&pid_f024&mi_02#8&ax5_mi02",
            "input_report_length": 65,
            "output_report_length": 65,
            "feature_report_length": 65,
        },
    ]


class Triage20261210Wave2Tests(unittest.TestCase):
    def test_mchose_ax5_catalog_and_key_isolation(self):
        self.assertEqual(M.A5_PIDS.get(0xF024), "MCHOSE AX5 (2.4G receiver)")
        self.assertEqual(M.device_key(0x2023, 0xF024), "mchose:2023:f024")
        self.assertEqual(M.device_key(0x2023, 0xF013), "mchose:2023")

        index = known_ids.build_index()
        self.assertNotIn("mchose", index["unparsed"])
        entries = {(r["provider"], r["vendorId"], r["productId"]) for r in index["devices"]}
        self.assertIn(("mchose", 0x2023, 0xF024), entries)

    def test_mchose_ax5_dpi_gated_off_while_legacy_a5_stays_eligible(self):
        base = {
            "vendor_id": M.A5_VID,
            "usage_page": M.A5_USAGE_PAGE,
            "physical_id": r"pnp:usb\vid_2023&pid_test\5&unit1",
            "feature_report_length": 65,
            "path": rb"\\?\hid#vid_2023&mi_02#8&unit1",
        }
        self.assertFalse(M._a5_dpi_eligible(dict(base, product_id=0xF024)))
        self.assertTrue(M._a5_dpi_eligible(dict(base, product_id=0xF013)))

    def test_mchose_ax5_poll_descriptor_fallback_and_no_ffa0_or_dpi_writes(self):
        ifaces = _ax5_ifaces(0xF024, "MCHOSE AX5 2.4G")
        path_ffa0 = ifaces[0]["path"]
        path_col05 = ifaces[1]["path"]
        path_mi02 = ifaces[2]["path"]
        reply = [0x00, 0xA1, 0x00, 0x00, 0x00, M.A5_PAGE, M.A5_CMD_BATTERY, 1, 74] + [0x00] * 56

        for col05_mode, col05_handler in (
            ("oserror", OSError("feature report unsupported on col05")),
            ("silent_zero", lambda _rid, length: [0x00] * length),
        ):
            with self.subTest(col05_mode=col05_mode):
                bus = _FakeMchoseBus(
                    {
                        path_col05: col05_handler,
                        path_mi02: lambda _rid, _length: reply,
                    }
                )
                prov = M.MchoseProvider()
                self.assertTrue(prov._read_dpi_enabled)
                with patch.object(M, "hid", types.SimpleNamespace(device=bus.device_class())), \
                     patch.object(
                         M.hidlist,
                         "enumerate",
                         side_effect=lambda vid=None: ifaces if vid in (None, M.A5_VID) else [],
                     ), \
                     patch.object(M.time, "sleep"), \
                     patch.object(M.time, "time", side_effect=[100.0 + i * 0.01 for i in range(20)]):
                    out = prov.poll()

                self.assertEqual(len(out), 1)
                reading = out[0]
                self.assertEqual(reading.key, "mchose:2023:f024")
                self.assertEqual(reading.name, "MCHOSE AX5 2.4G")
                self.assertEqual(reading.kind, "mouse")
                self.assertEqual(reading.level, 74)
                self.assertTrue(reading.charging)
                self.assertIsNone(reading.dpi)
                self.assertIsNone(reading.dpi_target)
                self.assertNotIn(path_ffa0, bus.opened)
                self.assertIn(path_mi02, bus.opened)
                mi02_writes = [req for p, req in bus.sent if p == path_mi02]
                self.assertEqual(mi02_writes, [M.make_a5_request()])

    def test_mchose_unlisted_2023_pid_stays_untouched(self):
        unlisted = [
            {
                "vendor_id": M.A5_VID,
                "product_id": 0xF099,
                "interface_number": 2,
                "usage_page": 0xFFFF,
                "usage": 0x0000,
                "product_string": "MCHOSE Future Mouse",
                "physical_id": r"pnp:usb\vid_2023&pid_f099\5&unit1",
                "path": rb"\\?\hid#vid_2023&pid_f099&mi_02#8&unit1",
                "feature_report_length": 65,
            }
        ]
        bus = _FakeMchoseBus({})
        prov = M.MchoseProvider()
        with patch.object(M, "hid", types.SimpleNamespace(device=bus.device_class())), \
             patch.object(
                 M.hidlist,
                 "enumerate",
                 side_effect=lambda vid=None: unlisted if vid in (None, M.A5_VID) else [],
             ):
            out = prov.poll()
        self.assertEqual(out, [])
        self.assertEqual(bus.opened, [])
        self.assertEqual(bus.sent, [])

    def test_xiberia_actions_4801_k01s_vs_baseus_negative_assertion(self):
        spec_path = ENGINE / "families" / "builtin" / "xiberia_actions_4801.json"
        spec_raw = json.loads(spec_path.read_text(encoding="utf-8"))
        self.assertIn("#2557", spec_raw.get("source", {}).get("origin", ""))

        loaded = families.load()
        xib = loaded["xiberia_actions_4801"]
        k01s = xib.device_for(0x10D6, 0x4801, "K01S")
        self.assertIsNotNone(k01s)
        self.assertEqual(k01s.name, "XIBERIA K01S")
        self.assertIsNone(xib.device_for(0x10D6, 0x4801, "Baseus AeQur G10"))
        self.assertIn(("xiberia_actions_4801", 0x10D6, 0x4801), families._RECEIVER_PARENTS)


if __name__ == "__main__":
    unittest.main()

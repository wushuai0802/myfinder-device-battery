"""WP-03 regressions: exact static-100% guards (#4030) without touching shared receivers."""
from __future__ import annotations

import pathlib
import sys
import unittest
from unittest import mock

ENGINE = pathlib.Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ENGINE))
sys.path.insert(0, str(ENGINE / "tests"))

import _hidstub  # noqa: E402, F401
from providers import mchose  # noqa: E402
from test_devices_beta10_night import _FakeHidDev  # noqa: E402


def g7_row(product, *, sizes=("0", 65), path=b"\\\\?\\hid#vid_a8a5&pid_2255&mi_02#unit"):
    report_id, length = sizes
    return {
        "vendor_id": 0xA8A5, "product_id": 0x2255, "product_string": product,
        "usage_page": 0xFF01, "usage": 0x0010, "path": path,
        "input_report_length": length, "output_report_length": length,
        "input_report_sizes": {report_id: length}, "output_report_sizes": {report_id: length},
    }


AA30_46 = bytes([0xAA, 0x30, 0xA5, 0x0B, 0x0A, 0x01, 0x01, 0x01, 46, 0]).ljust(64, b"\x00")


class MlMx301StaticFullTests(unittest.TestCase):
    def _poll(self, rows, fake):
        prov = mchose.MchoseProvider(running=lambda *_: False)
        with mock.patch.object(mchose.hidlist, "enumerate", return_value=rows), \
                mock.patch.object(mchose.hid, "device", return_value=fake) as factory, \
                mock.patch.object(mchose.time, "sleep", return_value=None):
            out = prov.poll()
        return out, prov, factory

    def test_4030_ml_mx301_is_never_opened_or_written(self):
        # #4030 diagnostic: MI_02 FF01:0010 i/o:00=65 (unnumbered), "ML MX301_2.4G".
        for product in ("ML MX301_2.4G", " ml mx301_2.4g "):
            with self.subTest(product=product):
                fake = _FakeHidDev(reads=[bytes(AA30_46[:8]) + bytes([100, 0]) + bytes(54)])
                out, prov, factory = self._poll([g7_row(product)], fake)
                self.assertEqual(out, [])
                self.assertEqual(fake.writes, [])
                factory.assert_not_called()
                self.assertTrue(any("static 100%" in line and "#4030" in line for line in prov.diagnostics()))

    def test_generic_receiver_names_and_g7_keep_the_aa30_path(self):
        # Never a blanket ProductString block: shared YJX-CHIP receivers still poll.
        for product in ("MCHOSE G7", "2.4G Wireless Receiver", "ML MX301", "ML MX301_2.4G Pro"):
            with self.subTest(product=product):
                fake = _FakeHidDev(reads=[AA30_46])
                out, _, _ = self._poll([g7_row(product)], fake)
                self.assertEqual([(s.level, s.charging) for s in out], [(46, False)])
                self.assertEqual(fake.writes, [mchose.G7_REQUEST])

    def test_static_full_set_is_exact_and_disjoint_from_freq_sets(self):
        self.assertEqual(mchose.G7_STATIC_FULL_PRODUCTS, frozenset({"ml mx301_2.4g"}))
        self.assertFalse(mchose.G7_STATIC_FULL_PRODUCTS & mchose.EWEADN_FREQ_A_PRODUCTS)
        self.assertFalse(mchose.G7_STATIC_FULL_PRODUCTS & mchose.EWEADN_FREQ_C_PRODUCTS)
        self.assertNotIn("2.4g wireless receiver", mchose.G7_STATIC_FULL_PRODUCTS)


if __name__ == "__main__":
    unittest.main()

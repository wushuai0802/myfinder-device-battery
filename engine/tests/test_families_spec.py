"""Regression tests for strict declarative family spec validation."""
import copy
import json
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import families
from families import spec

XIBERIA = json.loads((Path(families.__file__).with_name("builtin") / "xiberia.json").read_text(encoding="utf-8"))


class FamiliesSpecHardeningTests(unittest.TestCase):
    def _parse(self, mutate):
        doc = copy.deepcopy(XIBERIA)
        mutate(doc)
        return spec.parse_family(doc)

    def _reject(self, mutate):
        with self.assertRaises(spec.SpecError):
            self._parse(mutate)

    def test_rejects_signed_prefixed_and_whitespace_hex(self):
        for bad_word in ("-001", "+001", "0x01", " 001", "001 "):
            with self.subTest(bad_word=bad_word):
                self._reject(lambda d, v=bad_word: d["devices"][0].update(vendorId=v))
        for bad_byte in ("-1", "+1", " 1", "1 ", "0x"):
            with self.subTest(bad_byte=bad_byte):
                self._reject(lambda d, v=bad_byte: d["reports"]["input"].update(id=v))
                self._reject(lambda d, v=bad_byte: d["reads"][0].update(request=f"55 {v} 00 00"))

    def test_rejects_bool_for_schema_and_int_for_booleans(self):
        self._reject(lambda d: d.update(schema=True))
        self._reject(lambda d: d["reads"][0]["reply"].update(chargingAlways=1))
        self._reject(lambda d: d["reads"][0]["reply"].update(chargingAlways=0))
        self._reject(lambda d: d.update(preferProductName="yes"))
        self._reject(lambda d: d.update(preferProductName=1))
        parsed = self._parse(lambda d: d.update(preferProductName=True))
        self.assertTrue(parsed.prefer_product_name)

    def test_rejects_non_ascii_family_id_and_control_or_bidi_text(self):
        for bad_id in ("xiberia_α", "test²", "___", "BadId"):
            with self.subTest(bad_id=bad_id):
                self._reject(lambda d, v=bad_id: d.update(id=v))
        for bad_text in ("Xiberia\x00", "Xiberia\nLine", "Xiberia\x7f", "Xiberia\u202eSpoof", "Xiberia\u2066Iso"):
            with self.subTest(bad_text=bad_text):
                self._reject(lambda d, v=bad_text: d.update(name=v))

    def test_rejects_case_insensitive_duplicate_devices(self):
        def add_dup(doc):
            doc["devices"] = [
                {"vendorId": "36F9", "productId": "F099", "name": "Dev A", "productString": "Headset Pro"},
                {"vendorId": "36F9", "productId": "F099", "name": "Dev B", "productString": "headset pro"},
            ]
        self._reject(add_dup)

    def test_rejects_non_list_containers_and_out_of_bounds_spans(self):
        self._reject(lambda d: d.update(devices={"vendorId": "36F9"}))
        self._reject(lambda d: d.update(probeVendorIds="36F9"))
        self._reject(lambda d: d.update(collections="ff90"))
        self._reject(lambda d: d.update(standAsideFor="hub.exe"))
        self._reject(lambda d: d["reads"][0]["reply"].update(spans="invalid"))
        self._reject(lambda d: d["reads"][0]["reply"].update(
            spans=[{"at": 0, "count": 1, "min": "00", "max": "FF"}] * (spec.MAX_SPANS + 1)
        ))
        self._reject(lambda d: d["reads"][0]["reply"].update(
            spans=[{"at": spec.MAX_REPORT - 1, "count": 2, "min": "00", "max": "FF"}]
        ))

    def test_device_for_handles_non_string_product_string(self):
        family = spec.parse_family(XIBERIA)
        self.assertIsNone(family.device_for(0x36F9, 0xF016, 12345))
        self.assertIsNotNone(family.device_for(0x36F9, 0xF008, 12345))


if __name__ == "__main__":
    unittest.main()

"""Bootloader product IDs and port report lengths: anything unproven is refused before any I/O."""
import copy
import json
import sys
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

import families
from families import runner, spec

BUILTIN = Path(families.__file__).with_name("builtin")
XIBERIA = json.loads((BUILTIN / "xiberia.json").read_text(encoding="utf-8"))
VENDOR = int(XIBERIA["devices"][0]["vendorId"], 16)
PRODUCT = int(XIBERIA["devices"][0]["productId"], 16)
PAGE, USAGE = (int(XIBERIA["collections"][0][key], 16) for key in ("usagePage", "usage"))


class Untouchable:
    def __getattr__(self, name):
        raise AssertionError(f"device touched: {name}")


def parse(**changes):
    doc = copy.deepcopy(XIBERIA)
    lengths = changes.pop("lengths", None)
    doc.update(changes)
    if lengths:
        doc["collections"][0].update(lengths)
    return spec.parse_family(doc)


def port(**over):
    return {"vendor_id": VENDOR, "product_id": PRODUCT, "usage_page": PAGE, "usage": USAGE,
            "input_report_length": 64, "feature_report_length": 91, **over}


class ExcludedProductTests(unittest.TestCase):
    def test_a_bootloader_never_matches_even_for_a_probed_vendor(self):
        doc = {key: value for key, value in XIBERIA.items() if key != "devices"}
        doc.update(probeVendorIds=[XIBERIA["devices"][0]["vendorId"]], excludeProductIds=["B007"])
        try:
            family = spec.parse_family(copy.deepcopy(doc))
        except spec.SpecError as exc:
            self.fail(f"probe family with an exclusion was rejected: {exc}")
        self.assertIsNotNone(family.device_for(VENDOR, 0xB008, ""))
        self.assertIsNone(family.device_for(VENDOR, 0xB007, ""))

    def test_the_runner_refuses_an_excluded_product_on_a_matching_collection(self):
        family = parse(excludeProductIds=["B007"])
        self.assertIsNone(family.device_for(VENDOR, 0xB007, ""))
        for kwargs in ({"identity": (VENDOR, 0xB007)}, {"port": port(product_id=0xB007)},
                       {"identity": (VENDOR, PRODUCT), "port": port(product_id=0xB007)}):
            with self.subTest(kwargs=kwargs):
                outcome = runner.run(Untouchable(), family, family.reads[0], **kwargs)
                self.assertEqual(outcome.kind, "rejected")
                self.assertIn("bootloader", outcome.note)

    def test_the_schema_is_strict(self):
        for bad in ("B007", [0xB007], ["B07"], ["B007", "b007"], [XIBERIA["devices"][0]["productId"]],
                    [f"{n:04X}" for n in range(0x4000, 0x4041)]):
            with self.subTest(bad=str(bad)[:40]), self.assertRaises(spec.SpecError):
                parse(excludeProductIds=bad)


class PortLengthTests(unittest.TestCase):
    pinned = {"inputReportLength": 64, "featureReportLength": 91}

    def test_only_exact_integer_lengths_match(self):
        family = parse(lengths=self.pinned)
        self.assertTrue(family.port_matches(port()))
        self.assertIsNone(runner.port_refusal(family, port=port()))
        for over in ({"input_report_length": 65}, {"input_report_length": None}, {"input_report_length": 64.0},
                     {"input_report_length": True}, {"feature_report_length": 90},
                     {"feature_report_length": None}, {"usage": USAGE + 1}, {"usage_page": None}):
            with self.subTest(over=over):
                self.assertFalse(family.port_matches(port(**over)))
                outcome = runner.run(Untouchable(), family, family.reads[0], port=port(**over))
                self.assertEqual(outcome.kind, "rejected")
        self.assertFalse(family.port_matches(None))

    def test_missing_evidence_is_a_refusal(self):
        family = parse(lengths={"inputReportLength": 64})
        self.assertEqual(runner.run(Untouchable(), family, family.reads[0]).kind, "rejected")

    def test_dpi_reads_are_refused_too(self):
        dpi = {"exchanges": [{"name": "table", "transport": "output", "request": "55 70",
                              "reply": {"match": [{"at": 0, "eq": "55"}, {"at": 1, "eq": "70"}]}}],
               "stages": {"exchange": "table", "count": {"at": 2}, "first": 4, "stride": 2, "width": 2},
               "currentStage": {"exchange": "table", "at": 3}}
        family = parse(kind="mouse", dpi=dpi, lengths={"inputReportLength": 64}, excludeProductIds=["B007"])
        for bad in (None, port(input_report_length=65), port(product_id=0xB007)):
            with self.subTest(port=bad):
                self.assertIsNone(runner.run_dpi(Untouchable(), family, port=bad)[0])
        view, note = runner.run_dpi(Untouchable(), family)
        self.assertIsNone(view)
        self.assertIn("not proven", note)

    def test_the_schema_is_strict(self):
        for lengths in ({"inputReportLength": 1}, {"inputReportLength": True}, {"featureReportLength": "64"},
                        {"featureReportLength": spec.MAX_REPORT + 1}, {"outputReportLength": 64}):
            with self.subTest(lengths=lengths), self.assertRaises(spec.SpecError):
                parse(lengths=lengths)

    def test_builtin_families_pin_nothing_and_still_match_their_own_collections(self):
        for family in families.load().values():
            with self.subTest(family=family.id):
                self.assertFalse(family.pins_ports)
                for page, usage in family.collections:
                    self.assertTrue(family.port_matches({"usage_page": page, "usage": usage}))
                    self.assertIsNone(runner.port_refusal(family))


class NinjutsoSoraV3NameTests(unittest.TestCase):
    def test_only_the_exact_product_name_matches_093a_eb02(self):
        family = families.load()["ninjutso_sora_v3"]
        for name in ("Ninjutso Sora V3", "ninjutso sora v3", " Ninjutso Sora V3 ",
                     "ã9ã9ã9ã9ã9ã9ã9ã9Ninjutso Sora V3"):
            self.assertIsNotNone(family.device_for(0x093A, 0xEB02, name), name)
        from families.spec import strip_corrupted_product_prefix
        self.assertEqual(strip_corrupted_product_prefix("ã9ã9ã9ã9ã9ã9ã9ã9Ninjutso Sora V3"), "Ninjutso Sora V3")
        self.assertEqual(strip_corrupted_product_prefix("哈哈哈哈键盘"), "哈哈哈哈键盘")
        for name in ("", None, "2.4G Wireless Mouse", "Ninjutso Sora V2", "Ninjutso Sora V3 Pro", "Sora V3"):
            self.assertIsNone(family.device_for(0x093A, 0xEB02, name), name)
        self.assertIsNone(family.device_for(0x093A, 0x522C, "Ninjutso Sora V3"))


if __name__ == "__main__":
    unittest.main()

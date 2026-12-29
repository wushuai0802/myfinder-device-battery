"""The exact JSON documents exercised by DevicePackTests.cs; no hardware."""
import json
from pathlib import Path
import re
import sys
import unicodedata
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "engine"))
from device_pack import parse_pack

# The shared corpus expects Unicode 16.0.0 printable semantics (U+1FAE9, U+0897).
FIXTURE_UNICODE_VERSION = (16, 0)


def _host_unicode_version():
    return tuple(int(part) for part in unicodedata.unidata_version.split(".")[:2])


def _csharp_unicode_contract():
    source = (ROOT / "scripts/src/Devices/DevicePackUnicode.cs").read_text(encoding="utf-8")
    version = re.search(r'Version\s*=\s*"([0-9.]+)"', source)
    table = source.split("Ranges={", 1)[1].split("};", 1)[0]
    values = [int(value, 16) for value in re.findall(r"0x[0-9A-F]+", table)]
    return (version[1] if version else None), list(zip(values[::2], values[1::2]))


def _printable_per_table(ranges, code):
    low, high = 0, len(ranges) - 1
    while low <= high:
        middle = (low + high) // 2
        start, end = ranges[middle]
        if code < start:
            high = middle - 1
        elif code > end:
            low = middle + 1
        else:
            return True
    return False


class DevicePackContractTests(unittest.TestCase):
    def test_shared_schema_documents(self):
        corpus = json.loads((ROOT / "tests/fixtures/device-pack-contract.json").read_text(encoding="utf-8"))
        self.assertEqual(corpus["schema"], "engine/device_pack_schema.json")
        for case in corpus["cases"]:
            with self.subTest(case=case["name"]):
                # parse_pack uses the host Python's str.isprintable(); the unicode_16
                # document needs a Unicode 16 database (bundled runtime is Python 3.14).
                if case["name"] == "unicode_16" and _host_unicode_version() < FIXTURE_UNICODE_VERSION:
                    self.skipTest("host Python %d.%d uses Unicode %s (< 16.0.0)"
                                  % (sys.version_info[0], sys.version_info[1], unicodedata.unidata_version))
                result = parse_pack(case["json"].encode("utf-8"))
                self.assertEqual(result.loaded, case["loaded"], result.rejected)

    def test_csharp_unicode_table_matches_runtime(self):
        pinned, ranges = _csharp_unicode_contract()
        if pinned != unicodedata.unidata_version:
            self.skipTest("DevicePackUnicode.cs pins Unicode %s; host Python %d.%d uses %s"
                          % (pinned, sys.version_info[0], sys.version_info[1], unicodedata.unidata_version))
        iterator = iter(ranges)
        low, high = next(iterator)
        for code in range(0x110000):
            while code > high:
                low, high = next(iterator, (0x110000, 0x110000))
            self.assertEqual(low <= code <= high, chr(code).isprintable(), hex(code))

    def test_csharp_unicode_table_matches_fixture_samples(self):
        """Host-independent coverage of the pinned table against the shared corpus."""
        pinned, ranges = _csharp_unicode_contract()
        self.assertEqual(pinned, "%d.%d.0" % FIXTURE_UNICODE_VERSION)
        corpus = json.loads((ROOT / "tests/fixtures/device-pack-contract.json").read_text(encoding="utf-8"))
        by_name = {case["name"]: case for case in corpus["cases"]}
        for name in ("unicode_14", "unicode_16"):
            case = by_name[name]
            self.assertTrue(case["loaded"], name)
            sample = json.loads(case["json"])["entries"][0]["name"]
            self.assertTrue(all(_printable_per_table(ranges, ord(ch)) for ch in sample), name)
        for name in ("entries_0_name_3", "entries_0_name_4", "entries_0_name_5", "entries_0_name_7"):
            case = by_name[name]
            self.assertFalse(case["loaded"], name)
            sample = json.loads(case["json"])["entries"][0]["name"]
            self.assertFalse(any(_printable_per_table(ranges, ord(ch)) for ch in sample), name)
        for code in (0x00, 0x1F, 0x7F, 0x9F):
            self.assertFalse(_printable_per_table(ranges, code), hex(code))
        self.assertTrue(_printable_per_table(ranges, 0x20))
        self.assertFalse(_printable_per_table(ranges, 0xA0))
        self.assertFalse(_printable_per_table(ranges, 0xE000))

    def test_csharp_profile_revisions_match_engine(self):
        from providers.profiles import profiles
        source = (ROOT / "scripts/src/Devices/DevicePackValidation.cs").read_text(encoding="utf-8")
        names = set(re.findall(r'"([a-z0-9-]+)"', source.split("RazerProfiles=", 1)[1].split(";", 1)[0]))
        self.assertEqual({(p.provider, p.name, p.revision) for p in profiles()}, {("razer", name, 1) for name in names})
        for profile in profiles():
            self.assertEqual(profile.match_fields, {"vendorId", "productId", "interfaceNumber", "usagePage", "usage"})

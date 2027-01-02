"""Publication rejects rows the runtime would safely ignore."""
import copy
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("publish_validation", ROOT / "scripts/validate_device_pack.py")
publish = importlib.util.module_from_spec(spec)
spec.loader.exec_module(publish)


class PublishValidationTests(unittest.TestCase):
    def validate(self, data):
        with tempfile.TemporaryDirectory() as work:
            path = Path(work) / "source.json"
            path.write_text(json.dumps(data), encoding="utf-8")
            return publish.build(path, 2026110401)

    def test_empty_and_registered_profile(self):
        # A valid empty pack (0 accepted, 0 rejected) is publishable: it revokes earlier rows.
        empty = publish.parse_pack(self.validate({"entries": [], "disabled": []}))
        self.assertTrue(empty.loaded)
        self.assertEqual((empty.diagnostic()["accepted"], empty.rejected), (0, ()))
        self.validate(self.source())

    def test_empty_loader_v2_with_families(self):
        raw = self.validate({"entries": [], "disabled": [], "families": []})
        pack = publish.parse_pack(raw)
        self.assertTrue(pack.loaded)
        self.assertEqual(pack.loader, 2)
        self.assertEqual((pack.diagnostic()["accepted"], pack.rejected), (0, ()))

    def test_repo_source_contains_raigor_32c2_0018(self):
        raw = publish.build(ROOT / "devices/pack/source.json", 2027010202)
        pack = publish.parse_pack(raw)
        self.assertTrue(pack.loaded)
        self.assertEqual(pack.loader, 2)
        self.assertEqual(pack.rejected, ())
        expected = {
            "raigor_1ea7": {
                (0x32C2, 0x0018),
                (0x32C2, 0x0014),
                (0x1EA7, 0x0169),
            },
            "dareu_jm_24g": {
                (0x260D, 0x1155),
                (0x260D, 0x1165),
                (0x260D, 0x1168),
                (0x260D, 0x1181),
                (0x260D, 0x1182),
            },
            "huawei_cd28s": {(0x12D1, 0x10DD)},
            "rongyuan": {(0x3151, 0x5054)},
            "rongyuan_mouse": {(0x374A, 0xA337)},
            "akko_ff1c": {(0x38EE, 0x0028)},
        }
        actual = {ref.family_id: set(ref.pairs) for ref in pack.family_refs}
        self.assertEqual(actual, expected)
        self.assertEqual(sum(len(v) for v in actual.values()), 12)

    @staticmethod
    def source():
        return {"entries": [{"provider": "razer", "profile": "hyperspeed-mouse-1f", "profileRev": 1,
                             "match": {"vendorId": "1532", "productId": "FE01", "usagePage": "FF00"},
                             "name": "Test", "kind": "mouse"}], "disabled": []}

    def test_row_rejections_block_publication(self):
        for field, value in (("provider", "native_atk"), ("provider", "unknown"),
                             ("profile", "missing"), ("profileRev", 2), ("kind", "headset")):
            with self.subTest(field=field, value=value):
                source = self.source();source["entries"][0][field] = value
                with self.assertRaises(ValueError):
                    self.validate(source)
        for pid in ("00B9", "053A"):
            source = self.source();source["entries"][0]["match"]["productId"] = pid
            with self.assertRaisesRegex(ValueError, "builtin_id_conflict"):
                self.validate(source)
        source = self.source();source["entries"].append(copy.deepcopy(source["entries"][0]))
        with self.assertRaisesRegex(ValueError, "duplicate_id"):
            self.validate(source)

    def test_disabled_native_rejected_but_builtin_disable_allowed(self):
        source = {"entries": [], "disabled": [{"provider": "razer", "vendorId": "1532", "productId": "00B9", "reason": "test"}]}
        self.validate(source);source["disabled"][0]["provider"] = "native_atk"
        with self.assertRaisesRegex(ValueError, "unsupported_provider"):
            self.validate(source)

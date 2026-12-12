"""Regression tests for family registry loading, locking, and selection guards."""
import copy
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import families
from families import spec

XIBERIA = json.loads((Path(families.__file__).with_name("builtin") / "xiberia.json").read_text(encoding="utf-8"))


class FamiliesRegistryHardeningTests(unittest.TestCase):
    def test_load_rejects_duplicate_json_keys_constants_links_and_oversized_files(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            dup_path = root / "dup_key.json"
            dup_path.write_text('{"schema": 1, "schema": 1}', encoding="utf-8")
            with self.assertRaisesRegex(spec.SpecError, "duplicate JSON key"):
                families.load(root)
            dup_path.unlink()

            nan_path = root / "nan_val.json"
            nan_path.write_text('{"schema": NaN}', encoding="utf-8")
            with self.assertRaisesRegex(spec.SpecError, "invalid JSON constant"):
                families.load(root)
            nan_path.unlink()

            big_path = root / "big.json"
            big_path.write_bytes(b" " * (families.MAX_FAMILY_BYTES + 1))
            with self.assertRaisesRegex(spec.SpecError, "size limit"):
                families.load(root)
            big_path.unlink()

            valid = copy.deepcopy(XIBERIA)
            valid["id"] = "link_test"
            link_path = root / "link_test.json"
            link_path.write_text(json.dumps(valid), encoding="utf-8")
            with patch.object(families, "_is_link_or_junction", side_effect=lambda p: Path(p) == link_path):
                with self.assertRaisesRegex(spec.SpecError, "linked family file"):
                    families.load(root)
            with patch.object(families, "_is_link_or_junction", side_effect=lambda p: Path(p) == root):
                with self.assertRaisesRegex(spec.SpecError, "linked family directory"):
                    families.load(root)

    def test_load_rejects_case_insensitive_cross_family_device_duplicates(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            fam_a = copy.deepcopy(XIBERIA)
            fam_a["id"] = "fam_a"
            fam_a["devices"] = [{"vendorId": "36F9", "productId": "F099", "name": "Dev A", "productString": "Mouse Pro"}]
            fam_b = copy.deepcopy(XIBERIA)
            fam_b["id"] = "fam_b"
            fam_b["devices"] = [{"vendorId": "36F9", "productId": "F099", "name": "Dev B", "productString": "mouse pro"}]
            (root / "fam_a.json").write_text(json.dumps(fam_a), encoding="utf-8")
            (root / "fam_b.json").write_text(json.dumps(fam_b), encoding="utf-8")
            with self.assertRaisesRegex(spec.SpecError, "device also claimed"):
                families.load(root)

    def test_families_returns_defensive_copy(self):
        snap = families.families()
        snap.pop("xiberia", None)
        self.assertIn("xiberia", families.families())
        builtin_snap = families.builtin_families()
        builtin_snap.pop("xiberia", None)
        self.assertIn("xiberia", families.builtin_families())

    def test_select_and_proven_ignore_non_dict_entries(self):
        self.assertEqual(families.select(None), ([], []))
        self.assertEqual(families.select([None, "bad", 42]), ([], []))
        self.assertFalse(families.proven(families.load()["xiberia"], "not-a-dict"))


if __name__ == "__main__":
    unittest.main()

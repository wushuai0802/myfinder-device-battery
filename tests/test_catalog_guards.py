"""Regression tests for engine/catalog.py strict JSON, marker, link, and atomic sync guards."""
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "engine"))
import catalog


class CatalogGuardsTests(unittest.TestCase):
    def tearDown(self):
        catalog.load_catalog.cache_clear()

    def test_load_catalog_rejects_bool_schema_duplicate_keys_and_constants(self):
        for payload, pattern in (
            ('{"schema": true}', "unsupported compatibility schema"),
            ('["not", "dict"]', "unsupported compatibility schema"),
            ('{"schema": 1, "schema": 1}', "duplicate JSON key"),
            ('{"schema": NaN}', "invalid JSON constant"),
        ):
            with self.subTest(payload=payload):
                catalog.load_catalog.cache_clear()
                with patch.object(catalog, "_read_bounded_text", return_value=payload):
                    with self.assertRaisesRegex(ValueError, pattern):
                        catalog.load_catalog()

    def test_read_bounded_text_rejects_links_and_oversized_files(self):
        with tempfile.TemporaryDirectory() as folder:
            sample = Path(folder) / "sample.json"
            sample.write_bytes(b"a" * 32)
            with patch.object(catalog, "_is_link_or_junction", return_value=True):
                with self.assertRaisesRegex(ValueError, "linked path"):
                    catalog._read_bounded_text(sample, 64)
            with self.assertRaisesRegex(ValueError, "size limit"):
                catalog._read_bounded_text(sample, 16)

    def test_validate_catalog_rejects_orphan_end_reversed_markers_and_linked_docs(self):
        with tempfile.TemporaryDirectory() as folder:
            doc = Path(folder) / "compatibility.md"
            doc.write_text(f"header\n{catalog.END}\nfooter\n", encoding="utf-8")
            with patch.object(catalog, "docs_path", return_value=doc):
                with self.assertRaisesRegex(ValueError, "invalid generated compatibility markers"):
                    catalog.validate_catalog()

            doc.write_text(f"{catalog.END}\n{catalog.START}\n", encoding="utf-8")
            with patch.object(catalog, "docs_path", return_value=doc):
                with self.assertRaisesRegex(ValueError, "invalid generated compatibility markers"):
                    catalog.validate_catalog()

            with patch.object(catalog, "docs_path", return_value=doc), \
                    patch.object(catalog, "_is_link_or_junction", side_effect=lambda p: Path(p) == doc):
                with self.assertRaisesRegex(ValueError, "linked compatibility documentation"):
                    catalog.validate_catalog()

    def test_sync_docs_updates_atomically_and_rejects_linked_docs(self):
        with tempfile.TemporaryDirectory() as folder:
            doc = Path(folder) / "compatibility.md"
            doc.write_text(f"# Title\n\n{catalog.START}\nstale\n{catalog.END}\n", encoding="utf-8")
            with patch.object(catalog, "docs_path", return_value=doc):
                catalog.sync_docs()
                updated = doc.read_text(encoding="utf-8")
                self.assertIn(catalog.markdown(), updated)
                self.assertEqual(list(Path(folder).glob(".compatibility.*.tmp")), [])

                with patch.object(catalog, "_is_link_or_junction", side_effect=lambda p: Path(p) == doc):
                    with self.assertRaisesRegex(ValueError, "linked compatibility documentation"):
                        catalog.sync_docs()

    def test_builtin_families_all_64_synced_into_compatibility_json_and_docs(self):
        import families

        builtins = families.builtin_families()
        self.assertGreaterEqual(len(builtins), 64)
        self.assertIn("ninjutso_sora_v3", builtins)

        data = catalog.load_catalog()
        indexed = {entry["id"]: entry for entry in data.get("builtinFamilies", [])}
        self.assertEqual(set(indexed), set(builtins))
        sora = indexed["ninjutso_sora_v3"]
        self.assertIn(("093A", "EB02"), {(d["vendorId"], d["productId"]) for d in sora["devices"]})

        fam_reader = next(r for r in data["readers"] if r["provider"] == "families")
        scope = fam_reader["matchScope"]
        doc_text = catalog.docs_path().read_text(encoding="utf-8")
        # Handwritten header before generated marker is intact.
        self.assertTrue(doc_text.startswith("# 通用版兼容范围"))
        for fid, fam in builtins.items():
            self.assertIn(fid, scope)
            self.assertIn(fid, doc_text)
            for dev in fam.devices:
                vp = f"{dev.vendor_id:04X}:{dev.product_id:04X}"
                self.assertIn(vp, scope)
                self.assertIn(vp, doc_text)


if __name__ == "__main__":
    unittest.main()

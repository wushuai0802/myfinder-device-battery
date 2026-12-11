"""Regression tests for collect_installed link, path traversal, reserved output, and atomic write guards."""
import importlib.util
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
SPEC = importlib.util.spec_from_file_location("collect_installed_guards", ROOT / "tools/evidence/collect_installed.py")
collector = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(collector)


class CollectInstalledHardeningTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.source = self.root / "source"
        self.dest = self.root / "dest"
        self.source.mkdir()

    def tearDown(self):
        self.temp.cleanup()

    def test_source_link_is_rejected(self):
        with patch.object(collector, "_is_link", side_effect=lambda p: Path(p) == self.source):
            with self.assertRaisesRegex(collector.CollectError, "source must not be a link"):
                collector.collect(self.source, self.dest)

    def test_reserved_evidence_filenames_at_source_root_are_rejected(self):
        for idx, name in enumerate(("MANIFEST.json", "manifest.json", "SHA256SUMS.txt", "sha256sums.txt")):
            with self.subTest(name=name):
                src_dir = self.root / f"src_{idx}"
                dst_dir = self.root / f"dst_{idx}"
                src_dir.mkdir()
                (src_dir / name).write_text("{}", encoding="utf-8")
                with self.assertRaisesRegex(collector.CollectError, "reserved evidence file"):
                    collector.collect(src_dir, dst_dir)
                self.assertFalse(dst_dir.exists())
                with self.assertRaisesRegex(collector.CollectError, "reserved evidence file"):
                    collector.collect(src_dir, dst_dir, dry_run=True)

    def test_nested_manifest_or_checksum_is_still_allowed(self):
        nested = self.source / "sub" / "manifest.json"
        nested.parent.mkdir()
        nested.write_text("{}", encoding="utf-8")
        result = collector.collect(self.source, self.dest)
        self.assertEqual(result["copied"], 1)
        self.assertTrue((self.dest / "sub" / "manifest.json").is_file())
        self.assertTrue((self.dest / "MANIFEST.json").is_file())

    def test_copy_files_rejects_traversal_and_linked_destination_subdirs(self):
        src = self.source / "ok.json"
        src.write_text("{}", encoding="utf-8")
        self.dest.mkdir()
        for bad_rel in ("../escape.json", "/abs.json", "sub\\file.json", "C:drive.json", "bad\x00.json", "a//b.json"):
            with self.subTest(bad_rel=bad_rel):
                with self.assertRaisesRegex(collector.CollectError, "invalid relative path"):
                    collector._copy_files([(src, bad_rel)], self.dest, max_bytes=1024)

        sub = self.dest / "nested"
        sub.mkdir()
        with patch.object(collector, "_is_link", side_effect=lambda p: Path(p) == sub):
            with self.assertRaisesRegex(collector.CollectError, "destination subdirectory must not be a link"):
                collector._copy_files([(src, "nested/ok.json")], self.dest, max_bytes=1024)

    def test_write_text_is_atomic_and_rejects_linked_targets(self):
        self.dest.mkdir()
        out = self.dest / "MANIFEST.json"
        collector._write_text(out, "{}\n")
        self.assertEqual(out.read_text(encoding="utf-8"), "{}\n")
        self.assertEqual(list(self.dest.glob(".*.tmp")), [])

        with patch.object(collector, "_is_link", side_effect=lambda p: Path(p) == out):
            with self.assertRaisesRegex(collector.CollectError, "evidence file must not be a link"):
                collector._write_text(out, "{}\n")

    def test_dry_run_rejects_source_file_turned_into_link(self):
        src = self.source / "config.json"
        src.write_text("{}", encoding="utf-8")
        target_resolved = src.resolve()
        calls = {"count": 0}

        def fake_is_link(path):
            if Path(path).resolve() == target_resolved:
                calls["count"] += 1
                return calls["count"] > 1
            return False

        with patch.object(collector, "_is_link", side_effect=fake_is_link):
            with self.assertRaisesRegex(collector.CollectError, "became a link during dry-run"):
                collector.collect(self.source, self.dest, dry_run=True)


if __name__ == "__main__":
    unittest.main()

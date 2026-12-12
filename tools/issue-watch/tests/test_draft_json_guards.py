"""Regression tests for draft_json Bidi/control, link obfuscation, bounds, and atomic I/O guards."""
import copy
import importlib.util
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

SPEC = importlib.util.spec_from_file_location("draft_json_guards", Path(__file__).resolve().parents[1] / "draft_json.py")
helper = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(helper)


class DraftJsonHardeningTests(unittest.TestCase):
    def setUp(self):
        self.result = {
            "classification": "triage:bug",
            "confidence": "中",
            "reasoning": "需要诊断信息。",
            "reply": helper.MARKER + "\n感谢反馈，请补充复现步骤。",
            "packEntry": None,
            "questions": [],
        }

    def test_rejects_del_c1_and_bidi_override_characters(self):
        for bad in ("正常\x7f文本", "正常\x85文本", "正常\u202e反转", "正常\u2066隔离"):
            with self.subTest(bad=bad):
                candidate = copy.deepcopy(self.result)
                candidate["reply"] += "\n" + bad
                with self.assertRaisesRegex(ValueError, "control character"):
                    helper.validate(candidate)

    def test_rejects_obfuscated_markdown_html_and_backslash_links(self):
        for link in (
            "[x](<https://evil.test/a b>)",
            '<a href=" https://evil.test">x</a>',
            "<a href='java\tscript:alert(1)'>x</a>",
            "[x](https://github.com\\evil.test)",
            "https://github.com\\evil.test",
            "[ref]: <https://evil.test/space path>",
        ):
            with self.subTest(link=link):
                candidate = copy.deepcopy(self.result)
                candidate["reply"] += "\n" + link
                with self.assertRaises(ValueError):
                    helper.validate(candidate)

    def test_bounds_questions_array_and_validates_issue_source(self):
        candidate = copy.deepcopy(self.result)
        candidate["questions"] = ["问题"] * (helper.MAX_QUESTIONS + 1)
        with self.assertRaisesRegex(ValueError, "bounded array"):
            helper.validate(candidate)

        for bad_issue in (
            "not-a-dict",
            {"number": 1, "updatedAt": "2026-01-01T00:00:00Z", "labels": "bug"},
            {"number": 1, "updatedAt": "2026-01-01T00:00:00Z", "labels": [{"name": 123}]},
            {"number": 1, "updatedAt": "2026-01-01T00:00:00Z", "comments": ["raw"]},
        ):
            with self.subTest(bad_issue=bad_issue):
                with self.assertRaises(ValueError):
                    helper.source(bad_issue)

    def test_render_strips_bidi_and_c1_from_untrusted_excerpt(self):
        issue = {
            "number": 7,
            "title": "标题\u202e反转",
            "body": "正文\x85控制",
            "updatedAt": "2026-12-11T00:00:00Z",
            "labels": [],
            "comments": [],
        }
        text, _ = helper.render(issue, self.result)
        self.assertNotIn("\u202e", text)
        self.assertNotIn("\x85", text)

    def test_write_atomic_bytes_rejects_links_and_main_requires_args_and_bounded_template(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            out = root / "draft.md"
            helper._write_atomic_bytes(out, b"hello")
            self.assertEqual(out.read_bytes(), b"hello")
            self.assertEqual(list(root.glob(".draft.*.tmp")), [])

            with patch.object(helper, "_is_link_or_junction", return_value=True):
                with self.assertRaisesRegex(ValueError, "linked path"):
                    helper._write_atomic_bytes(out, b"blocked")

            issue_path = root / "issue.json"
            known_path = root / "known.json"
            tpl_path = root / "tpl.txt"
            issue_path.write_text(json.dumps({"number": 1, "updatedAt": "2026-01-01T00:00:00Z"}), encoding="utf-8")
            known_path.write_text(json.dumps({"vendors": {}, "devices": []}), encoding="utf-8")
            tpl_path.write_text("template", encoding="utf-8")
            with patch.object(sys, "argv", ["draft_json.py", "prepare", "--issue", str(issue_path), "--known", str(known_path), "--template", str(tpl_path)]), \
                    patch.object(helper, "_is_link_or_junction", side_effect=lambda p: Path(p) == tpl_path):
                with self.assertRaisesRegex(ValueError, "linked path"):
                    helper.main()

            with patch.object(sys, "argv", ["draft_json.py", "source"]):
                with self.assertRaisesRegex(ValueError, "missing required argument: --issue"):
                    helper.main()


if __name__ == "__main__":
    unittest.main()

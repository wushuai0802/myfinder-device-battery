import importlib.util
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[3]
SPEC = importlib.util.spec_from_file_location("confirm_supported", ROOT / "tools/issue-watch/confirm_supported.py")
confirm_supported = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(confirm_supported)


class ConfirmSupportedTests(unittest.TestCase):
    def test_classify_keeps_model_gates_and_user_replies_out_of_notify(self):
        rows = [
            {"编号": "1", "分组": "A", "含型号门禁ID": "否", "最后发言": "维护者", "目标ID": "1234:5678", "标题": "A"},
            {"编号": "2", "分组": "A", "含型号门禁ID": "是", "最后发言": "维护者", "目标ID": "1234:5679", "标题": "B"},
            {"编号": "3", "分组": "A", "含型号门禁ID": "否", "最后发言": "用户", "目标ID": "1234:5680", "标题": "C"},
            {"编号": "4", "分组": "B", "含型号门禁ID": "否", "最后发言": "维护者", "目标ID": "1234:5681", "标题": "D"},
            {"编号": "5", "分组": "B", "含型号门禁ID": "是", "最后发言": "机器人", "目标ID": "1234:5682", "标题": "E"},
        ]
        notify, model_check, manual = confirm_supported.classify(rows)
        self.assertEqual([row["编号"] for row in notify], ["1"])
        self.assertEqual([row["编号"] for row in model_check], ["2", "5"])
        self.assertEqual([row["编号"] for row in manual], ["3"])

    def test_table_uses_known_reader_names_and_template(self):
        text = confirm_supported.table([{"编号": "1", "标题": "x", "目标ID": "1234:5678", "最后发言时间": "now"}], {"1234:5678": "Reader"})
        self.assertIn("Reader", text)
        self.assertIn("最后发言时间", text)

    def test_short_csv_none_fields_and_markdown_html_bidi_escaping(self):
        short_row = {"编号": "9", "标题": "Bad|Title\n<script>\u202e\x07\x85\u2028\u2029", "目标ID": None, "最后发言时间": None}
        text = confirm_supported.table([None, short_row], None)
        self.assertIn("Bad\\|Title &lt;script&gt;", text)
        for forbidden in ("\u202e", "\x07", "\x85", "\u2028", "\u2029"):
            self.assertNotIn(forbidden, text)
        self.assertEqual(len(text.splitlines()), 3)

        notify, model_check, manual = confirm_supported.classify([None, {"编号": "1", "分组": None, "含型号门禁ID": None, "最后发言": None}])
        self.assertEqual((notify, model_check, manual), ([], [], []))

    def test_known_names_uses_sys_executable_utf8_timeout_and_rejects_nan(self):
        payload = json.dumps({"devices": [{"vendorId": 0x1234, "productId": 0x5678, "name": "Mouse"}, {"vendorId": True, "productId": 1, "name": "Bad"}]})
        with patch.object(confirm_supported.subprocess, "check_output", return_value=payload) as call:
            names = confirm_supported.known_names()
        self.assertEqual(names, {"1234:5678": "Mouse"})
        self.assertEqual(call.call_args.args[0][0], sys.executable)
        self.assertEqual(call.call_args.kwargs.get("encoding"), "utf-8")
        self.assertGreater(call.call_args.kwargs.get("timeout", 0), 0)

        with patch.object(confirm_supported.subprocess, "check_output", return_value='{"devices": null}'):
            self.assertEqual(confirm_supported.known_names(), {})
        with patch.object(confirm_supported.subprocess, "check_output", return_value='{"devices": [], "x": NaN}'):
            with self.assertRaises(ValueError):
                confirm_supported.known_names()

    def test_main_enforces_csv_size_limit_and_writes_outputs_atomically(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            snap = root / "snap"
            out = root / "out"
            snap.mkdir()
            (snap / "issues.csv").write_text("编号,分组,含型号门禁ID,最后发言,目标ID,标题,最后发言时间\n1,A,否,维护者,1234:5678,Test|Row,2026-12-10\n", encoding="utf-8-sig")
            with patch.object(confirm_supported, "known_names", return_value={"1234:5678": "Reader|A"}), patch("builtins.print"):
                confirm_supported.main(["--snapshot", str(snap), "--out", str(out)])
            notify_md = (out / "notify.md").read_text(encoding="utf-8")
            self.assertIn("Test\\|Row", notify_md)
            self.assertIn("Reader\\|A", notify_md)
            self.assertEqual({p.name for p in out.iterdir()}, {"notify.md", "model-check.md", "manual.md"})

            with patch.object(confirm_supported, "MAX_CSV_BYTES", 4):
                with self.assertRaises(ValueError):
                    confirm_supported.main(["--snapshot", str(snap), "--out", str(out)])


if __name__ == "__main__":
    unittest.main()

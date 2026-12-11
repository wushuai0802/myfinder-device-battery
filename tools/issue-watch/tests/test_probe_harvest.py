"""Fixtures for the experimental-family confirmation filter."""

from importlib.util import module_from_spec, spec_from_file_location
import io
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch


LOCATION = Path(__file__).resolve().parents[1] / "probe_harvest.py"
SPEC = spec_from_file_location("probe_harvest", LOCATION)
PROBE = module_from_spec(SPEC)
SPEC.loader.exec_module(PROBE)

AGREEMENT = "MyFinder 显示的电量和官方软件一致吗？"
ROW = "自动识别（实验） | 093a:522c | Incott 8K wireless mouse | incott_8k_passive | battery-listen | 读数"


def issue(number=5, answer="一致", rows=ROW):
    return {"number": number, "body": (
        f"**描述**\n```\n接收器电量读数\n{AGREEMENT}{answer}\n```\n\n"
        f"<details><summary>诊断信息</summary>\n\n```\n{rows}\n```\n</details>"
    )}


def browser_issue(answer="一致", rows=ROW):
    return {"number": 6, "body": (
        "### 品牌与完整型号\n\nIncott 8K\n\n### 反馈报告\n\n```text\n"
        f"类型：设备不识别\n描述：\n接收器电量读数\n{AGREEMENT}{answer}\n\n"
        f"MyFinder Device Battery 1.4.0-beta.1\nWindows 11\n\n有卡片的设备\n{rows}\n```"
    )}


class ProbeHarvestTests(unittest.TestCase):
    def test_qualifying_raw_and_paginated_exports(self):
        expected = [{
            "issue": 5, "vidPid": "093A:522C", "productString": "Incott 8K wireless mouse",
            "family": "incott_8k_passive",
        }]
        self.assertEqual(PROBE.harvest([issue()]), expected)
        self.assertEqual(PROBE.harvest([[issue()], [issue()]]), expected)

    def test_other_answers_and_quoted_confirmation_are_ignored(self):
        for answer in ("不一致", "官方读不到", "相差 5%", "", "一致 / 相差 X% / 官方读不到"):
            with self.subTest(answer=answer):
                self.assertEqual(PROBE.harvest([issue(answer=answer)]), [])
        quoted = {"number": 7, "body": f"```text\n{AGREEMENT}一致\n{ROW}\n```"}
        self.assertEqual(PROBE.harvest([quoted]), [])

    def test_wrong_result_mixed_devices_and_unusable_identities(self):
        for rows in (
            ROW.replace("读数", "已停用"),
            ROW.replace("自动识别（实验）", "内置读取器"),
            ROW.replace("Incott 8K wireless mouse", "[redacted]"),
            ROW.replace("093a:522c", "FF05:0001") + "\n" + ROW,
            ROW + "\n" + ROW.replace("读数", "无响应"),
        ):
            with self.subTest(rows=rows):
                self.assertEqual(PROBE.harvest([issue(rows=rows)]), [])
        self.assertEqual(PROBE.harvest([dict(issue(), pull_request={}), issue(number="7")]), [])

    def test_conflicting_answers_in_one_report_are_ignored(self):
        issue_with_conflict = issue(answer=f"一致\n{AGREEMENT}官方读不到")
        self.assertEqual(PROBE.harvest([issue_with_conflict]), [])

    def test_only_last_nonempty_description_line_can_confirm(self):
        expected = PROBE.harvest([issue()])
        outside = issue(rows=ROW + f"\n{AGREEMENT}官方读不到")
        outside["body"] += f"\n{AGREEMENT}不一致"
        self.assertEqual(PROBE.harvest([outside]), expected)
        self.assertEqual(PROBE.harvest([issue(answer="一致\n其他描述")]), [])
        self.assertEqual(PROBE.harvest([issue(answer="", rows=f"{ROW}\n{AGREEMENT}一致")]), [])
        self.assertEqual(PROBE.harvest([issue(answer=f"一致\n{ROW}", rows="无记录")]), [])
        self.assertEqual(PROBE.harvest([issue(answer="一致\n\n")]), expected)

    def test_browser_submission_uses_description_before_diagnostic_header(self):
        self.assertEqual(PROBE.harvest([browser_issue()]), [{
            "issue": 6, "vidPid": "093A:522C", "productString": "Incott 8K wireless mouse",
            "family": "incott_8k_passive",
        }])
        self.assertEqual(PROBE.harvest([browser_issue(answer="一致\n其他描述")]), [])
        self.assertEqual(PROBE.harvest([browser_issue(answer="", rows=f"{ROW}\n{AGREEMENT}一致")]), [])

    def test_conflicting_snapshots_of_the_same_issue_are_ignored(self):
        another = issue(rows=ROW.replace("093a:522c", "36b0:3002"))
        self.assertEqual(PROBE.harvest([[issue()], [another]]), [])
        self.assertEqual(PROBE.harvest([[issue()], [issue(answer="相差 5%")]]), [])

    def test_non_string_body_is_safely_ignored_by_public_helpers(self):
        for bad in (None, 123, ["line"], {"body": "x"}):
            with self.subTest(bad=bad):
                self.assertEqual(PROBE.feedback_sections(bad), (None, None))
                self.assertIsNone(PROBE.evidence(bad))
        self.assertIsNone(PROBE.fenced_section(None, "**描述**"))

    def test_main_rejects_nonstandard_json_constants_and_oversized_or_nonregular_inputs(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            nan_path = root / "nan.json"
            nan_path.write_text('[{"number": 5, "body": "x", "extra": NaN}]', encoding="utf-8")
            with patch("sys.stderr", new_callable=io.StringIO):
                with self.assertRaises(SystemExit) as ctx:
                    PROBE.main([str(nan_path)])
                self.assertNotEqual(ctx.exception.code, 0)

            big_path = root / "big.json"
            big_path.write_text("[]", encoding="utf-8")
            with patch.object(PROBE, "MAX_ISSUES_BYTES", 1), patch("sys.stderr", new_callable=io.StringIO):
                with self.assertRaises(SystemExit) as ctx:
                    PROBE.main([str(big_path)])
                self.assertNotEqual(ctx.exception.code, 0)

            with patch("sys.stderr", new_callable=io.StringIO):
                with self.assertRaises(SystemExit) as ctx:
                    PROBE.main([str(root)])
                self.assertNotEqual(ctx.exception.code, 0)

            valid_path = root / "valid.json"
            valid_path.write_text(json.dumps([issue()]), encoding="utf-8-sig")
            with patch("sys.stdout", new_callable=io.StringIO) as out:
                self.assertEqual(PROBE.main([str(valid_path)]), 0)
            parsed = json.loads(out.getvalue())
            self.assertEqual(len(parsed), 1)
            self.assertEqual(parsed[0]["vidPid"], "093A:522C")

            link_path = root / "link.json"
            try:
                os.symlink(valid_path, link_path)
            except (OSError, NotImplementedError):
                return
            with patch("sys.stderr", new_callable=io.StringIO):
                with self.assertRaises(SystemExit) as ctx:
                    PROBE.main([str(link_path)])
                self.assertNotEqual(ctx.exception.code, 0)


if __name__ == "__main__":
    unittest.main()

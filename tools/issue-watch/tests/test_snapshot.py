import csv
import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest import mock


ROOT = Path(__file__).resolve().parents[3]
SPEC = importlib.util.spec_from_file_location("snapshot", ROOT / "tools/issue-watch/snapshot.py")
snapshot = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(snapshot)
FIXTURES = Path(__file__).parent / "fixtures/snapshot"


class SnapshotTests(unittest.TestCase):
    def fixture(self, name):
        return json.loads((FIXTURES / name).read_text(encoding="utf-8"))

    def test_description_ids_take_priority_over_diagnostics(self):
        issue = self.fixture("description-priority.json")
        self.assertEqual(snapshot.target_ids(issue["body"]), [(0x1234, 0x5678)])
        self.assertEqual(snapshot.parse_body(issue["body"])[:2], ("1.3.10", "设备不识别"))

    def test_diagnostic_filter_and_groups(self):
        issue = self.fixture("diagnostic-filter.json")
        self.assertEqual(snapshot.target_ids(issue["body"]), [(0x1A2C, 0x7FFF)])
        released = {(0x1111, 0x0001)}
        main = released | {(0x2222, 0x0002)}
        self.assertEqual(snapshot.group_for([(0x1111, 0x0001)], released, main), "A")
        self.assertEqual(snapshot.group_for([(0x2222, 0x0002)], released, main), "B")
        self.assertEqual(snapshot.group_for([(0x3333, 0x0003)], released, main), "C")
        self.assertEqual(snapshot.group_for([], released, main), "D")

    def test_last_speaker_ignores_bots_and_keeps_supplements_as_user(self):
        issue = {"created_at": "2026-11-20T00:00:00Z"}
        comments = [
            {"created_at": "2026-11-20T00:01:00Z", "user": {"type": "Bot"}},
            {"created_at": "2026-11-20T00:02:00Z", "author_association": "OWNER",
             "body": "<!-- myfinder-supplement:v1 x -->", "user": {"type": "User"}},
        ]
        self.assertEqual(snapshot.last_speaker(issue, comments), ("用户", "2026-11-20T00:02:00Z"))

    def test_last_speaker_uses_creation_not_edit_time(self):
        issue = {"created_at": "2026-11-20T00:00:00Z"}
        comments = [
            {"created_at": "2026-11-20T00:01:00Z", "updated_at": "2026-11-20T01:00:00Z",
             "author_association": "OWNER", "user": {"type": "User"}},
            {"created_at": "2026-11-20T00:02:00Z", "updated_at": "2026-11-20T00:02:00Z",
             "user": {"type": "User"}},
        ]
        self.assertEqual(snapshot.last_speaker(issue, comments), ("用户", "2026-11-20T00:02:00Z"))
        self.assertEqual(snapshot.last_speaker({"created_at": "2026-11-20T00:03:00Z", "updated_at": "2026-11-20T02:00:00Z"}, []),
                         ("用户", "2026-11-20T00:03:00Z"))

    def test_flattened_pages_and_system_device_rules(self):
        self.assertEqual(snapshot.flatten_pages([[{"number": 1}], [{"number": 2}]]), [{"number": 1}, {"number": 2}])
        self.assertTrue(snapshot.system_device("04F3", "HIDI2C Device"))
        self.assertFalse(snapshot.system_device("04F3", "Keyboard Receiver"))

    def test_no_id_ui_feedback_is_group_d(self):
        issue = self.fixture("no-id-ui.json")
        self.assertEqual(snapshot.target_ids(issue["body"]), [])
        self.assertEqual(snapshot.group_for(snapshot.target_ids(issue["body"]), set(), set()), "D")

    def test_template_report_has_description_and_filtered_diagnostic_id(self):
        issue = self.fixture("template-report.json")
        self.assertEqual(snapshot.parse_body(issue["body"])[2].strip(), "钛度 TSG608\n\n### 本次连接方式\n\n2.4G 接收器\n\n### 官方软件显示的电量\n\n70%")
        self.assertEqual(snapshot.target_ids(issue["body"]), [(0x1D57, 0xFA60)])
        self.assertTrue(snapshot.is_template_issue(issue["body"]))

    def test_template_report_without_unadapted_section_uses_report_ids(self):
        issue = self.fixture("template-no-section.json")
        self.assertEqual(snapshot.target_ids(issue["body"], issue["title"]), [(0x391D, 0x1A23)])

    def test_parenthesized_unadapted_header_is_accepted(self):
        issue = self.fixture("template-parenthesized-section.json")
        self.assertEqual(snapshot.target_ids(issue["body"], issue["title"]), [(0x046D, 0xC547)])

    def test_template_inline_report_id_is_not_usage_page(self):
        issue = self.fixture("template-inline-id.json")
        self.assertEqual(snapshot.target_ids(issue["body"], issue["title"]), [(0x17EF, 0x60FF)])

    def test_title_ids_are_a_target_source(self):
        self.assertEqual(snapshot.target_ids("没有诊断", "[设备适配] 391D:1A23"), [(0x391D, 0x1A23)])

    def test_csv_omits_snapshot_internal_fields(self):
        row = {"编号": 1, "日期": "", "版本": "", "类型": "", "分组": "C", "目标ID": "ABCD:1234",
               "含型号门禁ID": "否", "最后发言": "用户", "最后发言时间": "", "标题": "测试",
               "模板格式": False, "诊断名称": {}}
        with tempfile.TemporaryDirectory() as directory:
            snapshot.write_outputs(Path(directory), [], [], [row], {})
            self.assertIn("ABCD:1234", (Path(directory) / "issues.csv").read_text(encoding="utf-8-sig"))

    def test_rows_for_guards_null_state_bool_number_and_pull_requests(self):
        issues = [
            {"number": 10, "state": None, "title": "null state"},
            {"number": True, "state": "open", "title": "bool number"},
            {"number": 0, "state": "open", "title": "zero number"},
            {"number": 11, "state": "open", "pull_request": {}, "title": "pr item"},
            {"number": 12, "state": "open", "title": None, "body": None, "created_at": None},
            "not-a-dict",
        ]
        comments = [
            {"issue_url": None, "created_at": "2026-11-20T00:01:00Z"},
            {"issue_url": "https://api.github.com/repos/o/r/issues/12", "id": 1,
             "created_at": "2026-11-20T00:01:00Z", "author_association": "OWNER", "user": {"type": "User"}},
            {"issue_url": "https://api.github.com/repos/o/r/issues/12", "id": 2,
             "created_at": "2026-11-20T00:01:00Z", "user": {"type": "User"}},
        ]
        rows = snapshot.rows_for(issues, comments, set(), set(), set())
        self.assertEqual([r["编号"] for r in rows], [12])
        self.assertEqual(rows[0]["最后发言"], "用户")
        self.assertEqual(rows[0]["标题"], "")

    def test_summary_markdown_escapes_untrusted_device_names(self):
        row = {"编号": 1, "日期": "", "版本": "", "类型": "", "分组": "C", "目标ID": "ABCD:1234",
               "含型号门禁ID": "否", "最后发言": "用户", "最后发言时间": "", "标题": "测试",
               "模板格式": False, "诊断名称": {(0xABCD, 0x1234): ["Bad|<b>Name</b>\nLine2"]}}
        with tempfile.TemporaryDirectory() as directory:
            snapshot.write_outputs(Path(directory), [], [], [row], {})
            md = (Path(directory) / "summary.md").read_text(encoding="utf-8")
            self.assertIn(r"Bad\|&lt;b&gt;Name&lt;/b&gt; Line2", md)
            self.assertNotIn("<b>Name</b>", md)

    def test_repo_validation_csv_formula_md_bidi_non_device_vids_and_worktree_cleanup(self):
        # Validate --repo slug rejects traversal, flags, and malformed slugs
        self.assertEqual(snapshot._validate_repo("owner/repo.name-1"), "owner/repo.name-1")
        for bad_repo in ("../evil/repo", "owner/../repo", "-X/repo", "owner/repo/extra", "owner/repo?q=1", "", None):
            with self.subTest(bad_repo=bad_repo):
                with self.assertRaises(ValueError):
                    snapshot._validate_repo(bad_repo)

        # gh_get_pages passes -- delimiter and timeout and rejects NaN
        with mock.patch.object(snapshot.subprocess, "check_output", return_value="[NaN]") as fake_cmd:
            with self.assertRaises(ValueError):
                snapshot.gh_get_pages("owner/repo", "issues")
            args = fake_cmd.call_args.args[0]
            self.assertIn("--", args)
            self.assertEqual(fake_cmd.call_args.kwargs.get("timeout"), snapshot.SUBPROCESS_TIMEOUT)

        # diagnostic_devices filters NOT_DEVICE_VIDS and >= 0xFF00 usage pages
        body = (
            "<summary>诊断信息</summary>\n```\n未取得电量的设备\n"
            '0000:1234 "ZeroVid"\n'
            'FF13:0001 "UsagePage"\n'
            '1234:5678 "RealMouse"\n'
            "```\n"
        )
        self.assertEqual(snapshot.diagnostic_devices(body), [(0x1234, 0x5678, "RealMouse")])

        # last_speaker handles non-string created_at safely
        speaker, at = snapshot.last_speaker(
            {"created_at": 12345},
            [{"created_at": 999, "id": "bad", "user": "not-a-dict", "body": 42}],
        )
        self.assertEqual((speaker, at), ("用户", ""))

        # CSV formula neutralization + backslash/Bidi Markdown sanitization + atomic write cleanup
        row = {"编号": 1, "日期": "", "版本": "=1+1", "类型": " @SUM(A1)", "分组": "C", "目标ID": "ABCD:1234",
               "含型号门禁ID": "否", "最后发言": "用户", "最后发言时间": "", "标题": "+cmd|' /C calc'!A0",
               "模板格式": False, "诊断名称": {(0xABCD, 0x1234): ["Slash\\|Bidi\u202e\x85"]}}
        with tempfile.TemporaryDirectory() as directory:
            out = Path(directory)
            snapshot.write_outputs(out, [], [], [row], {})
            with (out / "issues.csv").open(encoding="utf-8-sig", newline="") as stream:
                csv_rows = list(csv.DictReader(stream))
            self.assertEqual(csv_rows[0]["版本"], "'=1+1")
            self.assertEqual(csv_rows[0]["类型"], "' @SUM(A1)")
            self.assertEqual(csv_rows[0]["标题"], "'+cmd|' /C calc'!A0")
            md = (out / "summary.md").read_text(encoding="utf-8")
            self.assertIn(r"Slash\\\|Bidi", md)
            self.assertNotIn("\u202e", md)
            self.assertNotIn("\x85", md)
            self.assertEqual(list(out.glob(".*.tmp")), [])

        # release_index cleanup failure must not mask primary load_known error
        with tempfile.TemporaryDirectory() as directory:
            with mock.patch.object(snapshot.subprocess, "run", side_effect=[mock.Mock(returncode=0), mock.Mock(returncode=1, stderr="locked")]), \
                 mock.patch.object(snapshot, "load_known", side_effect=RuntimeError("primary failure")):
                with self.assertRaisesRegex(RuntimeError, "primary failure"):
                    snapshot.release_index(Path(directory))


if __name__ == "__main__":
    unittest.main()

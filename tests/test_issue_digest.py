"""Offline digest parsing and support labels; all tracker data is synthetic."""
import importlib.util
import io
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


ROOT = Path(__file__).resolve().parents[1]


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


digest = load("issue_digest", ROOT / "tools/issue-watch/issue_digest.py")
known_ids = load("digest_known_ids", ROOT / "engine/known_ids.py")
BODY = ('来自程序内反馈 · 版本 1.2.3\n**描述**\n```\n无电量\n```\n'
        '有卡片的设备\nWorking | mouse | example | 80%\n已隐藏的重复连接\n无记录\n'
        '未取得电量的设备\n'
        '1234:ABCD "Shared Receiver" FF04:0002 FF04:0002\n'
        '1234:ABCE "Ordinary Mouse" FF02:0002\n'
        '9999:0001 "Unknown Keyboard"\n'
        '9999:0002 "Virtual Device" FF00:0001\n')


def fake_index():
    return {"devices": [
        {"vendorId": 0x1234, "productId": 0xABCD, "name": "Gated Keyboard",
         "requiresModelMatch": True},
        {"vendorId": 0x1234, "productId": 0xABCE, "name": "Ordinary Mouse"},
    ]}


class DigestTests(unittest.TestCase):
    def read_index(self, index):
        with patch.object(digest.subprocess, "run", return_value=subprocess.CompletedProcess(
                [], 0, stdout=json.dumps(index))) as run:
            result = digest.known_ids()
        self.assertNotIn("gh", run.call_args.args[0])
        self.assertIn("--json", run.call_args.args[0])
        return result

    def test_known_ids_preserves_gate_and_defaults_legacy_rows_to_false(self):
        known = self.read_index(fake_index())
        self.assertEqual(known[0x1234, 0xABCD], {"name": "Gated Keyboard", "requiresModelMatch": True})
        self.assertEqual(known[0x1234, 0xABCE], {"name": "Ordinary Mouse", "requiresModelMatch": False})

    def test_duplicate_id_cannot_discard_a_gate(self):
        rows = fake_index()["devices"][:1] + [
            {"vendorId": 0x1234, "productId": 0xABCD, "name": "Other Provider"}]
        for devices in (rows, list(reversed(rows))):
            with self.subTest(devices=devices):
                known = self.read_index({"devices": devices})
                self.assertTrue(known[0x1234, 0xABCD]["requiresModelMatch"])

    def test_parse_and_annotate_gated_ordinary_unknown_and_noise(self):
        info = digest.parse_body(BODY)
        self.assertEqual(info["version"], "1.2.3")
        self.assertEqual(info["description"], "无电量")
        self.assertEqual(len(info["cards"]), 1)
        self.assertEqual([d["id"] for d in info["unknown"]], ["1234:ABCD", "1234:ABCE", "9999:0001"])
        self.assertEqual(info["unknown"][0]["vendor"], ["FF04:0002"])
        digest.annotate_unknown(info["unknown"], self.read_index(fake_index()))
        self.assertEqual([digest.support_tag(d) for d in info["unknown"]], [
            "仅部分型号（Gated Keyboard）", "已支持（Ordinary Mouse）", "未支持"])
        self.assertEqual([d["requiresModelMatch"] for d in info["unknown"]], [True, False, False])
        self.assertIsNone(info["unknown"][-1]["knownInMain"])

    def test_empty_body_and_index(self):
        self.assertEqual(digest.parse_body(None)["unknown"], [])
        info = digest.parse_body(BODY)
        digest.annotate_unknown(info["unknown"], self.read_index({}))
        self.assertTrue(all(digest.support_tag(d) == "未支持" for d in info["unknown"]))

    def test_main_writes_matching_markdown_and_json_without_gh(self):
        issue = {"number": 1, "title": "Synthetic feedback", "body": BODY, "state": "open",
                 "created_at": "2026-11-05T01:00:00Z", "html_url": "https://example.invalid/1"}
        known = self.read_index(fake_index())
        with tempfile.TemporaryDirectory() as folder:
            with patch.object(sys, "argv", ["issue_digest.py", "--dir", folder,
                                           "--since", "2026-11-05T00:00:00Z"]), \
                    patch.object(digest, "known_ids", return_value=known), \
                    patch.object(digest, "gh", side_effect=[[issue], []]), \
                    patch.object(digest.subprocess, "run", return_value=subprocess.CompletedProcess(
                        [], 0, stdout="1")), patch("builtins.print"):
                digest.main()
            markdown = (Path(folder) / "latest.md").read_text(encoding="utf-8")
            result = json.loads((Path(folder) / "latest.json").read_text(encoding="utf-8"))
            self.assertIn("仅部分型号（Gated Keyboard）", markdown)
            self.assertNotIn("已支持（Gated Keyboard）", markdown)
            self.assertIn("已支持（Ordinary Mouse）", markdown)
            self.assertIn('9999:0001 "Unknown Keyboard"  — 未支持', markdown)
            self.assertEqual([d["requiresModelMatch"] for d in result["newIssues"][0]["unknown"]],
                             [True, False, False])

    def test_regression_priority_from_each_feedback_channel(self):
        issues = [
            {"number": 998, "title": "闪退", "description": "打开面板后程序闪退", "unknown": []},
            {"number": 153, "title": "音响未显示电量", "unknown": [],
             "description": ("迈从bs585蓝牙连接的音响，能识别但是没有电量反馈，"
                             "之前有一个版本能显示电量的，但是不知道为什么最新的这两个版本里就没有显示了")},
        ]
        comments = [
            {"number": 146, "text": "另外更新后我的维咖nut65键盘识别不到设备了，之前是可以的。上上个版本还可以识别"},
            {"number": 153, "text": "以前可以显示电量。现在不显示了。"},  # Duplicate issue.
        ]
        supplements = [
            {"number": 157, "text": "旧版正常识别，更新后识别不到设备了。官方驱动下载地址：https://example.invalid/driver"},
            {"number": 997, "text": "附上抓包描述符。"},
        ]
        with tempfile.TemporaryDirectory() as folder:
            items = digest.priority_items(issues, comments, supplements, Path(folder) / "counts.json")
        self.assertEqual([(p["kind"], p["number"]) for p in items], [
            ("设备回归", 153), ("设备回归", 146), ("设备回归", 157),
            ("程序问题", 998), ("协议/驱动线索", 157), ("协议/驱动线索", 997),
        ])

    def test_ordinary_requests_recoveries_hypotheticals_and_quotes_stay_out(self):
        texts = [
            "版本 1.3.11，新买的键盘没有电量，希望适配",
            "之前一直无法识别，更新之后终于能正常识别了",
            "之前不能显示电量，现在可以显示",
            "之前可以识别，请保证更新后不要不显示",
            "如果之前能识别，更新后不显示，怎么办？",
            "> 之前能识别，现在识别不到设备了。\n我的设备是新买的。",
            "以前可以显示电量。" + "无关细节" * 30 + "现在读不到电量。",
        ]
        issues = [
            {"number": 1000, "title": "新设备", "unknown": [],
             "description": "&gt; 之前可以显示电量，现在不显示了。\n希望支持这台新鼠标。"},
        ]
        comments = [{"number": index, "text": line} for index, line in enumerate(texts, 1001)]
        with tempfile.TemporaryDirectory() as folder:
            self.assertEqual(
                digest.priority_items(issues, comments, [], Path(folder) / "counts.json"), [],
            )

    def test_gh_slurp_preserves_brackets_and_rejects_nan_with_timeout(self):
        slurped = json.dumps([[{"number": 1, "body": "a][b"}], []])
        with patch.object(digest.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, stdout=slurped)) as run:
            rows = digest.gh("repos/a/b/issues", paginate=True)
        self.assertEqual(rows, [{"number": 1, "body": "a][b"}])
        cmd = run.call_args.args[0]
        self.assertIn("--slurp", cmd)
        self.assertEqual(cmd[-2:], ["--", "repos/a/b/issues"])
        self.assertGreater(run.call_args.kwargs.get("timeout", 0), 0)

        with patch.object(digest.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, stdout='[[{"x": NaN}]]')):
            with self.assertRaises(ValueError):
                digest.gh("repos/a/b/issues", paginate=True)

    def test_main_rejects_invalid_repo_since_and_handles_null_comment_user_and_bidi(self):
        with tempfile.TemporaryDirectory() as folder:
            for bad_argv in (
                ["issue_digest.py", "--dir", folder, "--repo", "../evil"],
                ["issue_digest.py", "--dir", folder, "--since", "2026-11-05&evil=1"],
            ):
                with self.subTest(bad_argv=bad_argv), patch.object(sys, "argv", bad_argv), \
                        patch("sys.stderr", new_callable=io.StringIO):
                    with self.assertRaises(SystemExit) as ctx:
                        digest.main()
                    self.assertNotEqual(ctx.exception.code, 0)

            malformed_issue = {"number": 2, "title": "Bad\u202e\nTitle", "body": None, "state": "open",
                               "labels": None, "created_at": "2026-11-05T01:00:00Z", "html_url": "https://example.invalid/2"}
            deleted_user_comment = {"issue_url": "https://api.github.com/repos/a/b/issues/2",
                                    "user": None, "body": "Hi\x07\x85\u2028\nThere\u2029",
                                    "created_at": "2026-11-05T02:00:00Z", "html_url": "https://example.invalid/c1"}
            non_ascii_url_comment = {"issue_url": "https://api.github.com/repos/a/b/issues/²",
                                     "user": {"login": "u"}, "body": "Skip me",
                                     "created_at": "2026-11-05T02:00:00Z", "html_url": "https://example.invalid/c2"}
            zero_url_comment = {"issue_url": "https://api.github.com/repos/a/b/issues/0",
                                "user": {"login": "u"}, "body": "Skip zero",
                                "created_at": "2026-11-05T02:00:00Z", "html_url": "https://example.invalid/c3"}
            with patch.object(sys, "argv", ["issue_digest.py", "--dir", folder, "--since", "2026-11-05T00:00:00Z"]), \
                    patch.object(digest, "known_ids", return_value={}), \
                    patch.object(digest, "gh", side_effect=[[malformed_issue], [deleted_user_comment, non_ascii_url_comment, zero_url_comment]]), \
                    patch.object(digest.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, stdout="1")), \
                    patch("builtins.print"):
                digest.main()
            md = (Path(folder) / "latest.md").read_text(encoding="utf-8")
            self.assertIn("@ghost: Hi / There", md)
            self.assertIn("Bad / Title", md)
            self.assertNotIn("Skip me", md)
            self.assertNotIn("Skip zero", md)
            for forbidden in ("\u202e", "\x07", "\x85", "\u2028", "\u2029"):
                self.assertNotIn(forbidden, md)



class IndexGateTests(unittest.TestCase):
    def test_static_metadata_gates_arbitrary_ids_without_executing_providers(self):
        with tempfile.TemporaryDirectory() as folder:
            engine = Path(folder) / "engine"
            providers = engine / "providers"
            providers.mkdir(parents=True)
            catalog = {"readers": [
                {"provider": "astro", "kinds": ["headset"]},
                {"provider": "keychron", "kinds": ["mouse"], "matchScope": "仅产品全名 Test Mouse"},
                {"provider": "jbl", "kinds": ["headset"], "matchScope": "限既有型号表及HID集合"},
            ], "nativeProfiles": []}
            (engine / "compatibility.json").write_text(json.dumps(catalog), encoding="utf-8")
            for module, name in (("astro", "Test (model identification required)"),
                                 ("keychron", "Test Mouse"), ("jbl", "Test Headset")):
                (providers / (module + ".py")).write_text(
                    'raise AssertionError("provider executed")\nVID=0x1234\nPIDS={0xABCD: '
                    + repr(name) + '}\n', encoding="utf-8")
            rows = {d["provider"]: d for d in known_ids.build_index(engine_root=engine)["devices"]}
            self.assertTrue(rows["astro"]["requiresModelMatch"])
            self.assertTrue(rows["keychron"]["requiresModelMatch"])
            self.assertFalse(rows["jbl"].get("requiresModelMatch", False))


if __name__ == "__main__":
    unittest.main()

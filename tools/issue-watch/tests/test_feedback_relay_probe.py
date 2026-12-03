"""Test the daily relay probe against fake HTTP responses."""
import base64
import io
import json
from pathlib import Path
import sys
import unittest
from unittest.mock import Mock
import urllib.error
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from issue_digest import (
    FEEDBACK_PROBE_ROUTES,
    FEEDBACK_PROBE_URL,
    NoProbeRedirect,
    feedback_relay_summary,
    probe_feedback_relay,
)


def http_error(url, status, body):
    return urllib.error.HTTPError(url, status, "fixture", {}, io.BytesIO(body))


class FeedbackRelayProbeTest(unittest.TestCase):
    def test_expected_denial_probes_all_three_shipped_routes_with_isolated_missing_issue(self):
        opener = Mock()
        opener.open.side_effect = [
            http_error(url, 403, b'{"error":"denied"}') for _, url in FEEDBACK_PROBE_ROUTES
        ]
        result = probe_feedback_relay(opener)
        self.assertTrue(result["ok"])
        self.assertFalse(result["degraded"])
        self.assertEqual((result["status"], result["error"]), (403, "denied"))
        self.assertEqual(len(result["routes"]), 3)
        self.assertEqual(FEEDBACK_PROBE_URL, "https://fb.ugnas.cc/feedback/supplement")
        self.assertEqual(
            [r["url"] for r in result["routes"]],
            [
                "https://fb.ugnas.cc/feedback/supplement",
                "https://myfinder-fb.pages.dev/feedback/supplement",
                "https://fb2.ugnas.cc/feedback/supplement",
            ],
        )
        request_ids = set()
        for call_item, (_, expected_url) in zip(opener.open.call_args_list, FEEDBACK_PROBE_ROUTES):
            request = call_item.args[0]
            self.assertEqual((request.get_method(), request.full_url), ("POST", expected_url))
            self.assertEqual(request.get_header("User-agent"), "MyFinderDeviceBattery-RelayHealth/1")
            body = json.loads(request.data)
            self.assertEqual(body["number"], 999999)
            self.assertIsNone(body["diagnostics"])
            self.assertEqual(len(base64.urlsafe_b64decode(body["replyKey"] + "=")), 32)
            self.assertEqual(uuid.UUID(body["requestId"]).version, 4)
            request_ids.add(body["requestId"])
        self.assertEqual(len(request_ids), 3)
        summary = feedback_relay_summary(result)
        self.assertIn("创建权限", summary)
        self.assertNotIn("降级", summary)
        self.assertEqual(summary.encode("gbk").decode("gbk"), summary)

    def test_backup_route_degradation_keeps_primary_ok_with_explicit_degraded_notice(self):
        opener = Mock()
        opener.open.side_effect = [
            http_error(FEEDBACK_PROBE_ROUTES[0][1], 403, b'{"error":"denied"}'),
            http_error(FEEDBACK_PROBE_ROUTES[1][1], 403, b'{"error":"denied"}'),
            http_error(FEEDBACK_PROBE_ROUTES[2][1], 502, b'{"error":"unavailable"}'),
        ]
        result = probe_feedback_relay(opener)
        self.assertTrue(result["ok"])
        self.assertTrue(result["degraded"])
        self.assertEqual([r["ok"] for r in result["routes"]], [True, True, False])
        summary = feedback_relay_summary(result)
        self.assertIn("降级", summary)
        self.assertIn("backup HTTP 502 unavailable", summary)
        self.assertIn("创建权限", summary)
        self.assertEqual(summary.encode("gbk").decode("gbk"), summary)

    def test_alerts_when_primary_fails_and_never_reports_raw_body(self):
        for status, body in (
            (403, b'{"error":"upstream details"}'),
            (503, b'{"error":"disabled"}'),
            (502, b'{"error":"unavailable"}'),
            (302, b"not json"),
        ):
            with self.subTest(status=status):
                opener = Mock()
                opener.open.side_effect = [
                    http_error(FEEDBACK_PROBE_ROUTES[0][1], status, body),
                    http_error(FEEDBACK_PROBE_ROUTES[1][1], 403, b'{"error":"denied"}'),
                    http_error(FEEDBACK_PROBE_ROUTES[2][1], 403, b'{"error":"denied"}'),
                ]
                result = probe_feedback_relay(opener)
                self.assertFalse(result["ok"])
                self.assertEqual(result["status"], status)
                summary = feedback_relay_summary(result)
                self.assertIn("异常", summary)
                self.assertNotIn("upstream details", summary)
                self.assertEqual(summary.encode("gbk").decode("gbk"), summary)
        opener = Mock()
        opener.open.side_effect = TimeoutError()
        timeout_result = probe_feedback_relay(opener)
        self.assertFalse(timeout_result["ok"])
        self.assertEqual(
            (timeout_result["status"], timeout_result["error"]),
            (None, "network_or_invalid_response"),
        )
        empty_result = probe_feedback_relay(opener, routes=())
        self.assertEqual(
            empty_result,
            {"ok": False, "degraded": False, "status": None, "error": "no_routes_configured", "routes": []},
        )
        self.assertIn("异常", feedback_relay_summary(empty_result))
        self.assertIsNone(NoProbeRedirect().redirect_request(None, None, 302, None, None, "https://example.invalid/"))

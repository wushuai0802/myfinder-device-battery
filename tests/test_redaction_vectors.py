"""Schema and satisfiability checks for the canonical cross-language redaction corpus.

contracts/redaction-vectors.json is consumed by every redactor (C# feedback/diagnostics, Python
engine/tools). Each vector says what must disappear (`mustNotContain`) and what must survive
(`mustContain`). This test keeps the corpus well-formed and proves it is satisfiable with a small
reference redactor, so a consumer failing a vector has a real bug rather than a contradictory case.
"""
from __future__ import annotations

import json
from pathlib import Path
import re
import unittest
from urllib.parse import unquote


ROOT = Path(__file__).resolve().parent.parent
CORPUS = ROOT / "contracts" / "redaction-vectors.json"
ID_RE = re.compile(r"\A(pos|neg)-[a-z0-9]+(?:-[a-z0-9]+)*-\d{3}\Z")

# Reference oracle only (not shipped): ordered, case-insensitive, CJK-boundary safe.
_MASK = "[redacted]"
_REFERENCE_RULES = tuple(re.compile(p, re.IGNORECASE) for p in (
    # MyFinder supporter / QQ / offline codes, including URL-encoded dashes; CJK may touch both ends.
    r"MF-SUP1\.[A-Za-z0-9_.-]+",
    r"MF(?:QQ|2F)(?:-|%2D)[A-Za-z0-9]+(?:(?:-|%2D)[A-Za-z0-9]+)*",
    # Vendor key shapes.
    r"gh[pousr]_[A-Za-z0-9]{20,}",
    r"github_pat_[A-Za-z0-9_]{20,}",
    r"sk-(?:[A-Za-z0-9]+-)*[A-Za-z0-9]{16,}(?:-[A-Za-z0-9]+)*",
    # Authorization schemes (prefixed, bare, folded across a line break, URL/plus encoded).
    r"(?<=Bearer)(?:\s|%20|\+)+[A-Za-z0-9._~+/=-]+",
    r"(?<=Basic)\s+[A-Za-z0-9+/=]+",
    r"(?<=Authorization: token)\s+\S+",
    # Header / query / assignment secrets.
    r"(?<=Cookie: )[^;\r\n]+",
    r"(?<=Set-Cookie: )[^;\r\n]+",
    r"(?<=X-Api-Key: )\S+",
    r"(?<=x-api-key: )\S+",
    r"(?:(?<=[?&;\s])|^)(?:X-Amz-(?:Signature|Credential|Security-Token)|X-Goog-Signature|sig|Signature|Key-Pair-Id"
    r"|token|access_token|password|auth)=[^&\s\"'#]+",
    r"(?<=token%3D)[A-Za-z0-9._~-]+",
    r"(?<=\w_TOKEN=)[^&\s]+",
    r"(?<=\w_KEY=)[^&\s]+",
    r"https://[^@\s/]+@",
))


def reference_redact(text: str) -> str:
    out = text
    for rule in _REFERENCE_RULES:
        out = rule.sub(_MASK, out)
    return out


def _load():
    raw = CORPUS.read_bytes()
    return raw, json.loads(raw.decode("utf-8"))


class RedactionCorpusSchemaTests(unittest.TestCase):
    def test_valid_utf8_json_schema_1_with_exact_keys(self):
        raw, doc = _load()
        self.assertFalse(raw.startswith(b"\xef\xbb\xbf"), "no BOM")
        self.assertEqual(set(doc), {"schema", "vectors"})
        self.assertEqual(doc["schema"], 1)
        self.assertIsInstance(doc["vectors"], list)
        self.assertTrue(120 <= len(doc["vectors"]) <= 160, len(doc["vectors"]))
        for vector in doc["vectors"]:
            with self.subTest(vector=vector.get("id")):
                self.assertEqual(set(vector), {"id", "input", "mustNotContain", "mustContain"})
                self.assertIsInstance(vector["input"], str)
                self.assertTrue(vector["input"])
                for key in ("mustNotContain", "mustContain"):
                    self.assertIsInstance(vector[key], list)
                    self.assertTrue(all(isinstance(x, str) and x for x in vector[key]))
                    self.assertEqual(len(vector[key]), len(set(vector[key])))

    def test_ids_are_unique_and_prefix_matches_polarity(self):
        _, doc = _load()
        ids = [v["id"] for v in doc["vectors"]]
        self.assertEqual(len(ids), len(set(ids)))
        for vector in doc["vectors"]:
            with self.subTest(vector=vector["id"]):
                self.assertRegex(vector["id"], ID_RE)
                if vector["id"].startswith("pos-"):
                    self.assertTrue(vector["mustNotContain"], "positive vectors name what must disappear")
                else:
                    self.assertEqual(vector["mustNotContain"], [], "negative vectors redact nothing")
                    self.assertTrue(vector["mustContain"], "negative vectors name what must survive")

    def test_positive_and_negative_vectors_are_balanced(self):
        _, doc = _load()
        positives = sum(v["id"].startswith("pos-") for v in doc["vectors"])
        negatives = len(doc["vectors"]) - positives
        self.assertGreaterEqual(min(positives, negatives) / max(positives, negatives), 0.8,
                                (positives, negatives))

    def test_expectations_are_present_in_input_and_never_contradict(self):
        _, doc = _load()
        for vector in doc["vectors"]:
            with self.subTest(vector=vector["id"]):
                for needle in vector["mustNotContain"] + vector["mustContain"]:
                    self.assertIn(needle, vector["input"])
                for keep in vector["mustContain"]:
                    for secret in vector["mustNotContain"]:
                        self.assertNotIn(secret, keep, "a kept fragment may not carry a secret")

    def test_required_coverage_categories_exist(self):
        _, doc = _load()
        text = "\n".join(v["input"] for v in doc["vectors"])
        for marker in ("密钥MFQQ-ABCD-1234-EFGH结尾", "支持者MF-SUP1.fake_payload_123456谢谢",
                       "离线MF2F-1234-5678-90AB完成", "Authorization: Bearer", "\nBearer ", "ghp_", "sk-",
                       "X-Amz-Signature=", "%3A%20Bearer%20", "\r\nHost:", "VID:PID", "电量"):
            with self.subTest(marker=marker):
                self.assertIn(marker, "\n" + text)
        categories = {v["id"].rsplit("-", 1)[0] for v in doc["vectors"]}
        for category in ("pos-cjk-token", "pos-auth-header", "pos-bare-bearer", "pos-http-multiline",
                         "pos-github-token", "pos-api-key", "pos-presigned-url", "pos-url-encoded",
                         "neg-hw-benign"):
            self.assertIn(category, categories)

    def test_only_synthetic_tokens(self):
        _, doc = _load()
        for vector in doc["vectors"]:
            for secret in vector["mustNotContain"]:
                if re.match(r"(?i)(gh[pousr]_|github_pat_|sk-)", secret):
                    with self.subTest(vector=vector["id"], secret=secret[:12]):
                        self.assertIn("fake", secret.lower())

    def test_corpus_is_satisfiable_by_the_reference_redactor(self):
        _, doc = _load()
        for vector in doc["vectors"]:
            with self.subTest(vector=vector["id"]):
                out = reference_redact(vector["input"])
                decoded = unquote(out)
                for secret in vector["mustNotContain"]:
                    self.assertNotIn(secret, out)
                    self.assertNotIn(unquote(secret), decoded)
                for keep in vector["mustContain"]:
                    self.assertIn(keep, out)
                if vector["id"].startswith("neg-"):
                    self.assertEqual(out, vector["input"], "benign diagnostics are left untouched")


if __name__ == "__main__":
    unittest.main()

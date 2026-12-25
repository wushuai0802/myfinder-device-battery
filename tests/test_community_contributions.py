"""Unit tests for tools/validate_community_contributions.py."""
from __future__ import annotations

import json
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
if str(ROOT / "tools") not in sys.path:
    sys.path.insert(0, str(ROOT / "tools"))

import validate_community_contributions as vcc  # noqa: E402


def _sample_valid_family(
    family_id: str = "sample_mouse_ro",
    vid: str = "363C",
    pid: str = "AA01",
    interface: int | None = 2,
    product_string: str | None = None,
) -> dict:
    dev = {"vendorId": vid, "productId": pid, "name": "Sample Mouse"}
    if product_string is not None:
        dev["productString"] = product_string
    doc = {
        "schema": 1,
        "id": family_id,
        "name": "Sample Read-Only Mouse",
        "kind": "mouse",
        "verificationLevel": "C",
        "source": {
            "project": "community-contribution",
            "url": "https://github.com/wushuai0802/myfinder-device-battery",
            "revision": "2026-12-25",
            "license": "AGPL-3.0-only",
            "evidence": "Read-only query verified on sample device.",
        },
        "devices": [dev],
        "collections": [{"usagePage": "FFA0", "usage": "0002"}],
        "reports": {
            "input": {"id": "0B", "length": 64},
            "output": {"id": "0B", "length": 64},
        },
        "reads": [
            {
                "name": "battery",
                "transport": "output",
                "request": "0B 13 00",
                "timeoutMs": 300,
                "maxReads": 8,
                "reply": {
                    "match": [{"at": 0, "eq": "0B"}, {"at": 1, "eq": "13"}],
                    "percent": {"at": 18, "min": 1, "max": 100},
                },
            }
        ],
    }
    if interface is not None:
        doc["interface"] = interface
    return doc


def _sample_valid_skin(skin_id: str = "community-emerald-test") -> dict:
    return {
        "$schema": "./skin.schema.json",
        "schema": 1,
        "schemaVersion": "1.2",
        "minTier": "free",
        "id": skin_id,
        "name": "翡翠玻璃测试皮肤",
        "category": "card",
        "author": "community-dev",
        "description": "Zero-script declarative v1.2 skin",
        "tokens": {
            "surface": "#121E1CF0",
            "accent": "#10B981",
            "textPrimary": "#ECFDF5",
            "textSecondary": "#A7F3D0",
        },
        "canvas": {
            "width": 240,
            "height": 120,
            "padding": 12,
            "cornerRadius": 16,
            "background": "$surface",
            "borderColor": "#10B98188",
            "borderWidth": 1,
            "texture": "none",
            "effect": "none",
        },
        "layout": {
            "mode": "vertical",
            "itemWidth": 216,
            "itemHeight": 42,
            "gap": 8,
            "columns": 1,
            "maxDevices": 4,
        },
        "deviceTemplate": [
            {
                "type": "text",
                "x": 10,
                "y": 8,
                "width": 120,
                "height": 20,
                "text": "{name}",
                "color": "$textPrimary",
                "fontSize": 13,
            },
            {
                "type": "bar",
                "x": 10,
                "y": 30,
                "width": 180,
                "height": 6,
                "color": "$accent",
                "trackColor": "#FFFFFF22",
            },
        ],
    }


class CommunityContributionsValidatorTests(unittest.TestCase):
    def test_repo_builtin_families_and_skins_pass_100_percent(self) -> None:
        fam_count, fam_errors = vcc.validate_families_dir(vcc.BUILTIN_FAMILIES_DIR)
        skin_count, skin_errors = vcc.validate_skins_dir(vcc.BUILTIN_SKINS_DIR)
        self.assertEqual(fam_errors, [], f"Builtin family errors: {fam_errors}")
        self.assertEqual(skin_errors, [], f"Builtin skin errors: {skin_errors}")
        self.assertGreaterEqual(fam_count, 64)
        self.assertGreaterEqual(skin_count, 26)
        self.assertEqual(vcc.main(["--check-repo"]), 0)

    def test_family_rejects_unsigned_active_hid_write_fields(self) -> None:
        cases = [
            ("write", {"write": "0B 99 01"}),
            ("set_dpi", {"set_dpi": {"stages": [800, 1600]}}),
            ("flash", {"flash": True}),
            ("send_raw_write", {"send_raw_write": "0B FF 00"}),
            ("command_type_write", {"command_type": "write"}),
            ("read_only_false", {"readOnly": False}),
        ]
        for label, extra_field in cases:
            with self.subTest(case=label):
                with tempfile.TemporaryDirectory(prefix="wp11-fam-write-") as tmp:
                    doc = _sample_valid_family()
                    doc["reads"][0].update(extra_field)
                    (Path(tmp) / "bad.json").write_text(json.dumps(doc), encoding="utf-8")
                    _, errs = vcc.validate_families_dir(Path(tmp))
                    self.assertTrue(errs, f"Expected failure for {label}")
                    self.assertTrue(
                        any("forbidden" in e or "non-read-only" in e for e in errs),
                        f"Expected write/read-only error for {label}, got {errs}",
                    )

    def test_family_rejects_non_readonly_transport(self) -> None:
        with tempfile.TemporaryDirectory(prefix="wp11-fam-transport-") as tmp:
            doc = _sample_valid_family()
            doc["reads"][0]["transport"] = "write"
            (Path(tmp) / "bad.json").write_text(json.dumps(doc), encoding="utf-8")
            _, errs = vcc.validate_families_dir(Path(tmp))
            self.assertTrue(any("transport" in e for e in errs), f"Got errors: {errs}")

    def test_family_rejects_vid_pid_interface_product_string_collision(self) -> None:
        with tempfile.TemporaryDirectory(prefix="wp11-fam-dup-") as tmp:
            doc_a = _sample_valid_family("fam_a", "363C", "AA01", interface=2, product_string="G04 Pro")
            doc_b = _sample_valid_family("fam_b", "363C", "AA01", interface=2, product_string="g04 pro")
            (Path(tmp) / "fam_a.json").write_text(json.dumps(doc_a), encoding="utf-8")
            (Path(tmp) / "fam_b.json").write_text(json.dumps(doc_b), encoding="utf-8")
            _, errs = vcc.validate_families_dir(Path(tmp))
            self.assertTrue(any("conflicts with" in e for e in errs), f"Got errors: {errs}")

    def test_family_allows_same_vid_pid_with_distinct_product_string_or_interface(self) -> None:
        with tempfile.TemporaryDirectory(prefix="wp11-fam-ok-") as tmp:
            doc_a = _sample_valid_family("fam_a", "363C", "AA01", interface=2, product_string="Model A")
            doc_b = _sample_valid_family("fam_b", "363C", "AA01", interface=2, product_string="Model B")
            doc_c = _sample_valid_family("fam_c", "363C", "AA01", interface=3, product_string="Model A")
            (Path(tmp) / "fam_a.json").write_text(json.dumps(doc_a), encoding="utf-8")
            (Path(tmp) / "fam_b.json").write_text(json.dumps(doc_b), encoding="utf-8")
            (Path(tmp) / "fam_c.json").write_text(json.dumps(doc_c), encoding="utf-8")
            count, errs = vcc.validate_families_dir(Path(tmp))
            self.assertEqual(count, 3)
            self.assertEqual(errs, [])

    def test_family_enforces_rate_gate_and_timeout_floors(self) -> None:
        with tempfile.TemporaryDirectory(prefix="wp11-fam-rate-") as tmp:
            bad_rate = _sample_valid_family("fam_fast")
            bad_rate["rate_gate"] = {"min_interval_ms": 100}
            (Path(tmp) / "fast.json").write_text(json.dumps(bad_rate), encoding="utf-8")
            _, errs = vcc.validate_families_dir(Path(tmp))
            self.assertTrue(any("rate gate" in e for e in errs), f"Got errors: {errs}")

        with tempfile.TemporaryDirectory(prefix="wp11-fam-timeout-") as tmp:
            bad_timeout = _sample_valid_family("fam_tight")
            bad_timeout["reads"][0]["timeoutMs"] = 10
            (Path(tmp) / "tight.json").write_text(json.dumps(bad_timeout), encoding="utf-8")
            _, errs = vcc.validate_families_dir(Path(tmp))
            self.assertTrue(any("timeoutMs" in e for e in errs), f"Got errors: {errs}")

    def test_skin_v12_valid_passes(self) -> None:
        with tempfile.TemporaryDirectory(prefix="wp11-skin-ok-") as tmp:
            (Path(tmp) / "emerald.json").write_text(
                json.dumps(_sample_valid_skin(), ensure_ascii=False), encoding="utf-8"
            )
            count, errs = vcc.validate_skins_dir(Path(tmp))
            self.assertEqual(count, 1)
            self.assertEqual(errs, [])

    def test_skin_v12_rejects_scripts_urls_traversal_eval_and_disallowed_fields(self) -> None:
        mutations = [
            ("script_tag", lambda s: s["deviceTemplate"][0].__setitem__("text", "<script>alert(1)</script>")),
            ("javascript_uri", lambda s: s.__setitem__("description", "javascript:alert(1)")),
            ("https_url", lambda s: s.__setitem__("description", "see https://evil.example/a.png")),
            ("http_url", lambda s: s.__setitem__("author", "http://evil.example")),
            ("eval_call", lambda s: s["deviceTemplate"][0].__setitem__("text", "eval('1+1')")),
            ("path_traversal", lambda s: s["deviceTemplate"].append({"type": "image", "src": "../../secret.png"})),
            ("executable_field", lambda s: s["deviceTemplate"][0].__setitem__("onClick", "run()")),
            ("unknown_top_field", lambda s: s.__setitem__("customScript", "noop")),
        ]
        for label, mutate in mutations:
            with self.subTest(case=label):
                with tempfile.TemporaryDirectory(prefix="wp11-skin-bad-") as tmp:
                    doc = _sample_valid_skin()
                    mutate(doc)
                    (Path(tmp) / "bad.json").write_text(json.dumps(doc, ensure_ascii=False), encoding="utf-8")
                    _, errs = vcc.validate_skins_dir(Path(tmp))
                    self.assertTrue(errs, f"Expected skin validation error for {label}")

    def test_skin_v12_validates_colors_and_canvas_bounds(self) -> None:
        with tempfile.TemporaryDirectory(prefix="wp11-skin-bounds-") as tmp:
            bad = _sample_valid_skin()
            bad["canvas"]["width"] = 4096
            bad["canvas"]["background"] = "rgb(1,2,3)"
            (Path(tmp) / "bad.json").write_text(json.dumps(bad, ensure_ascii=False), encoding="utf-8")
            _, errs = vcc.validate_skins_dir(Path(tmp))
            self.assertTrue(any("canvas.width" in e for e in errs), f"Got errors: {errs}")
            self.assertTrue(any("canvas.background" in e for e in errs), f"Got errors: {errs}")


if __name__ == "__main__":
    unittest.main()

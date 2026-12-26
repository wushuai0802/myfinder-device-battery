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
    passive: bool = True,
) -> dict:
    dev = {"vendorId": vid, "productId": pid, "name": "Sample Mouse"}
    if product_string is not None:
        dev["productString"] = product_string
    if passive:
        reports = {"input": {"id": "0B", "length": 64}}
        reads = [
            {
                "name": "battery",
                "transport": "listen",
                "timeoutMs": 300,
                "maxReads": 8,
                "reply": {
                    "match": [{"at": 0, "eq": "0B"}, {"at": 1, "eq": "13"}],
                    "percent": {"at": 18, "min": 1, "max": 100},
                },
            }
        ]
    else:
        reports = {
            "input": {"id": "0B", "length": 64},
            "output": {"id": "0B", "length": 64},
        }
        reads = [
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
        ]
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
        "reports": reports,
        "reads": reads,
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
        self.assertEqual(skin_count, 24)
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

    def test_family_rejects_vid_pid_product_string_collision_even_across_interfaces(self) -> None:
        with tempfile.TemporaryDirectory(prefix="wp11-fam-dup-") as tmp:
            doc_a = _sample_valid_family("fam_a", "363C", "AA01", interface=2, product_string="G04 Pro")
            doc_b = _sample_valid_family("fam_b", "363C", "AA01", interface=3, product_string="g04 pro")
            (Path(tmp) / "fam_a.json").write_text(json.dumps(doc_a), encoding="utf-8")
            (Path(tmp) / "fam_b.json").write_text(json.dumps(doc_b), encoding="utf-8")
            _, errs = vcc.validate_families_dir(Path(tmp))
            self.assertTrue(any("conflicts with" in e for e in errs), f"Got errors: {errs}")

    def test_family_allows_same_vid_pid_with_distinct_product_string(self) -> None:
        with tempfile.TemporaryDirectory(prefix="wp11-fam-ok-") as tmp:
            doc_a = _sample_valid_family("fam_a", "363C", "AA01", interface=2, product_string="Model A")
            doc_b = _sample_valid_family("fam_b", "363C", "AA01", interface=2, product_string="Model B")
            (Path(tmp) / "fam_a.json").write_text(json.dumps(doc_a), encoding="utf-8")
            (Path(tmp) / "fam_b.json").write_text(json.dumps(doc_b), encoding="utf-8")
            count, errs = vcc.validate_families_dir(Path(tmp))
            self.assertEqual(count, 2)
            self.assertEqual(errs, [])

    def test_family_blocks_unaudited_and_tampered_active_hid_frames(self) -> None:
        # 1. Brand-new community family with active output query frame must be blocked
        with tempfile.TemporaryDirectory(prefix="wp13-fam-active-new-") as tmp:
            doc = _sample_valid_family("new_community_active", passive=False)
            (Path(tmp) / "new_community_active.json").write_text(json.dumps(doc), encoding="utf-8")
            _, errs = vcc.validate_families_dir(Path(tmp))
            self.assertTrue(
                any("unaudited active HID query/wake-up frame" in e for e in errs),
                f"Expected unaudited active frame rejection, got: {errs}",
            )

        # 2. Tampering 1 byte of an audited built-in active family must be blocked
        with tempfile.TemporaryDirectory(prefix="wp13-fam-active-tamper-") as tmp:
            builtin_path = vcc.BUILTIN_FAMILIES_DIR / "ajazz_aj200.json"
            doc = json.loads(builtin_path.read_text(encoding="utf-8"))
            req_bytes = doc["reads"][0]["request"].split()
            req_bytes[-1] = "FF" if req_bytes[-1].upper() != "FF" else "FE"
            doc["reads"][0]["request"] = " ".join(req_bytes)
            (Path(tmp) / "ajazz_aj200.json").write_text(json.dumps(doc), encoding="utf-8")
            _, errs = vcc.validate_families_dir(Path(tmp))
            self.assertTrue(
                any("active HID query/wake-up frame modified" in e for e in errs),
                f"Expected modified active frame rejection, got: {errs}",
            )

        # 3. Adding an unaudited wake-up prelude to an audited family must be blocked
        with tempfile.TemporaryDirectory(prefix="wp13-fam-prelude-tamper-") as tmp:
            builtin_path = vcc.BUILTIN_FAMILIES_DIR / "ajazz_aj200.json"
            doc = json.loads(builtin_path.read_text(encoding="utf-8"))
            doc["reads"][0]["prelude"] = ["0B 99 01"]
            (Path(tmp) / "ajazz_aj200.json").write_text(json.dumps(doc), encoding="utf-8")
            _, errs = vcc.validate_families_dir(Path(tmp))
            self.assertTrue(
                any("active HID query/wake-up frame modified" in e for e in errs),
                f"Expected prelude tamper rejection, got: {errs}",
            )

        # 4. Pure passive listen-only community family still passes
        with tempfile.TemporaryDirectory(prefix="wp13-fam-passive-ok-") as tmp:
            doc = _sample_valid_family("community_passive_only", passive=True)
            (Path(tmp) / "community_passive_only.json").write_text(json.dumps(doc), encoding="utf-8")
            count, errs = vcc.validate_families_dir(Path(tmp))
            self.assertEqual(count, 1)
            self.assertEqual(errs, [])

    def test_family_enforces_poll_execution_budget_and_rate_gate(self) -> None:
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

        with tempfile.TemporaryDirectory(prefix="wp13-fam-budget-") as tmp:
            bad_budget = _sample_valid_family("fam_heavy")
            bad_budget["reads"] = [
                {
                    "name": f"r{i}",
                    "transport": "listen",
                    "timeoutMs": 3000,
                    "maxReads": 40,
                    "reply": {
                        "match": [{"at": 0, "eq": "0B"}],
                        "percent": {"at": 18, "min": 1, "max": 100},
                    },
                }
                for i in range(4)
            ]
            (Path(tmp) / "fam_heavy.json").write_text(json.dumps(bad_budget), encoding="utf-8")
            _, errs = vcc.validate_families_dir(Path(tmp))
            self.assertTrue(any("combined polling execution budget" in e for e in errs), f"Got errors: {errs}")
            self.assertTrue(any("combined maxReads budget" in e for e in errs), f"Got errors: {errs}")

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

    @staticmethod
    def _sample_v13_skin() -> dict:
        doc = _sample_valid_skin("community-adaptive-test")
        doc["schemaVersion"] = "1.3"
        doc["lightTokens"] = {"surface": "#F8FAFCF0", "textPrimary": "#0F172AFF", "track": "#0F172A1A", "halo": "#FFFFFFD8"}
        doc["darkTokens"] = {"surface": "#101828E2", "textPrimary": "#F8FAFCFF"}
        doc["canvas"]["borderGradient"] = {
            "angle": 34, "width": 1.1,
            "stops": [{"at": 0, "color": "#FFFFFF80"}, {"at": 48, "color": "$border"}, {"at": 100, "color": "#FFFFFF40"}],
        }
        doc["elements"] = [{"type": "haze", "x": 0, "y": 0, "width": 200, "height": 120, "color": "$accentSoft"}]
        doc["deviceTemplate"].append({
            "type": "bar", "x": 8, "y": 40, "width": 100, "height": 8, "trackColor": "$track", "barStyle": "tube",
            "valueSource": "budsLeft", "lip": True, "innerShadow": {"dx": 0, "dy": 1.5, "blur": 3, "color": "#00000080"},
        })
        return doc

    def test_skin_v13_valid_passes_and_same_fields_are_rejected_in_v12(self) -> None:
        doc = self._sample_v13_skin()
        self.assertEqual(vcc.validate_skin_document(doc, "adaptive.json")[1], [])

        doc["schemaVersion"] = "1.2"
        text = "\n".join(vcc.validate_skin_document(doc, "adaptive.json")[1])
        for needle in ("lightTokens", "darkTokens", "borderGradient", "haze", "innerShadow", "barStyle", "valueSource", "unknown design token '$track'"):
            self.assertIn(needle, text)

        # A v1.2 skin may still not define the v1.3 token names.
        old = _sample_valid_skin()
        old["tokens"] = dict(old.get("tokens", {}), track="#FFFFFF1C")
        self.assertTrue(any("disallowed key(s): ['track']" in e for e in vcc.validate_skin_document(old, "old.json")[1]))

    def test_skin_v13_rejects_malformed_additions(self) -> None:
        ring = lambda *ats: [{"at": at, "color": "#FFFFFFFF"} for at in ats]
        mutations = {
            "one_stop": lambda s: s["canvas"]["borderGradient"].__setitem__("stops", ring(0)),
            "not_from_zero": lambda s: s["canvas"]["borderGradient"].__setitem__("stops", ring(10, 100)),
            "not_increasing": lambda s: s["canvas"]["borderGradient"].__setitem__("stops", ring(0, 50, 50, 100)),
            "ring_width": lambda s: s["canvas"]["borderGradient"].__setitem__("width", 9),
            "ring_extra_key": lambda s: s["canvas"]["borderGradient"].__setitem__("onClick", "x"),
            "unknown_light_token": lambda s: s["lightTokens"].__setitem__("glow", "#FFFFFFFF"),
            "bad_dark_color": lambda s: s["darkTokens"].__setitem__("surface", "red"),
            "bar_style": lambda s: s["deviceTemplate"][-1].__setitem__("barStyle", "liquid"),
            "value_source": lambda s: s["deviceTemplate"][-1].__setitem__("valueSource", ["percent"]),
            "lip": lambda s: s["deviceTemplate"][-1].__setitem__("lip", 1),
            "shadow_blur": lambda s: s["deviceTemplate"][-1]["innerShadow"].__setitem__("blur", 99),
            "shadow_shape": lambda s: s["deviceTemplate"][-1].__setitem__("innerShadow", "#000000FF"),
            "unknown_token_ref": lambda s: s["elements"][0].__setitem__("color", "$glow"),
        }
        for label, mutate in mutations.items():
            with self.subTest(case=label):
                doc = self._sample_v13_skin()
                mutate(doc)
                self.assertTrue(vcc.validate_skin_document(doc, "bad.json")[1], f"Expected an error for {label}")

    def test_skin_v12_rejects_non_finite_floats_bad_src_segments_and_schemes(self) -> None:
        # 1. Non-finite floats (NaN / Infinity) rejected directly in validate_skin_document
        for bad_val in (float("nan"), float("inf"), float("-inf")):
            doc = _sample_valid_skin()
            doc["canvas"]["gradientAngle"] = bad_val
            doc["deviceTemplate"][0]["x"] = bad_val
            _, errs = vcc.validate_skin_document(doc, "nonfinite.json")
            self.assertTrue(any("canvas.gradientAngle" in e for e in errs), f"Got errors: {errs}")
            self.assertTrue(any("deviceTemplate[0].x" in e for e in errs), f"Got errors: {errs}")

        # 2. Unsafe relative asset path segments aligned with SkinModel.cs
        bad_srcs = [
            "a//b.png",
            "./icon.png",
            "CON.png",
            "sub/nul.png",
            "dir./icon.png",
            "icon.png:stream",
            "sub /icon.png",
        ]
        for bad_src in bad_srcs:
            with self.subTest(src=bad_src):
                doc = _sample_valid_skin()
                doc["deviceTemplate"].append({"type": "image", "src": bad_src})
                _, errs = vcc.validate_skin_document(doc, "badsrc.json")
                self.assertTrue(any(".src" in e for e in errs), f"Expected src rejection for {bad_src}, got {errs}")

        # 3. Extended URI schemes rejected
        for scheme_str in ("ftp://evil/x", "ws://127.0.0.1/x", "data:image/svg+xml,<svg/>", "ms-msdt:/id", "blob:https://x"):
            with self.subTest(scheme=scheme_str):
                doc = _sample_valid_skin()
                doc["description"] = scheme_str
                _, errs = vcc.validate_skin_document(doc, "badscheme.json")
                self.assertTrue(errs, f"Expected scheme rejection for {scheme_str}")


if __name__ == "__main__":
    unittest.main()

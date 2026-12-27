"""Offline tests for tools/agent-kit (template, prompt and simulator)."""
from __future__ import annotations

import contextlib
import importlib.util
import io
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

ROOT = Path(__file__).resolve().parents[1]
KIT = ROOT / "tools" / "agent-kit"
if str(ROOT / "engine") not in sys.path:
    sys.path.insert(0, str(ROOT / "engine"))

from families import spec  # noqa: E402

_loader = importlib.util.spec_from_file_location("agent_kit_simulate_family", KIT / "simulate_family.py")
sim = importlib.util.module_from_spec(_loader)
_loader.loader.exec_module(sim)

TEMPLATE = KIT / "family-template.json"
DESCRIPTOR = ["--vid", "FFFF", "--pid", "0001", "--product-string", "EXAMPLE 2.4G Receiver",
              "--usage-page", "FF00", "--usage", "0001", "--input-len", "16"]


def frame(percent=76, charging=1, header=0xA1, length=16):
    data = bytearray(length)
    data[0:2] = bytes((0x05, header))
    data[4], data[5] = percent, charging
    data[-1] = (0x55 - sum(data)) & 0xFF
    return data


def hex_of(data):
    return bytes(data).hex(" ")


class AgentKitTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.folder = Path(folder.name)
        self.document = json.loads(TEMPLATE.read_text(encoding="utf-8"))

    def run_cli(self, *argv, path=TEMPLATE):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = sim.main([str(path), "--json", *argv])
        result = json.loads(out.getvalue())
        self.assertEqual(code, 0 if result["ok"] else 1)
        return result

    def write(self, document):
        path = self.folder / "candidate.json"
        path.write_text(json.dumps(document), encoding="utf-8")
        return path

    def reason(self, data, path=TEMPLATE):
        result = self.run_cli("--sample-hex", hex_of(data), path=path)
        self.assertFalse(result["ok"])
        return result["samples"][0]["reason"]

    def test_template_is_a_valid_passive_placeholder(self):
        family = spec.parse_family(self.document)
        self.assertEqual(family.id, "example_vendor_mouse")
        self.assertEqual([r.transport for r in family.reads], ["listen"])
        self.assertTrue(all(d.vendor_id == 0xFFFF for d in family.devices))
        self.assertTrue(any("placeholder" in n for n in self.run_cli()["notes"]))

    def test_valid_reply(self):
        result = self.run_cli("--sample-hex", hex_of(frame()), "--sample-hex", hex_of(frame(9, 0)), *DESCRIPTOR)
        self.assertTrue(result["ok"], result)
        self.assertEqual([(s["percent"], s["charging"]) for s in result["samples"]], [(76, True), (9, False)])
        self.assertTrue(result["descriptor"]["ok"])

    def test_bad_replies(self):
        bad_sum = frame()
        bad_sum[-1] ^= 1
        self.assertEqual(self.reason(bad_sum), "reply checksum")
        self.assertEqual(self.reason(frame(header=0xA2)), "reply header")
        self.assertEqual(self.reason(frame(length=15)), "reply length")
        self.assertIn("the report only 16", self.reason(frame(length=17)))
        self.assertEqual(self.reason(frame(percent=101)), "percent out of range")

    def test_request_echo_is_not_an_answer(self):
        self.document["reports"]["output"] = {"id": "05", "length": 16}
        self.document["reads"][0].update(transport="output", request="05 A1")
        path = self.write(self.document)
        echo = bytearray(16)
        echo[0:2] = b"\x05\xa1"
        self.assertIn("request read back", self.reason(echo, path))
        result = self.run_cli("--sample-hex", hex_of(frame()), path=path)
        self.assertTrue(result["ok"], result)
        self.assertTrue(any("maintainer must audit" in n for n in result["notes"]))

    def test_descriptor_gating(self):
        for option, value in (("--vid", "FFFE"), ("--pid", "0002"), ("--product-string", "Other"),
                              ("--usage-page", "FF01"), ("--usage", "0002"), ("--input-len", "17")):
            with self.subTest(option=option):
                args = list(DESCRIPTOR)
                args[args.index(option) + 1] = value
                result = self.run_cli("--sample-hex", hex_of(frame()), *args)
                self.assertFalse(result["ok"])
                self.assertEqual(len(result["descriptor"]["problems"]), 1)
        self.assertIn("EXAMPLE 2.4G Receiver", self.run_cli("--vid", "FFFF", "--pid", "0001")["descriptor"]["problems"][0])
        self.assertFalse(self.run_cli("--interface", "2")["descriptor"]["ok"])

    def test_write_and_script_fields_are_rejected(self):
        for field, value in (("write", "05 01"), ("script", "print(1)"), ("flash", True)):
            with self.subTest(field=field):
                result = self.run_cli("--sample-hex", hex_of(frame()), path=self.write({**self.document, field: value}))
                self.assertFalse(result["ok"])
                self.assertIn(field, result["errors"][0])
        self.document["reads"][0]["transport"] = "write"
        self.assertFalse(self.run_cli(path=self.write(self.document))["ok"])

    def test_excluded_product_ids(self):
        # Passes with and without native excludeProductIds support in the engine.
        path = self.write({**self.document, "excludeProductIds": ["0BAD"]})
        self.assertTrue(self.run_cli("--sample-hex", hex_of(frame()), *DESCRIPTOR, path=path)["ok"])
        args = list(DESCRIPTOR)
        args[args.index("--pid") + 1] = "0BAD"
        problems = self.run_cli(*args, path=path)["descriptor"]["problems"]
        self.assertIn("is excluded", problems[0])
        for value in (["0001"], "0BAD", ["BAD"]):
            with self.subTest(value=value):
                self.assertFalse(self.run_cli(path=self.write({**self.document, "excludeProductIds": value}))["ok"])

    def test_conflict_with_builtin_family_and_broken_json(self):
        self.document["devices"] = [{"vendorId": "258A", "productId": "002F", "name": "Copy"}]
        result = self.run_cli(path=self.write(self.document))
        self.assertTrue(any("redragon_m690_pro" in e for e in result["errors"]), result)
        path = self.folder / "broken.json"
        path.write_text('{"schema": 1, "schema": 1}', encoding="utf-8")
        self.assertIn("duplicate JSON key", self.run_cli(path=path)["errors"][0])
        self.assertFalse(self.run_cli(path=self.folder / "missing.json")["ok"])

    def test_works_without_the_community_validator(self):
        with mock.patch.object(sim, "community", None):
            result = self.run_cli("--sample-hex", hex_of(frame()))
        self.assertTrue(result["ok"])
        self.assertTrue(any("not checked" in n for n in result["notes"]))

    def test_readable_output_and_usage_errors(self):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            self.assertEqual(sim.main([str(TEMPLATE), "--sample-hex", hex_of(frame())]), 0)
        self.assertIn("76%, charging: yes", out.getvalue())
        self.assertIn("RESULT: PASS", out.getvalue())
        for argv in (["--sample-hex", "05 A"], ["--vid", "FFFF"], ["--usage", "1"], ["--input-len", "0"], ["--pid", "12345"]):
            with self.subTest(argv=argv), contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as stop:
                sim.main([str(TEMPLATE), *argv])
            self.assertEqual(stop.exception.code, 2)

    def test_prompt_covers_the_hard_rules(self):
        text = (KIT / "AGENT-PROMPT.md").read_text(encoding="utf-8")
        self.assertGreater(len(text), 1000)
        for term in ("usagePage", "productString", "excludeProductIds", "checksum", "simulate_family.py",
                     "family-template.json", "DFU", "factory reset", "只读", "不编造"):
            self.assertIn(term, text)
        self.assertNotIn("planned for 2.2.0", text)

    def test_two_stage_probe_and_cross_family_arbitration(self):
        doc = {
            **self.document,
            "probeVendorIds": ["FFFF", "093A"],
            "excludeProductIds": ["0DF0"],
        }
        path = self.write(doc)
        # 1. Stage 1 exact row succeeds even without --probe.
        exact_res = self.run_cli("--sample-hex", hex_of(frame()), *DESCRIPTOR, path=path)
        self.assertTrue(exact_res["ok"], exact_res)

        # 2. Listed VID:PID with mismatched productString NEVER falls back to stage-2 probe, even with --probe.
        wrong_name = list(DESCRIPTOR)
        wrong_name[wrong_name.index("--product-string") + 1] = "Different Product"
        no_fallback = self.run_cli("--sample-hex", hex_of(frame()), "--probe", *wrong_name, path=path)
        self.assertFalse(no_fallback["ok"])
        self.assertIn("needs product string", no_fallback["descriptor"]["problems"][0])

        # 3. Unlisted PID on probeVendorIds is rejected by default (probing off) and accepted only with --probe.
        unlisted = list(DESCRIPTOR)
        unlisted[unlisted.index("--pid") + 1] = "0099"
        default_off = self.run_cli("--sample-hex", hex_of(frame()), *unlisted, path=path)
        self.assertFalse(default_off["ok"])
        self.assertIn("without --probe", default_off["descriptor"]["problems"][0])
        probed_ok = self.run_cli("--sample-hex", hex_of(frame()), "--probe", *unlisted, path=path)
        self.assertTrue(probed_ok["ok"], probed_ok)
        self.assertTrue(any("stage-2 probeVendorIds" in n for n in probed_ok["notes"]))

        # 4. Excluded bootloader/DFU PID is blocked even with --probe.
        dfu_args = list(DESCRIPTOR)
        dfu_args[dfu_args.index("--pid") + 1] = "0DF0"
        dfu_res = self.run_cli("--sample-hex", hex_of(frame()), "--probe", *dfu_args, path=path)
        self.assertFalse(dfu_res["ok"])
        self.assertIn("is excluded", dfu_res["descriptor"]["problems"][0])

        # 5. Cross-family arbitration: builtin exact pair (093A:EB02 Ninjutso Sora V3) yields and is never claimed by stage-2 probe.
        sora_args = ["--vid", "093A", "--pid", "EB02", "--product-string", "Ninjutso Sora V3",
                     "--usage-page", "FF00", "--usage", "0001", "--input-len", "16"]
        sora_res = self.run_cli("--sample-hex", hex_of(frame()), "--probe", *sora_args, path=path)
        self.assertFalse(sora_res["ok"])
        self.assertIn("yields to an exact listed device", sora_res["descriptor"]["problems"][0])


if __name__ == "__main__":
    unittest.main()

"""Offline loader-2 identity, arbitration and adapter boundaries."""
import json
import tempfile
import unittest
from dataclasses import replace
from pathlib import Path
from unittest.mock import patch

import families
from families import dpi, memory, spec
from device_pack import parse_pack
from test_families import XIBERIA, collection


def ref(fid="dareu_jm_24g", pid=0xFEEE):
    base = families.builtin_families()[fid]
    return {"familyRef": fid, "familyRevision": families.family_revision(fid),
            "devices": [{"vendorId": f"{base.vendor_ids[0]:04X}", "productId": f"{pid:04X}", "name": "Fixture"}]}


def parse(*rows, loader=2):
    return parse_pack(json.dumps(dict(format="myfinder-device-pack", loader=loader, packVersion=5,
                                      keyId="test", createdAt="2026-12-27T00:00:00Z",
                                      entries=[], disabled=[], families=list(rows))))


class PackRefs(unittest.TestCase):
    def setUp(self):
        self.addCleanup(families.set_pack_families, ())
        self.addCleanup(families.set_probe_enabled, False)

    def test_all_builtin_refs_and_publication(self):
        from scripts.validate_device_pack import build
        rows = [ref(fid, 0xFA00 + i) for i, fid in enumerate(families.builtin_families())]
        with tempfile.TemporaryDirectory() as folder:
            source = Path(folder) / "source.json"
            source.write_text(json.dumps(dict(entries=[], disabled=[], families=rows)), encoding="utf8")
            result = parse_pack(build(source, 5))
        self.assertEqual((result.loader, result.diagnostic()["accepted"], result.rejected), (2, len(rows), ()))
        self.assertEqual(len(rows), 64)
        families.set_pack_families(result.families, result.family_refs)
        for r in result.family_refs:
            base = families.builtin_families()[r.family_id]
            current = families.families()[r.family_id]
            self.assertIs(current.reads, base.reads)
            self.assertEqual(current.pack_device_pairs, r.pairs)
            self.assertIs(dpi.adapter_for(current), dpi.adapter_for(base))
            self.assertIsNone(dpi.adapter_for(replace(current)))
        families.set_pack_families(())
        self.assertFalse(any(f.pack_device_pairs for f in families.families().values()))

    def test_revision_identity_and_protocol_override(self):
        for row, reason in [(dict(ref(), familyRevision="bad"), "family_revision_mismatch"),
                            (dict(ref(), reads=[]), "invalid_family_ref_fields"),
                            (dict(ref(), familyRef="unknown"), "unknown_family_ref"),
                            (ref(pid=0x1156), "builtin_id_conflict"),
                            (dict(ref(), devices=[]), "family_identity_mismatch")]:
            with self.subTest(reason=reason):
                result = parse(row, ref("xiberia"))
                self.assertEqual(result.rejected, ("families[0]: " + reason,))
                self.assertEqual(result.diagnostic()["accepted"], 1)
        self.assertFalse(parse(ref(), loader=1).loaded)
        self.assertEqual(len(parse(ref(), ref()).rejected), 2)

    def test_legacy_pack_cannot_introduce_an_output_command(self):
        row = dict(XIBERIA, id="unreviewed", devices=ref("xiberia")["devices"])
        row["reads"] = [dict(row["reads"][0], request="55 12 34")]
        self.assertEqual(parse(row).rejected, ("families[0]: unreviewed_query",))

    def test_exact_always_wins_even_on_product_string_mismatch(self):
        mixed = spec.parse_family(dict(XIBERIA, id="mixed", probeVendorIds=["36F9"],
                                       excludeProductIds=["FEDA"]))
        other = spec.parse_family(dict(XIBERIA, id="other", devices=[], probeVendorIds=["36F9"]))
        with patch.object(families, "_families", {"mixed": mixed, "other": other}):
            for enabled in (False, True):
                families.set_probe_enabled(enabled)
                self.assertEqual(len(families.select([collection()])[0]), 1)
                self.assertFalse(families.select([collection(product_string="other")])[0])
                self.assertFalse(families.wants_caps(0x36F9, 0xFEDA, 0xFF90, 1))
                self.assertFalse(families.select([collection(product_id=0xFEDA)])[0])
                self.assertFalse(families.select([collection(product_id=0xFEDB)])[0])  # ambiguous
        with patch.object(families, "_families", {"mixed": mixed}):
            self.assertEqual(len(families.select([collection(product_id=0xFEDB)])[0]), 1)

    def test_probe_anomaly_quarantine_survives_force_and_restore(self):
        state = memory.ReadMemory()
        for name in ["a", "b"]:
            state.record("mix", "unit-x", name, "anomaly", probe=True)
        copy = memory.ReadMemory()
        copy.restore(state.snapshot())
        self.assertTrue(copy.quarantined("mix", "unit-x"))
        self.assertFalse(copy.plan("mix", "unit-x", ["a", "b", "c"], True, allow_retire_recovery=True))
        self.assertEqual(copy.plan("mix", "unit-y", ["a"]), ["a"])
        copy.disable("mix", "unit-x", False)
        self.assertEqual(copy.plan("mix", "unit-x", ["a", "b"]), ["a", "b"])

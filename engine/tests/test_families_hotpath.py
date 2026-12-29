"""Hot-path tests for families.select()'s collection index, vendor_ids() cache and the
batched inventory used by FamiliesProvider.

The index may only narrow which families select() visits. ``_legacy_select`` below is the
pre-optimization select() body kept verbatim as the reference: every randomized or
constructed input must give the same (chosen, notes) -- same items, same order, same count.
"""
import copy
import json
import random
import re
import sys
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import families
from families import (
    _RECEIVER_PARENTS,
    _XIBERIA_CONSTANT_OUTPUT_FAMILIES,
    _XIBERIA_FF90_ONLY_TARGETS,
    _arbitration,
    _int_tuple,
    _valid_hid_path,
    _xiberia_constant_output_proven,
    active,
    probe_device_for,
    probe_enabled,
    proven,
    spec,
)
from providers import families as provider_module
from providers import hidlist

XIBERIA = json.loads((Path(families.__file__).with_name("builtin") / "xiberia.json").read_text(encoding="utf-8"))


def _legacy_select(infos):
    """The select() implementation before the collection index cache, unchanged."""
    if not infos:
        return [], []
    rows = [row for row in infos if isinstance(row, dict)]
    if not rows:
        return [], []
    chosen, notes = [], []
    ff90_by_pid = {}
    current = active()
    probe_on = probe_enabled()
    listed, excluded = _arbitration(current)
    for family in current:
        matches = []
        for info in rows:
            col = _int_tuple(info, "usage_page", "usage")
            if col is None or col not in family.collections:
                continue
            if hasattr(family, "port_matches") and not family.port_matches(info):
                continue
            if family.interface is not None:
                iface = info.get("interface_number")
                if type(iface) is not int or iface != family.interface:
                    continue
            device = probe_device_for(family, info, probe_on, listed, excluded)
            if device is None:
                continue
            if (family.id, device.vendor_id, device.product_id) in _RECEIVER_PARENTS:
                parent = info.get("physical_id")
                expected = rf"pnp:usb\\vid_{device.vendor_id:04x}&pid_{device.product_id:04x}(?:&rev_[0-9a-f]{{4}})?\\[^\\/\s\x00-\x1f]+"
                if not isinstance(parent, str) or not re.fullmatch(expected, parent, re.I | re.ASCII):
                    continue
            if family.id == "xiberia" and (device.vendor_id, device.product_id) in _XIBERIA_FF90_ONLY_TARGETS:
                vid, pid = device.vendor_id, device.product_id
                target_key = (vid, pid)
                if target_key not in ff90_by_pid:
                    ff90_by_pid[target_key] = [
                        row for row in rows
                        if _int_tuple(row, "vendor_id", "product_id", "usage_page", "usage") == (vid, pid, 0xFF90, 1)
                    ]
                    if len(ff90_by_pid[target_key]) != 1:
                        notes.append(f"xiberia: {len(ff90_by_pid[target_key])} {pid:04X} FF90 collections, expected one")
                if len(ff90_by_pid[target_key]) != 1 or info is not ff90_by_pid[target_key][0]:
                    continue
            matches.append((device, info))
        if not matches:
            continue
        if family.id == "durgod_k330w_passive":
            endpoints = [i for i in rows if _int_tuple(i, "vendor_id", "product_id", "usage_page", "usage") == (0x2F68, 0x8041, 0xFFC2, 2)]
            if (len(endpoints) != 1 or endpoints[0].get("manufacturer_string") != "Hoksi Technology"
                    or type(endpoints[0].get("release_number")) is not int
                    or endpoints[0].get("release_number") != 0x0111):
                continue
        proved = [(d, i) for d, i in matches if proven(family, i) and _valid_hid_path(i.get("path"))]
        if (len(proved) == 1 and family.id in _XIBERIA_CONSTANT_OUTPUT_FAMILIES
                and _xiberia_constant_output_proven(family, proved[0][1])):
            vid, pid = proved[0][0].vendor_id, proved[0][0].product_id
            ff90_rows = [row for row in rows
                         if _int_tuple(row, "vendor_id", "product_id", "usage_page", "usage") == (vid, pid, 0xFF90, 1)]
            if len(ff90_rows) != 1:
                notes.append(f"xiberia: {len(ff90_rows)} {pid:04X} FF90 collections, expected one")
                continue
        if len(proved) != 1:
            notes.append(f"{family.id}: {len(matches)} candidate collection(s), {len(proved)} with report proof; nothing sent")
            continue
        chosen.append((family, proved[0][0], proved[0][1]))
    probes = [(d.vendor_id, d.product_id) for f, d, _ in chosen
              if (d.vendor_id, d.product_id) not in listed]
    if len(probes) != len(set(probes)):
        notes.append("ambiguous vendor probes for the same device; nothing sent to that pair")
        chosen = [(f, d, i) for f, d, i in chosen if probes.count((d.vendor_id, d.product_id)) <= 1]
    return chosen, notes


def _signature(result):
    chosen, notes = result
    # Probe-stage device rows are built fresh on each call, so compare them by value.
    return [(id(f), (d.vendor_id, d.product_id, d.name, d.product_string), id(i))
            for f, d, i in chosen], list(notes)


def _row_for(family, collection=None, device=None, **changes):
    """A collection row that matches and proves one listed device/collection of a family."""
    device = device or family.devices[0]
    col = collection or family.collections[0]
    row = {
        "vendor_id": device.vendor_id,
        "product_id": device.product_id,
        "product_string": device.product_string or "",
        "usage_page": col[0],
        "usage": col[1],
        "path": f"path-{device.vendor_id:04x}-{device.product_id:04x}-{col[0]:04x}-{col[1]:04x}-{device.name}",
        "physical_id": rf"pnp:usb\vid_{device.vendor_id:04x}&pid_{device.product_id:04x}\receiver",
    }
    for prefix, report in (("input", family.input_report), ("output", family.output_report),
                           ("feature", family.feature_report)):
        if report is not None:
            row[prefix + "_report_length"] = report.length
            row[prefix + "_report_sizes"] = {str(report.report_id): report.length}
    if family.interface is not None:
        row["interface_number"] = family.interface
    row.update(changes)
    return row


def _row_pool():
    pool = []
    for family in families.builtin_families().values():
        try:
            base = _row_for(family)
        except IndexError:
            continue
        pool.append(base)
        pool.append({k: v for k, v in base.items()
                     if not k.endswith("_report_sizes")})            # listed, not proven
        pool.append(dict(base, path=""))                            # proven shape, invalid path
        pool.append(dict(base, usage_page=0xFFFF, usage=0x00FF))    # wrong collection
        if family.collections:
            page, usage = family.collections[-1]
            pool.append(dict(base, usage_page=page, usage=usage))
        if len(family.devices) > 1:
            pool.append(_row_for(family, device=family.devices[-1]))
    pool.extend([
        {"usage_page": "not-an-int", "usage": 1},
        {"vendor_id": 0x36F9, "product_id": 0xF016, "usage_page": 0xFF90, "usage": 1},
        {},
    ])
    return pool


class SelectEquivalenceTests(unittest.TestCase):
    def assert_same_as_legacy(self, infos):
        new_result = families.select(infos)
        legacy_result = _legacy_select(infos)   # reads the same active registry state
        self.assertEqual(_signature(new_result), _signature(legacy_result))

    def test_randomized_inputs_match_the_legacy_selection(self):
        pool = _row_pool()
        rnd = random.Random(20261230)
        for _ in range(250):
            count = rnd.randint(0, 6)
            rows = [dict(rnd.choice(pool)) for _ in range(count)]
            self.assert_same_as_legacy(rows)
        # Every builtin row on its own, and its common perturbations.
        for row in pool:
            self.assert_same_as_legacy([row])

    def test_real_multi_collection_device_shapes_match_the_legacy_selection(self):
        loaded = families.builtin_families()
        for family_id in ("xiberia", "razer_blackshark_v3", "dareu_jm_24g", "misiom_aries_pro",
                          "durgod_k330w_passive", "ajazz_aj200"):
            family = loaded[family_id]
            rows = [_row_for(family, collection=col) for col in family.collections]
            self.assert_same_as_legacy(rows)
            self.assert_same_as_legacy([dict(r, path="") for r in rows])
            self.assert_same_as_legacy(rows + [dict(rows[0], physical_id="collection:unknown")])

    def test_probe_on_and_pack_family_still_match_the_legacy_selection(self):
        self.addCleanup(families.set_probe_enabled, False)
        self.addCleanup(families.set_pack_families, ())
        document = copy.deepcopy(XIBERIA)
        document.update(id="pack_hotpath_probe", devices=[], probeVendorIds=["ABCD"])
        document["collections"] = [{"usagePage": "FF90", "usage": "0002"}]
        pack_family = spec.parse_family(document)
        families.set_pack_families([pack_family])
        base_probe = {
            "vendor_id": 0xABCD, "product_id": 0x0001, "product_string": "Mystery",
            "usage_page": 0xFF90, "usage": 0x0002, "path": "probe-path",
            "physical_id": r"pnp:usb\vid_abcd&pid_0001\receiver",
            "input_report_length": 64, "input_report_sizes": {"85": 64},
            "output_report_length": 64, "output_report_sizes": {"85": 64},
        }
        xiberia_rows = [_row_for(families.builtin_families()["xiberia"], collection=col)
                        for col in families.builtin_families()["xiberia"].collections]
        rnd = random.Random(4242)
        for probe_on in (False, True):
            families.set_probe_enabled(probe_on)
            rows = [base_probe] + xiberia_rows
            self.assert_same_as_legacy(rows)
            for _ in range(40):
                sample = []
                for _ in range(rnd.randint(1, 5)):
                    row = dict(base_probe, vendor_id=rnd.choice([0xABCD, 0x36F9]),
                               product_id=rnd.choice([0x0001, 0xF016, 0xF0F0]))
                    sample.append(dict(rnd.choice(rows + [row])))
                self.assert_same_as_legacy(sample)


class SelectIndexCacheTests(unittest.TestCase):
    def setUp(self):
        self.addCleanup(families.set_probe_enabled, False)
        self.addCleanup(families.set_pack_families, ())
        self.xiberia = families.builtin_families()["xiberia"]
        self.row = _row_for(self.xiberia, collection=(0xFF90, 1), device=next(
            d for d in self.xiberia.devices if d.product_id == 0xF016))

    def test_selection_index_is_reused_until_the_registry_changes(self):
        chosen, _ = families.select([self.row])
        self.assertEqual([f.id for f, _, _ in chosen], ["xiberia"])
        first = families._selection_cache
        self.assertIsNotNone(first)
        families.select([self.row])
        self.assertIs(families._selection_cache, first)   # untouched registry: cached view
        families.set_probe_enabled(not families.probe_enabled())
        self.assertIs(families._selection_cache, first)   # index does not depend on probe mode
        families.set_pack_families(())
        self.assertIsNone(families._selection_cache)      # pack update drops derived views

    def test_pack_change_invalidates_the_selection_index(self):
        probe_row = {
            "vendor_id": 0xABCD, "product_id": 0x0001, "product_string": "Mystery",
            "usage_page": 0xFF90, "usage": 0x0002, "path": "probe-path",
            "physical_id": r"pnp:usb\vid_abcd&pid_0001\receiver",
            "input_report_length": 64, "input_report_sizes": {"85": 64},
            "output_report_length": 64, "output_report_sizes": {"85": 64},
        }
        families.set_probe_enabled(True)
        self.assertEqual(families.select([probe_row]), ([], []))
        document = copy.deepcopy(XIBERIA)
        document.update(id="pack_hotpath_probe", devices=[], probeVendorIds=["ABCD"])
        document["collections"] = [{"usagePage": "FF90", "usage": "0002"}]
        families.set_pack_families([spec.parse_family(document)])
        chosen, notes = families.select([probe_row])
        self.assertEqual([f.id for f, _, _ in chosen], ["pack_hotpath_probe"])
        self.assertEqual(notes, [])
        families.set_pack_families(())
        self.assertEqual(families.select([probe_row]), ([], []))

    def test_select_follows_a_patched_active_list(self):
        families.select([self.row])                        # warm the cache for the real registry
        other = families.builtin_families()["razer_blackshark_v3"]
        with patch.object(families, "active", return_value=[other]):
            self.assertEqual(families.select([self.row]), ([], []))
        with patch.object(families, "active", return_value=[]):
            self.assertEqual(families.select([self.row]), ([], []))
        with patch.object(families, "active", return_value=[self.xiberia]):
            chosen, _ = families.select([self.row])
            self.assertEqual([f.id for f, _, _ in chosen], ["xiberia"])


class VendorIdsCacheTests(unittest.TestCase):
    def setUp(self):
        self.addCleanup(families.set_pack_families, ())

    def test_vendor_ids_is_a_cached_tuple_that_follows_the_registry(self):
        base = families.vendor_ids()
        self.assertIsInstance(base, tuple)
        self.assertTrue(all(type(v) is int for v in base))
        self.assertIn(0x36F9, base)
        self.assertIs(families.vendor_ids(), base)
        document = copy.deepcopy(XIBERIA)
        document.update(id="pack_hotpath", devices=[{"vendorId": "ABCD", "productId": "0001", "name": "Pack"}])
        families.set_pack_families([spec.parse_family(document)])
        with_pack = families.vendor_ids()
        self.assertIn(0xABCD, with_pack)
        self.assertEqual(with_pack, tuple(sorted(set(base) | {0xABCD})))
        families.set_pack_families(())
        self.assertEqual(families.vendor_ids(), base)

    def test_vendor_ids_follows_a_patched_families_registry(self):
        base = families.vendor_ids()                       # warm the cache
        self.assertIn(0x36F9, base)
        xiberia = families.builtin_families()["xiberia"]
        with patch.object(families, "families", return_value={xiberia.id: xiberia}):
            self.assertEqual(families.vendor_ids(), xiberia.vendor_ids)
        with patch.object(families, "families", return_value={}):
            self.assertEqual(families.vendor_ids(), ())
        self.assertEqual(families.vendor_ids(), base)


class ProviderInventoryTests(unittest.TestCase):
    """FamiliesProvider._inventory() enumerates every family vendor over one HID path listing."""

    def setUp(self):
        self._saved = (hidlist.hid, hidlist.interface_paths)
        self.addCleanup(self._restore)
        hidlist._cache.clear()
        hidlist._short_at.clear()
        hidlist._stats.update({"hidapi": 0, "cached": 0, "skipped": 0, "short": 0})

    def _restore(self):
        hidlist.hid, hidlist.interface_paths = self._saved

    def test_inventory_reads_interface_paths_once_and_keeps_oserror_diag(self):
        paths = frozenset({r"\?\hid#vid_36f9&pid_f016&col1#a",
                           r"\?\hid#vid_260d&pid_1261&col1#b"})
        reads = []
        calls = []

        def fake_paths():
            reads.append(1)
            return paths

        def fake_enum(vid=0):
            calls.append(vid)
            if vid == 0x260D:
                raise OSError("private path")
            if vid == 0x36F9:
                return [{"path": r"\?\hid#vid_36f9&pid_f016&col1#a", "vendor_id": 0x36F9, "product_id": 0xF016}]
            return []

        hidlist.interface_paths = fake_paths
        hidlist.hid = type("Hid", (), {"enumerate": staticmethod(fake_enum)})()
        provider = provider_module.FamiliesProvider(running=lambda names: False)
        rows = provider._inventory()
        self.assertEqual(len(reads), 1)
        self.assertEqual(len(rows), 1)
        self.assertEqual(rows[0]["product_id"], 0xF016)
        # Every family vendor is attempted in order; absent vendors never reach hidapi.
        self.assertEqual(calls, [0x260D, 0x36F9])
        self.assertEqual(provider.diagnostics(),
                         ["enumeration failed for 260d: nothing sent"])
        self.assertEqual(hidlist.stats()["skipped"], len(families.vendor_ids()) - 2)


if __name__ == "__main__":
    unittest.main()

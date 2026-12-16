"""Regression tests for engine core hardening (Batch N3):
processes, hid_guard, device_pack, families core/spec/dpi, and rate_gate.
"""
from __future__ import annotations

import copy
import itertools
import json
import math
from pathlib import Path
import sys
import types
import unittest
from unittest.mock import patch

TESTS_DIR = Path(__file__).resolve().parent
ENGINE_DIR = TESTS_DIR.parent
for _p in (str(TESTS_DIR), str(ENGINE_DIR)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

import _hidstub  # noqa: F401, E402
import device_pack as DP  # noqa: E402
import families  # noqa: E402
from families import dpi as FDPI  # noqa: E402
from families import processes  # noqa: E402
from families import spec as FSPEC  # noqa: E402
import hid_guard as HG  # noqa: E402
from rate_gate import ReceiverRateGate  # noqa: E402

XIBERIA = json.loads((Path(families.__file__).with_name("builtin") / "xiberia.json").read_text(encoding="utf-8"))


class _FakeRawHid:
    def __init__(self, path=None):
        self.opened_paths = [path] if path is not None else []
        self.writes = []
        self.output_reports = []
        self.closed = 0

    def open_path(self, path):
        self.opened_paths.append(path)

    def write(self, data):
        self.writes.append(data)
        return len(data)

    def set_output_report(self, data):
        self.output_reports.append(data)
        return len(data)

    def close(self):
        self.closed += 1


class _CallableApi:
    def __init__(self, fn):
        self._fn = fn
        self.restype = None
        self.argtypes = None

    def __call__(self, *args):
        return self._fn(*args)


class ProcessesHardeningTests(unittest.TestCase):
    def setUp(self):
        processes._reset_cache()

    def tearDown(self):
        processes._reset_cache()

    def test_win32_toolhelp_pins_system32_and_bounds_loop(self):
        calls = []

        class _FakeKernel:
            def __init__(self):
                self.closed = []
                self.next_calls = 0
                self.CreateToolhelp32Snapshot = _CallableApi(lambda flags, pid: 0x1234)
                self.Process32FirstW = _CallableApi(self._first)
                self.Process32NextW = _CallableApi(self._next)
                self.CloseHandle = _CallableApi(self._close)

            def _first(self, handle, entry_ptr):
                entry_ptr._obj.exe = "same_proc.exe"
                return 1

            def _next(self, handle, entry_ptr):
                self.next_calls += 1
                entry_ptr._obj.exe = "same_proc.exe"
                return 1

            def _close(self, handle):
                self.closed.append(handle)
                return 1

        fake_kernel = _FakeKernel()

        def fake_windll(name, **kwargs):
            calls.append((name, kwargs))
            return fake_kernel

        with patch.object(processes.sys, "platform", "win32"), \
                patch.object(processes.c, "WinDLL", side_effect=fake_windll, create=True):
            names = processes._names()

        self.assertEqual(names, frozenset({"same_proc.exe"}))
        self.assertEqual(len(calls), 1)
        self.assertEqual(calls[0][0], "kernel32")
        self.assertEqual(calls[0][1].get("winmode"), 0x00000800)
        self.assertEqual(fake_kernel.next_calls, 16384)
        self.assertEqual(fake_kernel.closed, [0x1234])

    def test_nan_or_bool_clock_falls_back_without_poisoning_cache(self):
        reads = [frozenset({"alpha.exe"}), frozenset({"beta.exe"})]

        def fake_names():
            return reads.pop(0)

        with patch.object(processes, "_names", side_effect=fake_names), \
                patch.object(processes.time, "monotonic", side_effect=[100.0, 120.0]):
            self.assertEqual(processes.snapshot(clock=lambda: float("nan")), frozenset({"alpha.exe"}))
            self.assertEqual(processes.snapshot(clock=lambda: True), frozenset({"beta.exe"}))


class HidGuardHardeningTests(unittest.TestCase):
    def test_to_bytes_rejects_out_of_range_and_oversized_payloads(self):
        for bad in ([-1], [256], [0x01, 300], b"\x00" * (HG.MAX_HID_PAYLOAD_BYTES + 1)):
            with self.subTest(bad=type(bad).__name__):
                with self.assertRaises(ValueError):
                    HG._to_bytes(bad)
        with self.assertRaises(ValueError):
            HG._to_bytes(itertools.repeat(0))
        with self.assertRaises(ValueError):
            HG._to_bytes(bytearray(HG.MAX_HID_PAYLOAD_BYTES + 1))
        with self.assertRaises(ValueError):
            HG._to_bytes(memoryview(b"\x01" * (HG.MAX_HID_PAYLOAD_BYTES + 1)))

    def test_non_string_provider_fails_closed(self):
        for bad in (123, object(), ["logitech"]):
            pol = HG.policy_for(bad, allow_dpi_write=True)
            self.assertTrue(pol.read_only)
            self.assertEqual(pol.tier, HG.WriteTier.TIER_0_FORBIDDEN)
            self.assertEqual(pol.provider, "")

    def test_open_path_and_device_cls_reject_nul_or_empty_even_with_unrestricted_paths(self):
        pol = HG.policy_for("logitech", allowed_paths=HG.UNRESTRICTED_PATHS)
        dev = HG.GuardedHidDevice(_FakeRawHid(), pol)
        for bad in ("", "   ", b"", b"   ", "hid\x00path", b"hid\x00path"):
            with self.subTest(bad=bad):
                with self.assertRaises(HG.HidWriteBlockedError):
                    dev.open_path(bad)

        fake_mod = types.ModuleType("hid")
        fake_mod.device = _FakeRawHid
        fake_mod.Device = _FakeRawHid
        with patch.dict(sys.modules, {"hid": fake_mod}):
            with HG.guard_hid_context("logitech", allowed_paths=HG.UNRESTRICTED_PATHS):
                with self.assertRaises(HG.HidWriteBlockedError):
                    fake_mod.Device(path=b"\\\\?\\hid#vid_046d\x00bad")
                with self.assertRaises(HG.HidWriteBlockedError):
                    fake_mod.Device(path="   ")

    def test_device_cls_with_path_records_opened_path_for_set_output_report(self):
        fake_mod = types.ModuleType("hid")
        fake_mod.device = _FakeRawHid
        fake_mod.Device = _FakeRawHid
        scoped = b"\\\\?\\hid#vid_046d&pid_c548"
        with patch.dict(sys.modules, {"hid": fake_mod}):
            with HG.guard_hid_context("logitech", allowed_paths=[scoped]):
                dev = fake_mod.Device(path=scoped)
                self.assertIsInstance(dev, HG.GuardedHidDevice)
                # Valid Logitech short register read (0x10 0x01 0x81 0x07 ...)
                n = dev.set_output_report([0x10, 1, 0x81, 0x07, 0, 0, 0])
                self.assertEqual(n, 7)

    def test_bind_driver_queries_rejects_non_dict_info(self):
        pol = HG.policy_for("driver_queries", allowed_paths=["\\\\?\\hid#test"])
        dev = HG.GuardedHidDevice(_FakeRawHid(), pol)
        for bad in (None, "path", 42, []):
            with self.assertRaises(HG.HidWriteBlockedError):
                dev.bind_driver_queries(bad)


class DevicePackAndFamiliesHardeningTests(unittest.TestCase):
    def test_match_and_select_inventory_reject_bool_and_malformed_rows(self):
        m = DP.Match(vendor_id=1, product_id=0, interface_number=0)
        self.assertFalse(m.matches({"vendor_id": True, "product_id": False, "interface_number": False}))
        self.assertFalse(m.matches(None))
        self.assertTrue(m.matches({"vendor_id": 1, "product_id": 0, "interface_number": 0}))

        pack = DP.DevicePack(loaded=True, version=1, entries=(), disabled=())
        inv = [
            "bad-row",
            {"vendor_id": [1], "product_id": 2},
            {"vendor_id": True, "product_id": False},
            {"vendor_id": 0x046D, "product_id": 0xC548},
        ]
        selected = pack.select_inventory("logitech", inv)
        self.assertEqual(len(selected), 3)

    def test_family_spec_rejects_bool_vid_pid_and_bad_source_metadata(self):
        raw = copy.deepcopy(XIBERIA)
        raw["devices"] = [{"vendorId": "0001", "productId": "0000", "name": "Demo"}]
        fam = FSPEC.parse_family(raw)
        self.assertIsNone(fam.device_for(True, False, None))
        self.assertIsNone(fam.device_for([1], 0, None))
        self.assertIsNotNone(fam.device_for(1, 0, None))

        for bad_source_patch in (
            {"file": "bad\x00name"},
            {"file": "bidi\u202ename"},
            {"origin": 123},
            {"origin": "x" * 601},
        ):
            bad_raw = copy.deepcopy(raw)
            bad_raw["source"] = dict(bad_raw["source"], **bad_source_patch)
            with self.subTest(bad_source_patch=bad_source_patch):
                with self.assertRaises(FSPEC.SpecError):
                    FSPEC.parse_family(bad_raw)

    def test_families_core_rejects_bool_unhashable_and_nul_paths(self):
        self.assertFalse(families.wants_caps(True, False, 1, 1))
        self.assertFalse(families.wants_caps([1], 2, 3, 4))
        self.assertEqual(families.listed_fallback_directions(True, 1, 1, 1), ())
        self.assertEqual(families.listed_fallback_directions("a", 1, 1, 1), ())

        doc = copy.deepcopy(XIBERIA)
        doc["id"] = "test_sel_n3"
        doc["collections"] = [{"usagePage": "FF00", "usage": "0001"}]
        doc["interface"] = 0
        doc["devices"] = [{"vendorId": "1234", "productId": "5678", "name": "Demo"}]
        fake_family = FSPEC.parse_family(doc)
        caps = {
            "input_report_length": 64,
            "input_report_sizes": {"85": 64},
            "output_report_length": 64,
            "output_report_sizes": {"85": 64},
        }
        infos = [
            "not-a-dict",
            {"vendor_id": 0x1234, "product_id": 0x5678, "usage_page": 0xFF00, "usage": 1,
             "interface_number": False, "path": b"ok-path", **caps},
            {"vendor_id": 0x1234, "product_id": 0x5678, "usage_page": 0xFF00, "usage": 1,
             "interface_number": 0, "path": b"bad\x00path", **caps},
            {"vendor_id": [0x1234], "product_id": 0x5678, "usage_page": 0xFF00, "usage": 1,
             "interface_number": 0, "path": b"ok-path", **caps},
            {"vendor_id": 0x1234, "product_id": 0x5678, "usage_page": 0xFF00, "usage": 1,
             "interface_number": 0, "path": b"valid-path", **caps},
        ]
        with patch.object(families, "active", return_value=(fake_family,)):
            picked, notes = families.select(infos)
        self.assertEqual(len(picked), 1)
        self.assertEqual(picked[0][2]["path"], b"valid-path")
        self.assertEqual(notes, [])


class FamiliesDpiHardeningTests(unittest.TestCase):
    def _family_and_info(self):
        fam = families.load()["dareu_jm_24g"]
        info = {
            "vendor_id": 0x260D,
            "product_id": 0x1105,
            "usage_page": 0xFF00,
            "usage": 1,
            "interface_number": 1,
            "path": b"\\\\?\\hid#dareu_n3",
        }
        return fam, info

    def test_inactive_stage_value_edit_reports_aligned_confirmed_dpi(self):
        fam, info = self._family_and_info()
        stages = [800, 1600, 3200]

        class _Adapter:
            REVISION = 1
            MAX_WRITES = 1
            MAX_QUERY_WRITES = 2
            MIN_DPI = 400
            MAX_DPI = 6400
            DPI_STEP = 100

            @staticmethod
            def read_stages(dev, inf):
                return {"current": stages[0], "stages": list(stages), "activeStageIndex": 0}

            @staticmethod
            def select_stage(dev, inf, idx):
                return None

            @staticmethod
            def set_dpi_value(dev, inf, slot_idx, value):
                stages[slot_idx] = value

        with patch.object(FDPI, "adapter_for", return_value=_Adapter):
            view, target, _ = FDPI.read(_FakeRawHid(), fam, info)
            res = FDPI.select(
                _FakeRawHid(), fam, info, target,
                value=2400, expected_dpi=800, target_token=view["targetToken"],
                mode="value", stage_index=1,
            )
        self.assertTrue(res["success"])
        self.assertEqual(res["confirmedDpi"], 2400)
        self.assertEqual(res["dpi"]["current"], 800)
        self.assertEqual(stages[1], 2400)

    def test_null_active_stage_index_falls_back_to_zero_without_typeerror(self):
        fam, info = self._family_and_info()
        stages = [800, 1600]

        class _Adapter:
            REVISION = 1
            MAX_WRITES = 1
            MAX_QUERY_WRITES = 2
            MIN_DPI = 400
            MAX_DPI = 6400
            DPI_STEP = 100

            @staticmethod
            def read_stages(dev, inf):
                return {"current": stages[0], "stages": list(stages), "activeStageIndex": None}

            @staticmethod
            def select_stage(dev, inf, idx):
                return None

            @staticmethod
            def set_dpi_value(dev, inf, slot_idx, value):
                stages[slot_idx] = value

        with patch.object(FDPI, "adapter_for", return_value=_Adapter):
            view, target, _ = FDPI.read(_FakeRawHid(), fam, info)
            res = FDPI.select(
                _FakeRawHid(), fam, info, target,
                value=1200, expected_dpi=800, target_token=view["targetToken"],
                mode="value",
            )
        self.assertTrue(res["success"])
        self.assertEqual(res["confirmedDpi"], 1200)
        self.assertEqual(stages[0], 1200)

    def test_malformed_target_stages_or_unserializable_target_rejected(self):
        fam, info = self._family_and_info()

        class _Adapter:
            REVISION = 1
            MAX_WRITES = 1
            MAX_QUERY_WRITES = 2

        with patch.object(FDPI, "adapter_for", return_value=_Adapter):
            res_unser = FDPI.select(_FakeRawHid(), fam, info, {"family": fam.id, "bad": object()}, 800, 800, "tok")
            self.assertEqual(res_unser["error"], "dpi_invalid_target")

            bad_target = {"family": fam.id, "stages": "800"}
            tok = FDPI.token(bad_target)
            res_stages = FDPI.select(_FakeRawHid(), fam, info, bad_target, 800, 800, tok)
            self.assertEqual(res_stages["error"], "dpi_invalid_target")


class RateGateHardeningTests(unittest.TestCase):
    def test_sanitizes_nan_negative_bool_params_and_clock(self):
        gate = ReceiverRateGate(
            clock=lambda: float("nan"),
            min_interval=float("nan"),
            settle_seconds=-5.0,
            startup_window=True,
            backoff_base=float("inf"),
            backoff_max=1.0,
            gone_reset=-1.0,
        )
        self.assertTrue(math.isfinite(gate._min_interval) and gate._min_interval > 0)
        self.assertTrue(math.isfinite(gate._settle_seconds) and gate._settle_seconds >= 0)
        self.assertTrue(math.isfinite(gate._startup_window) and gate._startup_window >= 0)
        self.assertGreaterEqual(gate._backoff_max, gate._backoff_base)
        self.assertGreater(gate._gone_reset, 0)

        t = gate._now(None)
        self.assertTrue(math.isfinite(t))
        t_bool = gate._now(True)
        self.assertTrue(math.isfinite(t_bool))

        gate2 = ReceiverRateGate(clock=lambda: 100.0, min_interval=float("nan"), backoff_base=10.0, backoff_max=2.0)
        self.assertEqual(gate2._backoff_max, 10.0)
        ok, cached = gate2.should_query("rx1", now=100.0)
        self.assertTrue(ok)
        self.assertIsNone(cached)
        gate2.record_result("rx1", None, now=100.0)
        ok_soon, _ = gate2.should_query("rx1", now=105.0)
        self.assertFalse(ok_soon)
        ok_after, _ = gate2.should_query("rx1", now=111.0)
        self.assertTrue(ok_after)


if __name__ == "__main__":
    unittest.main()

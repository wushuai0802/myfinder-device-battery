"""Offline unit tests for hardened PR #2115 (families read prelude) and Rapoo passive-only fix (#2117/#2113)."""
from __future__ import annotations

import copy
import json
import pathlib
import sys
import types
import unittest
from unittest.mock import patch

ENGINE = pathlib.Path(__file__).resolve().parent.parent
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

sys.modules.setdefault("hid", types.SimpleNamespace(device=lambda: None, enumerate=lambda *a, **k: []))

from families import runner, spec
from providers import rapoo_vt9


class _FakeClock:
    def __init__(self):
        self.t = 0.0

    def __call__(self):
        self.t += 0.01
        return self.t


class _FakeHidDev:
    def __init__(self, responses, *, feature_responses=None, fail_write_prefix=None):
        self.writes = []
        self.feature_writes = []
        self._responses = list(responses)
        self._feature_responses = list(feature_responses or [])
        self._fail_write_prefix = fail_write_prefix

    def write(self, data):
        raw = bytes(data)
        self.writes.append(raw)
        if self._fail_write_prefix and raw.startswith(self._fail_write_prefix):
            return 0
        return len(raw)

    def read(self, length, timeout_ms=0):
        if self._responses:
            return self._responses.pop(0)
        return []

    def send_feature_report(self, data):
        raw = bytes(data)
        self.feature_writes.append(raw)
        return len(raw)

    def get_feature_report(self, rid, length):
        if self._feature_responses:
            return self._feature_responses.pop(0)
        return []


def _load_xiberia():
    path = ENGINE / "families" / "builtin" / "xiberia.json"
    return spec.parse_family(json.loads(path.read_text(encoding="utf-8")))


class TestFamiliesPreludeHardened(unittest.TestCase):
    def test_xiberia_t10_status_carries_prelude(self):
        fam = _load_xiberia()
        t10 = next(r for r in fam.reads if r.name == "t10_status")
        self.assertEqual(t10.prelude, (bytes([0x55, 0xAA, 0x55, 0xAA, 0x55]),))
        self.assertEqual(t10.prelude_delay_ms, 2500)

    def test_online_device_never_sends_prelude(self):
        fam = _load_xiberia()
        t10 = next(r for r in fam.reads if r.name == "t10_status")
        online_frame = bytearray(64)
        online_frame[:8] = bytes([0x55, 0x10, 0x01, 0x0B, 0x01, 0x64, 0x2A, 0x4B])  # 75%
        dev = _FakeHidDev([list(online_frame)])
        sleeps = []
        out = runner.run(dev, fam, t10, clock=_FakeClock(), sleep=sleeps.append)
        self.assertEqual((out.kind, out.level), ("reading", 75))
        self.assertEqual(len(dev.writes), 1)
        self.assertEqual(sleeps, [])

    def test_cold_asleep_device_sends_prelude_once_then_reads_battery(self):
        fam = _load_xiberia()
        t10 = next(r for r in fam.reads if r.name == "t10_status")
        asleep_frame = bytearray(64)
        asleep_frame[:8] = bytes([0x55, 0x10, 0x01, 0x08, 0x00, 0x64, 0x2A, 0x00])
        online_frame = bytearray(64)
        online_frame[:8] = bytes([0x55, 0x10, 0x01, 0x0B, 0x01, 0x64, 0x2A, 0x4B])  # 75%
        # After sleep, _drain reads until empty ([]) then ask() gets online_frame
        dev = _FakeHidDev([list(asleep_frame), [], list(online_frame)])
        sleeps = []
        out = runner.run(dev, fam, t10, clock=_FakeClock(), sleep=sleeps.append)
        self.assertEqual((out.kind, out.level), ("reading", 75))
        self.assertEqual(len(dev.writes), 3)
        self.assertEqual(dev.writes[0][:3], bytes([0x55, 0x10, 0x01]))
        self.assertEqual(dev.writes[1][:5], bytes([0x55, 0xAA, 0x55, 0xAA, 0x55]))
        self.assertEqual(len(dev.writes[1]), 64)
        self.assertEqual(dev.writes[2][:3], bytes([0x55, 0x10, 0x01]))
        self.assertEqual(sleeps, [2.5])

    def test_still_asleep_after_prelude_returns_asleep_without_loop(self):
        fam = _load_xiberia()
        t10 = next(r for r in fam.reads if r.name == "t10_status")
        asleep_frame = bytearray(64)
        asleep_frame[:8] = bytes([0x55, 0x10, 0x01, 0x08, 0x00, 0x64, 0x2A, 0x00])
        dev = _FakeHidDev([list(asleep_frame), [], list(asleep_frame)])
        sleeps = []
        out = runner.run(dev, fam, t10, clock=_FakeClock(), sleep=sleeps.append)
        self.assertEqual(out.kind, "asleep")
        self.assertEqual(len(dev.writes), 3)
        self.assertEqual(sleeps, [2.5])

    def test_silent_retry_after_prelude_preserves_asleep_and_allow_prelude_false_skips(self):
        fam = _load_xiberia()
        t10 = next(r for r in fam.reads if r.name == "t10_status")
        asleep_frame = bytearray(64)
        asleep_frame[:8] = bytes([0x55, 0x10, 0x01, 0x08, 0x00, 0x64, 0x2A, 0x00])
        # Second ask gets silence -> must preserve original 'asleep' (not downgrade to 'silent')
        dev = _FakeHidDev([list(asleep_frame), [], []])
        sleeps = []
        out = runner.run(dev, fam, t10, clock=_FakeClock(), sleep=sleeps.append)
        self.assertEqual(out.kind, "asleep")
        self.assertEqual(len(dev.writes), 3)
        # allow_prelude=False skips prelude and sleep completely (cooldown path)
        dev2 = _FakeHidDev([list(asleep_frame)])
        sleeps2 = []
        out2 = runner.run(dev2, fam, t10, clock=_FakeClock(), sleep=sleeps2.append, allow_prelude=False)
        self.assertEqual(out2.kind, "asleep")
        self.assertEqual(len(dev2.writes), 1)
        self.assertEqual(sleeps2, [])

    def test_families_provider_prelude_cooldown_and_force_floor(self):
        from unittest import mock
        from test_families import FakeDevice, poll
        from test_xiberia_t10_status import STATUS_REQUEST, status_frame, t10_collection
        from providers import families as provider_module

        now = [100.0]
        provider = provider_module.FamiliesProvider(running=lambda names: False, clock=lambda: now[0])
        asleep = status_frame(state=0)
        prelude_req = bytes.fromhex("55 AA 55 AA 55").ljust(64, b"\0")
        with mock.patch.object(provider_module.runner.time, "sleep"):
            # First poll tries prelude once and arms cooldown
            dev1 = FakeDevice([asleep, [], asleep])
            statuses, _ = poll([t10_collection()], dev1, provider)
            self.assertEqual(statuses, [])
            self.assertEqual(dev1.writes, [STATUS_REQUEST, prelude_req, STATUS_REQUEST])

            # 10s later (normal poll & even force poll under 15s floor): skips prelude
            now[0] = 110.0
            dev2 = FakeDevice([asleep])
            poll([t10_collection()], dev2, provider)
            self.assertEqual(dev2.writes, [STATUS_REQUEST])

            dev3 = FakeDevice([asleep])
            with mock.patch.object(provider, "_inventory", return_value=[t10_collection()]), \
                 mock.patch.object(provider_module.hid, "device", return_value=dev3):
                provider.poll(force=True)
            self.assertEqual(dev3.writes, [STATUS_REQUEST])

            # 20s later with force=True (>=15s floor): allows prelude and clears cooldown on reading
            now[0] = 120.0
            dev4 = FakeDevice([asleep, [], status_frame(percent=75, state=1)])
            with mock.patch.object(provider, "_inventory", return_value=[t10_collection()]), \
                 mock.patch.object(provider_module.hid, "device", return_value=dev4):
                statuses = provider.poll(force=True)
            self.assertEqual(len(statuses), 1)
            self.assertEqual(statuses[0].level, 75)
            self.assertEqual(dev4.writes, [STATUS_REQUEST, prelude_req, STATUS_REQUEST])
            self.assertEqual(provider._prelude_cooldown, {})

    def test_spec_rejects_invalid_prelude_configs(self):
        base = json.loads((ENGINE / "families" / "builtin" / "xiberia.json").read_text(encoding="utf-8"))
        # 1. preludeDelayMs without prelude
        d1 = copy.deepcopy(base)
        d1["reads"][0]["preludeDelayMs"] = 500
        with self.assertRaises(ValueError):
            spec.parse_family(d1)
        # 2. wrong report ID in prelude
        d2 = copy.deepcopy(base)
        d2["reads"][0]["prelude"] = ["AA BB CC"]
        with self.assertRaises(ValueError):
            spec.parse_family(d2)
        # 3. >4 prelude frames
        d3 = copy.deepcopy(base)
        d3["reads"][0]["prelude"] = ["55 AA"] * 5
        with self.assertRaises(ValueError):
            spec.parse_family(d3)
        # 4. prelude combined with gate must be rejected
        d4 = copy.deepcopy(base)
        d4["reads"][1]["gate"] = {
            "request": "55 10 01",
            "reply": {"length": 64, "match": [{"at": 0, "eq": "55"}], "online": [{"at": 4, "eq": "01"}]},
        }
        with self.assertRaises(ValueError):
            spec.parse_family(d4)

    def test_feature_only_family_prelude_does_not_crash_without_input_report(self):
        feat_doc = {
            "schema": 1,
            "id": "feat_test",
            "name": "Feature Test",
            "kind": "mouse",
            "verificationLevel": "C",
            "source": {"project": "test", "url": "https://example.com", "revision": "1", "license": "MIT", "origin": "test", "evidence": "test"},
            "devices": [{"vendorId": "1234", "productId": "5678", "name": "Test"}],
            "collections": [{"usagePage": "FF00", "usage": "0001"}],
            "reports": {"feature": {"id": "0A", "length": 8}},
            "reads": [{
                "name": "bat",
                "transport": "feature",
                "request": "0A 01",
                "prelude": ["0A 02"],
                "preludeDelayMs": 100,
                "reply": {
                    "length": 8,
                    "match": [{"at": 0, "eq": "0A"}],
                    "asleep": [{"at": 1, "eq": "00"}],
                    "percent": {"at": 2, "min": 1, "max": 100},
                },
            }],
        }
        fam = spec.parse_family(feat_doc)
        self.assertIsNone(fam.input_report)
        dev = _FakeHidDev(
            [],
            feature_responses=[
                [0x0A, 0x00, 0x00, 0, 0, 0, 0, 0],  # asleep
                [0x0A, 0x01, 82, 0, 0, 0, 0, 0],    # reading 82%
            ],
        )
        sleeps = []
        out = runner.run(dev, fam, fam.reads[0], clock=_FakeClock(), sleep=sleeps.append)
        self.assertEqual((out.kind, out.level), ("reading", 82))
        self.assertEqual(sleeps, [0.1])


class TestRapooPassiveOnlyFix(unittest.TestCase):
    def test_1244_and_185a_are_passive_only_and_never_touch_feature_2a(self):
        for pid in (0x1200, 0x1214, 0x1244, 0x1601, 0x185A):
            self.assertIn(pid, rapoo_vt9.PIDS)
            self.assertEqual(rapoo_vt9.PASSIVE_ONLY_COLLECTIONS.get(pid), (0xFF00, 0x0002))

        # Verify 24AE:1244 ignores FF0B:0104 Feature 0x2A (frozen 98% bug #2117) and reads FF00:0002 Input 0xBB
        class _DummyDev:
            opened = []
            feature_calls = 0

            def open_path(self, p):
                self.opened.append(p)

            def get_feature_report(self, rid, n):
                self.feature_calls += 1
                return [0x2A, 1, 1, 1, 1, 1, 1, 1, 1, 98]

            def read(self, n, ms=0):
                return [0xBB, 0xB0, 0x42, 0x40, 0x06, 0x01, 64]

            def close(self):
                pass

        phys = "pnp:usb\\vid_24ae&pid_1244\\inst1"
        inv = [
            {
                "vendor_id": 0x24AE, "product_id": 0x1244, "usage_page": 0xFF0B, "usage": 0x0104,
                "path": b"\\\\?\\hid#vid_24ae&pid_1244&mi_01&col08#1", "physical_id": phys,
                "feature_report_length": 10, "feature_report_sizes": {"42": 10},
            },
            {
                "vendor_id": 0x24AE, "product_id": 0x1244, "usage_page": 0xFF00, "usage": 0x0002,
                "path": b"\\\\?\\hid#vid_24ae&pid_1244&mi_01&col05#1", "physical_id": phys,
                "input_report_length": 7, "input_report_sizes": {"187": 7},
            },
        ]
        hid_stub = types.SimpleNamespace(device=_DummyDev)
        prov = rapoo_vt9.RapooVT9Provider()
        try:
            with patch.object(rapoo_vt9.hid, "device", _DummyDev), patch.object(rapoo_vt9.hidlist, "enumerate", return_value=inv):
                [st] = prov.poll()
            self.assertEqual(st.level, 64)
            self.assertEqual(_DummyDev.feature_calls, 0)
            self.assertEqual(_DummyDev.opened, [b"\\\\?\\hid#vid_24ae&pid_1244&mi_01&col05#1"])
        finally:
            prov.close()


if __name__ == "__main__":
    unittest.main()

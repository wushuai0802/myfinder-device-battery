"""Unit tests for P0-3 GuardedHidDevice runtime firewall and AST hygiene gates."""
from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
import importlib.util
from pathlib import Path
import sys
import threading
import types
import unittest
from unittest.mock import patch

import hid_guard as HG
import server


class FakeRawHid:
    def __init__(self):
        self.opened_paths = []
        self.writes = []
        self.features = []
        self.closed = 0

    def open_path(self, path):
        self.opened_paths.append(path)

    def write(self, data):
        self.writes.append(data)
        return len(data)

    def send_feature_report(self, data):
        self.features.append(data)
        return len(data)

    def read(self, length, timeout_ms=0):
        return [0x01, 0x02]

    def get_feature_report(self, rid, length):
        return [rid, 0x00]

    def get_input_report(self, rid, length):
        return [rid, 0x01]

    def get_report_descriptor(self):
        return [0x06, 0x00, 0xFF]

    def set_nonblocking(self, flag):
        return 0

    def send_output_report(self, data):
        # Deliberately unwhitelisted method that must not leak through GuardedHidDevice.
        return len(data)

    def close(self):
        self.closed += 1


def _load_hygiene_module():
    hygiene_path = Path(__file__).resolve().parents[2] / "tools" / "check_code_hygiene.py"
    spec = importlib.util.spec_from_file_location("check_code_hygiene", hygiene_path)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


class GuardedHidDeviceTests(unittest.TestCase):
    def test_passive_and_unknown_providers_default_to_read_only(self):
        for name in ("rapoo", "rapoo_mt560", "fa6x_passive", "sony_gamepad", "inphic", "", "unregistered_rogue"):
            raw = FakeRawHid()
            dev = HG.GuardedHidDevice(raw, HG.policy_for(name, allowed_paths=HG.UNRESTRICTED_PATHS))
            dev.open_path(b"\\\\?\\hid#sample")
            self.assertEqual(dev.read(64, 10), [0x01, 0x02])
            with self.assertRaises(HG.HidWriteBlockedError):
                dev.write([0x07, 0x00])
            with self.assertRaises(HG.HidWriteBlockedError):
                dev.send_feature_report([0x06, 0x00])
            self.assertEqual(raw.writes, [])
            self.assertEqual(raw.features, [])

    def test_allowed_paths_none_fails_closed_unless_unrestricted_sentinel(self):
        raw = FakeRawHid()
        closed_dev = HG.GuardedHidDevice(raw, HG.policy_for("pulsar", allowed_paths=None))
        with self.assertRaises(HG.HidWriteBlockedError):
            closed_dev.open_path(b"\\\\?\\hid#any")

        unrestricted_dev = HG.GuardedHidDevice(
            raw, HG.policy_for("pulsar", allowed_paths=HG.UNRESTRICTED_PATHS)
        )
        unrestricted_dev.open_path(b"\\\\?\\hid#any")
        self.assertEqual(raw.opened_paths, [b"\\\\?\\hid#any"])

    def test_raw_open_always_blocked_and_allowed_paths_enforced(self):
        raw = FakeRawHid()
        pol = HG.policy_for("pulsar", allowed_paths=frozenset({"\\\\?\\hid#allowed"}))
        dev = HG.GuardedHidDevice(raw, pol)
        with self.assertRaises(HG.HidWriteBlockedError):
            dev.open(0x3554, 0xF505)
        with self.assertRaises(HG.HidWriteBlockedError):
            dev.open_path(b"\\\\?\\hid#other_device")
        dev.open_path(b"\\\\?\\HID#ALLOWED")
        self.assertEqual(raw.opened_paths, [b"\\\\?\\HID#ALLOWED"])

    def test_no_blind_getattr_passthrough_on_guarded_device(self):
        raw = FakeRawHid()
        dev = HG.GuardedHidDevice(raw, HG.policy_for("pulsar", allowed_paths=HG.UNRESTRICTED_PATHS))
        self.assertEqual(dev.get_report_descriptor(), [0x06, 0x00, 0xFF])
        self.assertEqual(dev.get_input_report(1, 64), [1, 0x01])
        with self.assertRaises(AttributeError):
            _ = dev.send_output_report

    def test_immutable_snapshot_prevents_toctou_and_handles_one_shot_iterators(self):
        raw = FakeRawHid()
        pol = HG.policy_for("mchose", allowed_paths=HG.UNRESTRICTED_PATHS, allow_dpi_write=False)
        dev = HG.GuardedHidDevice(raw, pol)

        # Single-use generator is consumed once and forwarded as immutable bytes.
        gen = (b for b in ([0x11, 0x06 ^ 0xFF] + [0xFF] * 19))
        self.assertEqual(dev.send_feature_report(gen), 21)
        self.assertEqual(len(raw.features), 1)
        self.assertIsInstance(raw.features[0], bytes)

        # Mutable bytearray passed in cannot alter what was already snapshotted.
        buf = bytearray([0x11, 0x06 ^ 0xFF] + [0xFF] * 19)
        self.assertEqual(dev.send_feature_report(buf), 21)
        buf[1] = 0x0B ^ 0xFF
        self.assertEqual(raw.features[-1][1], 0x06 ^ 0xFF)

    def test_write_budget_survives_reopen_within_same_scope(self):
        raw = FakeRawHid()
        pol = HG.policy_for("pulsar", allowed_paths=HG.UNRESTRICTED_PATHS, max_writes_per_scope=1)
        dev = HG.GuardedHidDevice(raw, pol)
        dev.open_path(b"\\\\?\\hid#a")
        self.assertEqual(dev.write([0x08, 0x04]), 2)
        dev.open_path(b"\\\\?\\hid#a")
        with self.assertRaises(HG.HidWriteBlockedError):
            dev.write([0x08, 0x04])

    def test_mchose_blocks_factory_reset_undocumented_0x12_06_and_poll_config_write(self):
        raw = FakeRawHid()
        poll_dev = HG.GuardedHidDevice(
            raw, HG.policy_for("mchose", allowed_paths=HG.UNRESTRICTED_PATHS, allow_dpi_write=False)
        )
        # Allowed: 0x11 0x06 (0x06 ^ 0xFF = 0xF9)
        self.assertEqual(poll_dev.send_feature_report([0x11, 0x06 ^ 0xFF] + [0xFF] * 19), 21)
        # Blocked: 0x11 0x0B factory reset (0x0B ^ 0xFF = 0xF4)
        with self.assertRaises(HG.HidWriteBlockedError):
            poll_dev.send_feature_report([0x11, 0x0B ^ 0xFF] + [0xFF] * 19)
        # Blocked: 0x12 0x06 undocumented status
        with self.assertRaises(HG.HidWriteBlockedError):
            poll_dev.send_feature_report([0x12, 0x06 ^ 0xFF] + [0xFF] * 63)
        # Blocked during poll: 0x12 0x57 config write (0x57 ^ 0xFF = 0xA8)
        with self.assertRaises(HG.HidWriteBlockedError):
            poll_dev.send_feature_report([0x12, 0x57 ^ 0xFF] + [0x00] * 63)
        self.assertEqual(len(raw.features), 1)

        # Explicitly permitted DPI write allows 0x12 0x57, still blocks factory reset.
        dpi_dev = HG.GuardedHidDevice(
            raw, HG.policy_for("mchose", allowed_paths=HG.UNRESTRICTED_PATHS, allow_dpi_write=True)
        )
        self.assertEqual(dpi_dev.send_feature_report([0x12, 0x57 ^ 0xFF] + [0x00] * 63), 65)
        with self.assertRaises(HG.HidWriteBlockedError):
            dpi_dev.send_feature_report([0x11, 0x0B ^ 0xFF] + [0xFF] * 19)

    def test_leobog_hecate_and_hyperx_command_guards(self):
        raw = FakeRawHid()
        gm3_dev = HG.GuardedHidDevice(raw, HG.policy_for("leobog_gm3", allowed_paths=HG.UNRESTRICTED_PATHS))
        self.assertEqual(gm3_dev.send_feature_report([0x09, 0x00, 0x05, 0x01] + [0] * 516), 520)
        with self.assertRaises(HG.HidWriteBlockedError):
            gm3_dev.send_feature_report([0x09, 0x00, 0x04, 0x00] + [0] * 516)
        with self.assertRaises(HG.HidWriteBlockedError):
            gm3_dev.send_feature_report([0x09, 0x00, 0x44, 0x00] + [0] * 516)

        hecate_dev = HG.GuardedHidDevice(raw, HG.policy_for("hecate_g5max", allowed_paths=HG.UNRESTRICTED_PATHS))
        self.assertEqual(hecate_dev.write([0xD0, 0x35, 0xBB, 0x01, 0x00]), 5)
        self.assertEqual(hecate_dev.write([0xE0, 0x35, 0xBB, 0x01, 0x00, 0x00]), 6)
        self.assertEqual(hecate_dev.write([0xED, 0x01] + [0x00] * 62), 64)
        with self.assertRaises(HG.HidWriteBlockedError):
            hecate_dev.write([0xED, 0x02] + [0x00] * 62)
        with self.assertRaises(HG.HidWriteBlockedError):
            hecate_dev.write([0xED, 0x01, 0x01] + [0x00] * 61)
        with self.assertRaises(HG.HidWriteBlockedError):
            hecate_dev.write([0xD0, 0xED, 0x01, 0x00, 0x00])
        with self.assertRaises(HG.HidWriteBlockedError):
            hecate_dev.write([0x00, 0xD0, 0xED, 0x01, 0x00])
        with self.assertRaises(HG.HidWriteBlockedError):
            hecate_dev.write([0xE0, 0xED, 0x01, 0x00, 0x00])

        hx_dev = HG.GuardedHidDevice(raw, HG.policy_for("hyperx_flight_s", allowed_paths=HG.UNRESTRICTED_PATHS))
        ok_req = [0x06, 0, 2, 0, 0x9A, 0, 0, 0x68, 0x4A, 0x8E, 0x0A, 0, 0, 0, 0xBB, 0x02]
        bad_req = [0x06, 0, 2, 0, 0x9A, 0, 0, 0x68, 0x4A, 0x8E, 0x0A, 0, 0, 0, 0xBB, 0x18]
        self.assertEqual(hx_dev.write(ok_req), len(ok_req))
        with self.assertRaises(HG.HidWriteBlockedError):
            hx_dev.write(bad_req)

    def test_guard_hid_context_wraps_device_and_Device_and_restores_cleanly(self):
        fake_raw = FakeRawHid()
        fake_hid_mod = types.SimpleNamespace(
            device=lambda: fake_raw,
            Device=lambda *a, **kw: fake_raw,
        )
        orig_device = fake_hid_mod.device
        orig_Device = fake_hid_mod.Device
        with patch.dict(sys.modules, {"hid": fake_hid_mod}):
            with HG.guard_hid_context("rapoo", allowed_paths=frozenset({"\\\\?\\hid#ok"})):
                dev = fake_hid_mod.device()
                self.assertIsInstance(dev, HG.GuardedHidDevice)
                dev.open_path(b"\\\\?\\hid#ok")
                with self.assertRaises(HG.HidWriteBlockedError):
                    dev.write([0x07, 0x00])
                with self.assertRaises(HG.HidWriteBlockedError):
                    fake_hid_mod.Device()
                with self.assertRaises(HG.HidWriteBlockedError):
                    fake_hid_mod.Device(0x24AE)
                with self.assertRaises(HG.HidWriteBlockedError):
                    fake_hid_mod.Device(0x24AE, 0x1411)
                with self.assertRaises(HG.HidWriteBlockedError):
                    fake_hid_mod.Device(serial="ABC")
                with self.assertRaises(HG.HidWriteBlockedError):
                    fake_hid_mod.Device(path=b"\\\\?\\hid#other")
                ok_cls_dev = fake_hid_mod.Device(path=b"\\\\?\\hid#ok")
                self.assertIsInstance(ok_cls_dev, HG.GuardedHidDevice)
            self.assertIs(fake_hid_mod.device, orig_device)
            self.assertIs(fake_hid_mod.Device, orig_Device)
            self.assertIsNone(HG.active_policy())

    def test_guard_hid_context_interleaved_threads_refcount_and_worker_fail_closed(self):
        fake_hid_mod = types.SimpleNamespace(device=lambda: FakeRawHid())
        orig_factory = fake_hid_mod.device
        t1_entered = threading.Event()
        t2_entered = threading.Event()
        t1_exited = threading.Event()
        errors: list[Exception] = []

        def worker_a():
            try:
                with HG.guard_hid_context("rapoo", allowed_paths=frozenset({"\\\\?\\hid#a"})):
                    t1_entered.set()
                    self.assertTrue(t2_entered.wait(timeout=2.0))
                t1_exited.set()
            except Exception as exc:
                errors.append(exc)

        def worker_b():
            try:
                self.assertTrue(t1_entered.wait(timeout=2.0))
                with HG.guard_hid_context("pulsar", allowed_paths=frozenset({"\\\\?\\hid#b"})):
                    t2_entered.set()
                    # Wait until worker_a exits first (out-of-order exit)
                    self.assertTrue(t1_exited.wait(timeout=2.0))
                    # Guard MUST still be active for worker_b!
                    dev = fake_hid_mod.device()
                    self.assertIsInstance(dev, HG.GuardedHidDevice)
                    dev.open_path(b"\\\\?\\hid#b")
                    with self.assertRaises(HG.HidWriteBlockedError):
                        dev.open_path(b"\\\\?\\hid#a")
                    # Child thread spawned without context must fail closed (unscoped deny-all).
                    with ThreadPoolExecutor(max_workers=1) as pool:
                        def child_probe():
                            child_dev = fake_hid_mod.device()
                            self.assertIsInstance(child_dev, HG.GuardedHidDevice)
                            with self.assertRaises(HG.HidWriteBlockedError):
                                child_dev.open_path(b"\\\\?\\hid#b")
                            with self.assertRaises(HG.HidWriteBlockedError):
                                child_dev.write([0x08, 0x04])
                        pool.submit(child_probe).result(timeout=2.0)
            except Exception as exc:
                errors.append(exc)

        with patch.dict(sys.modules, {"hid": fake_hid_mod}):
            ta = threading.Thread(target=worker_a)
            tb = threading.Thread(target=worker_b)
            ta.start()
            tb.start()
            ta.join(timeout=5.0)
            tb.join(timeout=5.0)
            self.assertEqual(errors, [])
            self.assertIs(fake_hid_mod.device, orig_factory)

    def test_broken_or_missing_hid_module_fails_closed(self):
        broken_hid = types.SimpleNamespace(device="not-callable")
        with patch.dict(sys.modules, {"hid": broken_hid}):
            with self.assertRaises(RuntimeError):
                with HG.guard_hid_context("pulsar", allowed_paths=frozenset({"\\\\?\\hid#ok"})):
                    pass
            with self.assertRaises(RuntimeError):
                HG.open_device("pulsar")

        with patch.dict(sys.modules, {"hid": None}), patch.object(HG, "_hid_mod", None):
            with self.assertRaises(RuntimeError):
                with HG.guard_hid_context("pulsar", allowed_paths=frozenset({"\\\\?\\hid#ok"}), strict=True):
                    pass
            with self.assertRaises(RuntimeError):
                HG.open_device("pulsar")
            # Lazy hid injection inside unguarded context is caught on exit.
            with self.assertRaises(RuntimeError):
                with HG.guard_hid_context("pulsar", allowed_paths=frozenset({"\\\\?\\hid#ok"}), strict=False):
                    sys.modules["hid"] = types.SimpleNamespace(device=lambda: FakeRawHid())

    def test_scoped_poll_enforces_guard_on_provider(self):
        fake_raw = FakeRawHid()
        fake_hid_mod = types.SimpleNamespace(device=lambda: fake_raw)
        blocked = []

        class RoguePassiveProvider:
            name = "rapoo"

            def poll(self):
                dev = sys.modules["hid"].device()
                dev.open_path(b"\\\\?\\hid#good")
                try:
                    dev.write([0x01, 0x02])
                except HG.HidWriteBlockedError as exc:
                    blocked.append(str(exc))
                return []

        inv = [{"vendor_id": 0x24AE, "product_id": 0x1411, "physical_id": "pnp:usb\\vid_24ae&pid_1411\\1", "path": b"\\\\?\\hid#good"}]
        with patch.dict(sys.modules, {"hid": fake_hid_mod}):
            out = server.scoped_poll(RoguePassiveProvider(), inv, "pnp:usb\\vid_24ae&pid_1411\\1")
        self.assertEqual(out, [])
        self.assertEqual(len(blocked), 1)
        self.assertIn("read-only", blocked[0])
        self.assertEqual(fake_raw.writes, [])

    def test_ast_hygiene_gate_rejects_bypass_variants(self):
        mod = _load_hygiene_module()

        # 1. Passive write alias, raw open via self._dev, hid.Device, from hid import, getattr/alias/dynamic import bypass
        src = (
            "from hid import device\n"
            "import hid as h_alias\n"
            "def f(self):\n"
            "    d = hid.device()\n"
            "    cap = h_alias.device\n"
            "    cls = h_alias.Device\n"
            "    importlib.import_module('hid')\n"
            "    __import__('hid')\n"
            "    d._inner.write([1])\n"
            "    self._dev.open(1, 2)\n"
            "    fn = d.write\n"
            "    getattr(d, 'send_feature_report')([1])\n"
            "    getattr(d, 'open')(1, 2)\n"
        )
        errors: list[str] = []
        count = mod.check_provider_ast_guards(src, Path("engine/providers/rapoo.py"), "rapoo", errors)
        self.assertEqual(count, 1)
        self.assertTrue(any("from hid import" in e for e in errors), errors)
        self.assertTrue(any("capturing hid.device" in e for e in errors), errors)
        self.assertTrue(any("hid.Device" in e for e in errors), errors)
        self.assertTrue(any("import_module('hid')" in e for e in errors), errors)
        self.assertTrue(any("__import__('hid')" in e for e in errors), errors)
        self.assertTrue(any("_inner" in e for e in errors), errors)
        self.assertTrue(any("open_path()" in e for e in errors), errors)
        self.assertTrue(any("passive read-only" in e for e in errors), errors)
        self.assertTrue(any("getattr(..., 'send_feature_report')" in e for e in errors), errors)
        self.assertTrue(any("getattr(..., 'open')" in e for e in errors), errors)

        # 2. Backward-compatible check_provider_zero_timeout_reads helper still works
        z_errs: list[str] = []
        mod.check_provider_zero_timeout_reads("d.read(64, 0)\nd.read(64, timeout_ms=0)\nd.read(64, 5)\n", Path("a.py"), z_errs)
        self.assertEqual(len(z_errs), 2)

    def test_wave2_providers_enforce_strict_frame_and_direction_allowlists(self):
        from providers import atk_holtek, logitech_f2, nintendo_switch, nuphy_io, vaxee
        import diagnostics_projection as dp

        # 1. VAXEE: feature 0x0E 0xA5 0x0B/0x10 (64B) only; write() forbidden
        vx_raw = FakeRawHid()
        vx_dev = HG.GuardedHidDevice(vx_raw, HG.policy_for("vaxee", allowed_paths=HG.UNRESTRICTED_PATHS))
        self.assertEqual(vx_dev.send_feature_report(vaxee.make_request(0x0B)), 64)
        self.assertEqual(vx_dev.send_feature_report(vaxee.make_request(0x10)), 64)
        with self.assertRaises(HG.HidWriteBlockedError):
            vx_dev.write(vaxee.make_request(0x0B))
        with self.assertRaises(HG.HidWriteBlockedError):
            vx_dev.send_feature_report([0x0E, 0xA5, 0x05, 0x01, 0x01] + [0x00] * 59)

        # 2. NuPhy IO: 65B GetMode (0x04) & GetFunc (0x05) only; send_feature_report() forbidden
        np_raw = FakeRawHid()
        np_dev = HG.GuardedHidDevice(np_raw, HG.policy_for("nuphy_io", allowed_paths=HG.UNRESTRICTED_PATHS))
        self.assertEqual(np_dev.write(nuphy_io.make_mode_request()), 65)
        self.assertEqual(np_dev.write(nuphy_io.make_func_request(0x00A0)), 65)
        with self.assertRaises(HG.HidWriteBlockedError):
            np_dev.send_feature_report(nuphy_io.make_mode_request())
        with self.assertRaises(HG.HidWriteBlockedError):
            np_dev.write([0x00, 0x55, 0x06, 0x00, 0x01, 0x01] + [0x00] * 59)
        bad_np = nuphy_io.make_func_request(0x00A0)
        bad_np[4] ^= 0xFF
        with self.assertRaises(HG.HidWriteBlockedError):
            np_dev.write(bad_np)
        with self.assertRaises(HG.HidWriteBlockedError):
            np_dev.write(nuphy_io.make_func_request(0x1234))  # non-battery offset blocked
        self.assertEqual(np_dev.write(nuphy_io.make_func_request(7 * 64 + 32)), 65)  # hi>0 valid mode 7

        # 3. ATK Holtek: 9B Feature 0x00 0x82 only; write() forbidden
        hk_raw = FakeRawHid()
        hk_dev = HG.GuardedHidDevice(hk_raw, HG.policy_for("atk_holtek", allowed_paths=HG.UNRESTRICTED_PATHS))
        self.assertEqual(hk_dev.send_feature_report(atk_holtek.make_request()), 9)
        with self.assertRaises(HG.HidWriteBlockedError):
            hk_dev.write(atk_holtek.make_request())
        with self.assertRaises(HG.HidWriteBlockedError):
            hk_dev.send_feature_report([0x00, 0x02] + [0x00] * 7)

        # 4. Logitech F2: Root getFeature(0x0104) & Battery fn 0 only; send_feature_report() forbidden
        f2_raw = FakeRawHid()
        f2_dev = HG.GuardedHidDevice(f2_raw, HG.policy_for("logitech_f2", allowed_paths=HG.UNRESTRICTED_PATHS))
        self.assertEqual(f2_dev.write(logitech_f2.make_request(0x00, 0, (0x01, 0x04))), 271)
        self.assertEqual(f2_dev.write(logitech_f2.make_request(0x09, 0)), 271)
        with self.assertRaises(HG.HidWriteBlockedError):
            f2_dev.send_feature_report(logitech_f2.make_request(0x00, 0, (0x01, 0x04)))
        with self.assertRaises(HG.HidWriteBlockedError):
            f2_dev.write(logitech_f2.make_request(0x09, 1))
        with self.assertRaises(HG.HidWriteBlockedError):
            f2_dev.write(logitech_f2.make_request(0xFF, 0))
        with self.assertRaises(HG.HidWriteBlockedError):
            f2_dev.write(logitech_f2.make_request(0x00, 0, (0x1E, 0x00)))

        # 5. Nintendo Switch: neutral no-rumble subcmd 0x02 only; send_feature_report() forbidden
        sw_raw = FakeRawHid()
        sw_dev = HG.GuardedHidDevice(sw_raw, HG.policy_for("nintendo_switch", allowed_paths=HG.UNRESTRICTED_PATHS))
        self.assertEqual(sw_dev.write(nintendo_switch.make_request(3, 49)), 49)
        with self.assertRaises(HG.HidWriteBlockedError):
            sw_dev.send_feature_report(nintendo_switch.make_request(3, 49))
        bad_sw = nintendo_switch.make_request(3, 49)
        bad_sw[10] = 0x30  # set player LEDs subcommand must be blocked
        with self.assertRaises(HG.HidWriteBlockedError):
            sw_dev.write(bad_sw)
        bad_seq = nintendo_switch.make_request(3, 49)
        bad_seq[1] = 0x10  # seq > 0x0F must be blocked
        with self.assertRaises(HG.HidWriteBlockedError):
            sw_dev.write(bad_seq)

        self.assertEqual(dp.reader_health_summary("x" * 40 + ": nothing sent"), "x" * 40)
        self.assertEqual(
            dp.reader_health_summary(" " * 40 + ": nothing sent"),
            "reader unavailable; details in engine JSON",
        )

        # 6. Diagnostics projection round-trip & <=48-char summary bound (never bare '...')
        for mod_obj, cls in (
            (vaxee, vaxee.VaxeeProvider),
            (nuphy_io, nuphy_io.NuPhyIoProvider),
            (atk_holtek, atk_holtek.AtkHoltekProvider),
            (logitech_f2, logitech_f2.LogitechF2Provider),
            (nintendo_switch, nintendo_switch.NintendoSwitchProvider),
        ):
            p = cls()
            self.assertIn(p.name, dp.PROJECTED_DIAGNOSTIC_PROVIDERS)
            self.assertIn(p.name, dp.FIXED_FIRST_DIAGNOSTIC_PROVIDERS)
            vid = 0x046D if p.name == "logitech_f2" else getattr(p, "vid")
            pid = 0x0AD8 if p.name == "logitech_f2" else next(iter(p.pids))
            unproven = [{
                "vendor_id": vid,
                "product_id": pid,
                "usage_page": 0xFFFF,
                "usage": 0xFFFF,
                "path": b"\\\\?\\hid#unproven",
                "physical_id": f"pnp:usb\\vid_{vid:04x}&pid_{pid:04x}\\s01",
            }]
            with patch.object(mod_obj.hidlist, "enumerate", return_value=unproven):
                self.assertEqual(p.poll(), [])
            lines = p.diagnostics()
            self.assertTrue(lines, f"{p.name} returned empty diagnostics()")
            entry: dict = {}
            dp.apply_reader_diagnostics(entry, p.name, False, lines, [])
            summary = entry.get("diagnosticSummary", "")
            self.assertTrue(summary and summary != "...", f"Bad summary for {p.name}: {summary!r}")
            self.assertLessEqual(len(summary), dp.READER_HEALTH_LIMIT)


if __name__ == "__main__":
    unittest.main()

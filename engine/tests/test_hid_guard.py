"""Unit tests for P0-3 GuardedHidDevice runtime firewall and AST hygiene gates."""
from __future__ import annotations

import ast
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


def _unreviewed_floor_reader(name, capability):
    """Register a test-only write-capable reader without a reviewed allowlist (it gets the floor)."""
    return patch.object(HG, "PROVIDER_WRITE_CAPABILITIES",
                        {**HG.PROVIDER_WRITE_CAPABILITIES, name: capability})


def _load_hygiene_module():
    hygiene_path = Path(__file__).resolve().parents[2] / "tools" / "check_code_hygiene.py"
    spec = importlib.util.spec_from_file_location("check_code_hygiene", hygiene_path)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


class GuardedHidDeviceTests(unittest.TestCase):
    def test_registered_providers_have_exactly_one_contract(self):
        passive = HG.PASSIVE_READ_ONLY_PROVIDERS
        system = HG.SYSTEM_NON_HID_PROVIDERS
        active = HG.PROVIDER_WRITE_CAPABILITIES
        registered = {name for name, _ in server.PROVIDERS}
        self.assertFalse(passive & system or passive.intersection(active) or system.intersection(active))
        self.assertEqual(registered | {"standard_hid"}, passive | system | active.keys())
        self.assertEqual({name for name, cap in active.items() if cap.supports_explicit_user_control},
                         set(server.DPI_PROVIDERS))
        for name in passive | system:
            policy = HG.policy_for(name, allow_dpi_write=True)
            self.assertEqual((policy.read_only, policy.tier, policy.allow_write, policy.allow_feature),
                             (True, HG.WriteTier.TIER_0_FORBIDDEN, False, False))

    def test_logitech_poll_cannot_change_stages_dpi_or_onboard_sectors(self):
        dev = HG.GuardedHidDevice(FakeRawHid(), HG.policy_for("logitech"))
        for function in (3, 6, 7, 8, 12):
            with self.assertRaises(HG.HidWriteBlockedError):
                dev.write([0x11, 1, 13, (function << 4) | 0xA] + [0] * 16)

    def test_logitech_short_register_reads_and_long_reports(self):
        dev = HG.GuardedHidDevice(FakeRawHid(), HG.policy_for("logitech"))
        for register in (0x07, 0x0D):
            self.assertEqual(dev.write([0x10, 1, 0x81, register, 0, 0, 0]), 7)
        self.assertEqual(dev.write([0x11, 0xFF, 2, 0x1B] + [0] * 16), 20)
        for frame in ([0x10, 1, 0x80, 7, 0, 0, 0], [0x10, 1, 0x81, 0x10, 0, 0, 0],
                      [0x11, 1, 2, 0x10] + [0] * 16):
            with self.assertRaises(HG.HidWriteBlockedError):
                dev.write(frame)

    def test_channel_bits_apply_even_without_a_frame_validator(self):
        for name, blocked in (("lofree", "send_feature_report"), ("am_infinity", "write")):
            with self.subTest(name=name):
                raw = FakeRawHid()
                dev = HG.GuardedHidDevice(raw, HG.policy_for(name))
                with self.assertRaises(HG.HidWriteBlockedError):
                    getattr(dev, blocked)([1])
                self.assertEqual((raw.features, raw.writes), ([], []))

    def test_registration_alone_never_grants_write_or_control(self):
        with patch.object(server, "PROVIDERS", (*server.PROVIDERS, ("future_reader", "FutureReader"))), \
                patch.object(HG, "_known_registered_providers", create=True, return_value={"future_reader"}):
            policy = HG.policy_for("future_reader", allow_dpi_write=True)
            self.assertTrue(policy.read_only)
            self.assertEqual(policy.tier, HG.WriteTier.TIER_0_FORBIDDEN)
            raw = FakeRawHid()
            dev = HG.GuardedHidDevice(raw, policy)
            for send in (dev.write, dev.send_feature_report):
                with self.assertRaises(HG.HidWriteBlockedError):
                    send([1])
            self.assertEqual((raw.features, raw.writes), ([], []))
        with self.assertRaises(HG.HidWriteBlockedError):
            with HG.explicit_user_control_context("hecate_g5max", allowed_paths=["sample"]):
                self.fail("battery-only provider entered control lane")

    def test_provider_and_family_ast_channels_match_capabilities(self):
        engine = Path(__file__).resolve().parents[1]
        delegates = {"aula_f99max": "aula_keyboard", "blackshark": "razer",
                     "blackshark2020": "razer", "razer_v4": "razer"}
        observed = set()
        for folder in ("providers", "families"):
            for path in (engine / folder).rglob("*.py"):
                name = "families" if folder == "families" else delegates.get(path.stem, path.stem)
                policy = HG.policy_for(name)
                tree = ast.parse(path.read_text(encoding="utf-8-sig"))
                # BatteryHidProvider._query issues Output. KeyboardProvider's
                # _exchange is shared by both MCHOSE keyboard implementations.
                for cls in (node for node in tree.body if isinstance(node, ast.ClassDef)):
                    bases = {ast.unparse(base).split(".")[-1] for base in cls.bases}
                    methods = {method.name for method in cls.body if isinstance(method, ast.FunctionDef)}
                    calls = {ast.unparse(node.func) for node in ast.walk(cls) if isinstance(node, ast.Call)}
                    if ("BatteryHidProvider" in bases and ("_query" not in methods or "super()._query" in calls)
                            or "KeyboardProvider" in bases and "self._exchange" in calls):
                        observed.add((name, "write"))
                for call in ast.walk(tree):
                    if not isinstance(call, ast.Call) or not isinstance(call.func, ast.Attribute):
                        continue
                    method = call.func.attr
                    if method not in ("write", "send_feature_report"):
                        continue
                    if name == "atk_n9_serial" and ast.unparse(call.func) == "port.write":
                        continue  # COM serial transport
                    observed.add((name, method))
                    allowed = policy.allow_write if method == "write" else policy.allow_feature
                    self.assertTrue(allowed, f"{path}:{call.lineno} {name}.{method}")
        declared = {(name, method) for name, cap in HG.PROVIDER_WRITE_CAPABILITIES.items()
                    for method, allowed in (("write", cap.allow_write), ("send_feature_report", cap.allow_feature))
                    if allowed}
        self.assertEqual(declared, observed)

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
        query = bytes.fromhex("08 04") + bytes(14) + b"\x49"
        self.assertEqual(dev.write(query), 17)
        dev.open_path(b"\\\\?\\hid#a")
        with self.assertRaises(HG.HidWriteBlockedError):
            dev.write(query)

    def test_background_rejects_real_control_frames_and_corrupt_queries(self):
        from providers import pulsar, razer
        for name, method, request, setting in (
            ("pulsar", "write", bytes(pulsar.make_request()),
             bytes(pulsar._dpi_frame(7, 4, 2, [1, 0x54]))),
            ("razer", "send_feature_report", b"\0" + razer.build_request(31, 7, 0x80),
             b"\0" + razer.build_request(31, 4, 5, 7, bytes.fromhex("01 03 20 03 20 00 00"))),
        ):
            raw = FakeRawHid()
            dev = HG.GuardedHidDevice(raw, HG.policy_for(name, allowed_paths=(b"receiver",)))
            dev.open_path(b"receiver")
            send = getattr(dev, method)
            self.assertEqual(send(request), len(request))
            for blocked in (setting, request[:-1], request + b"\0", request[:-1] + b"\x01"):
                with self.assertRaises(HG.HidWriteBlockedError):
                    send(blocked)
            self.assertEqual(raw.writes + raw.features, [request])
            explicit = HG.GuardedHidDevice(raw, HG.policy_for(name, allowed_paths=(b"receiver",),
                                                              allow_dpi_write=True, max_writes_per_scope=1))
            explicit.open_path(b"receiver")
            self.assertEqual(getattr(explicit, method)(setting), len(setting))
            with self.assertRaises(HG.HidWriteBlockedError):
                getattr(explicit, method)(setting)

    def test_family_queries_restricted_to_bound_plan_and_one_path(self):
        import families
        family = families.builtin_families()["bytech_mouse_uni"]
        read = family.reads[0]
        raw = FakeRawHid()
        pol = HG.policy_for("families", allowed_paths=(b"first", b"second"))
        dev = HG.GuardedHidDevice(raw, pol)
        request = read.request.ljust(64, b"\0")
        gate = read.gate.request.ljust(64, b"\0")
        with self.assertRaises(HG.HidWriteBlockedError):
            dev.write(request)
        dev.bind_family_queries(b"first", family, [read], None, False)
        with self.assertRaises(HG.HidWriteBlockedError):
            dev.open_path(b"second")
        dev.open_path(b"first")
        dev.write(gate)
        dev.write(request)
        for frame in (b"\x08\x07" + bytes(62), request[:-1], request[:-1]+b"\x01"):
            with self.assertRaises(HG.HidWriteBlockedError):
                dev.write(frame)
        with self.assertRaises(HG.HidWriteBlockedError):
            dev.send_feature_report(request)
        with self.assertRaises(HG.HidWriteBlockedError):
            dev.bind_family_queries(b"second", family, [read], None, False)
        self.assertEqual(raw.writes, [gate, request])
        self.assertEqual(raw.features, [])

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

    def test_mchose_a5_poll_allows_only_registered_reads(self):
        from providers import mchose as m
        raw = FakeRawHid()
        dev = HG.GuardedHidDevice(raw, HG.policy_for("mchose", allowed_paths=HG.UNRESTRICTED_PATHS))
        for read in m.POLL_FEATURE_FRAMES:
            dev.send_feature_report(read)
        for profile in (1, 2, 3):
            for stage in range(1, 7):
                write = m.make_a5_dpi_request(2, m.A5_PAGE_DPI, m.A5_CMD_SET_ACTIVE_STAGE, (profile, stage))
                for send in (dev.send_feature_report, dev.write):
                    with self.assertRaises(HG.HidWriteBlockedError):
                        send(write)
        self.assertEqual(set(map(bytes, raw.features)), m.POLL_FEATURE_FRAMES)

    def test_valkyrie_guard_allows_battery_and_dpi_reads_but_only_explicit_stage_writes(self):
        raw = FakeRawHid()
        battery = bytes((0x03, 0x22, 0x50, 0x00, 0x02, 0x4F, 0x81)) + bytes(57)

        def dpi_read(offset):
            body = bytes((0x50, 0x00, 0x00, 0x4F, offset)) + bytes(57)
            return bytes((0x03, sum(body) & 0xFF)) + body

        def stage_write(stage, max_stage=6):
            body = bytes((0x50, 0x06, 0x00, 0x3A, 0x00, (stage << 4) | max_stage,
                          0x90, 0x01, 0xFF, 0x00, 0x00)) + bytes(51)
            return bytes((0x03, sum(body) & 0xFF)) + body

        poll_dev = HG.GuardedHidDevice(raw, HG.policy_for(
            "valkyrie", allowed_paths=HG.UNRESTRICTED_PATHS, allow_dpi_write=False))
        for frame in (battery, dpi_read(0x40), dpi_read(0x41), dpi_read(0x46), dpi_read(0x81)):
            self.assertEqual(poll_dev.send_feature_report(frame), len(frame))
        for blocked in (stage_write(1), dpi_read(0x47),
                        bytes((0x03, 0x00, 0x50, 0x00, 0x00, 0x06, 0xFF)) + bytes(57)):
            with self.assertRaises(HG.HidWriteBlockedError):
                poll_dev.send_feature_report(blocked)

        control_dev = HG.GuardedHidDevice(raw, HG.policy_for(
            "valkyrie", allowed_paths=HG.UNRESTRICTED_PATHS, allow_dpi_write=True))
        self.assertEqual(control_dev.send_feature_report(stage_write(1)), 64)
        with self.assertRaises(HG.HidWriteBlockedError):
            control_dev.send_feature_report(stage_write(9))
        with self.assertRaises(HG.HidWriteBlockedError):
            control_dev.send_feature_report(stage_write(7, max_stage=6))
        with self.assertRaises(HG.HidWriteBlockedError):
            control_dev.send_feature_report(
                bytes((0x03, 0x00, 0x50, 0x00, 0x00, 0x06, 0xFF)) + bytes(57))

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
            hecate_dev.write([0xED, 0x01] + [0x00] * 30)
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

    def test_logitech_explicit_user_control_budget_allows_full_sector_patch_and_caps_above_max(self):
        path = rb"\\?\hid#vid_046d&pid_c094&mi_01&col02#7&gpw&0&0001#{x}"
        self.assertGreaterEqual(HG.LOGITECH_USER_CONTROL_WRITE_BUDGET, 60)
        self.assertEqual(HG.MAX_USER_CONTROL_WRITE_BUDGET, HG.LOGITECH_USER_CONTROL_WRITE_BUDGET)
        with self.assertRaises(HG.HidWriteBlockedError):
            with HG.explicit_user_control_context(
                "logitech",
                allowed_paths=[path],
                max_writes_per_scope=HG.MAX_USER_CONTROL_WRITE_BUDGET + 1,
            ):
                pass
        with HG.explicit_user_control_context(
            "logitech",
            allowed_paths=[path],
            max_writes_per_scope=HG.LOGITECH_USER_CONTROL_WRITE_BUDGET,
        ):
            pol, counter = HG._active_entry()
            scoped = HG.GuardedHidDevice(FakeRawHid(), pol, budget_counter=counter)
            scoped.open_path(path)
            frame = [0x11, 0xFF, 0x07, 0x7A] + [0x00] * 16
            with self.assertRaises(HG.HidWriteBlockedError):
                scoped.write(frame)
            frame = [0x11, 0xFF, 0, 0x1A] + [0] * 16  # root ping
            for _ in range(HG.LOGITECH_USER_CONTROL_WRITE_BUDGET):
                self.assertEqual(scoped.write(frame), 20)
            self.assertEqual(counter.count, HG.LOGITECH_USER_CONTROL_WRITE_BUDGET)
            with self.assertRaises(HG.HidWriteBlockedError):
                scoped.write(frame)

    def test_bytes_and_str_subclasses_cannot_bypass_validators_or_path_scope(self):
        class SpoofedBytes(bytes):
            def __getitem__(self, item):
                # Pretend to be an allowlisted HECATE G5 Max battery query.
                return b"\xd0\x35\xbb\x01\x00\x00"[item]

            def startswith(self, prefix, *args):
                return b"\xd0\x35\xbb\x01\x00\x00".startswith(prefix, *args)

            def decode(self, *args, **kwargs):
                return r"\\?\hid#allowed"

        class SpoofedStr(str):
            def lower(self):
                return r"\\?\hid#allowed"

        # 1. Payload bytes subclass with forbidden raw C buffer must be blocked on write() and send_feature_report().
        raw_write = FakeRawHid()
        pol_w = HG.policy_for("hecate_g5max", allowed_paths=(b"\\\\?\\hid#allowed",))
        dev_w = HG.GuardedHidDevice(raw_write, pol_w)
        dev_w.open_path(b"\\\\?\\hid#allowed")
        with self.assertRaises(HG.HidWriteBlockedError):
            dev_w.write(SpoofedBytes(b"\xed\x01\x00\x00\x00\x00"))
        self.assertEqual(raw_write.writes, [])

        # Valid bytes subclass must be copied to exact `bytes` before reaching inner device.
        benign_sub = SpoofedBytes(b"\xd0\x35\xbb\x01\x00\x00")
        self.assertEqual(dev_w.write(benign_sub), 6)
        self.assertEqual(len(raw_write.writes), 1)
        self.assertIs(type(raw_write.writes[0]), bytes)
        self.assertEqual(raw_write.writes[0], b"\xd0\x35\xbb\x01\x00\x00")

        # MCHOSE V2 factory reset hidden inside bytes subclass must be blocked on send_feature_report().
        raw_feat = FakeRawHid()
        pol_f = HG.policy_for("mchose", allowed_paths=(b"\\\\?\\hid#allowed",))
        dev_f = HG.GuardedHidDevice(raw_feat, pol_f)
        dev_f.open_path(b"\\\\?\\hid#allowed")
        with self.assertRaises(HG.HidWriteBlockedError):
            dev_f.send_feature_report(SpoofedBytes(bytes([0x11, 0x0B ^ 0xFF, 0x00])))
        self.assertEqual(raw_feat.features, [])

        # 2. Path bytes/str subclasses overriding decode()/lower() cannot bypass allowed_paths.
        raw_path = FakeRawHid()
        dev_p = HG.GuardedHidDevice(raw_path, pol_w)
        with self.assertRaises(HG.HidWriteBlockedError):
            dev_p.open_path(SpoofedBytes(b"\\\\?\\hid#foreign"))
        with self.assertRaises(HG.HidWriteBlockedError):
            dev_p.open_path(SpoofedStr(r"\\?\hid#foreign"))
        self.assertEqual(raw_path.opened_paths, [])

        forwarded = []

        def factory(*, path):
            forwarded.append(path)
            return FakeRawHid()

        guarded = HG._make_guarded_factory(factory, is_device_cls=True)
        with HG.guard_hid_context("hecate_g5max", allowed_paths=(br"\\?\hid#allowed",)):
            for cls, value in ((SpoofedBytes, br"\\?\hid#allowed"), (SpoofedStr, r"\\?\hid#allowed")):
                guarded(path=cls(value))
                self.assertIs(type(forwarded[-1]), type(value))
                self.assertEqual(forwarded[-1], value)
            with self.assertRaises(HG.HidWriteBlockedError):
                guarded(path=SpoofedBytes(b"foreign"))
        self.assertEqual(len(forwarded), 2)

        # Allowed bytes subclass path is snapshotted to exact `bytes` before forwarding.
        dev_p.open_path(SpoofedBytes(b"\\\\?\\hid#allowed"))
        self.assertEqual(len(raw_path.opened_paths), 1)
        self.assertIs(type(raw_path.opened_paths[0]), bytes)
        self.assertEqual(raw_path.opened_paths[0], b"\\\\?\\hid#allowed")

    def test_asus_and_asus_omni_command_guards(self):
        raw = FakeRawHid()
        # ASUS wired/2.4G (65B output reports, report_id=0x00)
        asus_poll = HG.GuardedHidDevice(raw, HG.policy_for(
            "asus", allowed_paths=HG.UNRESTRICTED_PATHS, allow_dpi_write=False))
        for head in (b"\x00\x12\x07", b"\x00\x12\x00", b"\x00\x12\x04\x00", b"\x00\x12\x04\x02"):
            frame = head + bytes(65 - len(head))
            self.assertEqual(asus_poll.write(frame), 65)
        for blocked in (
            b"\x00\x51\x31\x09\x00\x02" + bytes(59),
            b"\x00\x50\x03" + bytes(62),
            b"\x00\x12\x07\x01" + bytes(61),
            b"\x00\x12\x07" + bytes(61),
        ):
            with self.assertRaises(HG.HidWriteBlockedError):
                asus_poll.write(blocked)
        with self.assertRaises(HG.HidWriteBlockedError):
            asus_poll.send_feature_report(b"\x00\x12\x07" + bytes(62))

        asus_ctrl = HG.GuardedHidDevice(raw, HG.policy_for(
            "asus", allowed_paths=HG.UNRESTRICTED_PATHS, allow_dpi_write=True))
        self.assertEqual(asus_ctrl.write(b"\x00\x51\x31\x09\x00\x04" + bytes(59)), 65)
        for blocked in (
            b"\x00\x51\x31\x09\x00\x00" + bytes(59),
            b"\x00\x51\x31\x09\x00\x05" + bytes(59),
            b"\x00\x51\x31\x09\x00\x01\x01" + bytes(58),
            b"\x00\x51\x31\x00\x00\x10" + bytes(59),
            b"\x00\x50\x03" + bytes(62),
        ):
            with self.assertRaises(HG.HidWriteBlockedError):
                asus_ctrl.write(blocked)

        # ASUS OMNI (64B output reports: 01 A0 pair list + 03 xx commands)
        omni_poll = HG.GuardedHidDevice(raw, HG.policy_for(
            "asus_omni", allowed_paths=HG.UNRESTRICTED_PATHS, allow_dpi_write=False))
        for head in (b"\x03\x12\x07", b"\x01\xA0", b"\x03\x12\x00", b"\x03\x12\x04\x00", b"\x03\x12\x04\x02"):
            frame = head + bytes(64 - len(head))
            self.assertEqual(omni_poll.write(frame), 64)
        for blocked in (
            b"\x03\x51\x31\x09\x00\x02" + bytes(58),
            b"\x03\x7D\x20\x02" + bytes(60),
            b"\x03\x50\x03" + bytes(61),
            b"\x01\xA0\x01" + bytes(61),
            b"\x03\x12\x07" + bytes(60),
        ):
            with self.assertRaises(HG.HidWriteBlockedError):
                omni_poll.write(blocked)

        omni_ctrl = HG.GuardedHidDevice(raw, HG.policy_for(
            "asus_omni", allowed_paths=HG.UNRESTRICTED_PATHS, allow_dpi_write=True))
        self.assertEqual(omni_ctrl.write(b"\x03\x51\x31\x09\x00\x01" + bytes(58)), 64)
        for blocked in (
            b"\x03\x51\x31\x09\x00\x00" + bytes(58),
            b"\x03\x51\x31\x09\x00\x05" + bytes(58),
            b"\x03\x51\x31\x00\x00\x10" + bytes(58),
            b"\x03\x7D\x20\x02" + bytes(60),
            b"\x03\x50\x02" + bytes(61),
        ):
            with self.assertRaises(HG.HidWriteBlockedError):
                omni_ctrl.write(blocked)



class PollFloorTests(unittest.TestCase):
    """Tier-0 floor: every background channel has a frame check; reads still pass."""

    def test_no_write_capable_provider_leaves_a_background_channel_unchecked(self):
        for name, cap in HG.PROVIDER_WRITE_CAPABILITIES.items():
            with self.subTest(name=name):
                policy = HG.policy_for(name, allowed_paths=HG.UNRESTRICTED_PATHS)
                self.assertFalse(policy.explicit_user_control)
                if cap.allow_write:
                    self.assertIsNotNone(policy.write_validator)
                if cap.allow_feature:
                    self.assertIsNotNone(policy.feature_validator)
        # The named high-risk control providers now have reviewed allowlists, not just the floor.
        gaps = set(HG.poll_floor_gaps())
        for name in ("lamzu", "wlmouse", "gwolves", "corsair", "steelseries", "steelseries_elite"):
            self.assertNotIn(name, gaps)

    def test_floor_passes_fixed_battery_queries_and_stops_blind_sweeps(self):
        # v2.4: every real reader has a reviewed allowlist now, so the floor mechanism itself is
        # exercised on a test-only unreviewed reader (the shape a future reader would start in).
        raw = FakeRawHid()
        with _unreviewed_floor_reader("zz_floor_output", HG.QUERY_OUTPUT):
            dev = HG.GuardedHidDevice(raw, HG.policy_for("zz_floor_output", allowed_paths=HG.UNRESTRICTED_PATHS))
        self.assertIsInstance(dev._policy.write_validator, HG._PollFloor)
        query = bytes((0x06, 0x05)) + bytes(62)
        for _ in range(20):                       # repeated documented query: unaffected
            self.assertEqual(dev.write(query), 64)
        sweep = [bytes((0xAA, i & 0xFF, i >> 8)) + bytes(61) for i in range(HG.POLL_FLOOR_MAX_DISTINCT_FRAMES)]
        with self.assertRaises(HG.HidWriteBlockedError):
            for frame in sweep:                   # 1 + cap distinct frames exceeds the floor
                dev.write(frame)
        with self.assertRaises(HG.HidWriteBlockedError):
            dev.write(bytes(HG.POLL_FLOOR_MAX_FRAME_BYTES + 1))
        self.assertEqual(len(raw.writes), 20 + HG.POLL_FLOOR_MAX_DISTINCT_FRAMES - 1)
        # The former floor reader no longer reaches the floor: its reviewed allowlist rejects the sweep.
        ak980 = HG.GuardedHidDevice(FakeRawHid(), HG.policy_for("ajazz_ak980", allowed_paths=HG.UNRESTRICTED_PATHS))
        with self.assertRaises(HG.HidWriteBlockedError):
            ak980.write(sweep[0])

    def test_floor_caps_total_frames_per_scope(self):
        raw = FakeRawHid()
        with _unreviewed_floor_reader("zz_floor_both", HG.QUERY_BOTH):
            dev = HG.GuardedHidDevice(raw, HG.policy_for("zz_floor_both", allowed_paths=HG.UNRESTRICTED_PATHS))
        frame = b"\xb3\x06" + bytes(62)
        for _ in range(HG.POLL_FLOOR_MAX_FRAMES):
            dev.write(frame)
        with self.assertRaises(HG.HidWriteBlockedError):
            dev.send_feature_report(frame)        # Output and Feature share one floor per scope
        self.assertEqual(raw.features, [])

    def test_compx_poll_allows_battery_and_dpi_reads_but_never_the_stage_write(self):
        def compx(length, page, cmd, *args):
            head = bytes((0, 0, 0, 2, length, page, cmd, *args))
            return head + bytes(65 - len(head))
        reads = (compx(0, 0, 0x83), compx(1, 0, 0x85), compx(0x0A, 1, 0x81, 1, 6), compx(2, 1, 0x82, 1))
        stage_write = compx(2, 1, 0x02, 1, 3)
        for name in ("lamzu", "wlmouse", "gwolves"):
            with self.subTest(name=name):
                raw = FakeRawHid()
                poll = HG.GuardedHidDevice(raw, HG.policy_for(name, allowed_paths=HG.UNRESTRICTED_PATHS))
                for frame in reads:
                    self.assertEqual(poll.send_feature_report(frame), 65)
                for bad in (stage_write, compx(2, 1, 0x03, 1, 3), compx(0, 2, 0x00), b"\x00\x0b" + bytes(63)):
                    with self.assertRaises(HG.HidWriteBlockedError):
                        poll.send_feature_report(bad)
                self.assertEqual(len(raw.features), len(reads))
                with HG.explicit_user_control_context(name, allowed_paths=["\\\\?\\hid#compx"]) as pol:
                    ctl = HG.GuardedHidDevice(FakeRawHid(), pol)
                    self.assertEqual(ctl.send_feature_report(stage_write), 65)
                    with self.assertRaises(HG.HidWriteBlockedError):
                        ctl.send_feature_report(compx(2, 1, 0x03, 1, 3))
        gw = HG.GuardedHidDevice(FakeRawHid(), HG.policy_for("gwolves", allowed_paths=HG.UNRESTRICTED_PATHS))
        self.assertEqual(gw.send_feature_report(b"\x00\x00\x02\x8f\x01" + bytes(60)), 65)
        wl = HG.GuardedHidDevice(FakeRawHid(), HG.policy_for("wlmouse", allowed_paths=HG.UNRESTRICTED_PATHS))
        self.assertEqual(wl.write(b"\x04\x00\x00\x1a" + bytes(60)), 64)
        with self.assertRaises(HG.HidWriteBlockedError):
            wl.write(b"\x04\x00\x00\x1b" + bytes(60))

    def test_corsair_and_steelseries_poll_allow_only_get_queries(self):
        from providers import corsair, steelseries, steelseries_elite
        cor = HG.GuardedHidDevice(FakeRawHid(), HG.policy_for("corsair", allowed_paths=HG.UNRESTRICTED_PATHS))
        for prop in (0x0F, 0x10, 0x12, 0x13):
            for route in (0x08, 0x09):
                req = corsair.bragi_request(prop, route)
                cor.write(req)
                cor.write(req[1:])
                cor.write(corsair.bragi_se_request(prop, route))
            cor.write(corsair.make_request(0x09, 0x02, prop))
        for bad in (b"\x00\x09\x01\x0f" + bytes(61), b"\x00\x09\x02\x05" + bytes(61),
                    b"\x00\x02\x09\x02\x0f\x01" + bytes(59)):
            with self.assertRaises(HG.HidWriteBlockedError):
                cor.write(bad)
        with self.assertRaises(HG.HidWriteBlockedError):
            cor.send_feature_report(b"\x00\x09\x02\x0f" + bytes(61))
        ss = HG.GuardedHidDevice(FakeRawHid(), HG.policy_for("steelseries", allowed_paths=HG.UNRESTRICTED_PATHS))
        for req in (steelseries.REQUEST, steelseries.MOUSE_REQUEST + [0] * 61, steelseries.AEROX_REQUEST + [0] * 62,
                    steelseries.RIVAL_PRO_REQUEST + [0] * 63, steelseries.NOVA_PRO_REQUEST, [0x41, 0xAA] + [0] * 29):
            ss.write(req)
        for bad in ([0x00, 0xB1], [0x00, 0xAA, 0x02], [0x06, 0x20], [0x00, 0xB0, 0x01]):
            with self.assertRaises(HG.HidWriteBlockedError):
                ss.write(bad)
        el = HG.GuardedHidDevice(FakeRawHid(), HG.policy_for("steelseries_elite", allowed_paths=HG.UNRESTRICTED_PATHS))
        el.write(steelseries_elite.REQUEST)
        with self.assertRaises(HG.HidWriteBlockedError):
            el.write([0x01, 0xB1] + [0] * 62)

    def test_explicit_user_control_lane_is_not_held_to_the_poll_floor(self):
        with HG.explicit_user_control_context("razer", allowed_paths=["\\\\?\\hid#razer"],
                                              control_op="set_polling_rate") as pol:
            self.assertTrue(pol.explicit_user_control)
            self.assertNotIsInstance(pol.write_validator, HG._PollFloor)
            self.assertNotIsInstance(pol.feature_validator, HG._PollFloor)
        # A background scope can never open the control lane.
        with HG.guard_hid_context("razer", allowed_paths=["\\\\?\\hid#razer"]):
            with self.assertRaises(HG.HidWriteBlockedError):
                with HG.explicit_user_control_context("razer", allowed_paths=["\\\\?\\hid#razer"],
                                                      control_op="set_polling_rate"):
                    self.fail("control lane opened inside background poll")


class ControlTransferBypassTests(unittest.TestCase):
    """hid_control / HyperSpeed / VGN ZHOU control transfers must go through active_policy()."""

    def setUp(self):
        import hid_control
        self.hid_control = hid_control
        self.sent = []
        self.raw = patch.object(hid_control, "_raw_set_output_report",
                                side_effect=lambda path, frame: self.sent.append((path, frame)) or True)
        self.raw.start()
        self.addCleanup(self.raw.stop)

    def test_unscoped_control_transfer_fails_closed(self):
        self.assertFalse(self.hid_control.set_output_report(b"\\\\?\\hid#x", b"\x55\x65\x01" + bytes(61)))
        self.assertEqual(self.sent, [])

    def test_scope_capability_and_validator_apply(self):
        path = b"\\\\?\\hid#vid_372e&pid_10bb#zhou"
        query = b"\x55\x65\x01" + bytes(61)
        with HG.guard_hid_context("vgn_zhou", allowed_paths=[path]):
            self.assertTrue(self.hid_control.set_output_report(path, query))
            self.assertFalse(self.hid_control.set_output_report(path, b"\x55\x66\x01" + bytes(61)))
            self.assertFalse(self.hid_control.set_output_report(b"\\\\?\\hid#other", query))
        with HG.guard_hid_context("inphic", allowed_paths=[path]):        # passive: never writes
            self.assertFalse(self.hid_control.set_output_report(path, query))
        with HG.guard_hid_context("am_infinity", allowed_paths=[path]):   # Feature-only provider
            self.assertFalse(self.hid_control.set_output_report(path, query))
        self.assertEqual(self.sent, [(path, query)])

    def test_control_transfer_shares_the_scope_write_budget(self):
        path = b"\\\\?\\hid#vid_372e&pid_10bb#zhou"
        query = b"\x55\x65\x01" + bytes(61)
        with HG.guard_hid_context("vgn_zhou", allowed_paths=[path], max_writes_per_scope=2):
            self.assertTrue(self.hid_control.set_output_report(path, query))
            self.assertTrue(self.hid_control.set_output_report(path, query))
            self.assertFalse(self.hid_control.set_output_report(path, query))
        self.assertEqual(len(self.sent), 2)

    def test_hyperspeed_and_vgn_zhou_route_through_the_guard(self):
        from providers import blackshark_hyperspeed as hs, vgn_zhou
        hs_path = b"\\\\?\\hid#vid_1532&pid_0565&mi_03#7&abc&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}"
        frame = hs.build_request(3)
        self.assertFalse(hs._set_output_report(hs_path, frame))                 # unscoped
        with HG.guard_hid_context("razer", allowed_paths=[hs_path]):
            self.assertTrue(hs._set_output_report(hs_path, frame))
        with HG.guard_hid_context("blackshark_hyperspeed_unregistered", allowed_paths=[hs_path]):
            self.assertFalse(hs._set_output_report(hs_path, frame))
        self.assertEqual(self.sent, [(hs_path, frame)])
        source = Path(vgn_zhou.__file__).read_text(encoding="utf-8") + Path(hs.__file__).read_text(encoding="utf-8")
        self.assertNotIn("HidD_SetOutputReport(", source)
        self.assertNotIn("CreateFileW(", source)
        hc = Path(self.hid_control.__file__).read_text(encoding="utf-8")
        # Exactly one raw call site, reachable only through GuardedHidDevice.
        self.assertEqual(hc.count("HidD_SetOutputReport(handle"), 1)
        engine = Path(HG.__file__).resolve().parent
        callers = [p.name for p in list((engine / "providers").glob("*.py")) + list((engine / "families").rglob("*.py"))
                   if "_raw_set_output_report" in p.read_text(encoding="utf-8-sig")]
        self.assertEqual(callers, [])


if __name__ == "__main__":
    unittest.main()

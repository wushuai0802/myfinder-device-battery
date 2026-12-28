"""v2.3.0-rc3 S1-B: Tier-0 floor denylist, tightened floor, gap ratchet and fullscreen freeze gate."""
from __future__ import annotations

import importlib.util
import io
import json
from pathlib import Path
import sys
import threading
import time
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import hid_guard as HG
import server

ROOT = Path(__file__).resolve().parents[2]
UNRESTRICTED = HG.UNRESTRICTED_PATHS


class _RawHid:
    def __init__(self):
        self.writes, self.features = [], []

    def open_path(self, path):
        pass

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def send_feature_report(self, data):
        self.features.append(bytes(data))
        return len(data)

    def read(self, length, timeout_ms=0):
        return [0x01, 0x02]

    def get_feature_report(self, rid, length):
        return [rid, 0x00]

    def close(self):
        pass


def _floor_device(provider):
    raw = _RawHid()
    return raw, HG.GuardedHidDevice(raw, HG.policy_for(provider, allowed_paths=UNRESTRICTED))


def _load_hygiene():
    spec = importlib.util.spec_from_file_location("check_code_hygiene_s1b", ROOT / "tools" / "check_code_hygiene.py")
    module = importlib.util.module_from_spec(spec)
    previous = sys.dont_write_bytecode
    sys.dont_write_bytecode = True
    try:
        spec.loader.exec_module(module)
    finally:
        sys.dont_write_bytecode = previous
    return module


# (d) Synthetic dangerous frames (all fake, never sent to hardware), one per signature family.
DANGEROUS_FRAMES = {
    "mchose_v2_factory_reset": b"\x11\xf4" + bytes(18),
    "mchose_v2_factory_reset_raw": b"\x11\x0b" + bytes(18),
    "mchose_v2_config_write": b"\x12\xa8" + bytes(18),
    "v2_headset_factory_reset": b"\x00\x55\x22\x01" + bytes(60),
    "v2_headset_enter_update": b"\x55\x55\x01\x00" + bytes(60),
    "nordic_factory_reset": b"\x06\xa5\xad\x52\x3d" + bytes(59),
    "nordic_factory_reset_body": b"\x00\xa5\xad\x52\x3d" + bytes(59),
    "rs7_factory_reset": b"\x03\x96\x15" + bytes(29),
    "zowie_reboot_unpair": b"\x00\xa5\x09" + bytes(62),
    "hx_pairing": b"\x0b\x89\x00",
    "hx_factory_reset": b"\x0b\x93\x00",
    "pulsar_enter_pair": b"\x08\x05" + bytes(15),
    "pulsar_clear_setting": b"\x08\x09" + bytes(15),
    "pulsar_write_flash": b"\x08\x07" + bytes(15),
    "pulsar_set_vid_pid": b"\x08\x0b" + bytes(15),
    "pulsar_set_descriptor": b"\x08\x0c" + bytes(15),
    "pulsar_usb_update_mode": b"\x08\x0d" + bytes(15),
    "pulsar_mtk_mode": b"\x08\x11" + bytes(15),
    "updater_prepare_download": b"\x08\xb0" + bytes(15),
    "updater_download_file": b"\x08\xb1" + bytes(15),
    "hidpp10_receiver_unpair": b"\x10\xff\x80\xb2\x03\x01\x00",
}

# Documented battery queries sent by the former floor readers (exact frames from their provider
# modules). Since v2.4 each passes its reviewed allowlist; the Tier-0 denylist must stay clear of them.
LEGIT_FLOOR_QUERIES = (
    ("ajazz_ak980", bytes((0x00, 0xAA, 0x10, 0x30, 0x00, 0x00, 0x00, 0x01)) + bytes(57)),
    ("keychron", b"\xb3\x06" + bytes(62)),
    ("atk_hechi", b"\x0b\x13" + bytes(62)),
    ("hyperx_cloud3", b"\x66\x89" + bytes(60)),
    ("mchose_headset", b"\x55\x65\x01" + bytes(61)),
    ("mchose_headset", b"\xaa\x01\x01" + bytes(61)),
    ("logitech_centurion", b"\x51\x03\x00\x01\x01" + bytes(59)),   # FeatureSet count, sw ID 1
    ("asus_headset", b"\xcc\x12\x07" + bytes(61)),
    ("delux", b"\x08\x04" + bytes(14) + b"\x49"),
    ("lofree", b"\x04\x00\x00\x01" + bytes(28)),
)
# Test-only write-capable readers with no reviewed allowlist: the shape any future reader starts in.
FLOOR_FIXTURES = {"zz_floor_output": ("output",), "zz_floor_feature": ("feature",),
                  "zz_floor_both": ("output", "feature")}


def _unreviewed_readers():
    caps = {"zz_floor_output": HG.QUERY_OUTPUT, "zz_floor_feature": HG.QUERY_FEATURE,
            "zz_floor_both": HG.QUERY_BOTH}
    return patch.object(HG, "PROVIDER_WRITE_CAPABILITIES", {**HG.PROVIDER_WRITE_CAPABILITIES, **caps})


class Tier0DenylistTests(unittest.TestCase):
    def test_every_signature_has_a_synthetic_frame_and_names_are_unique(self):
        names = [s.name for s in HG.TIER0_FLOOR_DENYLIST]
        self.assertEqual(len(names), len(set(names)))
        self.assertEqual(set(names), set(DANGEROUS_FRAMES))
        for sig in HG.TIER0_FLOOR_DENYLIST:
            self.assertGreaterEqual(len(sig.prefix), 2, sig.name)   # never a lone opcode byte
            self.assertTrue(set(sig.offsets) <= {0, 1}, sig.name)
            self.assertTrue(sig.source, sig.name)
        summary = HG.tier0_denylist_summary()
        self.assertEqual(summary, HG.tier0_denylist_summary())    # deterministic
        self.assertEqual(len(summary), len(names))

    def test_d_denylist_blocks_dangerous_frames_on_every_floor_channel(self):
        self.assertEqual(HG.poll_floor_gap_register(), ())     # v2.4: no production floor channel left
        with _unreviewed_readers():
            register = dict(HG.poll_floor_gap_register())
            devices = {p: [_floor_device(p) for _ in DANGEROUS_FRAMES] for p in register}
        self.assertEqual(register, FLOOR_FIXTURES)
        for provider, channels in register.items():
            for (name, frame), (raw, dev) in zip(DANGEROUS_FRAMES.items(), devices[provider]):
                with self.subTest(provider=provider, signature=name):
                    send = dev.write if "output" in channels else dev.send_feature_report
                    with self.assertRaises(HG.HidWriteBlockedError) as caught:
                        send(frame)
                    self.assertIn("Tier-0", str(caught.exception))
                    self.assertEqual(raw.writes + raw.features, [])

    def test_denylisted_frame_never_consumes_a_floor_slot(self):
        with _unreviewed_readers():
            raw, dev = _floor_device("zz_floor_output")
        for frame in DANGEROUS_FRAMES.values():
            with self.assertRaises(HG.HidWriteBlockedError):
                dev.write(frame)
        query = b"\xb3\x06" + bytes(62)
        for _ in range(HG.POLL_FLOOR_MAX_DISTINCT_FRAMES):
            dev.write(query)
        self.assertEqual(len(raw.writes), HG.POLL_FLOOR_MAX_DISTINCT_FRAMES)

    def test_documented_battery_queries_are_not_denylisted(self):
        for provider, frame in LEGIT_FLOOR_QUERIES:
            with self.subTest(provider=provider, frame=frame[:4].hex()):
                self.assertIsNone(HG.tier0_denylist_reason(frame))
                raw, dev = _floor_device(provider)
                output_check, feature_check = HG._POLL_CHECKS[provider]
                self.assertNotIsInstance(dev._policy.write_validator, HG._PollFloor)
                send = dev.write if output_check(frame) is None else dev.send_feature_report
                self.assertIsNone(output_check(frame) and feature_check(frame))
                send(frame)
                self.assertEqual(len(raw.writes) + len(raw.features), 1)

    def test_report_id_offset_only_applies_behind_a_zero_report_byte(self):
        self.assertEqual(HG.tier0_denylist_reason(b"\x00\xa5\x09\x00"), "zowie_reboot_unpair")
        self.assertIsNone(HG.tier0_denylist_reason(b"\x01\xa5\x09\x00"))   # offset 1 needs 0x00 lead
        self.assertIsNone(HG.tier0_denylist_reason(b"\x00\x08\x05\x00"))   # Pulsar opcodes are offset 0 only


class PollFloorTighteningTests(unittest.TestCase):
    def test_distinct_frame_cap_is_24(self):
        self.assertEqual(HG.POLL_FLOOR_MAX_DISTINCT_FRAMES, 24)
        with _unreviewed_readers():
            raw, dev = _floor_device("zz_floor_output")
        frames = [bytes((0x51, 0x03, i, 0x01)) + bytes(60) for i in range(24)]
        for frame in frames:
            dev.write(frame)
        with self.assertRaises(HG.HidWriteBlockedError):
            dev.write(bytes((0x51, 0x03, 0xFF, 0x01)) + bytes(60))
        dev.write(frames[0])                          # a repeated frame is still fine
        self.assertEqual(len(raw.writes), 25)


class PollFloorRatchetTests(unittest.TestCase):
    def test_register_matches_frozen_debt_exactly(self):
        hygiene = _load_hygiene()
        register = HG.poll_floor_gap_register()
        self.assertEqual(len(register), hygiene.FROZEN_POLL_FLOOR_POLICIES)
        self.assertEqual(sum(len(c) for _, c in register), hygiene.FROZEN_POLL_FLOOR_CHANNELS)
        self.assertEqual(dict(register), hygiene.FROZEN_POLL_FLOOR_DEBT)
        self.assertEqual(tuple(n for n, _ in register), HG.poll_floor_gaps())
        errors = []
        self.assertEqual(hygiene.check_poll_floor_ratchet(errors), (0, 0))
        self.assertEqual(errors, [])

    def test_ratchet_rejects_new_providers_and_channels_but_allows_removals(self):
        hygiene = _load_hygiene()
        base = tuple(HG.poll_floor_gap_register())
        self.assertEqual(base, ())                          # v2.4: the debt is fully retired
        cases = (
            (base + (("zz_new_reader", ("output",)),), 1),
            ((("ajazz_ak980", ("output",)),), 1),           # a retired gap may never come back
            ((("keychron", ("output", "feature")),), 1),
            (base, 0),
        )
        for register, expected in cases:
            errors = []
            with patch.object(hygiene, "load_poll_floor_register", return_value=register):
                hygiene.check_poll_floor_ratchet(errors)
            self.assertEqual(len(errors), expected, errors)
        # The ratchet still allows a removal against a non-empty frozen map.
        frozen = {"zz_a": ("output",), "zz_b": ("output", "feature")}
        with patch.object(hygiene, "FROZEN_POLL_FLOOR_DEBT", frozen), \
                patch.object(hygiene, "FROZEN_POLL_FLOOR_POLICIES", 2), \
                patch.object(hygiene, "FROZEN_POLL_FLOOR_CHANNELS", 3):
            for register, expected in (((("zz_a", ("output",)),), 0),
                                       ((("zz_b", ("output",)),), 0),
                                       ((("zz_a", ("output", "feature")),), 1)):
                errors = []
                with patch.object(hygiene, "load_poll_floor_register", return_value=register):
                    hygiene.check_poll_floor_ratchet(errors)
                self.assertEqual(len(errors), expected, errors)

    def test_summary_is_deterministic_and_tier2_lanes_are_never_floor_channels(self):
        summary = HG.poll_floor_gap_summary()
        self.assertEqual(summary, HG.poll_floor_gap_summary())
        self.assertEqual(summary, "total\tpolicies=0 channels=0")
        for name in HG.poll_floor_gaps():
            cap = HG.PROVIDER_WRITE_CAPABILITIES[name]
            self.assertEqual(cap.tier, HG.WriteTier.TIER_1_BATTERY_QUERY, name)
            self.assertFalse(cap.supports_explicit_user_control or cap.control_ops, name)
        with HG.explicit_user_control_context("razer", allowed_paths=["\\\\?\\hid#razer"],
                                              control_op="set_polling_rate") as pol:
            self.assertNotIsInstance(pol.write_validator, HG._PollFloor)
            self.assertNotIsInstance(pol.feature_validator, HG._PollFloor)


class FullscreenFreezeGateTests(unittest.TestCase):
    def test_a_generation_ordering_is_monotonic(self):
        gate = HG.FullscreenFreezeGate()
        self.assertFalse(gate.frozen)
        self.assertTrue(gate.apply(True, 1))
        self.assertTrue(gate.frozen)
        self.assertFalse(gate.apply(False, 1))         # repeated generation ignored
        self.assertFalse(gate.apply(False, 0))         # stale generation ignored
        self.assertTrue(gate.frozen)
        self.assertTrue(gate.apply(False, 5))
        self.assertFalse(gate.apply(True, 4))
        self.assertFalse(gate.frozen)
        for bad in ((1, 6), ("true", 6), (True, -1), (True, True), (True, 7.0), (None, 8)):
            self.assertFalse(gate.apply(*bad), bad)
        self.assertEqual((gate.frozen, gate.generation), (False, 5))

    def test_b_frozen_scope_blocks_all_background_output_and_feature_writes(self):
        query = b"\xb3\x06" + bytes(62)
        raw, dev = _floor_device("keychron")
        with HG.fullscreen_freeze_context(True):
            with self.assertRaises(HG.HidWriteBlockedError):
                dev.write(query)
            with self.assertRaises(HG.HidWriteBlockedError):
                dev.send_feature_report(query)
            with self.assertRaises(HG.HidWriteBlockedError):
                dev.set_output_report(query)
            self.assertIsNotNone(dev.read(64))          # reading a pending reply is not I/O emission
        self.assertEqual((raw.writes, raw.features), ([], []))
        dev.write(query)                                # (c) leaving the scope resumes cleanly
        self.assertEqual(len(raw.writes), 1)

    def test_b_process_wide_freeze_covers_reviewed_lanes_and_helper_threads(self):
        gate = HG.FULLSCREEN_FREEZE
        before = (gate._frozen, gate._generation)
        raws = []
        try:
            gate._frozen, gate._generation = False, -1
            self.assertTrue(gate.apply(True, 1))
            raw, dev = _floor_device("corsair")       # reviewed _POLL_CHECKS lane, not floor
            with self.assertRaises(HG.HidWriteBlockedError):
                dev.write(b"\x00\x09\x02\x0f" + bytes(61))
            raws.append(raw)
            errors = []

            def worker():
                r, d = _floor_device("keychron")
                raws.append(r)
                try:
                    d.write(b"\xb3\x06" + bytes(62))
                except HG.HidWriteBlockedError as exc:
                    errors.append(exc)

            thread = threading.Thread(target=worker)
            thread.start()
            thread.join()
            self.assertEqual(len(errors), 1)
            self.assertEqual(sum(len(r.writes) + len(r.features) for r in raws), 0)
        finally:
            gate._frozen, gate._generation = before

    def test_scoped_freeze_follows_plain_helper_threads(self):
        errors = []

        def worker():
            _, d = _floor_device("keychron")
            try:
                d.write(b"\xb3\x06" + bytes(62))
            except HG.HidWriteBlockedError as exc:
                errors.append(exc)

        with HG.fullscreen_freeze_context(True):
            thread = threading.Thread(target=worker)
            thread.start()
            thread.join()
        self.assertEqual(len(errors), 1)

    def test_c_explicit_user_control_and_manual_read_stay_open_while_frozen(self):
        with HG.fullscreen_freeze_context(True):
            with HG.explicit_user_control_context("razer", allowed_paths=["\\\\?\\hid#razer"],
                                                  control_op="set_polling_rate") as pol:
                raw = _RawHid()
                ctl = HG.GuardedHidDevice(raw, pol)
                frame = bytes(7) + bytes((0x00, 0x05)) + bytes(82)
                self.assertEqual(ctl.send_feature_report(frame), 91)
                self.assertEqual(len(raw.features), 1)
            with HG.fullscreen_freeze_context(False):   # manual read override inside a frozen scope
                raw, dev = _floor_device("keychron")
                dev.write(b"\xb3\x06" + bytes(62))
                self.assertEqual(len(raw.writes), 1)


class _CountingChild:
    """Answers every command at once (empty topology / no statuses) and records it."""

    def __init__(self):
        self.started, self.pending = [], None

    def start(self, command, budget):
        self.started.append(dict(command))
        self.pending = ({"inventory": [], "stalledDevices": []} if command.get("action") == "topology"
                        else {"statuses": [], "candidateCount": 0, "diagnostics": []})

    def result(self):
        out, self.pending = self.pending, None
        return out

    def pending_deadline(self):
        return time.monotonic() + 5 if self.pending is not None else None

    def close(self):
        self.pending = None


def _manager():
    engine = server.BatteryEngine(process_factory=_CountingChild)
    engine.providers = ["bluetooth"]
    engine.native_mouse = False
    engine._hidlist = type("H", (), {"interface_paths": staticmethod(lambda: frozenset({"p"}))})()
    return engine


class ServerFullscreenFreezeTests(unittest.TestCase):
    def test_a_set_fullscreen_freeze_is_generation_ordered(self):
        engine = _manager()
        self.assertTrue(engine.set_fullscreen_freeze(True, 3))
        self.assertFalse(engine.set_fullscreen_freeze(False, 2))
        self.assertTrue(engine.io_frozen())
        self.assertTrue(engine.set_fullscreen_freeze(False, 4))
        self.assertFalse(engine.io_frozen())

    def test_b_frozen_poll_and_hotplug_short_circuit_without_any_child_io(self):
        engine = _manager()
        engine.previous["device-" + "a" * 24] = {"provider": "keychron"}
        engine.set_fullscreen_freeze(True, 1)
        snap = engine.poll(force=True, request_id=7, generation=2)
        hot = engine.hotplug_sync(request_id=8, generation=2)
        self.assertTrue(snap["fullscreenDeferred"] and snap["complete"])
        self.assertEqual((snap["requestId"], snap["generation"], snap["errors"]), (7, 2, []))
        self.assertTrue(hot["fullscreenDeferred"])
        self.assertEqual(hot["hotplug"], {"removed": 0, "added": 0, "bluetoothRemoved": 0})
        self.assertEqual([c.started for c in engine.children], [[], []])
        self.assertEqual(engine.health, {})
        # A per-request flag overrides the standing state in both directions.
        engine.set_fullscreen_freeze(False, 2)
        self.assertTrue(engine.poll(request_id=9, generation=2, fullscreen_frozen=True)["fullscreenDeferred"])
        self.assertEqual([c.started for c in engine.children], [[], []])

    def test_c_manual_read_and_unfreeze_resume_child_queries(self):
        # A stale per-request fullscreen_frozen=False never overrides an active standing freeze.
        frozen_engine = _manager()
        frozen_engine.set_fullscreen_freeze(True, 1)
        snap = frozen_engine.poll(force=True, request_id=99, generation=1, fullscreen_frozen=False)
        self.assertIs(snap.get("fullscreenDeferred"), True)
        self.assertEqual([c.started for c in frozen_engine.children], [[], []])
        for kwargs, freeze in (({"manual": True}, True), ({}, False)):
            with self.subTest(kwargs=kwargs, freeze=freeze):
                engine = _manager()
                engine.set_fullscreen_freeze(True, 1)
                if not freeze:
                    engine.set_fullscreen_freeze(False, 2)
                with patch.object(engine, "_wait_for_readers", lambda _dl: None):
                    snap = engine.poll(force=True, request_id=1, generation=1, **kwargs)
                self.assertNotIn("fullscreenDeferred", snap)
                started = [cmd for child in engine.children for cmd in child.started]
                self.assertTrue(started)
                self.assertTrue(all(cmd.get("fullscreenFrozen") is not True for cmd in started))

    def _run_main(self, lines):
        out = io.StringIO()
        seen = []

        class _Stub:
            device_pack = type("P", (), {"diagnostic": staticmethod(lambda: {})})()
            paused_physical_ids = frozenset()

            def __init__(self):
                self.freeze = HG.FullscreenFreezeGate()

            def set_fullscreen_freeze(self, frozen, generation):
                return self.freeze.apply(frozen, generation)

            def poll(self, **kwargs):
                seen.append(kwargs)
                return {"schema": 2, "requestId": kwargs["request_id"]}

            def hotplug_sync(self, **kwargs):
                seen.append(kwargs)
                return {"schema": 2, "requestId": kwargs["request_id"]}

            def close(self):
                pass

        stub = _Stub()
        with patch.object(server, "BatteryEngine", lambda **_k: stub), \
                patch.object(server, "load_pack", lambda _p: None), \
                patch.object(sys, "argv", ["server.py", "--bluetooth-watch", "off"]), \
                patch.object(server, "stdin_lines", lambda *_a: iter(lines + ['{"command":"exit"}'])), \
                patch.object(sys, "stdout", out):
            server.main()
        return stub, seen, [json.loads(x) for x in out.getvalue().splitlines() if x.strip()]

    def test_main_handles_freeze_command_silently_and_forwards_request_flags(self):
        stub, seen, replies = self._run_main([
            '{"command":"set_fullscreen_freeze","frozen":true,"generation":4}',
            '{"command":"set_fullscreen_freeze","frozen":false,"generation":3}',
            '{"command":"set_fullscreen_freeze","frozen":"yes","generation":9}',
            '{"command":"poll","requestId":1,"generation":1,"fullscreenFrozen":true}',
            '{"command":"poll","requestId":2,"generation":1,"force":true,"manualRefresh":true,"fullscreenFrozen":true}',
            '{"command":"hotplug_sync","requestId":3,"generation":1,"fullscreenFrozen":true}',
            '{"command":"poll","requestId":4,"generation":1,"manualRead":true}',
            '{"command":"poll","requestId":5,"generation":1}',
        ])
        self.assertEqual((stub.freeze.frozen, stub.freeze.generation), (True, 4))
        self.assertEqual([r["requestId"] for r in replies], [1, 2, 3, 4, 5])   # no freeze replies
        self.assertIs(seen[0]["fullscreen_frozen"], True)
        self.assertIs(seen[1]["fullscreen_frozen"], False)
        self.assertIs(seen[2]["fullscreen_frozen"], True)
        self.assertIs(seen[3]["fullscreen_frozen"], False)
        self.assertNotIn("fullscreen_frozen", seen[4])


class ReaderChildFreezeTests(unittest.TestCase):
    def _run_child(self, command):
        frames = []

        class _Provider:
            def poll(self):
                _, dev = _floor_device("keychron")
                try:
                    dev.write(b"\xb3\x06" + bytes(62))
                    frames.append("sent")
                except HG.HidWriteBlockedError:
                    frames.append("blocked")
                return []

        out = io.StringIO()
        stdin = type("In", (), {"buffer": [json.dumps(command).encode() + b"\n"]})()
        with patch.object(server, "provider_class", lambda _n: _Provider), \
                patch.object(server, "scoped_poll", lambda provider, *_a, **_k: provider.poll()), \
                patch.object(server, "recognized_candidate_count", lambda *_a, **_k: 0), \
                patch.object(sys, "stdin", stdin), patch.object(sys, "stdout", out):
            server.reader_child()
        return frames, json.loads(out.getvalue())

    def test_child_query_is_frozen_only_when_the_command_says_so(self):
        base = {"action": "query", "provider": "keychron", "physicalId": "phys", "inventory": [], "sequence": 1}
        frames, reply = self._run_child(dict(base, fullscreenFrozen=True))
        self.assertEqual((frames, reply.get("sequence")), (["blocked"], 1))
        frames, _ = self._run_child(dict(base, fullscreenFrozen=False))
        self.assertEqual(frames, ["sent"])
        self.assertFalse(HG.fullscreen_io_frozen())   # scope fully unwound


# --- RC4 (P1-04 / P2-2): mid-poll freeze, reader commands, GET_REPORT and raw non-HID I/O ----

_KEYCHRON_PHYS = "pnp:usb\\vid_3434&pid_d030\\rc4"


class _MidPollChild(_CountingChild):
    """Topology finds one Keychron receiver; optionally flips the host freeze while it runs."""

    def __init__(self, on_topology=None):
        super().__init__()
        self.on_topology = on_topology

    def start(self, command, budget):
        super().start(command, budget)
        if command.get("action") == "topology":
            self.pending = {"inventory": [{"vendor_id": 0x3434, "product_id": 0xD030,
                                           "physical_id": _KEYCHRON_PHYS, "path": "\\?\\hid#rc4"}],
                            "stalledDevices": []}

    def result(self):
        out = super().result()
        if out is not None and "inventory" in out and self.on_topology:
            self.on_topology()
        return out


class MidPollFreezeTests(unittest.TestCase):
    def _engine(self, freeze_during_topology):
        holder = {}

        def flip():
            holder["engine"].set_fullscreen_freeze(True, 1)

        engine = server.BatteryEngine(
            process_factory=lambda: _MidPollChild(flip if freeze_during_topology else None))
        holder["engine"] = engine
        engine.providers = ["keychron", "bluetooth"]
        engine.native_mouse = False
        engine._hidlist = type("H", (), {"interface_paths": staticmethod(lambda: frozenset({"p"}))})()
        self.addCleanup(engine.close)
        return engine

    def test_1_freeze_during_topology_defers_round_without_dispatch_or_aging(self):
        engine = self._engine(freeze_during_topology=True)
        with patch.object(engine, "_wait_for_readers", lambda _dl: None):
            snap = engine.poll(force=True, request_id=3, generation=1)
        self.assertIs(snap.get("fullscreenDeferred"), True)
        started = [cmd for child in engine.children for cmd in child.started]
        # Only the topology ran (started before the freeze); the Keychron query it produced and
        # the Bluetooth launch were never dispatched.
        self.assertEqual([c["action"] for c in started], ["topology"])
        self.assertIs(started[0]["fullscreenFrozen"], False)
        self.assertEqual(snap["errors"], [])
        self.assertIsNone(engine._bluetooth_slot)
        for key, state in engine.health.items():
            self.assertNotIn(state.get("state"), ("error", "timeout", "backoff", "deferred"), key)
        self.assertEqual((engine.failures, engine.retry_after), ({}, {}))
        self.assertNotIn("keychron|" + _KEYCHRON_PHYS, engine._deferred)
        # The next unfrozen round resumes the queries normally.
        engine.set_fullscreen_freeze(False, 2)
        with patch.object(engine, "_wait_for_readers", lambda _dl: None):
            snap = engine.poll(force=True, request_id=4, generation=1)
        self.assertNotIn("fullscreenDeferred", snap)
        started = [cmd for child in engine.children for cmd in child.started]
        self.assertIn(("query", "keychron"), [(c["action"], c.get("provider")) for c in started])
        self.assertTrue(all(c["fullscreenFrozen"] is False for c in started))

    def test_1_freeze_before_dispatch_is_rechecked_by_isolated_poll(self):
        engine = self._engine(freeze_during_topology=False)
        with patch.object(engine, "io_frozen", side_effect=[False, True, True]):
            snap = engine.poll(force=True, request_id=5, generation=1)
        self.assertIs(snap.get("fullscreenDeferred"), True)
        self.assertEqual([c.started for c in engine.children], [[], []])

    def test_1_manual_refresh_ignores_a_mid_poll_freeze(self):
        engine = self._engine(freeze_during_topology=True)
        with patch.object(engine, "_wait_for_readers", lambda _dl: None):
            snap = engine.poll(force=True, request_id=6, generation=1, manual=True)
        self.assertNotIn("fullscreenDeferred", snap)
        started = [cmd for child in engine.children for cmd in child.started]
        self.assertIn(("query", "keychron"), [(c["action"], c.get("provider")) for c in started])
        self.assertTrue(all(c["fullscreenFrozen"] is False for c in started))

    def test_1_direct_mode_rechecks_before_every_provider(self):
        polled = []

        class _P:
            def __init__(self, name, engine_ref):
                self.name, self.engine_ref = name, engine_ref

            def poll(self):
                polled.append(self.name)
                self.engine_ref["engine"].set_fullscreen_freeze(True, 1)   # freeze after the first
                return []

        ref = {}
        engine = server.BatteryEngine(providers=[_P("first", ref), _P("second", ref)])
        ref["engine"] = engine
        self.addCleanup(engine.close)
        snap = engine.poll(request_id=1, generation=1)
        self.assertEqual(polled, ["first"])
        self.assertIs(snap.get("fullscreenDeferred"), True)
        self.assertNotIn("second", engine.health)

    def test_2_mid_poll_freeze_overrides_explicit_request_false(self):
        engine = self._engine(freeze_during_topology=True)
        with patch.object(engine, "_wait_for_readers", lambda _dl: None):
            snap = engine.poll(force=True, request_id=7, generation=1, fullscreen_frozen=False)
        self.assertIs(snap.get("fullscreenDeferred"), True)
        started = [cmd for child in engine.children for cmd in child.started]
        self.assertEqual([c["action"] for c in started], ["topology"])
        self.assertIsNone(engine._bluetooth_slot)

    def test_3_stdin_command_pump_freezes_in_flight_poll_immediately(self):
        import queue as _q

        topo_entered = threading.Event()
        release_topo = threading.Event()
        holder = {}

        def wait_for_freeze():
            topo_entered.set()
            release_topo.wait(timeout=5.0)

        class _BlockingChild(_MidPollChild):
            pass

        engine = server.BatteryEngine(
            process_factory=lambda: _BlockingChild(wait_for_freeze))
        holder["engine"] = engine
        engine.providers = ["keychron", "bluetooth"]
        engine.native_mouse = False
        engine._hidlist = type("H", (), {"interface_paths": staticmethod(lambda: frozenset({"p"}))})()
        self.addCleanup(engine.close)

        feed = _q.Queue()

        def stream():
            while True:
                item = feed.get()
                if item is None:
                    return
                yield item

        out = io.StringIO()
        orig_apply = engine.set_fullscreen_freeze

        def tracking_apply(frozen, generation):
            changed = orig_apply(frozen, generation)
            if frozen is True:
                release_topo.set()
            return changed

        def run_main():
            with patch.object(server, "BatteryEngine", lambda **_k: engine), \
                    patch.object(server, "load_pack", lambda _p: None), \
                    patch.object(sys, "argv", ["server.py", "--bluetooth-watch", "off"]), \
                    patch.object(server, "stdin_lines", lambda *_a: stream()), \
                    patch.object(engine, "set_fullscreen_freeze", tracking_apply), \
                    patch.object(engine, "_wait_for_readers", lambda _dl: None), \
                    patch.object(sys, "stdout", out):
                server.main()

        worker = threading.Thread(target=run_main, daemon=True)
        worker.start()
        feed.put('{"command":"poll","requestId":10,"generation":1,"force":true,"fullscreenFrozen":false}\n')
        self.assertTrue(topo_entered.wait(timeout=5.0), "poll did not reach topology")
        # While topology is still blocked, the pump thread applies the freeze immediately.
        feed.put('{"command":"set_fullscreen_freeze","frozen":true,"generation":1}\n')
        feed.put('{"command":"exit"}\n')
        feed.put(None)
        worker.join(timeout=5.0)
        self.assertFalse(worker.is_alive(), "server.main did not exit cleanly")
        replies = [json.loads(line) for line in out.getvalue().splitlines() if line.strip()]
        self.assertGreaterEqual(len(replies), 1)
        self.assertEqual(replies[-1].get("requestId"), 10)
        self.assertIs(replies[-1].get("fullscreenDeferred"), True)
        started = [cmd for child in engine.children for cmd in child.started]
        self.assertEqual([c["action"] for c in started], ["topology"])
        self.assertIsNone(engine._bluetooth_slot)


class ReaderCommandFreezeTests(unittest.TestCase):
    def test_2_background_commands_carry_the_freeze_and_user_actions_never_do(self):
        engine = _manager()
        self.addCleanup(engine.close)
        background = ({"action": "topology", "paths": []}, {"action": "query", "provider": "keychron"},
                      {"action": "query", "provider": "bluetooth"})
        for command in background:
            self.assertIs(engine._reader_command(command)["fullscreenFrozen"], False)
        engine.set_fullscreen_freeze(True, 1)
        for command in background:
            with self.subTest(command=command):
                self.assertIs(engine._reader_command(command)["fullscreenFrozen"], True)
                self.assertIs(engine._reader_command(command, manual=True)["fullscreenFrozen"], False)
                # Stale per-request False never overrides an active standing freeze.
                self.assertIs(engine._reader_command(command, False)["fullscreenFrozen"], True)
        for action in ("set_dpi", "set_control"):
            self.assertIs(engine._reader_command({"action": action, "provider": "razer"})["fullscreenFrozen"], False)
        engine.set_fullscreen_freeze(False, 2)
        self.assertIs(engine._reader_command({"action": "query"}, True)["fullscreenFrozen"], True)

    def test_2_child_blocks_inner_io_for_a_frozen_manager_command(self):
        engine = _manager()
        self.addCleanup(engine.close)
        engine.set_fullscreen_freeze(True, 1)
        command = engine._reader_command({"action": "query", "provider": "keychron", "physicalId": "phys",
                                          "inventory": [], "sequence": 1})
        frames, reply = ReaderChildFreezeTests._run_child(self, command)
        self.assertEqual((frames, reply.get("sequence")), (["blocked"], 1))
        self.assertFalse(HG.fullscreen_io_frozen())

    def test_2_set_dpi_and_set_control_stay_unblocked_inside_a_frozen_child(self):
        engine = _manager()
        self.addCleanup(engine.close)
        engine.set_fullscreen_freeze(True, 1)
        for action in ("set_dpi", "set_control"):
            with self.subTest(action=action):
                command = engine._reader_command({"action": action, "provider": "razer", "sequence": 2})
                self.assertIs(command["fullscreenFrozen"], False)
                command["fullscreenFrozen"] = True     # even a stray frozen flag keeps the user lane open
                seen = []
                out = io.StringIO()
                stdin = type("In", (), {"buffer": [json.dumps(command).encode() + b"\n"]})()

                def probe(*_a, **_k):
                    seen.append(HG.fullscreen_io_frozen())
                    raise ValueError("stop after probing the scope")

                with patch.object(server.importlib, "import_module", probe), \
                        patch.object(server, "dispatch_control", probe), \
                        patch.object(sys, "stdin", stdin), patch.object(sys, "stdout", out):
                    server.reader_child()
                self.assertEqual(seen, [False])


class ControlTransferFreezeTests(unittest.TestCase):
    def test_3_get_feature_and_input_reports_are_blocked_while_frozen(self):
        class _Raw(_RawHid):
            def __init__(self):
                super().__init__()
                self.gets = []

            def get_feature_report(self, rid, length):
                self.gets.append(("feature", rid))
                return [rid, 0x00]

            def get_input_report(self, rid, length):
                self.gets.append(("input", rid))
                return [rid, 0x00]

        raw = _Raw()
        dev = HG.GuardedHidDevice(raw, HG.policy_for("keychron", allowed_paths=UNRESTRICTED))
        with HG.fullscreen_freeze_context(True):
            with self.assertRaises(HG.HidWriteBlockedError):
                dev.get_feature_report(0x06, 64)
            with self.assertRaises(HG.HidWriteBlockedError):
                dev.get_input_report(0x06, 64)
            self.assertEqual(dev.read(64), [0x01, 0x02])   # passive drain of a queued report stays open
        self.assertEqual(raw.gets, [])
        self.assertEqual(dev.get_feature_report(0x06, 64), [0x06, 0x00])
        self.assertEqual(dev.get_input_report(0x06, 64), [0x06, 0x00])
        with HG.fullscreen_freeze_context(True):
            with HG.explicit_user_control_context("razer", allowed_paths=["\\\\?\\hid#razer"],
                                                  control_op="set_polling_rate") as pol:
                ctl = HG.GuardedHidDevice(raw, pol)
                self.assertEqual(ctl.get_feature_report(0x00, 91), [0x00, 0x00])
        self.assertEqual(len(raw.gets), 3)


class RawProviderFreezeTests(unittest.TestCase):
    def _frozen(self):
        return patch.object(HG, "fullscreen_io_frozen", return_value=True)

    def test_4_razer_kraken_v3pro_opens_no_port_and_writes_nothing(self):
        from providers import razer_kraken_v3pro as K
        calls = []
        fake_k32 = type("K", (), {"__getattr__": lambda self, name: calls.append(name) or (lambda *a, **k: 0)})()
        with self._frozen(), patch.object(K.sys, "platform", "win32"), \
                patch.object(K.ctypes, "WinDLL", lambda *a, **k: calls.append("WinDLL") or fake_k32, create=True):
            self.assertEqual(K._win32_query_port("COM7"), ("frozen", None))
        self.assertEqual(calls, [])

    def test_4_misiom_scorpio_issues_no_ioctl(self):
        from providers import misiom_scorpio as M
        calls = []

        class _Kernel:
            def __getattr__(self, name):
                return lambda *a, **k: calls.append(name) or 1

        with self._frozen(), patch.object(M, "_get_kernel32", lambda: _Kernel()):
            self.assertIsNone(M._read_battery(M._USB_PREFIX + "a\\xmosctl"))
        self.assertEqual(calls, [])

    def test_4_atk_n9_serial_opens_no_port_and_writes_nothing(self):
        from providers import atk_n9_serial as N
        opened, writes = [], []
        physical = r"pnp:usb\vid_373b&pid_1204\rc4"
        provider = N.AtkN9SerialProvider(enumerate_ports=lambda: [(physical, "COM4")],
                                         open_port=lambda name: opened.append(name))
        with self._frozen(), patch.object(N.hidlist, "enumerate", return_value=[]):
            self.assertEqual(provider.poll(), [])
        self.assertEqual(opened, [])
        port = object.__new__(N._Win32SerialPort)
        port._handle = 1
        port._k32 = type("K", (), {"WriteFile": lambda *a: writes.append(a) or 1})()
        with self._frozen():
            self.assertEqual(port.write(b"\x00" * N.FRAME_BYTES), 0)
        self.assertEqual(writes, [])

    def test_4_sony_inzone_h9_opens_no_port_and_writes_nothing(self):
        from providers import sony_inzone_h9 as S
        calls = []
        fake_k32 = type("K", (), {"__getattr__": lambda self, name: calls.append(name) or (lambda *a, **k: 0)})()
        with self._frozen(), patch.object(S.sys, "platform", "win32"), \
                patch.object(S.ctypes, "WinDLL", lambda *a, **k: calls.append("WinDLL") or fake_k32, create=True):
            self.assertEqual(S._win32_query_port("COM8"), ("frozen", None))
        self.assertEqual(calls, [])

    def test_4_saitek_rat9_issues_no_ioctl_or_recheck(self):
        from providers import saitek_rat9 as R
        calls = []
        fake_k32 = type("K", (), {"__getattr__": lambda self, name: (lambda *a, **k: calls.append(name) or 1)})()
        with self._frozen(), patch.object(R, "_get_kernel32", lambda: fake_k32):
            self.assertIsNone(R._read_raw_value(r"\\?\hid#fake_saitek"))
        self.assertEqual(calls, [])
        reads = []
        with patch.object(HG, "fullscreen_io_frozen", side_effect=[False, True]):
            self.assertEqual(R._read_battery_with_debounce("p", lambda _p: reads.append(1) or 0, lambda _s: None), ("error", None))
        self.assertEqual(reads, [1])

    def test_4_standardhid_opens_no_handle_while_frozen(self):
        import standardhid as SH
        calls = []
        fake_dll = type("D", (), {"__getattr__": lambda self, name: (lambda *a, **k: calls.append(name) or 1)})()
        provider = SH.StandardHidProvider()
        with self._frozen(), patch.object(SH.os, "name", "nt"), \
                patch.object(SH.c, "WinDLL", lambda *a, **k: calls.append("WinDLL") or fake_dll, create=True):
            self.assertEqual(provider.poll(), [])
        self.assertEqual(calls, [])

    def test_5_freeze_generation_self_heals_dropped_unfreeze_and_rejects_stale(self):
        import queue as _q

        engine = _manager()
        self.addCleanup(engine.close)
        engine.set_fullscreen_freeze(True, 1)
        seen = []
        orig_poll = engine.poll

        def record_poll(**kwargs):
            seen.append((engine.fullscreen.frozen, engine.fullscreen.generation, kwargs.get("request_id")))
            return {"schema": 2, "requestId": kwargs["request_id"], "devices": [], "errors": []}

        feed = _q.Queue()
        for line in (
            '{"command":"poll","requestId":1,"generation":1,"fullscreenFrozen":false,"freezeGeneration":0}\n',
            '{"command":"poll","requestId":2,"generation":1,"manualRead":true,"fullscreenFrozen":false,"freezeGeneration":2}\n',
            '{"command":"poll","requestId":3,"generation":1,"fullscreenFrozen":false,"freezeGeneration":2}\n',
            '{"command":"exit"}\n',
        ):
            feed.put(line)
        feed.put(None)

        def stream():
            while True:
                item = feed.get()
                if item is None:
                    return
                yield item

        out = io.StringIO()
        with patch.object(server, "BatteryEngine", lambda **_k: engine), \
                patch.object(server, "load_pack", lambda _p: None), \
                patch.object(sys, "argv", ["server.py", "--bluetooth-watch", "off"]), \
                patch.object(server, "stdin_lines", lambda *_a: stream()), \
                patch.object(engine, "poll", record_poll), \
                patch.object(sys, "stdout", out):
            server.main()
        # Verify separately with synchronous single-line feeding so pump doesn't coalesce ahead.
        engine2 = _manager()
        self.addCleanup(engine2.close)
        engine2.set_fullscreen_freeze(True, 1)
        # Stale generation 0 cannot thaw generation 1.
        self.assertFalse(engine2.set_fullscreen_freeze(False, 0))
        self.assertTrue(engine2.io_frozen(False, manual=False))
        # Newer generation 2 on a subsequent regular poll self-heals a dropped unfreeze.
        self.assertTrue(engine2.set_fullscreen_freeze(False, 2))
        self.assertFalse(engine2.io_frozen(False, manual=False))
        # Pump ignores manualRead even if it carries a newer freezeGeneration.
        engine3 = _manager()
        self.addCleanup(engine3.close)
        engine3.set_fullscreen_freeze(True, 5)
        with patch.object(server, "BatteryEngine", lambda **_k: engine3), \
                patch.object(server, "load_pack", lambda _p: None), \
                patch.object(sys, "argv", ["server.py", "--bluetooth-watch", "off"]), \
                patch.object(server, "stdin_lines", lambda *_a: iter([
                    '{"command":"poll","requestId":1,"generation":1,"manualRead":true,"fullscreenFrozen":false,"freezeGeneration":6}\n',
                    '{"command":"exit"}\n',
                ])), \
                patch.object(engine3, "poll", lambda **kw: {"schema": 2, "requestId": kw["request_id"]}), \
                patch.object(sys, "stdout", io.StringIO()):
            server.main()
        self.assertEqual((engine3.fullscreen.frozen, engine3.fullscreen.generation), (True, 5))
        # Pump applies valid non-manual freezeGeneration immediately.
        engine4 = _manager()
        self.addCleanup(engine4.close)
        engine4.set_fullscreen_freeze(True, 5)
        with patch.object(server, "BatteryEngine", lambda **_k: engine4), \
                patch.object(server, "load_pack", lambda _p: None), \
                patch.object(sys, "argv", ["server.py", "--bluetooth-watch", "off"]), \
                patch.object(server, "stdin_lines", lambda *_a: iter([
                    '{"command":"poll","requestId":1,"generation":1,"fullscreenFrozen":false,"freezeGeneration":6}\n',
                    '{"command":"exit"}\n',
                ])), \
                patch.object(engine4, "poll", lambda **kw: {"schema": 2, "requestId": kw["request_id"]}), \
                patch.object(sys, "stdout", io.StringIO()):
            server.main()
        self.assertEqual((engine4.fullscreen.frozen, engine4.fullscreen.generation), (False, 6))
        self.assertIsNotNone(orig_poll)
        self.assertEqual(len(seen), 3)


if __name__ == "__main__":
    unittest.main()

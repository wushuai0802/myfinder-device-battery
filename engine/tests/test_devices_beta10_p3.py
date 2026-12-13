"""Unit tests for PR 3: Dareu #1420, EWEADN X98 Pro, MCHOSE V3, Flydigi, 8BitDo & declarative families."""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import families
import hid_guard
import known_ids
import server
from providers import dareu_headset, dareu_hs, eightbitdo, eweadn_x98_8k, flydigi, mchose


class DareuCommunityPackTests(unittest.TestCase):
    def test_dareu_hs_mouse_and_keyboard_parse_and_guard(self):
        # 260D:1131 mouse: 0A 12 04 07 80 00 00 00 5F 64 ... -> 95%
        reply_mouse = bytearray(65)
        reply_mouse[0] = 0x0A
        reply_mouse[1:10] = bytes([0x12, 0x04, 0x07, 0x80, 0x00, 0x00, 0x00, 0x5F, 0x64])
        self.assertEqual(dareu_hs.parse_reply(bytes(reply_mouse), 0x0A), (95, False, ""))

        # 260D:0037 keyboard: 00 12 04 07 80 00 00 00 55 64 ... -> 85%
        reply_kb = bytearray(65)
        reply_kb[0] = 0x00
        reply_kb[1:10] = bytes([0x12, 0x04, 0x07, 0x80, 0x00, 0x00, 0x00, 0x55, 0x64])
        self.assertEqual(dareu_hs.parse_reply(bytes(reply_kb), 0x00), (85, False, ""))

        # Forwarding status (nibble 1) must not be accepted as final reading
        forwarding = bytearray(reply_mouse)
        forwarding[1] = 0x11
        self.assertIsNone(dareu_hs.parse_reply(bytes(forwarding), 0x0A))

        # hid_guard allows exact GET_BAT_STATUS feature frames (dongle slot 0x10 and wired slot 0x00)
        # and blocks write() or undocumented slot/command combinations (#2417)
        policy = hid_guard.policy_for("dareu_hs", allowed_paths=hid_guard.UNRESTRICTED_PATHS)
        self.assertIsNone(policy.feature_validator(dareu_hs.make_request(0x0A, 0x10)))
        self.assertIsNone(policy.feature_validator(dareu_hs.make_request(0x0A, 0x00)))
        self.assertIsNone(policy.feature_validator(dareu_hs.make_request(0x00, 0x10)))
        self.assertIsNotNone(policy.feature_validator(dareu_hs.make_request(0x00, 0x00)))
        self.assertIsNotNone(policy.feature_validator(bytes([0x0A, 0x20, 0x03, 0x07, 0x80]) + bytes(60)))
        self.assertIsNotNone(policy.feature_validator(bytes([0x0A, 0x10, 0x03, 0x07, 0x01]) + bytes(60)))
        self.assertIsNotNone(policy.write_validator(b"\x0a\x10\x03\x07\x80"))

    def test_dareu_hs_wired_1148_passes_hid_guard_and_aborts_on_blocked_write(self):
        path = rb"\\?\hid#vid_260d&pid_1148&mi_01&col09#wired01"
        info = {
            "vendor_id": 0x260D,
            "product_id": 0x1148,
            "interface_number": 1,
            "usage_page": 0x000C,
            "usage": 0x0001,
            "path": path,
            "physical_id": r"pnp:usb\vid_260d&pid_1148\wired01",
            "feature_report_length": 65,
            "feature_report_sizes": {"10": 65},
        }
        reply = bytearray(65)
        reply[0] = 0x0A
        reply[1:10] = bytes([0x02, 0x04, 0x07, 0x80, 0x00, 0x00, 0x00, 0x55, 0x64])

        class _RawDev:
            def __init__(self):
                self.sent = []
                self.closed = False

            def open_path(self, _p):
                pass

            def send_feature_report(self, data):
                self.sent.append(bytes(data))
                return len(data)

            def get_feature_report(self, _rid, _size):
                return list(reply)

            def close(self):
                self.closed = True

        raw_dev = _RawDev()
        guarded = hid_guard.GuardedHidDevice(
            raw_dev,
            hid_guard.policy_for("dareu_hs", allowed_paths=(path,)),
        )
        prov = dareu_hs.DareuHsProvider()
        with patch("battery_hid.hidlist.enumerate", return_value=[info]), \
             patch("battery_hid.hid.device", return_value=guarded), \
             patch.object(dareu_hs.time, "sleep"):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].kind), ("Dareu A980 Pro", 85, "mouse"))
        self.assertEqual(raw_dev.sent, [dareu_hs.make_request(0x0A, 0x00)])
        self.assertTrue(raw_dev.closed)

        # If hid_guard blocks a feature request, _query must fail fast instead of retrying 20 times
        class _BlockedDev:
            def __init__(self):
                self.calls = 0

            def send_feature_report(self, _data):
                self.calls += 1
                raise hid_guard.HidWriteBlockedError("blocked")

        blocked = _BlockedDev()
        prov2 = dareu_hs.DareuHsProvider()
        self.assertIsNone(prov2._query(blocked, info))
        self.assertEqual(blocked.calls, 1)
        self.assertIn("feature request blocked by hid_guard", prov2.diagnostics())

    def test_dareu_headset_passive_parse_and_zero_write_policy(self):
        # 02 12 01 00 41 -> 65%
        self.assertEqual(dareu_headset.parse_battery(bytes([0x02, 0x12, 0x01, 0x00, 0x41]) + bytes(59)), 65)
        # Heartbeat 02 10 01 00 01 -> ignored
        self.assertIsNone(dareu_headset.parse_battery(bytes([0x02, 0x10, 0x01, 0x00, 0x01]) + bytes(59)))
        self.assertIn("dareu_headset", hid_guard.PASSIVE_READ_ONLY_PROVIDERS)
        self.assertIn("dareu_headset", server.IDLE_BACKOFF_EXEMPT)
        self.assertIn("dareu_headset", server.NO_CHARGING_EVIDENCE)
        self.assertIn("dareu_hs", server.NO_CHARGING_EVIDENCE)


class EweadnX98ProTests(unittest.TestCase):
    def test_w8k_framing_ack_clears_length_bits_and_guard(self):
        body = eweadn_x98_8k.make_body()
        self.assertEqual(len(body), 64)
        self.assertEqual((body[0], body[1], body[4]), (0x09, 0x87, 0x01))
        frames = eweadn_x98_8k.w8k_split(body, start_sync=0)
        self.assertEqual(len(frames), 5)

        policy = hid_guard.policy_for("eweadn_x98_8k", allowed_paths=hid_guard.UNRESTRICTED_PATHS)
        for _sync, _cur, pkt in frames:
            self.assertEqual(len(pkt), 20)
            self.assertIsNone(policy.write_validator(pkt))

        # Build a valid reply body (level=64%, charging=True) and split into 0x66 chunks
        rep_body = bytearray(63)
        rep_body[0] = 0x87
        rep_body[3] = 0x01
        rep_body[5] = 0x02
        rep_body[6] = 64
        rep_body[7] = 0x10
        self.assertEqual(eweadn_x98_8k.parse_body(bytes(rep_body)), (64, True))
        # Direct single-report reply
        direct = bytes([0x09, 0x87, 0x00, 0x00, 0x01, 0x00, 0x02, 99, 0x00]) + bytes(11)
        self.assertEqual(eweadn_x98_8k.parse_direct(direct), (99, False))

        # ACK clears length bits and preserves only sync bit7 (PR #2200) and passes hid_guard
        hdr4 = bytes([0x66, 0x05, 0x01, 0x0E])
        ack = eweadn_x98_8k.w8k_ack(hdr4)
        self.assertEqual(ack[4], 0x00)
        self.assertIsNone(policy.write_validator(ack))
        hdr4_sync = bytes([0x66, 0x05, 0x01, 0x8E])
        ack_sync = eweadn_x98_8k.w8k_ack(hdr4_sync)
        self.assertEqual(ack_sync[4], 0x80)
        self.assertIsNone(policy.write_validator(ack_sync))
        # Non-battery write or feature write is blocked
        self.assertIsNotNone(policy.write_validator(bytes([0x09, 0x66, 0x01, 0x01, 0x02, 0xAA, 0xBB]) + bytes(13)))
        self.assertIsNotNone(policy.feature_validator(b"\x09" + bytes(19)))

    def test_x98_poll_resident_handle_and_rejects_64b_wired(self):
        wired_64b = {
            "vendor_id": 0x372E, "product_id": 0x10B0, "usage_page": 0xFF60, "usage": 0x0061,
            "path": rb"\\?\hid#vid_372e&pid_10b0&mi_02#wired",
            "physical_id": r"pnp:usb\vid_372e&pid_10b0\wired01",
            "input_report_length": 64, "output_report_length": 64,
            "input_report_sizes": {"9": 64}, "output_report_sizes": {"9": 64},
        }
        self.assertFalse(eweadn_x98_8k.reports_proven(wired_64b))
        with patch.object(eweadn_x98_8k.hidlist, "enumerate", return_value=[wired_64b]), \
                patch.object(eweadn_x98_8k.hid_guard, "open_device") as opened:
            provider = eweadn_x98_8k.EweadnX98Provider()
            self.assertEqual(provider.poll(), [])
            opened.assert_not_called()
            self.assertIn("跳过有线 64B 接口（仅支持 2.4G 20B Report 09）", provider.diagnostics())

        row = {
            "vendor_id": 0x372E, "product_id": 0x106C, "usage_page": 0xFF60, "usage": 0x0061,
            "path": rb"\\?\hid#vid_372e&pid_106c&mi_02#rx01",
            "physical_id": r"pnp:usb\vid_372e&pid_106c\rx01",
            "input_report_length": 20, "output_report_length": 20,
            "input_report_sizes": {"9": 20}, "output_report_sizes": {"9": 20},
        }
        rep_body = bytearray(63)
        rep_body[0] = 0x87
        rep_body[3] = 0x01
        rep_body[5] = 0x02
        rep_body[6] = 51
        rep_body[7] = 0x00
        reply_frames = [pkt for _, _, pkt in eweadn_x98_8k.w8k_split(bytes(rep_body), 0)]

        class _FakeDev:
            def __init__(self):
                self.opens = 0
                self.writes = []
                self.queue = [b""] + list(reply_frames)

            def open_path(self, _p):
                self.opens += 1

            def write(self, data):
                self.writes.append(bytes(data))
                return len(data)

            def read(self, _n, _timeout):
                return self.queue.pop(0) if self.queue else b""

            def close(self):
                pass

        fake = _FakeDev()
        prov = eweadn_x98_8k.EweadnX98Provider()
        with patch.object(eweadn_x98_8k.hidlist, "enumerate", return_value=[row]), \
             patch.object(eweadn_x98_8k.hid_guard, "open_device", return_value=fake), \
             patch.object(eweadn_x98_8k.time, "sleep"):
            statuses = prov.poll()
            self.assertEqual(len(statuses), 1)
            self.assertEqual((statuses[0].level, statuses[0].charging, statuses[0].charging_known), (51, False, True))
            # Second poll reuses resident handle (opens stays 1) and keeps cached reading on sleep
            statuses2 = prov.poll()
            self.assertEqual(fake.opens, 1)
            self.assertEqual((statuses2[0].level, statuses2[0].cached, statuses2[0].online), (51, True, False))
        prov.close()

    def test_es98_10d5_polls_ff60_20b_and_ignores_sibling_collections(self):
        # #2473: 372E:10D5 ("2.4G Wireless Receiver", Beiying Tech) exposes MI_01 FF02:0002 (17B),
        # MI_02 Col01 FF60:0061 (i/o:09=20B), and MI_02 Col02 FF05:0002 (f:0C=20B).
        phys = r"pnp:usb\vid_372e&pid_10d5\es98_01"
        ff02 = {
            "vendor_id": 0x372E, "product_id": 0x10D5, "usage_page": 0xFF02, "usage": 0x0002,
            "path": rb"\\?\hid#vid_372e&pid_10d5&mi_01&col05#es98",
            "physical_id": phys,
            "input_report_length": 17, "output_report_length": 17,
            "input_report_sizes": {"8": 17}, "output_report_sizes": {"8": 17},
        }
        ff05 = {
            "vendor_id": 0x372E, "product_id": 0x10D5, "usage_page": 0xFF05, "usage": 0x0002,
            "path": rb"\\?\hid#vid_372e&pid_10d5&mi_02&col02#es98",
            "physical_id": phys,
            "feature_report_length": 20, "feature_report_sizes": {"12": 20},
        }
        ff60 = {
            "vendor_id": 0x372E, "product_id": 0x10D5, "usage_page": 0xFF60, "usage": 0x0061,
            "path": rb"\\?\hid#vid_372e&pid_10d5&mi_02&col01#es98",
            "physical_id": phys,
            "input_report_length": 20, "output_report_length": 20,
            "input_report_sizes": {"9": 20}, "output_report_sizes": {"9": 20},
        }
        self.assertFalse(eweadn_x98_8k.matches_collection(ff02))
        self.assertFalse(eweadn_x98_8k.matches_collection(ff05))
        self.assertTrue(eweadn_x98_8k.matches_collection(ff60))
        self.assertTrue(eweadn_x98_8k.reports_proven(ff60))

        direct_reply = bytes([0x09, 0x87, 0x00, 0x00, 0x01, 0x00, 0x02, 73, 0x10]) + bytes(11)

        class _FakeDev:
            def __init__(self):
                self.opened = []
                self.writes = []
                self.queue = [b"", direct_reply]

            def open_path(self, p):
                self.opened.append(p)

            def write(self, data):
                self.writes.append(bytes(data))
                return len(data)

            def read(self, _n, _timeout):
                return self.queue.pop(0) if self.queue else b""

            def close(self):
                pass

        fake = _FakeDev()
        prov = eweadn_x98_8k.EweadnX98Provider()
        try:
            with patch.object(eweadn_x98_8k.hidlist, "enumerate", return_value=[ff02, ff05, ff60]), \
                 patch.object(eweadn_x98_8k.hid_guard, "open_device", return_value=fake), \
                 patch.object(eweadn_x98_8k.time, "sleep"):
                statuses = prov.poll()
            self.assertEqual(len(statuses), 1)
            self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].charging, statuses[0].kind),
                             ("EWEADN ES98", 73, True, "keyboard"))
            self.assertEqual(fake.opened, [ff60["path"]])
            self.assertEqual(len(fake.writes), 5)
        finally:
            prov.close()

        idx = {(d["vendorId"], d["productId"]): d["provider"] for d in known_ids.build_index()["devices"]}
        self.assertEqual(idx[(0x372E, 0x10D5)], "eweadn_x98_8k")


class OssHarvestTests(unittest.TestCase):
    def test_mchose_v3_extended_pids_include_k5_ultra_4038(self):
        self.assertIn(0x4038, mchose.V3_PIDS)
        self.assertEqual(mchose.V3_PIDS[0x4038], "MCHOSE K5 Ultra")
        for pid in (0x101C, 0x4026, 0x4038, 0x4041):
            self.assertIn(pid, mchose.V3_PIDS)

    def test_flydigi_vader_and_apex6_parse_and_guard(self):
        self.assertIn(0x2401, flydigi.PIDS)
        self.assertIn(0x2502, flydigi.PIDS)
        # Vader 4/5 Pro: status=0 battery, tier=4 -> 80%
        vader_frame = bytes([0x5A, 0xA5, 0x01, 0, 0, 0, 0, 0, 0, 0, 0, 0x04]) + bytes(20)
        self.assertEqual(flydigi.parse_vader_reply(vader_frame, 0x2401), (80, False, "about 80%"))
        # APEX 6: status=1 charging, tier=7 -> 70%, charging=True
        apex6_frame = bytes([0x04, 0x5A, 0xA5, 0x01, 0, 0, 0, 0, 0, 0, 0, 0, 0x17]) + bytes(19)
        self.assertEqual(flydigi.parse_vader_reply(apex6_frame, 0x2502), (70, True, "about 70%"))
        # Full sentinel (status=2) -> 100%, charging=False
        full_frame = bytes([0x5A, 0xA5, 0x01, 0, 0, 0, 0, 0, 0, 0, 0, 0x20]) + bytes(20)
        self.assertEqual(flydigi.parse_vader_reply(full_frame, 0x2401), (100, False, ""))

        policy = hid_guard.policy_for("flydigi", allowed_paths=hid_guard.UNRESTRICTED_PATHS)
        req1, req2 = flydigi.make_unnumbered_requests(33)
        self.assertIsNone(policy.write_validator(bytes(flydigi.make_request())))
        self.assertIsNone(policy.write_validator(req1))
        self.assertIsNone(policy.write_validator(req2))
        # Must block ACQUIRE / SET_STATUS commands
        self.assertIsNotNone(policy.write_validator(bytes([0x00, 0x5A, 0xA5, 0x01, 0x02, 0x05]) + bytes(27)))

    def test_eightbitdo_dinput_passive_and_dongle_identity_gate(self):
        self.assertIn("eightbitdo", server.GAMEPAD_PROVIDERS)
        # D-Input passive: report 0x01, byte 14 = 0x80 | 62 -> 62% charging
        d_frame = bytes([0x01]) + bytes(13) + bytes([0x80 | 62]) + bytes(19)
        self.assertEqual(eightbitdo.parse_dinput_battery(d_frame), (62, True))
        # 100% with bit 7 -> charging False (full)
        d_full = bytes([0x03]) + bytes(13) + bytes([0x80 | 100]) + bytes(19)
        self.assertEqual(eightbitdo.parse_dinput_battery(d_full), (100, False))

        # X-Input dongle 310B: device type reply 0x6013 LE at bytes 22..23
        type_frame = bytearray(32)
        type_frame[0:6] = bytes([0x02, 0x04, 0x00, 0x00, 0x00, 0x01])
        type_frame[22] = 0x13
        type_frame[23] = 0x60
        self.assertEqual(eightbitdo.parse_device_type(bytes(type_frame)), 0x6013)

        # Battery reply: 02 04 .. .. 21 01, byte 18 = 0x80 | 84 -> 84% charging
        bat_frame = bytearray(32)
        bat_frame[0:6] = bytes([0x02, 0x04, 0x00, 0x00, 0x21, 0x01])
        bat_frame[18] = 0x80 | 84
        self.assertEqual(eightbitdo.parse_ultimate2_battery(bytes(bat_frame)), (84, True))

        # Non-Ultimate-2 310B (e.g. Pro 3 0x6009) must NOT send battery query!
        pro3_frame = bytearray(type_frame)
        pro3_frame[22] = 0x09
        pro3_frame[23] = 0x60
        row = {
            "vendor_id": 0x2DC8, "product_id": 0x310B, "usage_page": 0xFF7A, "usage": 0x0001,
            "path": rb"\\?\hid#vid_2dc8&pid_310b#pad",
            "physical_id": r"pnp:usb\vid_2dc8&pid_310b\pad01",
            "input_report_length": 32, "output_report_length": 32,
            "input_report_sizes": {"2": 32}, "output_report_sizes": {"129": 32},
        }

        class _Fake8BitDo:
            def __init__(self):
                self.writes = []
                self.replies = [bytes(pro3_frame)]

            def open_path(self, _p):
                pass

            def write(self, data):
                self.writes.append(bytes(data))
                return len(data)

            def read(self, _n, _t):
                return self.replies.pop(0) if self.replies else b""

            def close(self):
                pass

        fake = _Fake8BitDo()
        with patch.object(eightbitdo.hidlist, "enumerate", return_value=[row]), \
             patch.object(eightbitdo.hid_guard, "open_device", return_value=fake):
            self.assertEqual(eightbitdo.EightBitDoProvider().poll(), [])
        self.assertEqual(len(fake.writes), 1)
        self.assertTrue(fake.writes[0].startswith(eightbitdo.DEVICE_TYPE_PREFIX))

        policy = hid_guard.policy_for("eightbitdo", allowed_paths=hid_guard.UNRESTRICTED_PATHS)
        self.assertIsNone(policy.write_validator(eightbitdo.make_device_type_request(32)))
        self.assertIsNone(policy.write_validator(eightbitdo.make_battery_request(32)))
        self.assertIsNotNone(policy.write_validator(bytes([0x81, 0x04, 0x99, 0x01]) + bytes(28)))

    def test_new_declarative_families_and_known_ids_clean(self):
        by_id = families.builtin_families()
        self.assertIn("ajazz_aj200", by_id)
        self.assertIn("keychron_nape_pro_wired", by_id)
        self.assertGreaterEqual(len(by_id["ajazz_aj200"].devices), 37)
        self.assertEqual(
            families.listed_fallback_directions(0x363C, 0xED1C, 0xFFA0, 0x0002),
            ("input", "output"),
        )
        self.assertEqual(
            families.listed_fallback_directions(0x3434, 0x0440, 0xFF60, 0x0061),
            ("input", "output"),
        )
        index = known_ids.build_index()
        self.assertTrue(
            set(index["unparsed"]).issubset({"bluetooth", "xinput", "airpods_ble", "phone_link"}),
            index["unparsed"],
        )


class TopologyStallBreakerTests(unittest.TestCase):
    def setUp(self):
        import topology
        self.topology = topology
        topology.clear_stalled_devices()
        self.addCleanup(topology.clear_stalled_devices)

    def test_bounded_probe_times_out_and_releases_abandoned_handle(self):
        import threading
        gate = threading.Event()
        released = []

        def slow_probe():
            gate.wait(timeout=2.0)
            return ("fake-handle", True)

        completed, val, err = self.topology._run_bounded_probe(
            slow_probe, timeout_s=0.05, on_abandon=released.append
        )
        self.assertFalse(completed)
        self.assertIsNone(val)
        self.assertIsNone(err)
        # Once blocked OS call eventually returns, on_abandon frees the handle.
        gate.set()
        for t in list(self.topology._stalled_threads):
            t.join(timeout=1.0)
        self.assertEqual(released, [("fake-handle", True)])

    def test_stalled_device_quarantine_roundtrip_and_unplug_clear(self):
        self.topology.mark_stalled_devices(["36B0:3002"], now=100.0, cooldown=300.0)
        self.assertEqual(self.topology.stalled_device_ids(now=200.0), ["36B0:3002"])
        self.assertEqual(self.topology.stalled_device_ids(now=401.0), [])

        # Manager carries stalledDevices across topology calls and clears on unplug.
        seen_cmds = []

        class _FakeChild:
            def __init__(self):
                self.pending = None

            def start(self, cmd, _budget):
                self.pending = cmd

            def result(self):
                if self.pending is None:
                    return None
                cmd, self.pending = self.pending, None
                seen_cmds.append(cmd)
                if cmd["action"] == "topology":
                    return {"inventory": [], "stalledDevices": ["36B0:3002"] if not cmd.get("stalledSkip") else ["36B0:3002"]}
                return {"statuses": [], "checkedAtUtc": server.utcnow(), "candidateCount": 0}

            def close(self):
                self.pending = None

        paths = [r"\\?\hid#vid_36b0&pid_3002&mi_00#1"]
        engine = server.BatteryEngine(process_factory=_FakeChild)
        engine.providers = []
        engine._hidlist = type("H", (), {"interface_paths": staticmethod(lambda: frozenset(paths))})()
        self.addCleanup(engine.close)

        engine.poll()
        self.assertIn("36B0:3002", engine._stalled_topology)
        engine.poll(force=True)
        topo_cmds = [c for c in seen_cmds if c["action"] == "topology"]
        self.assertEqual(topo_cmds[-1].get("stalledSkip"), ["36B0:3002"])

        # Unplugging 36B0:3002 clears its cooldown so replugging probes fresh.
        paths.clear()
        engine.poll(force=True)
        self.assertNotIn("36B0:3002", engine._stalled_topology)

    def test_pool_saturation_raises_instead_of_blacklisting_healthy_device(self):
        class _AliveStub:
            def is_alive(self):
                return True

        orig = list(self.topology._stalled_threads)
        try:
            self.topology._stalled_threads[:] = [_AliveStub() for _ in range(self.topology._MAX_INFLIGHT_STALL_THREADS)]
            with self.assertRaises(OSError):
                self.topology._run_bounded_probe(lambda: ("ok", False), timeout_s=0.05)
        finally:
            self.topology._stalled_threads[:] = orig

    def test_open_caps_path_quarantine_isolates_exact_path_without_blocking_sibling_mi(self):
        mi0 = r"\\?\HID#VID_36B0&PID_3002&MI_00#7&11111111&0&0000"
        mi1 = r"\\?\HID#VID_36B0&PID_3002&MI_01#7&11111111&0&0000"
        self.topology.mark_stalled_paths([mi0], now=10.0, cooldown=300.0)
        self.assertEqual(self.topology.stalled_device_ids(now=20.0), ["path:" + mi0.lower()])
        self.assertIn(mi0.lower(), self.topology._active_stalled_paths(now=20.0))
        self.assertNotIn(mi1.lower(), self.topology._active_stalled_paths(now=20.0))
        # String-stall pair does NOT put MI_01 into path quarantine:
        self.topology.mark_stalled_devices(["36B0:3002"], now=10.0, cooldown=300.0)
        self.assertIn((0x36B0, 0x3002), self.topology._active_stalled_pairs(now=20.0))
        self.assertNotIn(mi1.lower(), self.topology._active_stalled_paths(now=20.0))
        # Unplugging MI_00 while MI_01 remains drops only MI_00 path quarantine:
        self.topology.prune_absent_stalled([mi1])
        self.assertEqual(self.topology._active_stalled_paths(now=20.0), set())
        self.assertIn((0x36B0, 0x3002), self.topology._active_stalled_pairs(now=20.0))
        self.topology.prune_absent_stalled([])
        self.assertEqual(self.topology._active_stalled_pairs(now=20.0), set())


if __name__ == "__main__":
    unittest.main()

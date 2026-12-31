"""Offline regression tests for Evolution Wave A1 (evo-20261205-a1).

Covers:
1. engine/rate_gate.py (ReceiverRateGate): startup vs hot-plug 15s settle,
   60s min interval reusing cached measurement timestamp, 120s->240s->300s
   failure backoff, 1st-failure asleep -> 2nd-failure offline, >150s absent reset.
2. BarracudaXProvider (1532:0550), BarracudaProvider (1532:0552), and
   HyperXStingerCoreProvider rate gating (zero extra HID opens inside cooldown).
3. engine/hid_guard.py Tier 0/1/2: WriteTier, validate_dpi_value, and
   explicit_user_control_context physical isolation from background poll.
4. Backlog protocols:
   - fa6x_passive 1D57:FA65 2-frame spike guard + model 0x73 (IN10R MAX)
   - weikav_nut75 0C45:FEF9 "2.4G Dongle" 33B 3-frame Sonix & 65B AA 10 38 fallback
     coexisting with NUT75 2.4G and JZ990 Pro
   - eweadn_x98_8k 372E:106C passive FE 05 push + strict isolation from FF05:0002 (#1749)
"""
from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest.mock import MagicMock, patch

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import _hidstub  # noqa: F401, E402
import hid_guard as HG  # noqa: E402
from providers import barracuda as BP  # noqa: E402
from providers import barracuda_x as BX  # noqa: E402
from providers import eweadn_x98_8k as X98  # noqa: E402
from providers import fa6x_passive as FA6X  # noqa: E402
from providers import hyperx_stinger_core as HX  # noqa: E402
from providers import weikav_nut75 as NUT75  # noqa: E402
from providers.base import DeviceStatus  # noqa: E402
from rate_gate import ReceiverRateGate  # noqa: E402
from test_barracuda_x import collection as bx_coll, customer_reply, remote_ack, ys_report  # noqa: E402
from test_fa6x_passive import descriptor as fa6x_desc, fixture as fa6x_fixture  # noqa: E402
from test_hid_guard import FakeRawHid  # noqa: E402
from test_hyperx_stinger_core import batt_reply, conn_reply, entry as hx_entry, fixture as hx_fixture  # noqa: E402


class ReceiverRateGateTests(unittest.TestCase):
    def _good(self, level=80):
        return DeviceStatus(
            key="test:rx", name="Test Headset", level=level, charging=False,
            online=True, source="barracuda_x", kind="headset",
            measured_at_utc="2026-12-05T10:00:00.000Z",
        )

    def _off(self):
        return DeviceStatus(
            key="test:rx", name="Test Headset", level=None, charging=False,
            online=False, source="barracuda_x", kind="headset",
            connection_known=True, level_unavailable=True,
        )

    def test_startup_query_60s_gap_and_cached_measurement_timestamp(self):
        now = [100.0]
        gate = ReceiverRateGate(clock=lambda: now[0])
        calls = []

        def query():
            calls.append(now[0])
            return self._good(76)

        first = gate.run("rx-1", query, off=self._off())
        self.assertEqual(len(calls), 1)
        self.assertEqual((first.level, first.online, first.cached), (76, True, False))
        orig_ts = first.measured_at_utc

        # Inside 60s min interval: zero hardware queries, original timestamp preserved.
        now[0] = 130.0
        cached = gate.run("rx-1", query, off=self._off())
        self.assertEqual(len(calls), 1)
        self.assertEqual((cached.level, cached.online, cached.cached, cached.measured_at_utc),
                         (76, True, True, orig_ts))

        # At +60s: allowed to query again.
        now[0] = 160.0
        second = gate.run("rx-1", query, off=self._off())
        self.assertEqual(len(calls), 2)
        self.assertFalse(second.cached)

    def test_hotplug_15s_settle_after_startup_window(self):
        now = [100.0]
        gate = ReceiverRateGate(clock=lambda: now[0])
        # Initial poll establishes startup t=100
        self.assertEqual(gate.should_query("startup-rx"), (True, None))
        gate.record_result("startup-rx", self._good(90))

        # New receiver plugged in at t=140 (>30s after startup): must settle for 15s
        now[0] = 140.0
        self.assertEqual(gate.should_query("hotplug-rx"), (False, None))
        now[0] = 154.0
        self.assertEqual(gate.should_query("hotplug-rx"), (False, None))
        now[0] = 155.0
        self.assertEqual(gate.should_query("hotplug-rx"), (True, None))

    def test_failure_backoff_120s_240s_300s_asleep_then_offline_and_absent_reset(self):
        now = [100.0]
        gate = ReceiverRateGate(clock=lambda: now[0])
        off = self._off()

        # Good reading at t=100
        self.assertEqual(gate.should_query("rx")[0], True)
        gate.record_result("rx", self._good(65), off=off)

        # 1st failure at t=160 -> asleep retaining level 65, backoff 120s (until t=280)
        now[0] = 160.0
        self.assertEqual(gate.should_query("rx")[0], True)
        fail1 = gate.record_result("rx", None, off=off)
        self.assertEqual((fail1.level, fail1.online, fail1.cached, fail1.wake_on_input),
                         (65, False, True, True))

        now[0] = 279.0
        allowed, held = gate.should_query("rx")
        self.assertFalse(allowed)
        self.assertEqual(held.level, 65)

        # 2nd failure at t=280 -> offline, backoff 240s (until t=520)
        now[0] = 280.0
        self.assertEqual(gate.should_query("rx")[0], True)
        fail2 = gate.record_result("rx", None, off=off)
        self.assertEqual((fail2.level, fail2.online, fail2.level_unavailable), (None, False, True))

        now[0] = 400.0  # Keep seen fresh (<150s gap), still held under 240s backoff
        self.assertFalse(gate.should_query("rx")[0])
        now[0] = 519.0
        self.assertFalse(gate.should_query("rx")[0])

        # 3rd failure at t=520 -> backoff capped at 300s (until t=820)
        now[0] = 520.0
        self.assertEqual(gate.should_query("rx")[0], True)
        gate.record_result("rx", None, off=off)
        now[0] = 650.0  # Refresh seen within 150s
        self.assertFalse(gate.should_query("rx")[0])
        now[0] = 790.0  # Refresh seen within 150s
        self.assertFalse(gate.should_query("rx")[0])
        now[0] = 820.0
        self.assertTrue(gate.should_query("rx")[0])

        # Unplugged / unseen > 150s resets slot immediately
        gate.record_result("rx", None, off=off)
        now[0] = 975.0
        self.assertEqual(gate.should_query("rx"), (True, None))
        gate.release_in_flight("rx")

    def test_concurrent_same_key_only_allows_one_in_flight_query(self):
        import threading

        gate = ReceiverRateGate(clock=lambda: 100.0)
        entered = threading.Event()
        release = threading.Event()
        calls = []

        def slow_query():
            calls.append(1)
            entered.set()
            release.wait(timeout=2.0)
            return self._good(88)

        out = [None, None]
        t1 = threading.Thread(target=lambda: out.__setitem__(0, gate.run("rx-conc", slow_query)))
        t1.start()
        self.assertTrue(entered.wait(timeout=2.0))
        # Second concurrent caller must NOT execute query_fn while t1 is in_flight
        out[1] = gate.run("rx-conc", lambda: (calls.append(2), self._good(50))[1])
        release.set()
        t1.join(timeout=2.0)
        self.assertEqual(calls, [1])
        self.assertEqual(out[0].level, 88)
        self.assertIsNone(out[1])

    def test_in_flight_slot_not_reset_after_gone_reset_and_base_exception_releases(self):
        now = [100.0]
        gate = ReceiverRateGate(clock=lambda: now[0])
        self.assertEqual(gate.should_query("slow-rx"), (True, None))
        # Advance past gone_reset (150s) while query is still in_flight: must NOT allow concurrent query!
        now[0] = 300.0
        self.assertEqual(gate.should_query("slow-rx"), (False, None))
        gate.record_result("slow-rx", self._good(77))

        # BaseException in query_fn must still release in_flight
        now[0] = 500.0
        gate.should_query("interrupt-rx")  # hot-plug settle starts at t=500
        now[0] = 515.0
        with self.assertRaises(KeyboardInterrupt):
            gate.run("interrupt-rx", lambda: (_ for _ in ()).throw(KeyboardInterrupt()))
        self.assertEqual(gate.should_query("interrupt-rx"), (True, None))
        gate.release_in_flight("interrupt-rx")

    def test_clock_rollback_and_stale_slot_pruning_bound_cache(self):
        now = [1000.0]
        gate = ReceiverRateGate(clock=lambda: now[0])
        self.assertEqual(gate.should_query("rx-rb"), (True, None))
        gate.record_result("rx-rb", self._good(85))
        # Clock steps backward by 500s: receiver must not stay locked out for 560s
        now[0] = 500.0
        self.assertEqual(gate.should_query("rx-rb"), (True, None))
        gate.record_result("rx-rb", self._good(84))

        # Stale absent slots are pruned on new keys, and cache never exceeds MAX_SLOTS
        now[0] = 1000.0
        for i in range(300):
            key = f"ephemeral-{i}"
            gate.should_query(key)
            gate.record_result(key, self._good(50))
        self.assertLessEqual(len(gate._slots), 256)
        now[0] = 1500.0
        gate.should_query("fresh-after-prune")
        gate.release_in_flight("fresh-after-prune")
        self.assertEqual(list(gate._slots.keys()), ["fresh-after-prune"])


class ProviderRateGateIntegrationTests(unittest.TestCase):
    def test_barracuda_x_second_poll_within_60s_makes_zero_hid_writes(self):
        now = [500.0]
        gate = ReceiverRateGate(clock=lambda: now[0])
        dev = MagicMock()
        dev.write.return_value = 64
        dev.get_input_report.return_value = [0x02, ord("O")] + [0] * 62
        dev.read.side_effect = [
            ys_report(remote_ack(1, 0)),
            ys_report(customer_reply(BX.CMD_BATTERY, 72)),
            ys_report(customer_reply(BX.CMD_CABLE, 0)),
            ys_report(remote_ack(4, 0)),
        ]
        provider = BX.BarracudaXProvider(rate_gate=gate)
        with patch.object(BX.hidlist, "enumerate", return_value=[bx_coll()]), \
                patch.object(BX.hid, "device", return_value=dev) as factory, \
                patch.object(BX.time, "sleep"):
            first = provider.poll()
            self.assertEqual((len(first), first[0].level, first[0].cached), (1, 72, False))
            self.assertEqual(factory.call_count, 1)

            now[0] = 520.0
            second = provider.poll()
            self.assertEqual((len(second), second[0].level, second[0].cached), (1, 72, True))
            self.assertEqual(factory.call_count, 1)  # Zero extra HID opens!

    def test_barracuda_0552_rate_gated_within_60s(self):
        now = [200.0]
        gate = ReceiverRateGate(clock=lambda: now[0])
        provider = BP.BarracudaProvider(rate_gate=gate)
        inv = [{
            "vendor_id": BP.VID,
            "product_id": 0x0552,
            "usage_page": 0xFF00,
            "usage": 0x0000,
            "path": b"\\\\?\\hid#vid_1532&pid_0552#mock",
            "physical_id": r"pnp:usb\vid_1532&pid_0552\0001",
        }]
        with patch("providers.hidlist.enumerate", return_value=inv), \
                patch.object(BP, "read_battery", return_value=("ok", 83, False)) as reader:
            first = provider.poll()
            self.assertEqual((len(first), first[0].level, first[0].cached), (1, 83, False))
            self.assertEqual(reader.call_count, 1)
            now[0] = 230.0
            second = provider.poll()
            self.assertEqual((len(second), second[0].level, second[0].cached), (1, 83, True))
            self.assertEqual(reader.call_count, 1)

    def test_hyperx_stinger_core_rate_gated_within_60s(self):
        now = [300.0]
        gate = ReceiverRateGate(clock=lambda: now[0])
        provider = HX.HyperXStingerCoreProvider(rate_gate=gate)
        replies = [conn_reply(True), batt_reply(0x03, 3785, hp_header=True)]
        with hx_fixture(replies, [hx_entry()]) as bus:
            first = provider.poll()
            self.assertEqual((len(first), first[0].level, first[0].cached), (1, 50, False))
            self.assertEqual(len(bus.opened), 1)
            now[0] = 325.0
            second = provider.poll()
            self.assertEqual((len(second), second[0].level, second[0].cached), (1, 50, True))
            self.assertEqual(len(bus.opened), 1)


class TieredHidGuardTests(unittest.TestCase):
    def test_validate_dpi_value_range_and_step_snapping(self):
        self.assertEqual(HG.validate_dpi_value(1600), (1600, False, None))
        self.assertEqual(HG.validate_dpi_value(1620, step_dpi=50), (1600, True, "dpi_step_adjusted"))
        self.assertEqual(HG.validate_dpi_value(1630, step_dpi=50), (1650, True, "dpi_step_adjusted"))
        self.assertEqual(HG.validate_dpi_value(50), (None, False, "dpi_out_of_range"))
        self.assertEqual(HG.validate_dpi_value(25000), (None, False, "dpi_out_of_range"))
        self.assertEqual(HG.validate_dpi_value(True), (None, False, "dpi_out_of_range"))
        self.assertEqual(HG.validate_dpi_value("1600"), (None, False, "dpi_out_of_range"))

    def test_explicit_user_control_isolation_and_tier0_redline_preserved(self):
        path = b"\\\\?\\hid#vid_3837&pid_100b&mi_01#target"
        raw = FakeRawHid()

        # Cannot enter Tier-2 user control while inside a Tier-1 background poll!
        with HG.guard_hid_context("mchose", allowed_paths=[path], allow_dpi_write=False):
            with self.assertRaises(HG.HidWriteBlockedError):
                with HG.explicit_user_control_context("mchose", allowed_paths=[path]):
                    pass

        # Passive / unregistered / wildcard / invalid budget are all rejected
        for bad_args in (
            ("fa6x_passive", [path], 4),
            ("rogue_provider", [path], 4),
            ("mchose", None, 4),
            ("mchose", [], 4),
            ("mchose", HG.UNRESTRICTED_PATHS, 4),
            ("mchose", [path], 0),
            ("mchose", [path], 99),
        ):
            prov, paths, budget = bad_args
            with self.subTest(bad_args=bad_args), self.assertRaises(HG.HidWriteBlockedError):
                with HG.explicit_user_control_context(prov, allowed_paths=paths, max_writes_per_scope=budget):
                    pass

        # Valid Tier-2 lane permits MCHOSE DPI write (0x12 0x57^FF) within budget,
        # while Tier-0 factory reset (0x11 0x0B^FF) remains permanently hard-blocked!
        with HG.explicit_user_control_context("mchose", allowed_paths=[path], max_writes_per_scope=2) as pol:
            self.assertEqual(pol.tier, HG.WriteTier.TIER_2_EXPLICIT_USER_CONTROL)
            self.assertTrue(pol.explicit_user_control)
            dev = HG.GuardedHidDevice(raw, pol)
            dev.open_path(path)
            with self.assertRaises(HG.HidWriteBlockedError):
                dev.send_feature_report([0x11, 0x0B ^ 0xFF, 0x00])
            self.assertEqual(dev.send_feature_report([0x12, 0x57 ^ 0xFF, 0x01]), 3)
            self.assertEqual(dev.send_feature_report([0x12, 0x57 ^ 0xFF, 0x02]), 3)
            with self.assertRaises(HG.HidWriteBlockedError):
                dev.send_feature_report([0x12, 0x57 ^ 0xFF, 0x03])  # budget exceeded


class BacklogProtocolWaveA1Tests(unittest.TestCase):
    def test_fa65_spike_guard_holds_lone_100_and_confirms_on_second_frame_and_supports_0x73(self):
        desc = fa6x_desc(0xFA65, input_report_length=5, input_report_sizes={"3": 5})
        # Model 0x73 (Inphic IN10R MAX): 41/01 accepted, 40/01 rejected
        self.assertEqual(FA6X.parse_battery([0x03, 0x73, 0x41, 0x01, 0x37], 0xFA65), 55)
        self.assertIsNone(FA6X.parse_battery([0x03, 0x73, 0x40, 0x01, 0x37], 0xFA65))

        # Lone first-frame 100% on 0x74 is held pending; second 100% confirms it!
        f100 = [0x03, 0x74, 0x41, 0x01, 100]
        with fa6x_fixture([f100], [desc]) as (bus, provider):
            self.assertEqual(provider.poll(), [])
            self.assertTrue(any("100%" in d for d in provider.diagnostics()))
            bus.queues[desc["path"]].append(f100)
            st, = provider.poll()
            self.assertEqual(st.level, 100)

        # Two confirmed 42% frames followed by a lone 100% spike -> keeps confirmed 42%
        f42 = [0x03, 0x74, 0x41, 0x01, 42]
        with fa6x_fixture([f42, f42, f100], [desc]) as (_, provider):
            st, = provider.poll()
            self.assertEqual(st.level, 42)

    def test_0c45_fef9_x87_v2_33b_and_65b_coexist_with_jz990_and_nut75(self):
        def make_info(product, size, iface=3):
            return {
                "vendor_id": 0x0C45,
                "product_id": 0xFEF9,
                "product_string": product,
                "interface_number": iface,
                "usage_page": 0xFF60,
                "usage": 0x0061,
                "physical_id": r"pnp:usb\vid_0c45&pid_fef9\7&abc&0&1",
                "path": b"\\\\?\\hid#vid_0c45&pid_fef9&mi_03#test",
                "input_report_length": size,
                "output_report_length": size,
                "input_report_sizes": {"0": size},
                "output_report_sizes": {"0": size},
            }

        # 33-byte "2.4G Dongle" (#1780 X87 V2) uses 3-frame Sonix device-info read
        p = NUT75.Nut75Provider()
        info33 = make_info("2.4G Dongle", 33, iface=3)
        self.assertIsNotNone(p._pick([info33]))
        self.assertIsNone(p._pick([make_info("2.4G Dongle", 33, iface=2)]))  # wrong iface rejected

        head32 = bytearray(32)
        head32[:4] = bytes((0x55, 0x10, 0x18, 0x00))
        head32[25] = 68
        ack32 = bytes((0x55, 0x10, 0x18, 0x18)) + bytes(28)
        dev33 = MagicMock()
        dev33.write.return_value = 33
        dev33.read.side_effect = [list(head32), list(ack32), list(ack32)]
        self.assertEqual(p._query(dev33, info33), (68, False, ""))
        self.assertEqual([c.args[0] for c in dev33.write.call_args_list], list(NUT75.REQUESTS_33_INFO))
        self.assertEqual(p.device_name(info33), "2.4G 无线键盘（0C45:FEF9）")

        # 65-byte "2.4G Dongle" falls back to AA 10 38 if AA 10 30 is silent or reports level=0 (#4689)
        info65 = make_info("2.4G Dongle", 65, iface=3)
        rep64 = bytearray(64)
        rep64[:4] = bytes((0x55, 0x10, 0x38, 0x00))
        rep64[25] = 81
        dev65 = MagicMock()
        dev65.write.return_value = 65
        dev65.read.side_effect = [[], list(rep64)]
        self.assertEqual(p._query(dev65, info65), (81, False, ""))
        self.assertEqual(dev65.write.call_args_list[0].args[0], NUT75.REQUEST_65_PRIMARY)
        self.assertEqual(dev65.write.call_args_list[1].args[0], NUT75.REQUEST_65_LONG)

        rep64_zero = bytearray(64)
        rep64_zero[:4] = bytes((0x55, 0x10, 0x30, 0x00))
        rep64_zero[25] = 0
        dev65_zero = MagicMock()
        dev65_zero.write.return_value = 65
        dev65_zero.read.side_effect = [list(rep64_zero), list(rep64)]
        p._diag = []
        self.assertEqual(p._query(dev65_zero, info65), (81, False, ""))
        self.assertEqual(dev65_zero.write.call_args_list[1].args[0], NUT75.REQUEST_65_LONG)

        dev65_both_zero = MagicMock()
        dev65_both_zero.write.return_value = 65
        dev65_both_zero.read.side_effect = [list(rep64_zero), list(rep64_zero)]
        p._diag = []
        self.assertIsNone(p._query(dev65_both_zero, info65))
        self.assertIn("Sonix 65B 电量字段为空或设备休眠", p._diag)

        # JZ990 Pro stays on exact 65B primary path (never sends AA 10 38)
        info_jz = make_info("JZ990 Pro", 65, iface=3)
        rep_jz = bytearray(64)
        rep_jz[:4] = bytes((0x55, 0x10, 0x30, 0x00))
        rep_jz[25] = 87
        dev_jz = MagicMock()
        dev_jz.write.return_value = 65
        dev_jz.read.side_effect = [list(rep_jz)]
        self.assertEqual(p._query(dev_jz, info_jz), (87, False, ""))
        self.assertEqual(dev_jz.write.call_count, 1)
        self.assertEqual(p.device_name(info_jz), "京造 JZ990 Pro")

        # hid_guard frame allowlist permits only the 5 documented read-only Sonix frames
        raw = FakeRawHid()
        pol = HG.policy_for("weikav_nut75", allowed_paths=[info33["path"]])
        gdev = HG.GuardedHidDevice(raw, pol)
        gdev.open_path(info33["path"])
        for frame in (NUT75.REQUEST_65_PRIMARY, NUT75.REQUEST_65_LONG, *NUT75.REQUESTS_33_INFO):
            self.assertEqual(gdev.write(frame), len(frame))
        with self.assertRaises(HG.HidWriteBlockedError):
            gdev.write(bytes.fromhex("00 AA 99 00").ljust(65, b"\x00"))
        with self.assertRaises(HG.HidWriteBlockedError):
            gdev.send_feature_report(NUT75.REQUEST_65_PRIMARY)

    def test_eweadn_x98_372e_106c_passive_fe05_push_and_ff05_isolation(self):
        self.assertEqual(X98.parse_body(bytes((0xFE, 0x05, 74, 0x00))), (74, False))
        self.assertEqual(X98.parse_body(bytes((0xFE, 0x05, 74, 0x10))), (74, True))
        self.assertIsNone(X98.parse_body(bytes((0xFE, 0x05, 0, 0x00))))
        self.assertIsNone(X98.parse_body(bytes((0xFE, 0x05, 101, 0x00))))

        # Strictly isolated from #1749 FF05:0002 / FF02:0002 collections
        for bad_col in ((0xFF05, 0x0002), (0xFF02, 0x0002), (0xFF03, 0x0000)):
            self.assertFalse(X98.matches_collection({
                "vendor_id": 0x372E,
                "product_id": 0x106C,
                "usage_page": bad_col[0],
                "usage": bad_col[1],
            }))


if __name__ == "__main__":
    unittest.main()

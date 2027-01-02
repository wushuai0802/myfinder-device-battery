"""Regression tests for external-charger false-100% guard, idle wireless keyboard sleep protection, and sony_gamepad instant unplug."""
from datetime import datetime, timezone, timedelta
from pathlib import Path
import sys
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "engine"))
sys.path.insert(0, str(ROOT / "engine" / "tests"))

import _hidstub  # noqa: F401
import server
from providers.base import DeviceStatus


def _iso(dt):
    return dt.isoformat().replace("+00:00", "Z")


class ExternalChargeSpikeGuardTests(unittest.TestCase):
    def test_instant_jump_to_100_on_wireless_is_held_until_unplug_or_soak(self):
        guard = server.ExternalChargeSpikeGuard()
        t0 = datetime(2026, 12, 3, 12, 0, 0, tzinfo=timezone.utc)

        base = {"online": True, "connectionState": "connected", "measurementState": "current",
                "percent": 55, "approximate": False, "charging": False}
        out0 = guard.observe("dev-1", base, _iso(t0), wired=False)
        self.assertEqual(out0["percent"], 55)
        self.assertFalse(out0.get("externalChargeSpike", False))

        # 30 seconds later, external wall charger lifts terminal voltage -> firmware reports 100%
        t1 = t0 + timedelta(seconds=30)
        spike_in = dict(base, percent=100, charging=True)
        out1 = guard.observe("dev-1", spike_in, _iso(t1), wired=False)
        self.assertEqual(out1["percent"], 55)
        self.assertTrue(out1["approximate"])
        self.assertTrue(out1["externalChargeSpike"])

        # 10 minutes later still showing 100% -> still held (required soak for 45% delta = 2025s)
        t2 = t1 + timedelta(minutes=10)
        out2 = guard.observe("dev-1", spike_in, _iso(t2), wired=False)
        self.assertEqual(out2["percent"], 55)
        self.assertTrue(out2["externalChargeSpike"])

        # Even past required soak (2025s), while charging=True remains asserted, hold baseline (avoid false 100% mid-charge)
        t2b = t1 + timedelta(minutes=45)
        out2b = guard.observe("dev-1", spike_in, _iso(t2b), wired=False)
        self.assertEqual(out2b["percent"], 55)
        self.assertTrue(out2b["externalChargeSpike"])

        # User unplugs wall charger -> voltage drops back to real 64% -> spike clears immediately
        t3 = t2b + timedelta(seconds=15)
        unplug = dict(base, percent=64, charging=False)
        out3 = guard.observe("dev-1", unplug, _iso(t3), wired=False)
        self.assertEqual(out3["percent"], 64)
        self.assertFalse(out3.get("externalChargeSpike", False))

    def test_wired_usb_charging_is_never_suppressed(self):
        guard = server.ExternalChargeSpikeGuard()
        t0 = datetime(2026, 12, 3, 12, 0, 0, tzinfo=timezone.utc)
        base = {"online": True, "connectionState": "connected", "measurementState": "current",
                "percent": 50, "approximate": False, "charging": False}
        guard.observe("dev-w", base, _iso(t0), wired=False)

        wired_full = dict(base, percent=100, charging=True, chargingSource="wired")
        out = guard.observe("dev-w", wired_full, _iso(t0 + timedelta(seconds=20)), wired=True)
        self.assertEqual(out["percent"], 100)
        self.assertFalse(out.get("externalChargeSpike", False))

    def test_long_offline_gap_or_genuine_soak_accepts_100(self):
        guard = server.ExternalChargeSpikeGuard()
        t0 = datetime(2026, 12, 3, 12, 0, 0, tzinfo=timezone.utc)
        base = {"online": True, "connectionState": "connected", "measurementState": "current",
                "percent": 40, "approximate": False, "charging": False}
        guard.observe("dev-s", base, _iso(t0), wired=False)

        # Goes offline (e.g. turned off or AA battery swapped), wakes at 100% -> accepted
        guard.observe("dev-s", dict(base, online=False, connectionState="disconnected"), _iso(t0 + timedelta(seconds=10)), wired=False)
        out_reconn = guard.observe("dev-s", dict(base, percent=100), _iso(t0 + timedelta(seconds=30)), wired=False)
        self.assertEqual(out_reconn["percent"], 100)
        self.assertFalse(out_reconn.get("externalChargeSpike", False))

        # Trigger spike from 70% -> 100% in 10s, then wait past required soak (30 * 45 = 1350s)
        t1 = t0 + timedelta(minutes=2)
        guard.observe("dev-soak", dict(base, percent=70), _iso(t1), wired=False)
        out_hold = guard.observe("dev-soak", dict(base, percent=100), _iso(t1 + timedelta(seconds=10)), wired=False)
        self.assertTrue(out_hold["externalChargeSpike"])
        self.assertEqual(out_hold["percent"], 70)
        out_done = guard.observe("dev-soak", dict(base, percent=100), _iso(t1 + timedelta(seconds=1370)), wired=False)
        self.assertEqual(out_done["percent"], 100)
        self.assertFalse(out_done.get("externalChargeSpike", False))

    def test_bluetooth_audio_skips_external_charge_spike_guard_4887(self):
        eng = server.BatteryEngine(providers=())
        try:
            t0 = datetime(2027, 1, 1, 21, 0, 0, tzinfo=timezone.utc)
            t1 = t0 + timedelta(seconds=30)
            bt_key = "bt:EDIFIER-XCLIP"
            bt0 = DeviceStatus(key=bt_key, name="EDIFIER X Clip", level=10, charging=False, online=True,
                               source="bluetooth", kind="headset", connection_known=True, charging_known=False)
            bt1 = DeviceStatus(key=bt_key, name="EDIFIER X Clip", level=100, charging=False, online=True,
                               source="bluetooth", kind="headset", connection_known=True, charging_known=False)
            eng._accept("bluetooth", "bluetooth", [bt0], _iso(t0), candidate_count=1)
            eng._accept("bluetooth", "bluetooth", [bt1], _iso(t1), candidate_count=1)
            bt_entry = eng.by_provider["bluetooth"][server.public_id(bt_key)]
            self.assertEqual(bt_entry["percent"], 100)
            self.assertFalse(bt_entry.get("externalChargeSpike", False))

            # 2.4G wireless mouse must still be guarded.
            m_phys = r"pnp:usb\vid_046d&pid_c543\m1"
            m_key = "logitech:m1"
            m0 = DeviceStatus(key=m_key, name="PRO 2 LIGHTSPEED", level=10, charging=False, online=True,
                              source="logitech", kind="mouse", physical_id=m_phys,
                              connection_known=True, charging_known=True)
            m1 = DeviceStatus(key=m_key, name="PRO 2 LIGHTSPEED", level=100, charging=True, online=True,
                              source="logitech", kind="mouse", physical_id=m_phys,
                              connection_known=True, charging_known=True)
            eng._inventory_groups = {m_phys: [{"vendor_id": 0x046D, "product_id": 0xC543}]}
            eng._accept("logitech|" + m_phys, "logitech", [m0], _iso(t0), physical=m_phys, candidate_count=1)
            eng._accept("logitech|" + m_phys, "logitech", [m1], _iso(t1), physical=m_phys, candidate_count=1)
            m_entry = eng.by_provider["logitech|" + m_phys][server.public_id(m_key)]
            self.assertEqual(m_entry["percent"], 10)
            self.assertTrue(m_entry.get("externalChargeSpike", False))
        finally:
            eng.close()


class IdleKeyboardSleepProtectionTests(unittest.TestCase):
    def test_skip_idle_physical_ids_skips_auto_query_but_force_still_queries(self):
        phys = "pnp:usb\\vid_36b0&pid_3002\\kb1"
        pub_phys = server.public_id(phys)
        inv = [{"vendor_id": 0x36B0, "product_id": 0x3002, "usage_page": 0xFF60, "usage": 0x0061,
                "interface_number": 1, "path": r"\\?\hid#vid_36b0&pid_3002&mi_01#kb1",
                "product_string": "PMO P75", "physical_id": phys}]
        queries = []

        class FakeChild:
            def __init__(self):
                self._res = None

            def start(self, cmd, _budget):
                action = cmd.get("action")
                if action == "topology":
                    self._res = {"inventory": inv, "stalledDevices": []}
                elif action == "query":
                    queries.append((cmd.get("provider"), cmd.get("physicalId")))
                    if cmd.get("provider") == "pmo_keyboard":
                        self._res = {
                            "statuses": [vars(DeviceStatus(
                                key="pmo:kb1", name="PMO P75", level=84, charging=False, online=True,
                                source="pmo_keyboard", kind="keyboard", physical_id=phys,
                                connection_known=True, charging_known=False,
                            ))],
                            "candidateCount": 1,
                        }
                    else:
                        self._res = {"statuses": [], "candidateCount": 0}
                else:
                    self._res = {}

            def result(self):
                r = self._res
                self._res = None
                return r

            def close(self):
                self._res = None

        eng = server.BatteryEngine(process_factory=FakeChild)
        eng.providers = ["pmo_keyboard"]
        try:
            eng._hidlist = type("StubHid", (), {"interface_paths": staticmethod(lambda: frozenset({inv[0]["path"]}))})()
            snap1 = eng.poll(force=True)
            self.assertEqual(len(snap1["devices"]), 1)
            self.assertEqual(snap1["devices"][0]["percent"], 84)
            self.assertEqual(queries.count(("pmo_keyboard", phys)), 1)

            # Auto poll with skip_idle_physical_ids skips pmo_keyboard HID query while keeping the card
            snap2 = eng.poll(force=False, skip_idle_physical_ids=[pub_phys])
            self.assertEqual(len(snap2["devices"]), 1)
            self.assertEqual(snap2["devices"][0]["percent"], 84)
            self.assertEqual(queries.count(("pmo_keyboard", phys)), 1)

            # Manual force poll bypasses skip_idle_physical_ids and queries immediately
            snap3 = eng.poll(force=True, skip_idle_physical_ids=[pub_phys])
            self.assertEqual(queries.count(("pmo_keyboard", phys)), 2)
            self.assertEqual(snap3["devices"][0]["percent"], 84)
        finally:
            eng.close()

    def test_sony_gamepad_disappears_immediately_on_unplug(self):
        phys = "pnp:usb\\vid_054c&pid_0ce6\\ps5"
        eng = server.BatteryEngine(providers=())
        try:
            st = DeviceStatus(key="sony:ps5", name="DualSense", level=72, charging=False, online=True,
                              source="sony_gamepad", kind="gamepad", physical_id=phys,
                              connection_known=True, charging_known=True)
            eng._inventory_groups = {phys: [{"vendor_id": 0x054C, "product_id": 0x0CE6}]}
            eng._accept("sony_gamepad|" + phys, "sony_gamepad", [st], server.utcnow(), physical=phys, candidate_count=1)
            snap1 = eng._snapshot()
            self.assertEqual(len(snap1["devices"]), 1)

            # Transient topology error must NOT drop sony_gamepad prematurely
            eng._inventory_groups = {}
            eng.by_provider.clear()
            eng.health["topology"] = {"provider": "topology", "ok": False, "errorCode": "topology_timeout"}
            snap_err = eng._snapshot()
            self.assertEqual(len(snap_err["devices"]), 1)

            # Once topology succeeds with device gone -> must disappear immediately without 5-min linger
            eng.health["topology"] = {"provider": "topology", "ok": True, "errorCode": None}
            snap2 = eng._snapshot()
            self.assertEqual(len(snap2["devices"]), 0)
        finally:
            eng.close()


if __name__ == "__main__":
    unittest.main()

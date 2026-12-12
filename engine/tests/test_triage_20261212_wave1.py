"""Offline regression tests for 2026-12-12 work-queue [272]/[273] device fixes."""
from __future__ import annotations

import json
from pathlib import Path
import sys
import types
import unittest
from unittest.mock import Mock, patch

ENGINE = Path(__file__).resolve().parent.parent
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))
if str(ENGINE / "tests") not in sys.path:
    sys.path.insert(0, str(ENGINE / "tests"))

import _hidstub  # noqa: F401,E402
import catalog  # noqa: E402
import known_ids  # noqa: E402
import server  # noqa: E402
import topology  # noqa: E402
from providers import blackshark2020 as B20  # noqa: E402
from standardhid import Caps  # noqa: E402
from providers import hyperx_cloud3 as HC3  # noqa: E402
from providers import hyperx_stinger_core as HSC  # noqa: E402
from providers import profiles as RP_REG  # noqa: E402
from providers import pulsar as P  # noqa: E402
from providers import rapoo_vt9 as VT9  # noqa: E402
from providers import razer as R  # noqa: E402
from providers import razer_profiles as RP  # noqa: E402


class RapooVt9Passive1205Tests(unittest.TestCase):
    @staticmethod
    def _vt9_iface(pid: int, suffix: str, page: int, usage: int, *, in_sizes=None, in_max=0, feat_sizes=None, feat_max=0):
        return {
            "vendor_id": 0x24AE,
            "product_id": pid,
            "path": f"\\\\?\\hid#vid_24ae&pid_{pid:04x}&{suffix}#7&abcd&0&0000".encode(),
            "physical_id": f"pnp:usb\\vid_24ae&pid_{pid:04x}\\5&1234&0&1",
            "product_string": "Rapoo Gaming Device",
            "usage_page": page,
            "usage": usage,
            "input_report_length": in_max,
            "output_report_length": 0,
            "feature_report_length": feat_max,
            "input_report_sizes": in_sizes,
            "feature_report_sizes": feat_sizes,
        }

    def test_1205_and_1211_use_passive_ff00_0002_and_never_read_feature_0x2a(self):
        for pid in (0x1205, 0x1211):
            with self.subTest(pid=hex(pid)):
                col_bb = self._vt9_iface(pid, "mi_01&col05", 0xFF00, 0x0002, in_sizes={"187": 7}, in_max=7)
                col_bc = self._vt9_iface(pid, "mi_01&col06", 0xFF00, 0x0002, in_sizes={"188": 10}, in_max=10)
                col_ba = self._vt9_iface(pid, "mi_01&col04", 0xFF00, 0x000E, in_sizes={"186": 32}, in_max=32)
                col_feat = self._vt9_iface(
                    pid,
                    "mi_01&col07",
                    0xFF0B,
                    0x0104,
                    feat_sizes={"42": 61, "43": 61},
                    feat_max=61,
                )
                opened = []
                writes = []
                feature_reads = []

                class _FakeDev:
                    def open_path(self, path):
                        opened.append(path)
                        self._path = path
                        self._reads = [[0xBB, 0xB0, 0x42, 0x40, 0x06, 0x01, 0x37]] if path == col_bb["path"] else []

                    def write(self, pkt):
                        writes.append(pkt)
                        return len(pkt)

                    def get_feature_report(self, rid, size):
                        feature_reads.append((self._path, rid, size))
                        raise AssertionError("Feature 0x2A must never be read for passive-only 1205/1211")

                    def read(self, _n, _timeout_ms=0):
                        return self._reads.pop(0) if self._reads else []

                    def close(self):
                        pass

                prov = VT9.RapooVT9Provider()
                try:
                    with patch.object(VT9.hidlist, "enumerate", return_value=[col_ba, col_bc, col_bb, col_feat]), \
                         patch.object(VT9.hid, "device", _FakeDev):
                        statuses = prov.poll()
                finally:
                    prov.close()

                self.assertEqual(len(statuses), 1)
                self.assertEqual(
                    (statuses[0].name, statuses[0].level, statuses[0].charging_known, statuses[0].kind),
                    ("Rapoo VT9 PRO", 55, False, "mouse"),
                )
                self.assertEqual(opened, [col_bb["path"]])
                self.assertEqual(feature_reads, [])
                self.assertEqual(writes, [])

                # Fail closed when sibling FF00:0002 lacks proven input sizes
                bad_opened = []
                bad_prov = VT9.RapooVT9Provider()

                class _NeverDev:
                    def open_path(self, path):
                        bad_opened.append(path)

                    def close(self):
                        pass

                with patch.object(VT9.hidlist, "enumerate", return_value=[col_bb, dict(col_bc, input_report_sizes=None)]), \
                     patch.object(VT9.hid, "device", _NeverDev):
                    self.assertEqual(bad_prov.poll(), [])
                self.assertEqual(bad_opened, [])

                # Fail closed on malformed sibling sizes (max != input_report_length) & never fall back to FF00:000E or Feature 0x2A
                bad_opened.clear()
                malformed_prov = VT9.RapooVT9Provider()
                with patch.object(VT9.hidlist, "enumerate", return_value=[col_ba, col_bb, dict(col_bc, input_report_sizes={"188": 9}), col_feat]), \
                     patch.object(VT9.hid, "device", _NeverDev):
                    self.assertEqual(malformed_prov.poll(), [])
                self.assertEqual(bad_opened, [])

                # Silent passive listener on FF00:0002 must NOT fall back to FF00:000E or Feature 0x2A (zero active HID calls)
                silent_opened = []
                silent_writes = []
                silent_features = []

                class _SilentPassiveDev:
                    def open_path(self, path):
                        silent_opened.append(path)
                        self._path = path

                    def read(self, _n, _timeout_ms=0):
                        return []

                    def write(self, pkt):
                        silent_writes.append(pkt)
                        raise AssertionError("passive-only PID must never call write()")

                    def send_feature_report(self, pkt):
                        silent_writes.append(pkt)
                        raise AssertionError("passive-only PID must never call send_feature_report()")

                    def get_feature_report(self, rid, size):
                        silent_features.append((self._path, rid, size))
                        raise AssertionError("passive-only PID must never call get_feature_report()")

                    def close(self):
                        pass

                silent_prov = VT9.RapooVT9Provider()
                try:
                    with patch.object(VT9.hidlist, "enumerate", return_value=[col_ba, col_bc, col_bb, col_feat]), \
                         patch.object(VT9.hid, "device", _SilentPassiveDev), \
                         patch.object(VT9.time, "monotonic", side_effect=[0.0, 0.05, 1.0]):
                        self.assertEqual(silent_prov.poll(), [])
                finally:
                    silent_prov.close()
                self.assertEqual(silent_opened, [col_bb["path"]])
                self.assertEqual(silent_writes, [])
                self.assertEqual(silent_features, [])

    def test_1221_and_4405_retain_primary_feature_0x2a_channel(self):
        for pid, want_name in ((0x1221, "Rapoo VT9 PRO Dual 8K"), (0x4405, "Rapoo VT9 PRO")):
            with self.subTest(pid=hex(pid)):
                col_feat = self._vt9_iface(pid, "mi_01&col07", 0xFF0B, 0x0104, feat_sizes={"42": 11}, feat_max=11)
                feature_calls = []

                class _FeatDev:
                    def open_path(self, _path):
                        pass

                    def get_feature_report(self, rid, size):
                        feature_calls.append((rid, size))
                        return [0x2A, 0x01, 0x00, 0x00, 0x04, 0x11, 0x20, 0x00, 0x00, 0x48, 0x00]

                    def close(self):
                        pass

                prov = VT9.RapooVT9Provider()
                with patch.object(VT9.hidlist, "enumerate", return_value=[col_feat]), \
                     patch.object(VT9.hid, "device", _FeatDev):
                    statuses = prov.poll()
                self.assertEqual([(s.name, s.level) for s in statuses], [(want_name, 72)])
                self.assertEqual(feature_calls, [(0x2A, 11)])


class HyperXCloud3EchoAndGrace2675Tests(unittest.TestCase):
    ENTRY = {
        "vendor_id": HC3.HP_VID,
        "product_id": 0x05B7,
        "path": rb"\\?\hid#vid_03f0&pid_05b7&mi_03&col01#2675",
        "physical_id": r"pnp:usb\vid_03f0&pid_05b7\5&2675",
        "interface_number": 3,
        "usage_page": HC3.USAGE_PAGE,
        "usage": HC3.USAGE,
    }
    BAT_00 = [0x66, 0x89, 0x00, 0x00, 0x00] + [0] * 57
    BAT_81 = [0x66, 0x89, 0x0E, 0xD7, 81] + [0] * 57
    CHG_0 = [0x66, 0x8A, 0x00] + [0] * 59

    def test_echo_66890000_followed_by_real_reply_returns_ok_not_offline(self):
        writes = []
        bat_00, bat_81 = self.BAT_00, self.BAT_81

        class _Dev:
            def __init__(self):
                self._q = [[0x66, 0x09, 0x01] + [0] * 59]

            def open_path(self, _p):
                pass

            def set_nonblocking(self, _f):
                return 0

            def write(self, pkt):
                writes.append(pkt)
                self._q.extend([bat_00, bat_81])
                return len(pkt)

            def read(self, _n, _ms=0):
                return self._q.pop(0) if self._q else []

            def error(self):
                return ""

            def close(self):
                pass

        prov = HC3.HyperXCloud3Provider()
        with patch.object(HC3.hid, "device", _Dev), \
             patch.object(HC3, "time", types.SimpleNamespace(sleep=lambda _s: None)):
            reply, outcome = prov._query_ex(self.ENTRY["path"], HC3.CMD_BATTERY, (HC3.CMD_BATTERY, HC3.RESP_BATTERY))
        self.assertEqual(outcome, "ok")
        self.assertEqual(HC3.parse_battery(reply), 81)
        self.assertEqual(len(writes), 1)

    def test_online_transient_echo_rechecked_once_recovers_while_true_poweroff_emits_disconnected(self):
        bat_00, bat_81, chg_0 = self.BAT_00, self.BAT_81, self.CHG_0
        bat_batches = [
            [bat_81],
            [bat_00],
            [bat_81],
            [bat_00],
            [bat_00],
        ]
        state = {"bat_idx": -1, "q": [], "writes": []}

        class _BusDev:
            def open_path(self, _p):
                pass

            def set_nonblocking(self, _f):
                return 0

            def write(self, pkt):
                state["writes"].append(pkt[1])
                if pkt[1] == HC3.CMD_BATTERY:
                    state["bat_idx"] += 1
                    state["q"].extend(bat_batches[state["bat_idx"]])
                elif pkt[1] == HC3.CMD_CHARGING:
                    state["q"].append(chg_0)
                return len(pkt)

            def read(self, _n, _ms=0):
                return state["q"].pop(0) if state["q"] else []

            def error(self):
                return ""

            def close(self):
                pass

        prov = HC3.HyperXCloud3Provider()
        with patch.object(HC3.hid, "device", _BusDev), \
             patch.object(HC3.hidlist, "enumerate", return_value=[self.ENTRY]), \
             patch.object(HC3, "time", types.SimpleNamespace(sleep=lambda _s: None)):
            [s1] = prov.poll()
            [s2] = prov.poll()  # transient echo 00 00 on try 1 -> confirmed 81% on try 2
            [s3] = prov.poll()  # true power-off: confirmed 00 00 on both tries -> disconnected
        self.assertEqual((s1.online, s1.level), (True, 81))
        self.assertEqual((s2.online, s2.level, s2.cached), (True, 81, False))
        self.assertEqual((s3.online, s3.connection_known, s3.level, s3.charging_known), (False, True, None, False))
        self.assertEqual(state["bat_idx"], 4)

    def test_transient_miss_grace_is_two_and_reader_diagnostics_registered(self):
        self.assertEqual(HC3.TRANSIENT_MISS_GRACE, 2)
        self.assertIn("hyperx_cloud3", server.READER_DIAGNOSTICS)

        chg_0 = self.CHG_0
        poll_responses = [[self.BAT_81], [], [], []]
        cur = {"idx": -1, "q": []}

        class _MissDev:
            def open_path(self, _p):
                pass

            def set_nonblocking(self, _f):
                return 0

            def write(self, pkt):
                if pkt[1] == HC3.CMD_BATTERY:
                    cur["q"].extend(poll_responses[cur["idx"]])
                else:
                    cur["q"].extend([chg_0] if poll_responses[cur["idx"]] else [])
                return len(pkt)

            def read(self, _n, _ms=0):
                return cur["q"].pop(0) if cur["q"] else []

            def error(self):
                return ""

            def close(self):
                pass

        prov = HC3.HyperXCloud3Provider()
        with patch.object(HC3.hid, "device", _MissDev), \
             patch.object(HC3.hidlist, "enumerate", return_value=[self.ENTRY]), \
             patch.object(HC3, "time", types.SimpleNamespace(sleep=lambda _s: None)):
            cur["idx"] = 0
            [p0] = prov.poll()
            cur["idx"] = 1
            [p1] = prov.poll()
            cur["idx"] = 2
            [p2] = prov.poll()
            cur["idx"] = 3
            p3 = prov.poll()
        self.assertEqual((p0.level, p0.cached), (81, False))
        self.assertEqual((p1.level, p1.cached, p1.online), (81, True, True))
        self.assertEqual((p2.level, p2.cached, p2.online), (81, True, True))
        self.assertEqual(p3, [])

    def test_explicit_offline_followed_by_silent_or_invalid_retry_emits_disconnected(self):
        bat_00, bat_81, chg_0 = self.BAT_00, self.BAT_81, self.CHG_0
        bad_bat = [0x66, 0x89, 0x0E, 0xD7, 250] + [0] * 57
        for retry_reply in ([], [bad_bat]):
            with self.subTest(retry_reply=bool(retry_reply)):
                bat_batches = [
                    [bat_81],     # poll 1: online 81%
                    [bat_00],     # poll 2 try 1: explicit_offline
                    retry_reply,  # poll 2 try 2: silent no_reply or malformed invalid_reply
                ]
                state = {"bat_idx": -1, "q": []}

                class _RetryDev:
                    def open_path(self, _p):
                        pass

                    def set_nonblocking(self, _f):
                        return 0

                    def write(self, pkt):
                        if pkt[1] == HC3.CMD_BATTERY:
                            state["bat_idx"] += 1
                            state["q"].extend(bat_batches[state["bat_idx"]])
                        elif pkt[1] == HC3.CMD_CHARGING:
                            state["q"].append(chg_0)
                        return len(pkt)

                    def read(self, _n, _ms=0):
                        return state["q"].pop(0) if state["q"] else []

                    def error(self):
                        return ""

                    def close(self):
                        pass

                prov = HC3.HyperXCloud3Provider()
                with patch.object(HC3.hid, "device", _RetryDev), \
                     patch.object(HC3.hidlist, "enumerate", return_value=[self.ENTRY]), \
                     patch.object(HC3, "time", types.SimpleNamespace(sleep=lambda _s: None)):
                    [s1] = prov.poll()
                    [s2] = prov.poll()
                self.assertEqual((s1.online, s1.level), (True, 81))
                self.assertEqual((s2.online, s2.connection_known, s2.level, s2.cached, s2.charging_known),
                                 (False, True, None, False, False))
                self.assertEqual(state["bat_idx"], 2)

    def test_malformed_battery_frame_allows_later_valid_frame_or_returns_invalid_reply(self):
        bad_frame = [0x66, 0x89, 0x0E, 0xD7, 250] + [0] * 57
        bat_81 = self.BAT_81

        def _run_once(seq):
            writes = []
            q = []

            class _Dev:
                def open_path(self, _p):
                    pass

                def set_nonblocking(self, _f):
                    return 0

                def write(self, pkt):
                    writes.append(pkt)
                    q.extend(seq)
                    return len(pkt)

                def read(self, _n, _ms=0):
                    return q.pop(0) if q else []

                def error(self):
                    return ""

                def close(self):
                    pass

            prov = HC3.HyperXCloud3Provider()
            with patch.object(HC3.hid, "device", _Dev), \
                 patch.object(HC3, "time", types.SimpleNamespace(sleep=lambda _s: None)):
                reply, outcome = prov._query_ex(self.ENTRY["path"], HC3.CMD_BATTERY, (HC3.CMD_BATTERY, HC3.RESP_BATTERY))
            return reply, outcome, len(writes)

        reply_ok, outcome_ok, writes_ok = _run_once([bad_frame, bat_81])
        self.assertEqual((outcome_ok, HC3.parse_battery(reply_ok), writes_ok), ("ok", 81, 1))

        reply_bad, outcome_bad, writes_bad = _run_once([bad_frame])
        self.assertEqual((outcome_bad, reply_bad, writes_bad), ("invalid_reply", bad_frame, 1))


class HyperXStingerCoreKingston2823Tests(unittest.TestCase):
    def test_kingston_170b_skips_stale_and_echo_within_read_budget_with_two_writes(self):
        self.assertEqual(HSC.KINGSTON_MAX_READS, 6)
        stale_frame = [0xFF, 0x01, 0x00] + [0] * 61
        conn_echo = list(HSC.CONNECTION_PREFIX) + [0] * (64 - len(HSC.CONNECTION_PREFIX))
        conn_ok = [0xFF, 0x10, 0x02] + [0] * 61
        conn_ok[11] = 0x01
        batt_echo = list(HSC.BATTERY_PREFIX) + [0] * (64 - len(HSC.BATTERY_PREFIX))
        batt_ok = [0xFF, 0x07, 0x01] + [0] * 61
        batt_ok[9] = 0x03
        mv = (3905).to_bytes(2, "little", signed=True)
        batt_ok[11], batt_ok[12] = mv[0], mv[1]

        info = {
            "vendor_id": 0x0951,
            "product_id": 0x170B,
            "usage_page": 0xFF00,
            "usage": 0x0001,
            "path": rb"\\?\hid#vid_0951&pid_170b&mi_03&col03#2823",
            "physical_id": r"pnp:usb\vid_0951&pid_170b\0001",
            "product_string": "Hid Interface",
            "feature_report_length": 64,
            "feature_report_sizes": {"255": 64},
        }
        replies = [stale_frame, conn_echo, conn_ok, batt_echo, batt_ok]
        writes = []

        class _Dev:
            def open_path(self, _p):
                pass

            def send_feature_report(self, pkt):
                writes.append(pkt)
                return len(pkt)

            def get_feature_report(self, _rid, _len):
                return replies.pop(0) if replies else [0] * 64

            def close(self):
                pass

        prov = HSC.HyperXStingerCoreProvider()
        with patch.object(HSC.hid, "device", _Dev), \
             patch.object(HSC.hidlist, "enumerate", side_effect=lambda vid=0: [info] if vid == 0x0951 else []), \
             patch.object(HSC.time, "sleep", lambda _s: None):
            [status] = prov.poll()
        self.assertEqual((status.level, status.charging, status.kind), (69, False, "headset"))
        self.assertEqual(len(writes), 2)
        self.assertEqual(replies, [])

    def test_kingston_170b_stops_after_six_non_connection_reads_with_one_write(self):
        info = {
            "vendor_id": 0x0951,
            "product_id": 0x170B,
            "usage_page": 0xFF00,
            "usage": 0x0001,
            "path": rb"\\?\hid#vid_0951&pid_170b&mi_03&col03#2823_timeout",
            "physical_id": r"pnp:usb\vid_0951&pid_170b\0001",
            "product_string": "Hid Interface",
            "feature_report_length": 64,
            "feature_report_sizes": {"255": 64},
        }
        conn_echo = list(HSC.CONNECTION_PREFIX) + [0] * (64 - len(HSC.CONNECTION_PREFIX))
        writes = []
        reads = []

        class _LoopDev:
            def open_path(self, _p):
                pass

            def send_feature_report(self, pkt):
                writes.append(list(pkt))
                return len(pkt)

            def get_feature_report(self, rid, size):
                reads.append((rid, size))
                return list(conn_echo)

            def close(self):
                pass

        prov = HSC.HyperXStingerCoreProvider()
        with patch.object(HSC.hid, "device", _LoopDev), \
             patch.object(HSC.hidlist, "enumerate", side_effect=lambda vid=0: [info] if vid == 0x0951 else []), \
             patch.object(HSC.time, "sleep", lambda _s: None):
            self.assertEqual(prov.poll(), [])
        self.assertEqual(len(writes), 1)
        self.assertEqual(writes[0][:len(HSC.CONNECTION_PREFIX)], list(HSC.CONNECTION_PREFIX))
        self.assertEqual(len(reads), HSC.KINGSTON_MAX_READS)


class RazerNariEssential051ETests(unittest.TestCase):
    @staticmethod
    def _nari_ifaces():
        return [
            {
                "vendor_id": 0x1532,
                "product_id": 0x051E,
                "serial_number": "",
                "interface_number": 3,
                "usage_page": 0xFFC0,
                "usage": 0x0001,
                "product_string": "Hid Interface",
                "path": rb"\\?\hid#vid_1532&pid_051e&mi_03&col02#nari_mic",
            },
            {
                "vendor_id": 0x1532,
                "product_id": 0x051E,
                "serial_number": "",
                "interface_number": 3,
                "usage_page": 0xFF00,
                "usage": 0x0001,
                "product_string": "Hid Interface",
                "feature_report_length": 64,
                "feature_report_sizes": {"255": 64},
                "path": rb"\\?\hid#vid_1532&pid_051e&mi_03&col03#nari_ff00",
            },
        ]

    def test_nari_essential_poll_lifecycle_and_registry(self):
        discharging = bytes.fromhex("ff 0f 05 fe 12 04 1f 08 05 03 05 01 0e c0 50").ljust(64, b"\0")
        charging = bytes.fromhex("ff 0f 05 fe 12 04 1f 08 05 05 03 09 10 80 50").ljust(64, b"\0")
        offline_stale = bytes.fromhex("ff 01 00 fe 12 04 1f 08 05 05 03 09 10 88 50").ljust(64, b"\0")
        offline_zero_mv = bytes.fromhex("ff 0f 05 fe 12 04 1f 08 05 03 05 01 00 00 00").ljust(64, b"\0")

        dev = Mock()
        dev.send_feature_report.return_value = 64
        dev.get_feature_report.side_effect = [discharging, charging, offline_stale, offline_zero_mv]
        prov = R.RazerProvider()
        with patch.object(R.hidlist, "enumerate", return_value=self._nari_ifaces()), \
             patch.object(B20.hid, "device", return_value=dev), \
             patch.object(B20.time, "sleep"), \
             patch.object(B20.time, "monotonic", side_effect=[0, 0, 0, 1, 0, 0]), \
             patch.object(prov, "_poll_group") as generic, \
             patch.object(prov, "_poll_pa") as pa:
            [st_on] = prov.poll()
            [st_chg] = prov.poll()
            self.assertEqual(prov.poll(), [])
            self.assertEqual(prov.poll(), [])

        generic.assert_not_called()
        pa.assert_not_called()
        self.assertEqual((st_on.name, st_on.level, st_on.charging, st_on.kind, st_on.verification_level),
                         ("Razer Nari Essential", 80, False, "headset", "C"))
        self.assertEqual((st_chg.name, st_chg.level, st_chg.charging, st_chg.approx, st_chg.kind, st_chg.verification_level),
                         ("Razer Nari Essential", None, True, "battery level unknown, charging", "headset", "C"))

        self.assertFalse(B20.is_candidate(dict(self._nari_ifaces()[1], feature_report_length=32)))
        self.assertFalse(B20.is_candidate(dict(self._nari_ifaces()[1], feature_report_sizes={"254": 64})))

        self.assertNotIn(0x051E, RP.KNOWN)
        self.assertEqual(RP.NARI_ESSENTIAL_PID, 0x051E)
        self.assertIn((0x1532, 0x051E), RP_REG.builtin_ids())
        by_key = {(r["provider"], r["vendorId"], r["productId"]): r for r in known_ids.build_index()["devices"]}
        self.assertEqual(by_key[("razer", 0x1532, 0x051E)]["name"], "Razer Nari Essential")
        self.assertEqual(by_key[("razer", 0x1532, 0x051E)]["kind"], "headset")

    def test_unproven_051e_and_0528_fail_closed_with_zero_hid_io(self):
        base_051e = self._nari_ifaces()[1]
        base_0528_topo = dict(base_051e, product_id=0x0528, input_report_length=0, path=rb"\\?\hid#0528")
        unproven_cases = [
            {"vendor_id": 0x1532, "product_id": 0x051E, "usage_page": 0xFF00, "usage": 0x0001, "path": rb"\\?\hid#bare051e", "serial_number": ""},
            dict(base_051e, feature_report_sizes=None),
            dict(base_051e, feature_report_sizes={"255": 32}),
            dict(base_051e, feature_report_sizes={"1": 64}),
            dict(base_051e, feature_report_length=None),
            dict(base_0528_topo, feature_report_sizes=None),
            dict(base_0528_topo, feature_report_sizes={"1": 64}),
            dict(base_0528_topo, feature_report_length=32),
        ]
        for iface in unproven_cases:
            with self.subTest(pid=hex(iface["product_id"]), sizes=iface.get("feature_report_sizes"), flen=iface.get("feature_report_length")):
                self.assertFalse(B20.is_candidate(iface))
                prov = R.RazerProvider()
                dev_factory = Mock(side_effect=AssertionError("unproven collection must never open HID device"))
                with patch.object(R.hidlist, "enumerate", return_value=[iface]), \
                     patch.object(B20.hid, "device", dev_factory), \
                     patch.object(prov, "_poll_group") as generic, \
                     patch.object(prov, "_poll_pa") as pa:
                    self.assertEqual(prov.poll(), [])
                dev_factory.assert_not_called()
                generic.assert_not_called()
                pa.assert_not_called()

    def test_topology_descriptor_fallback_proves_feature_ff_64_for_051e_0528(self):
        raw_ff_64 = bytes.fromhex("06 00 ff 09 01 a1 01 85 ff 75 08 95 3f b1 02 c0")
        caps = Caps()
        caps.page, caps.usage, caps.feature = 0xFF00, 0x0001, 64
        caps.fb = 1
        info = {
            "path": rb"\\?\hid#vid_1532&pid_051e&mi_03&col03#desc",
            "vendor_id": 0x1532,
            "product_id": 0x051E,
            "usage_page": 0xFF00,
            "usage": 0x0001,
            "feature_report_length": 64,
            "feature_report_sizes": None,
        }
        with patch.object(topology, "_read_report_descriptor", return_value=(raw_ff_64, None)):
            topology._descriptor_fallback(info, caps, ("feature",))
        self.assertEqual(info["feature_report_sizes"], {"255": 64})
        self.assertEqual(info["feature_report_proof"], "descriptor")
        self.assertTrue(B20.is_candidate(info))


class Atk1KDongleAndCatalogVerificationTests(unittest.TestCase):
    def test_atk_1k_dongle_101a_default_name_and_known_ids(self):
        self.assertEqual(P.PIDS[0x373B][0x101A], "ATK 1K 接收器")
        by_key = {(r["provider"], r["vendorId"], r["productId"]): r for r in known_ids.build_index()["devices"]}
        self.assertEqual(by_key[("pulsar", 0x373B, 0x101A)]["name"], "ATK 1K 接收器")
        self.assertEqual(by_key[("pulsar", 0x373B, 0x101A)]["kind"], "mouse")

    def test_verified_beta9_912_and_2717_recorded_as_grade_c(self):
        self.assertEqual(catalog.validate_catalog()["errors"], [])
        vgn_doc = json.loads((ENGINE / "families" / "builtin" / "vgn_ldms_64.json").read_text(encoding="utf-8"))
        self.assertEqual(vgn_doc["verificationLevel"], "C")
        self.assertIn("用户实机验证，#912", vgn_doc["source"]["evidence"])

        comp = json.loads((ENGINE / "compatibility.json").read_text(encoding="utf-8"))
        readers = {row["provider"]: row for row in comp["readers"]}
        self.assertEqual(readers["aula_keyboard"]["verificationLevel"], "C")
        self.assertIn("用户实机验证，#2717", readers["aula_keyboard"]["matchScope"])
        self.assertEqual(readers["families"]["verificationLevel"], "C")
        self.assertIn("用户实机验证，#912", readers["families"]["matchScope"])


if __name__ == "__main__":
    unittest.main()

"""Offline regression tests for post-beta.9 work-queue device fixes (#2743, #2748, #2736, #2738/#2763)."""
from __future__ import annotations

from pathlib import Path
import sys
import types
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parent.parent
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))
if str(ENGINE / "tests") not in sys.path:
    sys.path.insert(0, str(ENGINE / "tests"))

import _hidstub  # noqa: F401,E402
import battery_hid  # noqa: E402
import server  # noqa: E402
from providers import aula_f87v2c as AF  # noqa: E402
from providers import hyperx_cloud3 as HC3  # noqa: E402
from providers import logitech as L  # noqa: E402
from providers import pulsar as P  # noqa: E402
from test_devices_wave1_1203 import FakeScDevice  # noqa: E402
from test_logitech_dpi import profile_sector  # noqa: E402


class MpandaF5ACCharging2743Tests(unittest.TestCase):
    def test_captured_discharge_and_charge_frames_decode_charging_state(self):
        discharging = bytes.fromhex("08 04 00 00 00 02 46 00 0F 94 00 00 00 00 00 00 5E")
        charging = bytes.fromhex("08 04 00 00 00 02 46 01 0F 94 00 00 00 00 00 00 5D")
        info = {
            "vendor_id": 0x3554,
            "product_id": 0xF5AC,
            "product_string": "MpandaMouse Ultra",
            "interface_number": 1,
            "usage_page": 0xFF02,
            "usage": 0x0002,
            "path": rb"\\?\hid#vid_3554&pid_f5ac&mi_01&col05#f5ac2743",
            "physical_id": r"pnp:usb\vid_3554&pid_f5ac\f5ac2743",
            "input_report_length": 17,
            "output_report_length": 17,
            "input_report_sizes": {"8": 17},
            "output_report_sizes": {"8": 17},
        }
        for frame, want_charging in ((discharging, False), (charging, True)):
            with self.subTest(want_charging=want_charging):
                dev = FakeScDevice(reads=[b"", frame])
                with patch.object(P.hid, "device", return_value=dev), \
                     patch.object(P.hidlist, "enumerate", side_effect=lambda vid=0: [info] if vid in (0, 0x3554) else []):
                    [st] = P.PulsarProvider().poll()
                self.assertEqual((st.name, st.level, st.charging, st.charging_known, st.kind),
                                 ("MpandaMouse Ultra", 70, want_charging, True, "mouse"))
                self.assertIsNone(st.dpi)


class HyperXCloud3ExplicitOffline2748Tests(unittest.TestCase):
    def test_explicit_offline_updates_engine_card_to_disconnected_while_io_error_does_not(self):
        phys = r"pnp:usb\vid_03f0&pid_0fcc\5&2748"
        entry = {
            "vendor_id": HC3.HP_VID,
            "product_id": 0x0FCC,
            "path": rb"\\?\hid#vid_03f0&pid_0fcc&mi_03&col01#2748",
            "physical_id": phys,
            "interface_number": 3,
            "usage_page": HC3.USAGE_PAGE,
            "usage": HC3.USAGE,
        }
        bat_87 = [0x66, 0x89, 0x0E, 0xD7, 87] + [0] * 57
        bat_00 = [0x66, 0x89, 0x00, 0x00, 0x00] + [0] * 57
        chg_0 = [0x66, 0x8A, 0x00] + [0] * 59

        class _ScriptedDongle:
            def __init__(self, script):
                self._script = script
                self._idx = -1
                self._pending = []

            def next_poll(self):
                self._idx += 1
                self._pending.clear()

            def device_class(self):
                outer = self

                class _Dev:
                    def open_path(self, _p):
                        pass

                    def set_nonblocking(self, _flag):
                        return 0

                    def write(self, pkt):
                        action = outer._script[outer._idx]
                        if isinstance(action, Exception):
                            raise action
                        outer._pending.extend(action(pkt))
                        return len(pkt)

                    def read(self, _n, _timeout_ms=0):
                        return outer._pending.pop(0) if outer._pending else []

                    def error(self):
                        return ""

                    def close(self):
                        pass

                return _Dev

        scripted = _ScriptedDongle([
            lambda pkt: [bat_87] if pkt[1] == HC3.CMD_BATTERY else [chg_0],
            lambda pkt: [bat_00] if pkt[1] == HC3.CMD_BATTERY else [],
            lambda pkt: [bat_00] if pkt[1] == HC3.CMD_BATTERY else [],
            lambda pkt: [[0x66, 0x89, 0x0E, 0xD7, 82] + [0] * 57] if pkt[1] == HC3.CMD_BATTERY else [chg_0],
            OSError("temporary I/O glitch"),
        ])
        prov = HC3.HyperXCloud3Provider()
        eng = server.BatteryEngine()
        try:
            eng._inventory_groups[phys] = [entry]
            with patch.object(HC3.hid, "device", scripted.device_class()), \
                 patch.object(HC3.hidlist, "enumerate", return_value=[entry]), \
                 patch.object(HC3, "time", types.SimpleNamespace(sleep=lambda _s: None)):
                scripted.next_poll()
                s1 = prov.poll()
                now1 = server.utcnow()
                eng._accept("hyperx_cloud3|" + phys, "hyperx_cloud3", s1, now1, physical=phys, candidate_count=1)
                snap1 = eng._snapshot()["devices"]
                self.assertEqual(len(snap1), 1)
                card_id = snap1[0]["id"]
                self.assertEqual((snap1[0]["percent"], snap1[0]["online"], snap1[0]["connectionState"], snap1[0]["measurementState"]),
                                 (87, True, "connected", "current"))

                # Poll 2 & 3: explicit offline persists disconnected on the same card ID even after _last clears
                for _ in range(2):
                    scripted.next_poll()
                    s_off = prov.poll()
                    self.assertEqual([(s.key, s.online, s.connection_known, s.level) for s in s_off],
                                     [("hyperx:05b7", False, True, None)])
                    eng._accept("hyperx_cloud3|" + phys, "hyperx_cloud3", s_off, server.utcnow(), physical=phys, candidate_count=1)
                    snap_off = eng._snapshot()["devices"]
                    self.assertEqual(len(snap_off), 1)
                    self.assertEqual(snap_off[0]["id"], card_id)
                    self.assertEqual((snap_off[0]["percent"], snap_off[0]["online"], snap_off[0]["connectionState"], snap_off[0]["measurementState"]),
                                     (87, False, "disconnected", "cached"))

                # Poll 4: headset powers back ON -> same card recovers connected with fresh 82%
                scripted.next_poll()
                s_back = prov.poll()
                eng._accept("hyperx_cloud3|" + phys, "hyperx_cloud3", s_back, server.utcnow(), physical=phys, candidate_count=1)
                snap_back = eng._snapshot()["devices"]
                self.assertEqual(len(snap_back), 1)
                self.assertEqual(snap_back[0]["id"], card_id)
                self.assertEqual((snap_back[0]["percent"], snap_back[0]["online"], snap_back[0]["connectionState"], snap_back[0]["measurementState"]),
                                 (82, True, "connected", "current"))

                # Poll 5: communication / write error must NOT falsely emit disconnected
                scripted.next_poll()
                self.assertEqual(prov.poll(), [])
        finally:
            eng.close()

        # Mixed entry priority: write_failed on 05B7 + explicit_offline on 0FCC under canon still emits explicit_offline
        e_05b7 = dict(entry, product_id=0x05B7, path=rb"\\?\hid#05b7", physical_id=r"pnp:usb\vid_03f0&pid_05b7\5&mix")
        e_0fcc = dict(entry, path=rb"\\?\hid#0fcc", physical_id=phys)
        mix_prov = HC3.HyperXCloud3Provider()

        class _MixedDev:
            def open_path(self, path):
                self._path = path
                self._q = []

            def set_nonblocking(self, _flag):
                return 0

            def write(self, pkt):
                if self._path == e_05b7["path"]:
                    return -1
                if pkt[1] == HC3.CMD_BATTERY:
                    self._q.append(bat_00)
                return len(pkt)

            def read(self, _n, _timeout_ms=0):
                return self._q.pop(0) if self._q else []

            def error(self):
                return "device disconnected"

            def close(self):
                pass

        with patch.object(HC3.hid, "device", _MixedDev), \
             patch.object(HC3.hidlist, "enumerate", return_value=[e_05b7, e_0fcc]), \
             patch.object(HC3, "time", types.SimpleNamespace(sleep=lambda _s: None)):
            mix_out = mix_prov.poll()
        self.assertEqual(len(mix_out), 1)
        self.assertEqual((mix_out[0].key, mix_out[0].online, mix_out[0].connection_known, mix_out[0].level),
                         ("hyperx:05b7", False, True, None))


class Logitech0x2202OnboardAndReadonly2736Tests(unittest.TestCase):
    def _build_gpw4(self, *, fmt=7, mode=1, slots=(400, 800, 1200, 1600, 0), current_dpi=800,
                    reject_fn6=True, fn12_outcome="ok", onboard_probe_raises=False):
        sector = profile_sector(fmt if fmt in (2, 3, 4, 7, 8) else 7, list(slots), 1)
        state = {"dpi": current_dpi, "lod": 2, "fn6_calls": 0, "fn12_calls": [], "mode": mode}

        class _Gpw4Channel:
            def __init__(self, _short, _long):
                self.error = False
                self.error_code = 0
                self.last_reply_length = 0

            def close(self):
                pass

            def feature_index(self, _slot, feature_id):
                if feature_id == L.F_PROFILES and onboard_probe_raises:
                    raise OSError("onboard lookup glitch")
                return {L.F_ROOT: 0, L.F_INFO: 2, L.F_NAME: 3, L.F_UNIFIED: 6, L.F_EXTENDED_DPI: 11, L.F_PROFILES: 13}.get(feature_id, 0)

            def identity(self, _slot):
                return ("PRO X SUPERLIGHT 2c", "mouse", "AABB1122")

            def request(self, _slot, feat, func, params=(), timeout=L.TIMEOUT):
                self.error, self.error_code = False, 0
                if feat == L.F_ROOT and func == 1:
                    reply = [4, 5, 0]
                elif feat == 2 and func == 0:
                    reply = [1, 0xAA, 0xBB, 0x11, 0x22]
                elif feat == 3:
                    if func == 0:
                        reply = [19]
                    elif func == 1:
                        reply = list(b"PRO X SUPERLIGHT 2c"[params[0]:params[0] + 16])
                    elif func == 2:
                        reply = [3]
                    else:
                        return None
                elif feat == 6 and func == 1:
                    reply = [65, 4, 0]
                elif feat == 11:
                    if func == 1:
                        reply = [0, 0, 0x03]
                    elif func == 2:
                        reply = [0, 0, 0, 0x00, 0x64, 0xE0, 0x32, 0x0C, 0x80, 0x00, 0x00]
                    elif func == 5:
                        d = state["dpi"]
                        reply = [0, d >> 8, d & 0xFF, 0, 0, d >> 8, d & 0xFF, 0, 0, state["lod"]]
                    elif func == 6:
                        state["fn6_calls"] += 1
                        if reject_fn6:
                            self.error, self.error_code = True, 0x05
                            return None
                        state["dpi"] = (params[1] << 8) | params[2]
                        reply = [0]
                    else:
                        return None
                elif feat == 13:
                    if func == L.PROFILE_FN_INFO:
                        reply = [0, fmt, 0, 0, 0, 0, 0, len(sector) >> 8, len(sector) & 0xFF]
                    elif func == L.PROFILE_FN_GET_MODE:
                        reply = [state["mode"]]
                    elif func == L.PROFILE_FN_GET_CURRENT:
                        reply = [0x00, 0x01]
                    elif func == L.PROFILE_FN_MEMORY_READ:
                        off = (params[2] << 8) | params[3]
                        reply = list(sector[off:off + 16])
                    elif func == L.PROFILE_FN_GET_DPI_INDEX:
                        reply = [slots.index(state["dpi"])]
                    elif func == L.PROFILE_FN_SET_DPI_INDEX:
                        idx = params[0]
                        state["fn12_calls"].append(idx)
                        if fn12_outcome == "timeout":
                            return None
                        if fn12_outcome == "reject":
                            self.error, self.error_code = True, 0x05
                            return None
                        state["dpi"] = slots[idx]
                        reply = [idx]
                    else:
                        return None
                else:
                    return None
                self.last_reply_length = len(reply)
                return reply + [0] * max(0, 16 - len(reply))

        inventory = [
            {"vendor_id": L.LOGITECH_VID, "product_id": 0xC54D, "usage_page": 0xFF00, "usage": 1,
             "path": rb"\\?\HID#VID_046D&PID_C54D&MI_01&Col01#7&gpw4&0&0000#{x}", "physical_id": "inst-gpw4"},
            {"vendor_id": L.LOGITECH_VID, "product_id": 0xC54D, "usage_page": 0xFF00, "usage": 2,
             "path": rb"\\?\HID#VID_046D&PID_C54D&MI_01&Col02#7&gpw4&0&0001#{x}", "physical_id": "inst-gpw4"},
        ]
        cols = {(0xC54D, "7&gpw4&0"): {1: inventory[0]["path"], 2: inventory[1]["path"]}}
        return _Gpw4Channel, state, inventory, cols

    def test_0x2202_onboard_mode_shows_onboard_stages_and_switches_via_fn12_directly(self):
        ch_cls, state, inventory, cols = self._build_gpw4(fmt=7, mode=1, slots=(400, 800, 1200, 1600, 0), current_dpi=800)
        with patch.object(L, "_Channel", ch_cls), \
             patch.object(L, "hidlist", types.SimpleNamespace(enumerate=lambda vid=0: inventory)), \
             patch.object(L.LogitechProvider, "_collections", return_value=cols):
            [st] = L.LogitechProvider().poll()
            self.assertEqual(st.dpi["stages"], [400, 800, 1200, 1600])
            self.assertEqual(st.dpi["stageSource"], "onboard")
            self.assertTrue(st.dpi["canSet"])
            self.assertTrue(st.dpi["canEditValue"])
            self.assertTrue(st.dpi_target["onboard_mode"])

            res = L.set_device_dpi(inventory, st.dpi_target, 1200, 800, st.dpi["targetToken"], mode="stage", stage_index=2)
            self.assertTrue(res["success"])
            self.assertEqual(res["confirmedDpi"], 1200)
            self.assertEqual(state["fn6_calls"], 0)
            self.assertEqual(state["fn12_calls"], [2])
            self.assertEqual(res["dpi"]["stageSource"], "onboard")
            self.assertEqual(res["dpi"]["stages"], [400, 800, 1200, 1600])
            self.assertTrue(res["dpi"]["canEditValue"])

            # A disappeared stage is never an implicit flash edit.
            res_missing = L.set_device_dpi(inventory, st.dpi_target, 2400, 1200, st.dpi["targetToken"], mode="stage")
            self.assertFalse(res_missing["success"])
            self.assertFalse(res_missing["outcomeUnknown"])
            self.assertEqual(res_missing["error"], "dpi_target_changed")
            self.assertEqual(state["fn6_calls"], 0)

    def test_fn12_timeout_or_reject_never_falls_through_to_second_fn6_write(self):
        for outcome, want_err, want_unknown in (
            ("timeout", "dpi_readback_mismatch", True),
            ("reject", "dpi_device_readonly", False),
        ):
            with self.subTest(outcome=outcome):
                ch_cls, state, inventory, cols = self._build_gpw4(
                    fmt=7, mode=1, slots=(400, 800, 1200, 1600, 0), current_dpi=800, fn12_outcome=outcome
                )
                with patch.object(L, "_Channel", ch_cls), \
                     patch.object(L, "hidlist", types.SimpleNamespace(enumerate=lambda vid=0: inventory)), \
                     patch.object(L.LogitechProvider, "_collections", return_value=cols):
                    [st] = L.LogitechProvider().poll()
                    res = L.set_device_dpi(inventory, st.dpi_target, 1200, 800, st.dpi["targetToken"], mode="stage", stage_index=2)
                self.assertFalse(res["success"])
                self.assertEqual(res["error"], want_err)
                self.assertEqual(res["outcomeUnknown"], want_unknown)
                self.assertEqual(state["fn12_calls"], [2])
                self.assertEqual(state["fn6_calls"], 0)

    def test_onboard_probe_transport_error_preserves_0x2202_poll_view(self):
        ch_cls, _state, inventory, cols = self._build_gpw4(onboard_probe_raises=True, current_dpi=800)
        with patch.object(L, "_Channel", ch_cls), \
             patch.object(L, "hidlist", types.SimpleNamespace(enumerate=lambda vid=0: inventory)), \
             patch.object(L.LogitechProvider, "_collections", return_value=cols):
            [st] = L.LogitechProvider().poll()
        self.assertIsNotNone(st.dpi)
        self.assertEqual((st.dpi["current"], st.dpi["canSet"], st.dpi["stageSource"]), (800, True, "quick"))
        self.assertFalse(st.dpi_target.get("onboard_mode", False))

    def test_explicit_hidpp_error_on_stage_switch_reports_readonly_not_unknown(self):
        ch_cls, state, inventory, cols = self._build_gpw4(fmt=6, mode=1, current_dpi=800, reject_fn6=True)
        with patch.object(L, "_Channel", ch_cls), \
             patch.object(L, "hidlist", types.SimpleNamespace(enumerate=lambda vid=0: inventory)), \
             patch.object(L.LogitechProvider, "_collections", return_value=cols):
            [st] = L.LogitechProvider().poll()
            res = L.set_device_dpi(inventory, st.dpi_target, 1600, 800, st.dpi["targetToken"], mode="stage", stage_index=2)
        self.assertFalse(res["success"])
        self.assertFalse(res["outcomeUnknown"])
        self.assertEqual(res["error"], "dpi_device_readonly")
        self.assertEqual(res["confirmedDpi"], 800)
        self.assertEqual(res["dpi"]["current"], 800)
        self.assertFalse(res["dpi"]["canSet"])

        # Server must mark stage-readonly device as canSet=False while preserving current=800
        eng = server.BatteryEngine()
        try:
            did = "device-" + ("9" * 24)
            tok = st.dpi["targetToken"]
            entry = {
                "id": did, "name": "PRO X SUPERLIGHT 2c", "kind": "mouse", "provider": "logitech",
                "physicalId": server.public_id("inst-gpw4"), "percent": 65, "online": True,
                "connectionState": "connected", "dpi": server.normalise_dpi(st.dpi, usable=True),
            }
            eng.previous[did] = dict(entry)
            eng.by_provider["logitech"] = {did: dict(entry)}
            eng.physical_by_id[did] = "inst-gpw4"
            eng.provider_by_id[did] = "logitech"
            eng.dpi_targets[did] = dict(st.dpi_target)
            with patch.object(eng._hidlist, "interface_paths", return_value={p["path"].decode().lower() for p in inventory}), \
                 patch.object(eng, "_single_reader", side_effect=[{"inventory": inventory}, dict(res, target=st.dpi_target)]):
                snap = eng.set_dpi(did, 1600, tok, 800, mode="stage", stage_index=2)
            self.assertFalse(snap["dpiResult"]["success"])
            self.assertFalse(snap["dpiResult"]["outcomeUnknown"])
            self.assertEqual(snap["dpiResult"]["error"], "dpi_device_readonly")
            self.assertFalse(eng.previous[did]["dpi"]["canSet"])
            self.assertEqual(eng.previous[did]["dpi"]["current"], 800)
            self.assertEqual(eng.previous[did]["dpi"]["error"], "dpi_device_readonly")
        finally:
            eng.close()

    def test_onboard_sector_patch_preserves_other_bytes_and_updates_v6_and_v1_dpi(self):
        for fmt, size, use_extended in ((7, 256, True), (4, 255, False)):
            with self.subTest(fmt=fmt, size=size, use_extended=use_extended):
                raw_sector = bytearray(profile_sector(fmt, [400, 800, 1200, 1600, 0] if fmt == 7 else [400, 0, 0, 0, 0], 1 if fmt == 7 else 0, size=size))
                # Inject distinctive macro/button bytes outside DPI table + LOD byte on V6 slot 1
                marker = bytes(range(0xA0, 0xB4))
                raw_sector[60:80] = marker
                if fmt == 7:
                    raw_sector[4 + 5 * 1 + 4] = 0x02
                crc = L._profile_crc(raw_sector)
                raw_sector[-2], raw_sector[-1] = (crc >> 8) & 0xFF, crc & 0xFF

                state = {
                    "dpi": 800 if fmt == 7 else 400,
                    "lod": 2,
                    "active_idx": 1 if fmt == 7 else 0,
                    "sector": bytes(raw_sector),
                    "write_buf": None,
                    "write_sector": None,
                    "write_len": 0,
                    "writes": [],
                }

                tester = self

                class _PatchChannel:
                    def remaining_writes(self):
                        return 60

                    def __init__(self, _short, _long):
                        self.long = self
                        self.error = False
                        self.error_code = 0
                        self.last_reply_length = 0

                    def close(self):
                        pass

                    def feature_index(self, _slot, feature_id):
                        table = {L.F_ROOT: 0, L.F_INFO: 2, L.F_NAME: 3, L.F_UNIFIED: 6, L.F_PROFILES: 13}
                        table[L.F_EXTENDED_DPI if use_extended else L.F_DPI] = 11
                        return table.get(feature_id, 0)

                    def identity(self, _slot):
                        return ("PRO X Wireless", "mouse", "F4B27001")

                    def request(self, _slot, feat, func, params=(), timeout=L.TIMEOUT):
                        self.error, self.error_code = False, 0
                        state["writes"].append((feat, func, list(params)))
                        if feat == L.F_ROOT and func == 1:
                            reply = [4, 5, 0]
                        elif feat == 2 and func == 0:
                            reply = [1, 0xF4, 0xB2, 0x70, 0x01]
                        elif feat == 3:
                            reply = [14] if func == 0 else (list(b"PRO X Wireless") if func == 1 else [3])
                        elif feat == 6 and func == 1:
                            reply = [99, 4, 0]
                        elif feat == 11:
                            if use_extended:
                                if func == 1:
                                    reply = [0, 0, 0x03]
                                elif func == 2:
                                    reply = [0, 0, 0, 0x00, 0x64, 0xE0, 0x32, 0x0C, 0x80, 0x00, 0x00]
                                elif func == 5:
                                    d = state["dpi"]
                                    reply = [0, d >> 8, d & 0xFF, 0, 0, d >> 8, d & 0xFF, 0, 0, state["lod"]]
                                elif func == 6:
                                    self.error, self.error_code = True, 0x05
                                    return None
                                else:
                                    return None
                            else:
                                if func == 0:
                                    reply = [1]
                                elif func == 1:
                                    reply = [0, 0x00, 0x64, 0xE0, 0x32, 0x64, 0x00, 0x00, 0x00]
                                elif func == 2:
                                    d = state["dpi"]
                                    reply = [0, d >> 8, d & 0xFF, 0x03, 0x20]
                                elif func == 3:
                                    # Volatile write ignored in onboard mode
                                    reply = [0]
                                else:
                                    return None
                        elif feat == 13:
                            if func == L.PROFILE_FN_INFO:
                                reply = [1, fmt, 1, 5, 1, 5, 16, 0, size, 10, 4]
                            elif func == L.PROFILE_FN_GET_MODE:
                                reply = [1]
                            elif func == L.PROFILE_FN_GET_CURRENT:
                                reply = [0x00, 0x01]
                            elif func == L.PROFILE_FN_MEMORY_READ:
                                off = (params[2] << 8) | params[3]
                                reply = list(state["sector"][off:off + 16])
                            elif func == L.PROFILE_FN_MEMORY_ADDR_WRITE:
                                state["write_sector"] = (params[0] << 8) | params[1]
                                state["write_len"] = (params[4] << 8) | params[5]
                                state["write_buf"] = bytearray()
                                reply = [0]
                            elif func == L.PROFILE_FN_MEMORY_WRITE:
                                state["write_buf"].extend(params[:16])
                                reply = [0]
                            elif func == L.PROFILE_FN_MEMORY_WRITE_END:
                                committed = bytes(state["write_buf"][:state["write_len"]])
                                tester.assertEqual(state["write_sector"], 1)
                                tester.assertEqual(len(committed), size)
                                tester.assertEqual(L._profile_crc(committed), (committed[-2] << 8) | committed[-1])
                                state["sector"] = committed
                                reply = [0]
                            elif func == L.PROFILE_FN_SET_CURRENT:
                                reply = [0]
                            elif func == L.PROFILE_FN_GET_DPI_INDEX:
                                reply = [state["active_idx"]]
                            elif func == L.PROFILE_FN_SET_DPI_INDEX:
                                state["active_idx"] = params[0]
                                decoded, _ = L.parse_onboard_dpi(state["sector"], fmt)
                                state["dpi"] = decoded[state["active_idx"]]
                                reply = [params[0]]
                            else:
                                return None
                        else:
                            return None
                        self.last_reply_length = len(reply)
                        return reply + [0] * max(0, 16 - len(reply))

                inventory = [
                    {"vendor_id": L.LOGITECH_VID, "product_id": 0xC094, "usage_page": 0xFF00, "usage": 1,
                     "path": rb"\\?\HID#VID_046D&PID_C094&MI_01&Col01#7&patch&0&0000#{x}", "physical_id": "inst-patch"},
                    {"vendor_id": L.LOGITECH_VID, "product_id": 0xC094, "usage_page": 0xFF00, "usage": 2,
                     "path": rb"\\?\HID#VID_046D&PID_C094&MI_01&Col02#7&patch&0&0001#{x}", "physical_id": "inst-patch"},
                ]
                cols = {(0xC094, "7&patch&0"): {1: inventory[0]["path"], 2: inventory[1]["path"]}}
                with patch.object(L, "_Channel", _PatchChannel), \
                     patch.object(L, "hidlist", types.SimpleNamespace(enumerate=lambda vid=0: inventory)), \
                     patch.object(L.LogitechProvider, "_collections", return_value=cols):
                    provider = L.LogitechProvider()
                    [st] = provider.poll()
                    self.assertTrue(st.dpi["canEditValue"])
                    new_target = 1050 if use_extended else 800
                    expected_now = 800 if fmt == 7 else 400
                    res = L.set_device_dpi(
                        inventory, st.dpi_target, new_target, expected_now, st.dpi["targetToken"],
                        mode="value" if use_extended else "stage",
                    )
                    [st_after] = provider.poll()
                if not use_extended:
                    self.assertFalse(res["success"])
                    self.assertEqual(res["error"], "dpi_target_changed")
                    self.assertIsNone(state["write_buf"])
                    self.assertEqual(state["sector"], bytes(raw_sector))
                    continue
                self.assertTrue(res["success"])
                self.assertEqual(res["confirmedDpi"], new_target)
                self.assertEqual(st_after.dpi["current"], new_target)
                if use_extended:
                    self.assertEqual(st_after.dpi["stages"], [400, 1050, 1200, 1600])
                self.assertEqual(state["sector"][60:80], marker)
                if fmt == 7:
                    self.assertEqual(state["sector"][4 + 5 * 1 + 4], 0x02)
                # fn 1 (setMode) is NEVER sent and sector 0 is NEVER written
                self.assertFalse(any(w[0] == 13 and w[1] == 1 for w in state["writes"]))


class AulaWiredRetirement2738Tests(unittest.TestCase):
    def test_wired_2712_and_273b_are_ignored_while_0c45_fefc_stays_active(self):
        wired_2712 = {
            "vendor_id": 0x38A6, "product_id": 0x2712, "usage_page": 0xFF68, "usage": 0x0061,
            "interface_number": 2, "input_report_length": 65, "output_report_length": 65,
            "input_report_sizes": {"0": 65}, "output_report_sizes": {"0": 65},
            "product_string": "AULA F87ProV2C",
            "physical_id": r"pnp:usb\vid_38a6&pid_2712\wired", "path": b"wired-2712",
        }
        wired_273b = dict(
            wired_2712, product_id=0x273B, product_string="AULA NOVA98",
            physical_id=r"pnp:usb\vid_38a6&pid_273b\wired", path=b"wired-273b",
        )
        dongle_80 = {
            "vendor_id": 0x0C45, "product_id": 0xFEFC, "usage_page": 0xFF80, "usage": 0x0001,
            "interface_number": 2, "input_report_length": 33, "output_report_length": 33,
            "input_report_sizes": {"0": 33}, "output_report_sizes": {"0": 33},
            "product_string": "AULA F87ProV2C Dongle",
            "physical_id": r"pnp:usb\vid_0c45&pid_fefc\dongle", "path": b"dongle-fefc",
        }
        self.assertFalse(AF.is_candidate_info(wired_2712))
        self.assertFalse(AF.is_candidate_info(wired_273b))
        self.assertTrue(AF.is_candidate_info(dongle_80))

        reply_80 = bytearray(32)
        reply_80[0:4] = b"\x55\x10\x18\x00"
        reply_80[12:16] = b"\xA6\x38\x12\x27"
        reply_80[25] = 80
        opened = []

        class _Dev:
            def open_path(self, p):
                opened.append(p)

            def write(self, data):
                return len(data)

            def read(self, _n, _ms=0):
                return list(reply_80)

            def close(self):
                pass

        with patch.object(AF.hidlist, "enumerate", side_effect=lambda vid=0: [dongle_80] if vid == 0x0C45 else [wired_2712, wired_273b]), \
             patch.object(battery_hid.hid, "device", return_value=_Dev()):
            statuses = AF.AulaF87V2CProvider().poll()
        self.assertEqual([(s.name, s.level) for s in statuses], [("AULA F87 Pro V2 C", 80)])
        self.assertEqual(opened, [b"dongle-fefc"])


if __name__ == "__main__":
    unittest.main()

"""Offline regression tests for 2026-12-07 Wave 3 deep triage (PR #1881 & #2221-#2230)."""
from __future__ import annotations

import unittest
from unittest.mock import patch

import families
import server
from providers import flydigi, gamesir, logitech as L, pulsar
from test_logitech_dpi import profile_sector


class Wave3LogitechOnboardDpiFallbackTests(unittest.TestCase):
    def _setup_hero2_onboard_mouse(self, *, onboard_stages=(400, 800, 1600, 3200, 0), current_dpi=800, mode=1):
        """Mock a HERO 2 (0x2202 + 0x8100) mouse in Onboard Memory Mode where 0x2202 fn 6 is rejected."""
        sector = profile_sector(7, list(onboard_stages), 1)
        state = {"dpi": current_dpi, "lod": 2, "set_index_calls": [], "writes": []}

        class _Hero2Channel:
            def __init__(self, _short, _long):
                self.error = False
                self.error_code = 0

            def close(self):
                pass

            def feature_index(self, _slot, feature_id):
                return {
                    L.F_ROOT: 0,
                    L.F_INFO: 2,
                    L.F_DPI: 0,
                    L.F_EXTENDED_DPI: 11,
                    L.F_PROFILES: 13,
                }.get(feature_id, 0)

            def identity(self, _slot):
                return ("PRO X SUPERLIGHT 2c", "mouse", "AABBCCDD")

            def request(self, _slot, feat, func, params=(), timeout=L.TIMEOUT):
                state["writes"].append((feat, func, list(params)))
                if feat == L.F_ROOT and func == 1:
                    return [4, 5, 0]
                if feat == 2 and func == 0:
                    return [0, 0xAA, 0xBB, 0xCC, 0xDD]
                if feat == 11:
                    if func == 1:
                        return [0, 0, 0x03]  # has_y + has_lod
                    if func == 2:
                        # range 100..3200 step 50 -> 0xE032, then terminator 0x0000
                        return [0, 0, 0, 0x00, 0x64, 0xE0, 0x32, 0x0C, 0x80, 0x00, 0x00]
                    if func == 5:
                        d = state["dpi"]
                        return [0, d >> 8, d & 0xFF, 0, 0, d >> 8, d & 0xFF, 0, 0, state["lod"]]
                    if func == 6:
                        # Onboard Memory Mode rejects volatile 0x2202 fn 6!
                        self.error, self.error_code = True, 0x05
                        return None
                if feat == 13:
                    if func == L.PROFILE_FN_INFO:
                        return [0, 7, 0, 0, 0, 0, 0, len(sector) >> 8, len(sector) & 0xFF]
                    if func == L.PROFILE_FN_GET_MODE:
                        return [mode]
                    if func == L.PROFILE_FN_GET_CURRENT:
                        return [0x00, 0x01]
                    if func == L.PROFILE_FN_MEMORY_READ:
                        off = (params[2] << 8) | params[3]
                        return list(sector[off:off + 16])
                    if func == L.PROFILE_FN_SET_DPI_INDEX:
                        idx = params[0]
                        state["set_index_calls"].append(idx)
                        state["dpi"] = onboard_stages[idx]
                        return [idx]
                return None

        target = {
            "provider": "logitech", "pid": 0xC54D, "instance": "inst-1", "slot": 1,
            "unit": "AABBCCDD", "name": "PRO X SUPERLIGHT 2c", "sensor": 0,
            "long_path": b"long-path", "short_path": b"short-path",
        }
        inventory = [
            {"vendor_id": L.LOGITECH_VID, "product_id": 0xC54D, "usage_page": 0xFF00, "usage": 1,
             "path": b"short-path", "physical_id": "inst-1"},
            {"vendor_id": L.LOGITECH_VID, "product_id": 0xC54D, "usage_page": 0xFF00, "usage": 2,
             "path": b"long-path", "physical_id": "inst-1"},
        ]
        token = L._target_token(target)
        return _Hero2Channel, state, inventory, target, token

    def test_issue2228_onboard_mode_switches_existing_stage_via_fn12_without_flash_or_mode_write(self):
        ch_cls, state, inventory, target, token = self._setup_hero2_onboard_mouse(
            onboard_stages=(400, 800, 1600, 3200, 0), current_dpi=800, mode=1,
        )
        with patch.object(L, "_Channel", ch_cls), \
             patch.object(L.LogitechProvider, "_collections", return_value={(0xC54D, "inst-1"): {1: b"short-path", 2: b"long-path"}}):
            res = L.set_device_dpi(inventory, target, 1600, 800, token, mode="value")
        self.assertTrue(res["success"])
        self.assertEqual(res["confirmedDpi"], 1600)
        self.assertIsNone(res["error"])
        self.assertEqual(state["set_index_calls"], [2])
        # Never calls fn 1 (setMode), fn 3 (setCurrentProfile), or fn 6/7/8 (flash writes) on 0x8100.
        forbidden = [w for w in state["writes"] if w[0] == 13 and w[1] in (1, 3, 6, 7, 8)]
        self.assertEqual(forbidden, [])

    def test_issue2228_custom_value_outside_onboard_stages_stays_readonly(self):
        ch_cls, state, inventory, target, token = self._setup_hero2_onboard_mouse(
            onboard_stages=(400, 800, 1600, 3200, 0), current_dpi=800, mode=1,
        )
        with patch.object(L, "_Channel", ch_cls), \
             patch.object(L.LogitechProvider, "_collections", return_value={(0xC54D, "inst-1"): {1: b"short-path", 2: b"long-path"}}):
            res = L.set_device_dpi(inventory, target, 1200, 800, token, mode="value")
        self.assertFalse(res["success"])
        self.assertEqual(res["error"], "dpi_device_readonly")
        self.assertEqual(res["confirmedDpi"], 800)
        self.assertEqual(state["set_index_calls"], [])


class Wave3DevicesAndGamepadsTests(unittest.TestCase):
    def test_issue2228_atk_11d9_shared_model_name(self):
        self.assertEqual(pulsar.PIDS[0x373B][0x11D9], "ATK 烈空 F1 V2 / 魂 Ghost")

    def test_issue2230_xiberia_s21gs_enrolled(self):
        loaded = families.builtin_families()
        self.assertIsNone(loaded["xiberia_actions_4801"].device_for(0x10D6, 0x4801, "S21GS"))
        dev = loaded["xiberia_actions_4801"].device_for(0x36F9, 0xF039, "S21GS")
        self.assertIsNotNone(dev)
        self.assertEqual(dev.name, "XIBERIA S21GS")

    def test_issue2214_2210_gamesir_10bd_and_reject_offline_zero_percent(self):
        self.assertIn(0x10BD, gamesir.STATUS_PAD_PIDS)
        self.assertIn(0x10BD, gamesir.PIDS)
        # Discharging 0% on Report 0x12 is rejected as asleep/disconnected (#2210)
        off_frame = bytearray(64)
        off_frame[0] = 0x12
        off_frame[1] = 0x80
        off_frame[35] = 0x00
        off_frame[36] = 0x00
        self.assertIsNone(gamesir.parse_report12_reply(bytes(off_frame)))
        # Charging 0% stays accepted
        chg_zero = bytearray(off_frame)
        chg_zero[35] = 0x01
        self.assertEqual(gamesir.parse_report12_reply(bytes(chg_zero)), (0, True))
        # Normal discharging 77% stays accepted
        ok_frame = bytearray(off_frame)
        ok_frame[36] = 77
        self.assertEqual(gamesir.parse_report12_reply(bytes(ok_frame)), (77, False))

    def test_flydigi_direwolf4_enrolled(self):
        for pid in (0x2414, 0x2601):
            self.assertIn(pid, flydigi.PIDS)
            self.assertIn(pid, flydigi.UNNUMBERED_PIDS)

    def test_pr1881_atk_axe_gamepad_candidate_gate_and_xinput_suppression(self):
        self.assertIn("atk_axe_gamepad", server.CANDIDATE_GATED_PROVIDERS)
        self.assertIn("atk_axe_gamepad", server.GAMEPAD_PROVIDERS)
        self.assertIn("atk_axe_gamepad", server.DEDICATED_GAMEPAD_PROVIDERS)
        devices = {
            "atk_axe": {"id": "atk_axe", "provider": "atk_axe_gamepad", "kind": "gamepad", "online": True, "percent": 67},
            server.public_id("xinput:0"): {"id": server.public_id("xinput:0"), "provider": "xinput", "kind": "gamepad", "online": True, "percent": None},
            server.public_id("xinput:1"): {"id": server.public_id("xinput:1"), "provider": "xinput", "kind": "gamepad", "online": True, "percent": 70},
        }
        visible = server.suppress_dedicated_gamepad_xinput(devices)
        self.assertIn("atk_axe", visible)
        self.assertNotIn(server.public_id("xinput:0"), visible)
        # Real wireless Xbox controller with a battery reading must NOT be hidden.
        self.assertIn(server.public_id("xinput:1"), visible)


if __name__ == "__main__":
    unittest.main()

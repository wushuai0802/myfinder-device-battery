"""Offline regression tests for HUAWEI CD28S proof, Moon75 2.4G (36B0:2003), and GameSir Cyclone 2 (3537:0575)."""
from __future__ import annotations

from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import _hidstub  # noqa: E402, F401
import families  # noqa: E402
import known_ids  # noqa: E402
from providers import gamesir, pmo_keyboard as P  # noqa: E402


def _moon75_info(pid=0x2003, product="Moon75 2.4G", **overrides):
    info = {
        "vendor_id": 0x36B0,
        "product_id": pid,
        "product_string": product,
        "usage_page": 0xFF60,
        "usage": 0x0061,
        "input_report_length": 33,
        "output_report_length": 33,
        "input_report_sizes": {"0": 33},
        "output_report_sizes": {"0": 33},
        "path": f"\\\\?\\hid#vid_36b0&pid_{pid:04x}&mi_01#moon75".encode("ascii"),
        "physical_id": rf"pnp:usb\vid_36b0&pid_{pid:04x}\199712170414",
    }
    info.update(overrides)
    return info


class Moon75RdrTests(unittest.TestCase):
    def test_2003_is_shared_unindexed_and_product_string_gated(self):
        self.assertIn((0x36B0, 0x2003), known_ids.SHARED_UNINDEXED)
        self.assertTrue(P.matches_collection(_moon75_info(0x2003, "Moon75 2.4G")))
        self.assertTrue(P.matches_collection(_moon75_info(0x2003, "moon75 wireless")))
        self.assertFalse(P.matches_collection(_moon75_info(0x2003, "2.4G Dongle")))
        self.assertFalse(P.matches_collection(_moon75_info(0x2003, "")))
        self.assertTrue(P.matches_collection(_moon75_info(0x2018, "Moon75", input_report_length=65,
                                                          output_report_length=65,
                                                          input_report_sizes={"0": 65},
                                                          output_report_sizes={"0": 65})))

    def test_moon75_2003_handles_0f_status_and_silent_start_comm(self):
        """Replays real MR HUB 2.4G trace: silent 0x10 -> 0x30 returns 0x0F -> re-send 0x10 -> 0x30 returns 100%."""
        info = _moon75_info()
        status_0f = bytearray(32)
        status_0f[:8] = bytes((0xAA, 0x30, 0x00, 0x00, 0x18, 0x00, 0x00, 0x0F))
        real_reply = bytes([0xAA, 0x30, 0x00, 0x00, 0x18, 0x00, 0x00, 0x55, 100, 0] + [0] * 22)
        writes = []
        queue = []

        class Handle:
            def open_path(self, path):
                self.path = path

            def write(self, data):
                raw = bytes(data)
                writes.append(raw[:6])
                if raw[2] == P.CMD_START_COMM:
                    queue[:] = []
                elif raw[2] == P.CMD_GET_BATTERY_STATUS:
                    if sum(1 for w in writes if w[2] == P.CMD_GET_BATTERY_STATUS) == 1:
                        queue[:] = [bytes(status_0f)]
                    else:
                        queue[:] = [real_reply]
                return len(raw)

            def read(self, size, timeout):
                if timeout == P.DRAIN_TIMEOUT_MS:
                    return b""
                return queue.pop(0) if queue else b""

            def close(self):
                pass

        prov = P.PmoKeyboardProvider()
        with patch.object(P.hid, "device", return_value=Handle()), \
             patch.object(P.hidlist, "enumerate", return_value=[info]), \
             patch.object(P, "time", SimpleNamespace(monotonic=lambda: 10.0, sleep=lambda _s: None)):
            statuses = prov.poll()

        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging, st.charging_known, st.kind),
                         ("Moon75 2.4G", 100, False, True, "keyboard"))
        # 2.4G receiver skips CMD_STOP_COMM and sends len=0 for CMD_START_COMM
        self.assertEqual([w[2] for w in writes], [0x10, 0x30, 0x10, 0x30])
        self.assertEqual(writes[0], bytes((0x00, 0xAA, 0x10, 0x00, 0x00, 0x00)))
        self.assertEqual(writes[1], bytes((0x00, 0xAA, 0x30, 0x00, 0x00, 0x18)))

    def test_moon75_start_comm_write_failure_still_queries_battery_and_retries(self):
        """Red-Line-1: failed prelude 0x10 write or first 0x30 write must still attempt battery query & retry."""
        info = _moon75_info()
        real_reply = bytes([0xAA, 0x30, 0x00, 0x00, 0x18, 0x00, 0x00, 0x55, 88, 1] + [0] * 22)
        writes = []
        queue = []

        class Handle:
            def open_path(self, path):
                self.path = path

            def write(self, data):
                raw = bytes(data)
                writes.append(raw[2])
                if raw[2] == P.CMD_START_COMM:
                    return -1  # prelude write fails -> must still proceed to 0x30
                if sum(1 for c in writes if c == P.CMD_GET_BATTERY_STATUS) == 1:
                    return -1  # first 0x30 write fails -> must retry on attempt 2
                queue[:] = [real_reply]
                return len(raw)

            def read(self, size, timeout):
                if timeout == P.DRAIN_TIMEOUT_MS:
                    return b""
                return queue.pop(0) if queue else b""

            def close(self):
                pass

        prov = P.PmoKeyboardProvider()
        with patch.object(P.hid, "device", return_value=Handle()), \
             patch.object(P.hidlist, "enumerate", return_value=[info]), \
             patch.object(P, "time", SimpleNamespace(monotonic=lambda: 10.0, sleep=lambda _s: None)):
            statuses = prov.poll()

        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging, statuses[0].charging_known), (88, True, True))
        self.assertEqual(writes, [0x10, 0x30, 0x10, 0x30])

    def test_evo75_3002_is_excluded_without_opening_hid(self):
        info = _moon75_info(
            product_id=0x3002,
            product_string="EVO75 2.4G",
            path=rb"\\?\hid#vid_36b0&pid_3002&mi_01#evo75",
            physical_id=r"pnp:usb\vid_36b0&pid_3002\evo75",
        )
        self.assertFalse(P.matches_collection(info))
        prov = P.PmoKeyboardProvider()
        with patch.object(P.hidlist, "enumerate", return_value=[info]), \
             patch.object(P.hid_guard, "open_device") as open_mock:
            self.assertEqual(prov.poll(), [])
        open_mock.assert_not_called()


class Cyclone2FallbackTests(unittest.TestCase):
    def test_cyclone2_0575_falls_back_to_f2_and_survives_high_rate_0x10_stream(self):
        info = {
            "vendor_id": 0x3537,
            "product_id": 0x0575,
            "product_string": "GameSir-Cyclone 2",
            "usage_page": 0xFFF0,
            "usage": 0x0040,
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"16": 64, "18": 64},
            "output_report_sizes": {"15": 64},
            "path": rb"\\?\hid#vid_3537&pid_0575&col03#cyclone2",
            "physical_id": r"pnp:usb\vid_3537&pid_0575\cyclone2",
        }
        writes = []
        frame10 = bytes((0x10,)) + bytes(63)
        frame12 = bytearray(64)
        frame12[0] = 0x12
        frame12[1] = 0x80
        frame12[35] = 0x00
        frame12[36] = 68

        class Handle:
            def __init__(self):
                self._queue = []

            def open_path(self, path):
                self.path = path

            def write(self, data):
                raw = bytes(data)
                writes.append(raw[:2])
                if raw[1] == 0x03:
                    return -1  # Red-Line-1: failed 0x03 write must still try fallback 0xF2
                if raw[1] == 0xF2:
                    self._queue = [frame10] * 40 + [bytes(frame12)]
                else:
                    self._queue = []
                return len(raw)

            def read(self, size, timeout):
                if timeout == 1:
                    return b""
                return self._queue.pop(0) if self._queue else b""

            def close(self):
                pass

        prov = gamesir.GameSirProvider()
        with patch.object(gamesir, "open_hid_device", side_effect=lambda *a, **k: Handle()), \
             patch.object(gamesir.hidlist, "enumerate", return_value=[info]):
            statuses = prov.poll()

        self.assertEqual(writes, [b"\x0f\x03", b"\x0f\xf2"])
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging, st.charging_known, st.kind),
                         ("GameSir Cyclone 2", 68, False, True, "gamepad"))


class HuaweiCd28sProofTests(unittest.TestCase):
    def test_huawei_cd28s_selected_when_single_id_caps_proof_populated(self):
        loaded = families.builtin_families()
        fam = loaded["huawei_cd28s"]
        row = {
            "vendor_id": 0x12D1,
            "product_id": 0x10DB,
            "product_string": "HUAWEI Mouse CD28S",
            "interface_number": 1,
            "usage_page": 0xFFB3,
            "usage": 0x0001,
            "path": rb"\\?\hid#vid_12d1&pid_10db&mi_01&col05#cd28s",
            "physical_id": r"pnp:usb\vid_12d1&pid_10db\cd28s",
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"5": 64},
            "output_report_sizes": {"5": 64},
        }
        self.assertTrue(families.proven(fam, row))
        chosen, notes = families.select([row])
        self.assertEqual(len(chosen), 1, notes)
        self.assertEqual(chosen[0][0].id, "huawei_cd28s")


if __name__ == "__main__":
    unittest.main()

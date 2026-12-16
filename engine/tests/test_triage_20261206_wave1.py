"""Offline regression tests for 2026-12-06 Morning Triage Wave 1 adaptations & fixes."""
from __future__ import annotations

from pathlib import Path
import sys
import types
import unittest
from unittest.mock import patch

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import _hidstub  # noqa: F401, E402
import families  # noqa: E402
import hid_guard as HG  # noqa: E402
from providers import (  # noqa: E402
    acer_okr239,
    aula_keyboard,
    bloody_r72pro,
    families as families_provider,
    hyperx,
    mchose_qhw_keyboard,
    pulsar,
)
from test_families import FakeDevice, collection, poll as poll_families  # noqa: E402


class _MockHidDevice:
    def __init__(self, replies_by_path):
        self.replies_by_path = replies_by_path
        self.path = None
        self.writes = []
        self.features = []
        self.closed = False

    def open_path(self, path):
        self.path = path

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def send_feature_report(self, data):
        self.features.append(bytes(data))
        return len(data)

    def read(self, length, timeout_ms=0):
        queue = self.replies_by_path.get(self.path)
        if queue:
            return list(queue.pop(0))
        return []

    def close(self):
        self.closed = True


class Triage20261206Wave1Tests(unittest.TestCase):
    def test_mchose_g87_v3_and_vk99_pro_and_pulsar_expansions(self):
        # 1. #1883 / #1999 / #2016: MCHOSE G87 V3 2.4G
        self.assertEqual(
            mchose_qhw_keyboard.MchoseQhwKeyboardProvider.products["MCHOSE G87 V3 2.4G"],
            "MCHOSE G87 V3",
        )
        # 2. PR #1994: Valkyrie VK99 Pro (05AC:024F)
        self.assertIn("VK99Pro Wireless Receiver", aula_keyboard.F108_PRODUCTS)
        self.assertEqual(
            aula_keyboard.AulaF108ProProvider().device_name(
                {"vendor_id": 0x05AC, "product_id": 0x024F, "product_string": "VK99Pro Wireless Receiver"}
            ),
            "瓦尔基里 VK99 Pro",
        )
        # 3. #2002 ATK Zero & #1987 EXX Alpha 6
        for pid in (0x1155, 0x124F, 0x12CD):
            self.assertIn(pid, pulsar.NANO_PIDS[0x373B])
        self.assertIn(0xFB5F, pulsar.PIDS[0x3554])
        self.assertIn((0x3554, 0xFB5F), pulsar.STRICT_COMPX_IDS)

    def test_hyperx_cloud_stinger_2_uses_20b_request_and_rate_gate(self):
        self.assertIn(0x0D93, hyperx.PIDS)
        self.assertEqual(len(hyperx.make_request(hyperx.CMD_LEVEL, 20)), 20)
        self.assertEqual(len(hyperx.make_request(hyperx.CMD_LEVEL)), 52)

        path = b"\\\\?\\hid#vid_03f0&pid_0d93&mi_03&col03#1"
        inv = [{
            "vendor_id": 0x03F0,
            "product_id": 0x0D93,
            "interface_number": 3,
            "usage_page": 0xFF90,
            "usage": 0x0303,
            "output_report_length": 20,
            "input_report_length": 20,
            "path": path,
            "physical_id": "pnp:usb\\vid_03f0&pid_0d93\\1",
        }]
        sent = []

        class _Dev:
            def open_path(self, p):
                self._p = p

            def write(self, data):
                sent.append(list(data))
                self._cmd = data[3]
                return len(data)

            def read(self, n, t):
                if self._cmd == hyperx.CMD_LEVEL:
                    return [0x06, 0xFF, 0xBB, 0x02, 0, 0x0F, 0xA0, 84] + [0] * 12
                return [0x06, 0xFF, 0xBB, 0x03, 0x01] + [0] * 15

            def close(self):
                pass

        prov = hyperx.HyperXProvider()
        with patch.object(hyperx.hidlist, "enumerate", return_value=inv), \
                patch.object(hyperx.hid, "device", _Dev), \
                patch.object(hyperx.time, "sleep"):
            [st1] = prov.poll()
            self.assertEqual((st1.name, st1.level, st1.charging, st1.charging_known),
                             ("HyperX Cloud Stinger 2 Wireless", 84, True, True))
            self.assertEqual(len(sent), 2)
            self.assertEqual(len(sent[0]), 20)
            # Immediate second poll is rate-gated (reuses cached status, 0 extra writes!)
            [st2] = prov.poll()
            self.assertEqual(st2.level, 84)
            self.assertEqual(len(sent), 2)

    def test_hyperx_short_write_aborts_before_sleep_and_read_and_guards_malformed_inventory(self):
        path = b"\\\\?\\hid#vid_03f0&pid_0696&mi_03&col03#1"

        # 1. Short/failed write (-1, 0, False, or < len - 1) aborts immediately without sleeping or reading
        for bad_written in (-1, 0, False, 10):
            calls = {"sleep": 0, "read": 0, "close": 0}

            class _ShortWriteDev:
                def open_path(self, p):
                    self._p = p

                def write(self, data):
                    return bad_written

                def read(self, n, t):
                    calls["read"] += 1
                    return [0x06, 0xFF, 0xBB, 0x02, 0, 0x0F, 0xA0, 77] + [0] * 12

                def close(self):
                    calls["close"] += 1
                    raise OSError("close boom")

            prov = hyperx.HyperXProvider()
            inv = [{
                "vendor_id": 0x03F0,
                "product_id": 0x0696,
                "interface_number": 3,
                "usage_page": 0xFF90,
                "usage": 0x0303,
                "path": path,
            }]
            with patch.object(hyperx.hidlist, "enumerate", return_value=inv), \
                    patch.object(hyperx.hid, "device", _ShortWriteDev), \
                    patch.object(hyperx.time, "sleep", side_effect=lambda _s: calls.__setitem__("sleep", calls["sleep"] + 1)):
                self.assertEqual(prov.poll(), [])
            self.assertEqual(calls["sleep"], 0)
            self.assertEqual(calls["read"], 0)
            self.assertEqual(calls["close"], 1)
            diag = "\n".join(prov.diagnostics())
            self.assertIn("short write", diag)
            self.assertIn("close: close boom", diag)

        # 2. Malformed inventory (non-dict, None/bool/unhashable fields, NUL/empty path, None usage formatting)
        malformed_inv = [
            "not-a-dict",
            {"product_id": [0x0696], "path": path, "usage_page": 0xFF90, "usage": 0x0303},
            {"product_id": 0x0696, "path": b"", "usage_page": 0xFF90, "usage": 0x0303},
            {"product_id": 0x0696, "path": b"bad\x00path", "usage_page": 0xFF90, "usage": 0x0303},
            {"product_id": 0x0696, "path": b"other", "usage_page": None, "usage": None},
            {"product_id": 0x0696, "path": bytearray(path), "usage_page": 0xFF90, "usage": 0x0303},
        ]

        class _LevelOnlyDev:
            def open_path(self, p):
                self._p = p

            def write(self, data):
                self._cmd = data[3]
                return len(data) - 1  # hidapi report-ID-stripped full write is accepted

            def read(self, n, t):
                if self._cmd == hyperx.CMD_LEVEL:
                    return [0x06, 0xFF, 0xBB, 0x02, 0, 0x0F, 0xA0, 62] + [0] * 12
                return []

            def close(self):
                pass

        prov = hyperx.HyperXProvider()
        # First check _pick safely formats None usage_page/usage without TypeError
        self.assertIsNone(prov._pick([{"usage_page": None, "usage": None}]))
        self.assertTrue(any("None:None" in line for line in prov.diagnostics()))

        # Then poll with malformed_inv + bytearray path + missing charging reply -> charging=False, charging_known=False
        with patch.object(hyperx.hidlist, "enumerate", return_value=malformed_inv), \
                patch.object(hyperx.hid, "device", _LevelOnlyDev), \
                patch.object(hyperx.time, "sleep"):
            [st] = prov.poll()
            self.assertEqual((st.level, st.charging, st.charging_known), (62, False, False))

        # 3. hid_guard.open_device() error is caught per device instead of escaping poll()
        with patch.object(hyperx.hidlist, "enumerate", return_value=[malformed_inv[-1]]), \
                patch.object(hyperx.hid_guard, "open_device", side_effect=OSError("guard open fail")):
            self.assertEqual(prov.poll(), [])
            self.assertTrue(any("open: guard open fail" in line for line in prov.diagnostics()))

    def test_razer_kraken_v4_accepts_non_60_reply_and_payload_only_xor_single_send(self):
        row = collection(
            vendor_id=0x1532, product_id=0x056C, product_string="Razer Kraken V4 - Chat",
            usage_page=0xFF14, usage=1, path=b"rz-kv4",
            physical_id=r"pnp:usb\vid_1532&pid_056c\dev1",
            input_report_length=64, output_report_length=64,
            input_report_sizes={"2": 64}, output_report_sizes={"2": 64},
        )
        # Case A: reply with r[2] == 0x00 (upper bits not 0x60), count=2, and payload-only XOR
        # (xor(0..62) == 0x02). Must succeed on a SINGLE battery-query send!
        frame = bytearray(64)
        frame[0], frame[2], frame[9], frame[10], frame[11], frame[12], frame[13] = (
            0x02, 0x00, 0x80, 0x21, 0x01, 0x02, 68
        )
        xor_payload = 0
        for b in frame[1:62]:
            xor_payload ^= b
        frame[62] = xor_payload
        dev = FakeDevice(replies=[b"", bytes(frame)])
        statuses, _ = poll_families([row], dev)
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 68)
        self.assertEqual(len(dev.writes), 1)

        # Case B: bad checksum frame must be rejected (zero false positives)
        bad = bytearray(frame)
        bad[62] ^= 0xFF
        dev_bad = FakeDevice(replies=[b"", bytes(bad), b""])
        statuses_bad, _ = poll_families([row], dev_bad)
        self.assertEqual(statuses_bad, [])
        self.assertEqual(len(dev_bad.writes), 1)

    def test_bloody_r72pro_cached_direct_unlinked_and_hid_guard(self):
        # 1. hid_guard strict 2-frame Feature allowlist + Output write forbidden
        pol = HG.policy_for("bloody_r72pro", allowed_paths=HG.UNRESTRICTED_PATHS)
        self.assertIsNone(pol.feature_validator(bloody_r72pro.CMD_CACHED))
        self.assertIsNone(pol.feature_validator(bloody_r72pro.CMD_DIRECT))
        self.assertIsNotNone(pol.feature_validator(bytes((0x00, 0x99)) + bytes(7)))
        self.assertIsNotNone(pol.write_validator(bloody_r72pro.CMD_CACHED))

        w_path = b"\\\\?\\hid#vid_1956&pid_3064&mi_01&col02#1"
        r_path = b"\\\\?\\hid#vid_1956&pid_3064&mi_01&col01#1"
        phys = "pnp:usb\\vid_1956&pid_3064\\dev1"
        inv = [
            {"vendor_id": 0x1956, "product_id": 0x3064, "usage_page": 0xFF02, "usage": 1,
             "feature_report_length": 9, "path": w_path, "physical_id": phys},
            {"vendor_id": 0x1956, "product_id": 0x3064, "usage_page": 0xFF01, "usage": 1,
             "input_report_length": 8, "path": r_path, "physical_id": phys},
        ]

        # 2. Cached reply on FF01:0001 (06 56 50 -> 80%)
        replies = {r_path: [b"", bytes((0x06, 0x56, 0x50, 0, 0, 0, 0, 0))]}
        created = []

        def fake_open(_name):
            d = _MockHidDevice(replies)
            created.append(d)
            return d

        with patch.object(bloody_r72pro.hidlist, "enumerate", return_value=inv), \
                patch.object(bloody_r72pro.hid_guard, "open_device", side_effect=fake_open):
            [st] = bloody_r72pro.BloodyR72ProProvider().poll()
            self.assertEqual((st.level, st.online, st.kind, st.charging_known), (80, True, "mouse", False))
            self.assertEqual(created[0].features, [bloody_r72pro.CMD_CACHED])

        # 3. Cached 0% falls back to CMD_DIRECT instead of reporting false 0%
        replies_zero = {
            r_path: [b"", bytes((0x06, 0x56, 0x00, 0, 0, 0, 0, 0))],
            w_path: [b"", bytes((0x8B, 0x4A, 0, 0, 0, 0, 0, 0))],
        }
        with patch.object(bloody_r72pro.hidlist, "enumerate", return_value=inv), \
                patch.object(bloody_r72pro.hid_guard, "open_device", side_effect=lambda _n: _MockHidDevice(replies_zero)), \
                patch.object(bloody_r72pro, "CACHED_WAIT_S", 0.02):
            [st_fb] = bloody_r72pro.BloodyR72ProProvider().poll()
            self.assertEqual((st_fb.level, st_fb.online), (0x4A, True))

        # 4. Direct fallback unlinked (8B 01 -> online=False, level=None, level_unavailable=True)
        replies_unlinked = {w_path: [b"", bytes((0x8B, 0x01, 0, 0, 0, 0, 0, 0))]}
        with patch.object(bloody_r72pro.hidlist, "enumerate", return_value=[inv[0]]), \
                patch.object(bloody_r72pro.hid_guard, "open_device", side_effect=lambda _n: _MockHidDevice(replies_unlinked)):
            [st_off] = bloody_r72pro.BloodyR72ProProvider().poll()
            self.assertFalse(st_off.online)
            self.assertIsNone(st_off.level)
            self.assertTrue(st_off.level_unavailable)

        # 5. Missing feature_report_length fails closed (nothing sent)
        inv_unproven = [dict(inv[0])]
        inv_unproven[0].pop("feature_report_length")
        with patch.object(bloody_r72pro.hidlist, "enumerate", return_value=inv_unproven), \
                patch.object(bloody_r72pro.hid_guard, "open_device") as mock_open:
            self.assertEqual(bloody_r72pro.BloodyR72ProProvider().poll(), [])
            mock_open.assert_not_called()

        # 6. Opening r_dev failure still cleanly closes already-opened w_dev
        opened = []

        def open_second_fails(_name):
            d = _MockHidDevice({})
            if len(opened) == 1:
                def fail_open(_path):
                    raise OSError("r_dev open failed")
                d.open_path = fail_open
            opened.append(d)
            return d

        with patch.object(bloody_r72pro.hidlist, "enumerate", return_value=inv), \
                patch.object(bloody_r72pro.hid_guard, "open_device", side_effect=open_second_fails):
            self.assertEqual(bloody_r72pro.BloodyR72ProProvider().poll(), [])
            self.assertEqual(len(opened), 2)
            self.assertTrue(opened[0].closed)

    def test_acer_okr239_wireless_combo_wired_reuse_and_hid_guard(self):
        # 1. hid_guard strict 1-frame Output allowlist + Feature write forbidden
        pol = HG.policy_for("acer_okr239", allowed_paths=HG.UNRESTRICTED_PATHS)
        self.assertIsNone(pol.write_validator(acer_okr239.QUERY))
        self.assertIsNotNone(pol.write_validator(bytes((0x00, 0x55, 0x31)) + bytes(62)))
        self.assertIsNotNone(pol.feature_validator(acer_okr239.QUERY))

        rx_path = b"\\\\?\\hid#vid_a8a6&pid_3353&mi_02#dev1"
        rx_phys = "pnp:usb\\vid_a8a6&pid_3353\\dev1"
        wired_path = b"\\\\?\\hid#vid_a8a6&pid_3352&mi_02#dev2"
        wired_phys = "pnp:usb\\vid_a8a6&pid_3352\\dev2"
        inv_rx = [{
            "vendor_id": 0xA8A6, "product_id": 0x3353, "interface_number": 2,
            "usage_page": 0xFF01, "usage": 0x0010,
            "input_report_length": 65, "output_report_length": 65,
            "path": rx_path, "physical_id": rx_phys,
        }]
        inv_both = inv_rx + [{
            "vendor_id": 0xA8A6, "product_id": 0x3352, "interface_number": 2,
            "usage_page": 0xFF01, "usage": 0x0010,
            "input_report_length": 65, "output_report_length": 65,
            "path": wired_path, "physical_id": wired_phys,
        }]

        mouse_frame = bytes((0xAA, 0x30, 0xA5, 0x8C, 0x38, 0x01, 0x01, 0x01, 81, 0x00)).ljust(64, b"\x00")
        kbd_frame = bytes((0xAA, 0x30, 0xA5, 0x96, 0x2E, 0x01, 0x01, 0x01, 100, 0x01)).ljust(64, b"\x00")
        wired_mouse_frame = bytes((0xAA, 0x30, 0xA5, 0x7B, 0x38, 0x01, 0x01, 0x01, 63, 0x01)).ljust(64, b"\x00")

        store = acer_okr239._RoleStore(state_dir="")
        prov = acer_okr239.AcerOkr239Provider(store=store)

        # Wireless combo reports both mouse (81%) and keyboard (100% charging)
        replies_rx = {rx_path: [mouse_frame, kbd_frame]}
        with patch.object(acer_okr239.hidlist, "enumerate", return_value=inv_rx), \
                patch.object(acer_okr239.hid_guard, "open_device", side_effect=lambda _n: _MockHidDevice(replies_rx)):
            statuses = prov.poll()
            self.assertEqual(len(statuses), 2)
            by_key = {s.key: s for s in statuses}
            self.assertEqual((by_key["acer_okr239:mouse"].level, by_key["acer_okr239:mouse"].charging), (81, False))
            self.assertEqual((by_key["acer_okr239:keyboard"].level, by_key["acer_okr239:keyboard"].charging), (100, True))

        # Mouse moves to cable (3352): receiver answers only keyboard, wired half reuses mouse card key!
        replies_cabled = {rx_path: [kbd_frame, kbd_frame], wired_path: [wired_mouse_frame, wired_mouse_frame]}
        with patch.object(acer_okr239.hidlist, "enumerate", return_value=inv_both), \
                patch.object(acer_okr239.hid_guard, "open_device", side_effect=lambda _n: _MockHidDevice(replies_cabled)), \
                patch.object(acer_okr239, "READ_DEADLINE_S", 0.02), \
                patch.object(acer_okr239, "QUIET_STOP_S", 0.01):
            statuses2 = prov.poll()
            by_key2 = {s.key: s for s in statuses2}
            self.assertEqual(set(by_key2), {"acer_okr239:keyboard", "acer_okr239:mouse"})
            self.assertEqual((by_key2["acer_okr239:mouse"].level, by_key2["acer_okr239:mouse"].charging), (63, True))
            self.assertEqual(by_key2["acer_okr239:mouse"].physical_id, rx_phys)

        # Privacy check: I/O failure diagnostics never leak raw HID path
        def boom(_n):
            raise OSError("device path \\\\?\\hid#vid_a8a6&pid_3353 secret")

        with patch.object(acer_okr239.hidlist, "enumerate", return_value=inv_rx), \
                patch.object(acer_okr239.hid_guard, "open_device", side_effect=boom):
            self.assertEqual(prov.poll(), [])
            self.assertTrue(all("vid_a8a6" not in line and "secret" not in line for line in prov.diagnostics()))

        # Atomic persistence check with a temp state_dir
        import tempfile
        with tempfile.TemporaryDirectory() as td:
            disk_store = acer_okr239._RoleStore(state_dir=td)
            disk_store.save_units(rx_phys, {"8C38": "mouse", "962E": "keyboard"})
            disk_store.save_cabled("mouse", rx_phys, now=1000.0)
            self.assertEqual(disk_store.load_units(rx_phys), {"8C38": "mouse", "962E": "keyboard"})
            self.assertEqual(disk_store.load_cabled(now=1005.0), ("mouse", rx_phys))
            # NaN/bool timestamp in persisted cabled file is rejected cleanly on fresh load
            Path(td, "acer-okr239-cabled.json").write_text('{"role":"mouse","receiver":"r","at":true}', encoding="utf-8")
            self.assertEqual(acer_okr239._RoleStore(state_dir=td).load_cabled(now=1005.0), (None, ""))

        # Malformed inventory, strict int caps/identity, bool frame elements, and stuck-clock read bound
        self.assertFalse(acer_okr239.matches_identity(None))
        self.assertFalse(acer_okr239.matches_identity(dict(inv_rx[0], interface_number=2.0)))
        self.assertFalse(acer_okr239.matches_identity(dict(inv_rx[0], path=rx_path + b"\x7f")))
        bool_frame = list(mouse_frame)
        bool_frame[9] = True
        self.assertIsNone(acer_okr239.parse_frame(bool_frame))

        bad_inv = [
            None,
            "not-a-dict",
            dict(inv_rx[0], input_report_length=65.0),
            dict(inv_rx[0], physical_id="COLLECTION:upper"),
        ]
        with patch.object(acer_okr239.hidlist, "enumerate", return_value=bad_inv), \
                patch.object(acer_okr239.hid_guard, "open_device") as mock_open:
            self.assertEqual(prov.poll(), [])
            mock_open.assert_not_called()

        # Stuck monotonic clock with empty reads still terminates cleanly at MAX_READ_ATTEMPTS
        reads = []

        class _SilentDev:
            def open_path(self, _p):
                pass

            def write(self, data):
                return len(data)

            def read(self, _n, _t):
                reads.append(1)
                return []

            def close(self):
                pass

        with patch.object(acer_okr239.hidlist, "enumerate", return_value=inv_rx), \
                patch.object(acer_okr239.hid_guard, "open_device", side_effect=lambda _n: _SilentDev()), \
                patch.object(acer_okr239.time, "monotonic", return_value=10.0):
            self.assertEqual(prov.poll(), [])
        self.assertEqual(len(reads), acer_okr239.MAX_READ_ATTEMPTS * 2)

        # Transient hardware write failure (-1) on attempt 1 still retries on attempt 2 and accepts padded write return.
        retry_state = {"writes": 0, "reads": 0}

        class _RetryPadDev:
            def open_path(self, _p):
                pass

            def write(self, data):
                retry_state["writes"] += 1
                if retry_state["writes"] == 1:
                    return -1
                return len(data) + 1

            def read(self, _n, _t):
                retry_state["reads"] += 1
                if retry_state["reads"] == 1:
                    return list(mouse_frame)
                return []

            def close(self):
                pass

        with patch.object(acer_okr239.hidlist, "enumerate", return_value=inv_rx), \
                patch.object(acer_okr239.hid_guard, "open_device", side_effect=lambda _n: _RetryPadDev()), \
                patch.object(acer_okr239.time, "monotonic", side_effect=[0.0, 0.0, 0.0, 0.0, 0.05, 0.05, 0.05, 1.5, 1.5, 1.5]):
            recovered = prov.poll()
        self.assertEqual(retry_state["writes"], 2)
        self.assertEqual([d.level for d in recovered], [81])


if __name__ == "__main__":
    unittest.main()

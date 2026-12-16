"""Offline hardening regression tests for Batch E HID mouse/keyboard/headset providers.

Verifies Red-Line-1 padded Feature write tolerance and write-failure fallback,
path-scoped guard isolation, bytes-frame parsing, and malformed-inventory guards.
No real HID hardware is accessed.
"""
from __future__ import annotations

from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import _hidstub  # noqa: F401, E402
import battery_hid as H  # noqa: E402
import by_keyboard  # noqa: E402
from providers import (  # noqa: E402
    aula_mouse,
    aula_sc580se,
    eweadn_s9pro,
    machenike_l7mix,
    mchose_glw_keyboard,
    mchose_v9pro2,
    ninjutso_legacy,
    rapoo_mt560,
    vgn_beiying,
    vgn_kc2,
)


class _ScriptedFeatureDevice:
    def __init__(self, *, send_results=(), get_results=()):
        self.send_results = list(send_results)
        self.get_results = list(get_results)
        self.sent = []
        self.reads = []
        self.opened_path = None
        self.closed = False

    def open_path(self, path):
        self.opened_path = path

    def send_feature_report(self, data):
        self.sent.append(bytes(data))
        if self.send_results:
            val = self.send_results.pop(0)
            if isinstance(val, Exception):
                raise val
            return val
        return len(data)

    def get_feature_report(self, report_id, length):
        self.reads.append((report_id, length))
        if self.get_results:
            val = self.get_results.pop(0)
            if isinstance(val, Exception):
                raise val
            return val
        return []

    def close(self):
        self.closed = True


class BatchEHardeningTests(unittest.TestCase):
    # ------------------------------------------------------------------
    # 1. eweadn_s9pro
    # ------------------------------------------------------------------
    def test_eweadn_s9pro_padded_write_succeeds_and_bad_writes_fail(self):
        valid_reply = [3, 0x50, 0, 7, 0, 0x81, 68] + [0] * 57
        info = {
            "vendor_id": 0x372E, "product_id": 0x1026,
            "usage_page": 0xFF00, "usage": 1,
            "path": b"s9-padded", "physical_id": "receiver-a",
            "feature_report_length": 64, "feature_report_sizes": {"3": 64},
        }
        # Red Line 1: Windows may pad Feature writes and return > len(request).
        dev = _ScriptedFeatureDevice(send_results=[65], get_results=[valid_reply])
        with patch.object(eweadn_s9pro.time, "sleep"):
            reading = eweadn_s9pro.EweadnS9ProProvider()._query(dev, info)
        self.assertEqual(reading, (68, False, ""))

        for bad_written in (-1, 0, 63, True, False, None):
            with self.subTest(bad_written=bad_written):
                dev_bad = _ScriptedFeatureDevice(send_results=[bad_written], get_results=[valid_reply])
                prov = eweadn_s9pro.EweadnS9ProProvider()
                with patch.object(eweadn_s9pro.time, "sleep"):
                    self.assertIsNone(prov._query(dev_bad, info))
                self.assertEqual(dev_bad.reads, [])

    def test_eweadn_s9pro_malformed_inputs_and_inventory(self):
        with self.assertRaises(ValueError):
            eweadn_s9pro.make_request(True)
        with self.assertRaises(ValueError):
            eweadn_s9pro.make_request("0")
        valid = [3, 0x50, 0, 7, 0, 0x81, 55] + [0] * 57
        bool_frame = list(valid)
        bool_frame[6] = True
        for bad in (None, 123, "bad", bool_frame):
            self.assertIsNone(eweadn_s9pro.parse_reply(bad))
        self.assertIsNone(eweadn_s9pro.parse_reply(valid, expected_seq=True))

        prov = eweadn_s9pro.EweadnS9ProProvider()
        bad_rows = [
            None,
            "not-a-dict",
            {"vendor_id": 0x372E, "product_id": [0x1026], "usage_page": 0xFF00, "usage": 1},
            {"vendor_id": 0x372E, "product_id": 0x1026, "usage_page": 0xFF00, "usage": True,
             "feature_report_length": 64, "feature_report_sizes": {"3": 64},
             "path": b"ok", "physical_id": "rx"},
        ]
        self.assertIsNone(prov._pick(bad_rows))
        for bad_field in ({"path": b"bad\x00path"}, {"physical_id": "COLLECTION:unresolved"}):
            row = {
                "vendor_id": 0x372E, "product_id": 0x1026,
                "usage_page": 0xFF00, "usage": 1,
                "path": b"ok", "physical_id": "rx",
                "feature_report_length": 64, "feature_report_sizes": {"3": 64},
                **bad_field,
            }
            self.assertIsNone(eweadn_s9pro.EweadnS9ProProvider()._pick([row]))

    # ------------------------------------------------------------------
    # 2. machenike_l7mix
    # ------------------------------------------------------------------
    def test_machenike_l7mix_padded_write_and_allowed_paths_isolation(self):
        rx_info = {
            "vendor_id": 0x248A, "product_id": 0xFF4C, "interface_number": 1,
            "usage_page": 0x008C, "usage": 0x0001, "product_string": "Machenike L7 Mix",
            "path": br"\\?\hid#vid_248a&pid_ff4c&mi_01#1",
            "physical_id": r"pnp:usb\vid_248a&pid_ff4c\dev1",
            "feature_report_length": 21, "feature_report_sizes": {"81": 21},
        }
        reply = bytearray(21)
        reply[0:2] = b"\x51\x06"
        reply[4:8] = b"\x8a\x24\x4e\xff"
        reply[10] = 0x09
        reply[11] = 74
        reply[12] = 1

        dev = _ScriptedFeatureDevice(send_results=[22], get_results=[bytes(reply)])
        captured_kwargs = {}

        def fake_open(name, **kwargs):
            captured_kwargs["name"] = name
            captured_kwargs.update(kwargs)
            return dev

        with patch.object(machenike_l7mix.hidlist, "enumerate", return_value=[rx_info]), \
                patch.object(machenike_l7mix.hid_guard, "open_device", side_effect=fake_open), \
                patch.object(machenike_l7mix.time, "sleep"):
            [st] = machenike_l7mix.MachenikeL7MixProvider().poll()
        self.assertEqual((st.level, st.charging, st.online), (74, True, True))
        self.assertEqual(captured_kwargs.get("allowed_paths"), (rx_info["path"],))
        self.assertTrue(dev.closed)

        for bad_written in (-1, 0, 20, True, None):
            with self.subTest(bad_written=bad_written):
                dev_bad = _ScriptedFeatureDevice(send_results=[bad_written], get_results=[bytes(reply)])
                with patch.object(machenike_l7mix.hidlist, "enumerate", return_value=[rx_info]), \
                        patch.object(machenike_l7mix.hid_guard, "open_device", return_value=dev_bad), \
                        patch.object(machenike_l7mix.time, "sleep"):
                    self.assertEqual(machenike_l7mix.MachenikeL7MixProvider().poll(), [])
                self.assertEqual(dev_bad.reads, [])

        # Reject bool elements in list reply and non-dict / NUL / bool inventory rows.
        bool_reply = list(reply)
        bool_reply[12] = True
        self.assertIsNone(machenike_l7mix.parse_reply(bool_reply, cable=False))
        prov = machenike_l7mix.MachenikeL7MixProvider()
        self.assertIsNone(prov._pick([None, dict(rx_info, product_string=123)], 0xFF4C))
        self.assertIsNone(prov._pick([dict(rx_info, interface_number=True)], 0xFF4C))
        self.assertIsNone(prov._pick([dict(rx_info, path=b"bad\x00path")], 0xFF4C))

    # ------------------------------------------------------------------
    # 3. ninjutso_legacy
    # ------------------------------------------------------------------
    def test_ninjutso_legacy_padded_writes_fallback_and_none_reply_guard(self):
        state_ok = [5, 0x15, 0, 0, 1, 0, 0, 0, 0, 64, 1, 0, 1] + [0] * 19
        profile_ok = [5] + [0] * 31
        profile_ok[9] = 2
        settings_ok = [4] + [0] * 703
        settings_ok[16], settings_ok[17] = 81, 0
        csum = sum(settings_ok[:701])
        settings_ok[702], settings_ok[703] = csum & 0xFF, csum >> 8

        state_info = {
            "product_id": 0xAE1C, "_ninjutso_state": True, "_ninjutso_compact": False,
        }
        # Red Line 1: padded write on STATE_QUERY (33 > 32) succeeds.
        dev1 = _ScriptedFeatureDevice(send_results=[33], get_results=[state_ok])
        with patch.object(ninjutso_legacy.time, "sleep"):
            self.assertEqual(ninjutso_legacy.NinjutsoLegacyProvider()._query(dev1, state_info), (64, True, ""))

        # Red Line 1: write failure on STATE_QUERY falls back to legacy profile/settings read,
        # and padded writes on profile (33 > 32) and settings (705 > 704) both succeed.
        for bad_state_write in (-1, 0, 31, True, None):
            with self.subTest(bad_state_write=bad_state_write):
                dev2 = _ScriptedFeatureDevice(
                    send_results=[bad_state_write, 33, 705],
                    get_results=[profile_ok, settings_ok],
                )
                with patch.object(ninjutso_legacy.time, "sleep"):
                    res = ninjutso_legacy.NinjutsoLegacyProvider()._query(dev2, state_info)
                self.assertEqual(res, (81, False, ""))

        # None returned by get_feature_report(5, 32) must not crash with TypeError.
        legacy_info = {"product_id": 0xAE12, "_ninjutso_state": False, "_ninjutso_compact": False}
        dev_none = _ScriptedFeatureDevice(send_results=[32], get_results=[None])
        with patch.object(ninjutso_legacy.time, "sleep"):
            self.assertIsNone(ninjutso_legacy.NinjutsoLegacyProvider()._query(dev_none, legacy_info))
        self.assertEqual(len(dev_none.sent), 1)

        # Malformed parser inputs & inventory rows.
        self.assertIsNone(ninjutso_legacy.parse_profile(None))
        self.assertIsNone(ninjutso_legacy.parse_reply(None))
        bool_prof = list(profile_ok)
        bool_prof[9] = True
        self.assertIsNone(ninjutso_legacy.parse_profile(bool_prof))
        bool_set = list(settings_ok)
        bool_set[17] = True
        self.assertIsNone(ninjutso_legacy.parse_reply(bool_set))
        self.assertFalse(ninjutso_legacy._state_endpoint(None))
        self.assertIsNone(ninjutso_legacy.NinjutsoLegacyProvider()._pick([
            None, {"vendor_id": 0x1915, "product_id": [0xAE12], "usage_page": 0xFFA0, "usage": 1},
        ]))

    # ------------------------------------------------------------------
    # 4. aula_sc580se
    # ------------------------------------------------------------------
    def test_aula_sc580se_padded_write_and_malformed_guards(self):
        reply = bytearray.fromhex("0C 01 20 00 01 01 10 00 4D 30 35 37 70 01 00 25 56 02 4C 00 FF 01") + bytes(11)
        info = {
            "vendor_id": 0x248D, "product_id": 0x5B5F, "release_number": 0x0212,
            "usage_page": 0xFF00, "usage": 1,
            "path": b"sc580", "physical_id": "rx",
            "feature_report_length": 33, "feature_report_sizes": {"12": 33},
        }
        dev = _ScriptedFeatureDevice(send_results=[34], get_results=[reply])
        with patch.object(aula_sc580se.time, "sleep"):
            self.assertEqual(aula_sc580se.AulaSc580seProvider()._query(dev, info), (76, False, ""))

        for bad_written in (-1, 0, 32, True, None, ValueError("bad")):
            with self.subTest(bad_written=bad_written):
                dev_bad = _ScriptedFeatureDevice(send_results=[bad_written], get_results=[reply])
                with patch.object(aula_sc580se.time, "sleep"):
                    self.assertIsNone(aula_sc580se.AulaSc580seProvider()._query(dev_bad, info))
                self.assertEqual(dev_bad.reads, [])

        for bad_seq in (True, False, 0, 256, "1"):
            self.assertIsNone(aula_sc580se.parse_reply(reply, sequence=bad_seq))
        self.assertEqual(aula_sc580se.AulaSc580seProvider._device_key(None), "")
        self.assertIsNone(aula_sc580se.AulaSc580seProvider()._pick([
            None,
            {"vendor_id": 0x248D, "product_id": [0x5B5F], "usage_page": 0xFF00, "usage": 1},
            dict(info, path=b"bad\x00path"),
        ]))

    # ------------------------------------------------------------------
    # 5. rapoo_mt560
    # ------------------------------------------------------------------
    def test_rapoo_mt560_parse_and_inventory_guards(self):
        self.assertIsNone(rapoo_mt560.parse_battery(None))
        self.assertIsNone(rapoo_mt560.parse_battery(123))
        self.assertIsNone(rapoo_mt560.parse_battery([0xBB, 0xB0, 0, 0, 0, True, 50]))
        self.assertIsNone(rapoo_mt560.parse_battery([0xBB, 0xB0, 0, 0, 0, 1, True]))
        self.assertEqual(rapoo_mt560.parse_battery(bytes([0xBB, 0xB0, 0, 0, 0, 1, 50])), (50, False, False))

        prov = rapoo_mt560.RapooMT560Provider()
        self.assertFalse(prov._allowed_collection(None))
        self.assertFalse(prov._allowed_collection(
            {"vendor_id": 0x24AE, "product_id": [0x1872], "usage_page": 0xFF00, "usage": 0x000E}
        ))
        self.assertFalse(rapoo_mt560._identity_consistent(r"pnp:usb\vid_24ae&pid_1872\x", "pnp:", True))
        self.assertFalse(rapoo_mt560._has_valid_input_sizes(None))
        bad_row = {
            "vendor_id": 0x24AE, "product_id": 0x1872,
            "usage_page": 0xFF00, "usage": 0x000E,
            "physical_id": "COLLECTION:unresolved",
            "path": br"\\?\hid#vid_24ae&pid_1872&mi_00#ok",
            "input_report_length": 7, "input_report_sizes": {"187": 7},
        }
        self.assertFalse(prov._inventory_safe([bad_row]))

    # ------------------------------------------------------------------
    # 6. vgn_kc2
    # ------------------------------------------------------------------
    def test_vgn_kc2_collection_and_nul_path_guards(self):
        self.assertFalse(vgn_kc2.matches_collection(None))
        self.assertFalse(vgn_kc2.matches_collection({
            "vendor_id": 0x391D, "product_id": [0x1A21],
            "usage_page": 0xFFC1, "usage": 1, "interface_number": 1,
        }))
        self.assertFalse(vgn_kc2.matches_collection({
            "vendor_id": 0x391D, "product_id": 0x1A21,
            "usage_page": 0xFFC1, "usage": 1, "interface_number": True,
        }))
        bad_path_row = {
            "vendor_id": 0x391D, "product_id": 0x1A21,
            "usage_page": 0xFFC1, "usage": 1, "interface_number": 1,
            "path": b"bad\x00path", "physical_id": "receiver-a",
            "input_report_length": 64, "output_report_length": 64,
            "input_report_sizes": {"180": 64}, "output_report_sizes": {"179": 64},
        }
        self.assertIsNone(vgn_kc2.VgnKc2Provider()._pick([bad_path_row]))

    # ------------------------------------------------------------------
    # 7. by_keyboard & vgn_beiying
    # ------------------------------------------------------------------
    def test_by_keyboard_and_vgn_beiying_state_restore(self):
        self.assertIsNone(by_keyboard.payload(None, 0x4A))
        self.assertIsNone(by_keyboard.payload(123, 0x4A))
        frame = [0x13, 0x4A, 1, 0, 2, 85, 0x10] + [0] * 12
        frame.append(sum(frame) & 0xFF)
        self.assertIsNone(by_keyboard.payload(frame, True))
        self.assertIsNotNone(by_keyboard.payload(bytes(frame), 0x4A, check_checksum=True))

        info = {
            "vendor_id": 0x258A, "product_id": 0x024F,
            "usage_page": 0xFF02, "usage": 0x0002,
            "path": b"vgn-024f", "physical_id": "rx-024f",
            "input_report_length": 20, "output_report_length": 20,
            "input_report_sizes": {"19": 20}, "output_report_sizes": {"19": 20},
        }

        class _FakeDev:
            def open_path(self, path):
                pass

            def write(self, data):
                return len(data)

            def read(self, size, timeout):
                return list(frame)

            def close(self):
                pass

        prov = vgn_beiying.VgnBeiyingProvider()
        self.assertFalse(prov.charging_known)
        fake_hid = SimpleNamespace(device=_FakeDev)
        with patch.object(H, "hid", fake_hid), \
                patch.object(H.hidlist, "enumerate", side_effect=lambda vid=0: [info] if vid == 0x258A else []):
            [st] = prov.poll()
        self.assertTrue(st.charging_known)
        self.assertEqual((st.level, st.charging), (85, True))
        # poll() restores charging_known so the provider instance never leaks state.
        self.assertFalse(prov.charging_known)

    # ------------------------------------------------------------------
    # 8. mchose_glw_keyboard
    # ------------------------------------------------------------------
    def test_mchose_glw_keyboard_accepts_bytes_and_rejects_bools(self):
        with self.assertRaises(ValueError):
            mchose_glw_keyboard.make_request(4, False, 56)
        with self.assertRaises(ValueError):
            mchose_glw_keyboard.make_request(True, 0, 56)

        payload_bytes = bytes([0xAA, 5, 0, 0xA9, 8, 56, 0, 0] + [1, 2, 3, 4, 5, 6, 7, 8] + [0] * 48)
        self.assertEqual(mchose_glw_keyboard.parse_reply(payload_bytes, 5, 56, 8), [1, 2, 3, 4, 5, 6, 7, 8])

        for bad_payload in (None, 123, [0xAA, 5, 0, 0xA9, 8, 56, 0, 0, True] + [0] * 55):
            with self.assertRaises(ValueError):
                mchose_glw_keyboard.parse_reply(bad_payload, 5, 56, 8)
        with self.assertRaises(ValueError):
            mchose_glw_keyboard.active_profile(None)
        with self.assertRaises(ValueError):
            mchose_glw_keyboard.active_profile([True, 0, 0, 1, 2, 3] + [0] * 50)
        self.assertEqual(mchose_glw_keyboard.active_profile(bytes([1, 0, 3, 2, 1, 0] + [0] * 50)), 2)

    # ------------------------------------------------------------------
    # 9. mchose_v9pro2
    # ------------------------------------------------------------------
    def test_mchose_v9pro2_parse_and_inventory_guards(self):
        self.assertIsNone(mchose_v9pro2.parse_reply(None))
        self.assertIsNone(mchose_v9pro2.parse_reply(123))
        valid = list(bytes.fromhex("55 aa 01 00 03 00 01 0b 01 28 00").ljust(64, b"\0"))
        self.assertEqual(mchose_v9pro2.parse_reply(valid), (40, False, ""))
        bool_frame = list(valid)
        bool_frame[8] = True
        self.assertIsNone(mchose_v9pro2.parse_reply(bool_frame))

        base_v9 = {
            "vendor_id": 0x3837, "product_id": 0x6011, "product_string": "MCHOSE V9 Pro 2",
            "interface_number": 3, "usage_page": 0xFF07, "usage": 0x0222,
            "path": b"v9-ok", "physical_id": r"pnp:usb\vid_3837&pid_6011\rx",
            "input_report_length": 64, "output_report_length": 64,
            "input_report_sizes": {"85": 64}, "output_report_sizes": {"85": 64},
        }
        prov = mchose_v9pro2.MchoseV9Pro2Provider()
        self.assertIsNone(prov._pick([dict(base_v9, product_string=123)]))
        self.assertIsNone(prov._pick([dict(base_v9, physical_id=456)]))
        self.assertIsNone(prov._pick([dict(base_v9, interface_number=True)]))

        r9 = dict(
            base_v9, product_id=0x6013, product_string="MCHOSE R9",
            interface_number=2, physical_id=r"pnp:usb\vid_3837&pid_6013\rx",
        )
        # Non-dict sibling row in infos must not crash R9 uniqueness count.
        self.assertIsNotNone(mchose_v9pro2.MchoseV9Pro2Provider()._pick([None, "junk", r9]))

    # ------------------------------------------------------------------
    # 10. aula_mouse
    # ------------------------------------------------------------------
    def test_aula_mouse_pick_guards(self):
        base = {
            "vendor_id": 0x320F, "product_id": 0x22BA, "product_string": "AULA-V9Pro+",
            "interface_number": 1, "usage_page": 0xFF1C, "usage": 0x0092,
            "path": b"aula-ok", "physical_id": r"pnp:usb\vid_320f&pid_22ba\rx",
            "input_report_length": 64, "output_report_length": 64,
            "input_report_sizes": {"4": 64}, "output_report_sizes": {"4": 64},
        }
        for bad in (
            dict(base, physical_id="COLLECTION:unresolved"),
            dict(base, product_string=123),
            dict(base, input_report_sizes=None),
            dict(base, output_report_sizes={"4": True}),
        ):
            with self.subTest(bad=bad):
                self.assertIsNone(aula_mouse.AulaMouseProvider()._pick([bad]))


if __name__ == "__main__":
    unittest.main()

"""Offline unit tests for v1.4.3-beta.3 open-source-verified device batch and HERO 2 DPI fix."""
from __future__ import annotations

import pathlib
import sys
import types
import unittest
from unittest.mock import patch

ENGINE = pathlib.Path(__file__).resolve().parent.parent
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

# Ensure hid stub exists on Linux CI where hidapi is not installed
sys.modules.setdefault("hid", types.SimpleNamespace(device=lambda: None, enumerate=lambda *a, **k: []))

from providers import aula_sc580se, betop, bigbigwon, dareu_hs, edifier_audio, gamesir
from providers import hecate_g5max, hyperx_flight2, logitech, mchose, mchose_headset
from providers import pulsar, rapoo_vt9, sony_inzone_h9, zowie


class TestHero2DpiFix(unittest.TestCase):
    def test_hero2_44000_step5_and_step1_ranges_parse(self):
        # 100..44000 step 5 -> 8780 entries (previously broke the 4096 cap on GPW4 / Superlight 2c)
        reply_step5 = [0, 0x00, 0x64, 0xE0, 0x05, 0xAB, 0xE0, 0x00, 0x00]
        vals = logitech.parse_dpi_list(reply_step5)
        self.assertEqual(vals[0], 100)
        self.assertEqual(vals[-1], 44000)
        self.assertIn(800, vals)
        self.assertIn(1600, vals)
        self.assertEqual(len(vals), 8781)

        # 100..32000 step 1 -> 31901 entries
        reply_step1 = [0, 0x00, 0x64, 0xE0, 0x01, 0x7D, 0x00, 0x00, 0x00]
        vals1 = logitech.parse_dpi_list(reply_step1)
        self.assertEqual(vals1[0], 100)
        self.assertEqual(vals1[-1], 32000)
        self.assertEqual(len(vals1), 31901)


class TestExistingProviderExpansions(unittest.TestCase):
    def test_new_pids_registered(self):
        self.assertIn((0x20BC, 0x5174), betop.PIDS)
        self.assertIn(0xA22B, hecate_g5max.WIRELESS_PIDS)
        self.assertIn(0xA22D, hecate_g5max.WIRELESS_PIDS)
        self.assertIn(0xA22C, hecate_g5max.WIRED_PIDS)
        self.assertIn((0x3837, 0x600D), mchose_headset.PIDS)
        self.assertIn((0x10D6, 0xB011), mchose_headset.PIDS)
        self.assertIn(0x1021, mchose.LEGACY_5253_PIDS)
        for pid in (0x1200, 0x1214, 0x1244):
            self.assertIn(pid, rapoo_vt9.PIDS)
        for pid in (0x0042, 0x0046, 0x1148):
            self.assertIn(pid, dareu_hs.PIDS)
            self.assertIn(pid, dareu_hs.DEVICES)
        self.assertIn((0x35BB, 0xD3FB), pulsar.STRICT_REPORT8_PREFIXES)
        self.assertIn((0x35BB, 0xD017), pulsar.STRICT_REPORT8_PREFIXES)
        self.assertIn(0xD3FB, pulsar.PIDS[0x35BB])
        self.assertIn(0xD017, pulsar.PIDS[0x35BB])

    def test_dareu_hs_wired_slot0_and_zero_max(self):
        req = dareu_hs.make_request(0x0A, 0x00)
        self.assertEqual(len(req), 65)
        self.assertEqual(req[:5], bytes([0x0A, 0x00, 3, 0x07, 0x80]))
        reply = bytearray(65)
        reply[0] = 0x0A
        reply[1] = 0x02  # slot 0, done
        reply[3] = 0x07
        reply[4] = 0x80
        reply[8] = 85
        reply[9] = 0  # max=0 means 100 when level is 1..100
        self.assertEqual(dareu_hs.parse_reply(bytes(reply), 0x0A, 0x00), (85, False, ""))
        reply[8] = 0  # zeroed frame with max=0 must be rejected
        self.assertIsNone(dareu_hs.parse_reply(bytes(reply), 0x0A, 0x00))


class TestAulaSc580se(unittest.TestCase):
    def test_request_and_owner_frame(self):
        req = aula_sc580se.make_request()
        self.assertEqual(len(req), 33)
        self.assertEqual(req[:5], bytes([0x0C, 0x01, 0x20, 0x00, 0x01]))
        frame = bytearray([
            0x0C, 0x01, 0x20, 0x00, 0x01, 0x01, 0x10, 0x00,
            0x4D, 0x30, 0x35, 0x37, 0x70, 0x01, 0x00, 0x25,
            0x56, 0x02, 0x4C, 0x00, 0xFF, 0x01,
        ] + [0] * 11)
        self.assertEqual(aula_sc580se.parse_reply(frame), (76, False, ""))
        frame[19] = 1
        self.assertEqual(aula_sc580se.parse_reply(frame), (76, True, ""))
        frame[6] = 0  # asleep
        self.assertIsNone(aula_sc580se.parse_reply(frame))
        frame[6] = 0x10
        frame[8] = ord("X")  # other vendor on shared ID
        self.assertIsNone(aula_sc580se.parse_reply(frame))


class TestBigBigWon(unittest.TestCase):
    def test_frame_and_parsers(self):
        req65 = bigbigwon.make_frame(bigbigwon.CMD_POWER, 65)
        self.assertEqual(len(req65), 65)
        self.assertEqual(req65[:5], bytes([0x00, 0xA5, 0x04, 0x04, 0xAD]))
        req64 = bigbigwon.make_frame(bigbigwon.CMD_MODEL, 64)
        self.assertEqual(len(req64), 64)
        self.assertEqual(req64[:4], bytes([0xA5, 0x04, 0xE2, 0x8B]))
        # Real capture: A5 06 04 4F 00 FE -> 79% discharging
        self.assertEqual(bigbigwon.parse_power_reply(bytes([0xA5, 0x06, 0x04, 0x4F, 0x00, 0xFE])), (79, False, ""))
        self.assertEqual(bigbigwon.parse_power_reply(bytes([0x00, 0xA5, 0x06, 0x04, 0x4F, 0x01, 0xFF])), (79, True, ""))
        self.assertIsNone(bigbigwon.parse_power_reply(bytes([0xA5, 0x06, 0x04, 0x4F, 0x00, 0x00])))
        # Model name reply
        payload = b"BLITZ2"
        body = bytes([0xA5, len(payload) + 4, 0xE2]) + payload
        model_frame = body + bytes([sum(body) & 0xFF])
        self.assertEqual(bigbigwon.parse_model_reply(model_frame), "BLITZ2")


class TestGameSir(unittest.TestCase):
    def test_all_three_protocols(self):
        # 1098 status pad (with and without leading 0x00)
        r = bytearray(64)
        r[:11] = bytes([0x01, 0xC1, 0x77, 0xAB, 0x55, 0x03, 0x01, 0, 0, 0, 0x28])
        r[18] = 22
        self.assertEqual(gamesir.parse_status_pad_reply(r), (22, False))
        self.assertEqual(gamesir.parse_status_pad_reply(bytes([0x00]) + r), (22, False))
        r[18] = 0xFF
        self.assertEqual(gamesir.parse_status_pad_reply(r), (None, True))

        # Sapjoy 103E
        sj = bytearray(64)
        sj[:4] = bytes([0x06, 0x0E, 0x0A, 0x01])
        sj[13] = 96
        self.assertEqual(gamesir.parse_sapjoy_reply(sj), (96, False))
        sj[13] = 0xFF
        self.assertEqual(gamesir.parse_sapjoy_reply(sj), (None, True))

        # Report 12 (Cyclone 2 / G7 Pro)
        r12 = bytearray(64)
        r12[0] = 0x12
        r12[35] = 1
        r12[36] = 77
        self.assertEqual(gamesir.parse_report12_reply(r12), (77, True))
        self.assertTrue(gamesir.is_cyclone_product("GameSir Cyclone 2"))
        self.assertFalse(gamesir.is_cyclone_product("GameSir G7 Pro"))

    def test_unlinked_nova_vision_2106_diagnostic_is_zero_write(self):
        from unittest.mock import patch
        p = gamesir.GameSirProvider()
        unlinked = [{"vendor_id": 0x3537, "product_id": 0x2106, "usage_page": 0xFF7A, "usage": 1}]
        with patch.object(gamesir.hidlist, "enumerate", return_value=unlinked), \
             patch.object(gamesir, "open_hid_device", side_effect=AssertionError("must not open 2106")):
            self.assertEqual(p.poll(), [])
        self.assertIn("3537:2106", " ".join(p.diagnostics()))
        self.assertNotIn(0x2106, gamesir.PIDS)


class TestZowie(unittest.TestCase):
    def test_voltage_curve_and_trend(self):
        self.assertEqual(zowie.make_request()[:3], bytes([0x08, 0xB4, 0x15]))
        self.assertEqual(len(zowie.make_request()), 16)
        # 0x0185 = 389 -> 3890 mV -> 50%
        frame = bytes([0x09, 0x01, 0x85, 0x00, 0xC8] + [0] * 11)
        mv = zowie.parse_voltage_mv(frame)
        self.assertEqual(mv, 3890)
        self.assertEqual(zowie.voltage_to_percent(mv), 50)
        # Offline 0 mV
        self.assertEqual(zowie.parse_voltage_mv(bytes([0x09, 0x00, 0x00, 0x00, 0xC8])), 0)
        # Rejected 0xE6
        self.assertIsNone(zowie.parse_voltage_mv(bytes([0x09, 0xE6, 0x00, 0x00, 0xC8])))
        t = zowie._VoltageTrend()
        self.assertFalse(t.update(3800))
        self.assertTrue(t.update(3860))
        self.assertFalse(t.update(3830))


class TestHyperxFlight2(unittest.TestCase):
    def test_passive_frames_and_zero_write_policy(self):
        import hid_guard
        self.assertIn("hyperx_flight2", hid_guard.PASSIVE_READ_ONLY_PROVIDERS)
        st = hyperx_flight2._HeadsetState()
        self.assertFalse(hyperx_flight2.apply_pushed_frame(st, bytes([0x45, 0x02, 0x00, 0x00])))
        self.assertTrue(hyperx_flight2.apply_pushed_frame(st, bytes([0xFB, 0x13, 0x00, 84]), "2026-12-05T00:00:00Z"))
        self.assertEqual((st.level, st.off), (84, False))
        self.assertTrue(hyperx_flight2.apply_pushed_frame(st, bytes([0xFB, 0x09, 0x01])))
        self.assertEqual((st.charging, st.charging_known), (True, True))
        self.assertTrue(hyperx_flight2.apply_pushed_frame(st, bytes([0xFB, 0x0A, 0x00])))
        self.assertTrue(st.off)
        self.assertTrue(hyperx_flight2.apply_pushed_frame(st, bytes([0x51, 0x02, 91])))
        self.assertEqual((st.level, st.off), (91, False))


class TestEdifierAudio(unittest.TestCase):
    def test_edifier_ec_xor_and_checksum(self):
        req = edifier_audio.make_ec_request(0xD0, 64)
        self.assertEqual(len(req), 64)
        self.assertEqual(req[:6], bytes([0x2E, 0xAA, 0xEC, 0xD0, 0x00, 0x00]))
        # Build F2 reply with XOR 0xA5 payload: [peer=0, lb=0, rb=0, db=73, dc=1]
        raw_payload = bytes([0, 0, 0, 73, 1])
        enc = bytes(b ^ 0xA5 for b in raw_payload)
        head = bytes([0x2F, 0xBB, 0xEC, 0xF2, 0x00, len(enc)]) + enc
        frame = head + bytes([sum(head[1:]) & 0xFF]) + bytes(64 - len(head) - 1)
        self.assertEqual(edifier_audio.parse_ec_battery(frame, enc_mode=0x10), (73, True, True))
        # Corrupted checksum rejected
        bad = bytearray(frame)
        bad[len(head)] ^= 0x01
        self.assertIsNone(edifier_audio.parse_ec_battery(bytes(bad), enc_mode=0x10))

    def test_hecate_gx03_tws_buds_contract_b(self):
        req = edifier_audio.make_tws_request(64)
        self.assertEqual(req[:5], bytes([0xD0, 0x35, 0xBB, 0x01, 0x00]))
        # Both buds connected: left=80% discharging, right=65% charging
        frame = bytes([0xD0, 0x35, 0xBB, 0x04, 0x00, 0x03, 80, 0x80 | 65]) + bytes(56)
        self.assertEqual(
            edifier_audio.parse_tws_reply(frame),
            (65, True, {"left": 80, "leftCharging": False, "right": 65, "rightCharging": True}),
        )
        # Offline when mask == 0
        off_frame = bytes([0xD0, 0x35, 0xBB, 0x04, 0x00, 0x00, 0, 0]) + bytes(56)
        self.assertEqual(edifier_audio.parse_tws_reply(off_frame), (None, False, None))


class TestSonyInzoneH9(unittest.TestCase):
    def test_hci_frames_and_provider(self):
        # Frames mirrored from InZoneH9Tray / Octans / ferloom inzone.rs.
        self.assertEqual(
            sony_inzone_h9.make_hci_request(0x21, 0x01),
            bytes.fromhex("01 00 FC 08 96 C3 21 01 01 01 00 7D"),
        )
        self.assertEqual(
            sony_inzone_h9.make_hci_request(0x41, 0x02),
            bytes.fromhex("01 00 FC 08 96 C3 41 02 01 01 00 9E"),
        )
        self.assertEqual(
            sony_inzone_h9.make_hci_request(0x41, 0x04),
            bytes.fromhex("01 00 FC 08 96 C3 41 04 01 01 00 A0"),
        )
        self.assertEqual(
            sony_inzone_h9.make_hci_request(0x41, 0x04, 2),
            bytes.fromhex("01 00 FC 08 96 C3 41 04 01 02 00 A1"),
        )
        # Legacy mis-derived command pairs and unknown transaction values are refused.
        for command, event_id in ((0x42, 0x01), (0x44, 0x04)):
            with self.assertRaises(ValueError):
                sony_inzone_h9.make_hci_request(command, event_id)
        with self.assertRaises(ValueError):
            sony_inzone_h9.make_hci_request(0x41, 0x04, 3)

        # Build connected event + battery event with garbage prefix
        conn_body = bytes([0x04, 0xFF, 0x0A, 0x00, 0x96, 0xC3, 0x12, 0x01, 0x10, 0x01, 0x00, 0x01])
        conn_ev = b"\x00\xFF" + conn_body + bytes([sum(conn_body[4:]) & 0xFF])
        self.assertTrue(sony_inzone_h9.parse_connected_event(conn_ev))

        bat_body = bytes([0x04, 0xFF, 0x0B, 0x00, 0x96, 0xC3, 0x14, 0x04, 0x10, 0x01, 0x00, 0x01, 88])
        bat_ev = bat_body + bytes([sum(bat_body[4:]) & 0xFF])
        self.assertEqual(sony_inzone_h9.parse_battery_event(bat_ev), (88, True))

        # Unsolicited battery notifications (0xA0) are accepted too.
        notify_body = bytes([0x04, 0xFF, 0x0B, 0x00, 0x96, 0xC3, 0x14, 0x04, 0xA0, 0x01, 0x00, 0x00, 64])
        notify_ev = notify_body + bytes([sum(notify_body[4:]) & 0xFF])
        self.assertEqual(sony_inzone_h9.parse_battery_event(notify_ev), (64, False))

        # Transaction 2 replies only match the retry transaction.
        txn2_body = bytes([0x04, 0xFF, 0x0B, 0x00, 0x96, 0xC3, 0x14, 0x04, 0x10, 0x02, 0x00, 0x00, 42])
        txn2_ev = txn2_body + bytes([sum(txn2_body[4:]) & 0xFF])
        self.assertIsNone(sony_inzone_h9.parse_battery_event(txn2_ev))
        self.assertEqual(sony_inzone_h9.parse_battery_event(txn2_ev, 2), (42, False))

        # Status init replies (0x14 0x02, 18 bytes) are recognized.
        status_body = bytes([0x04, 0xFF, 0x0F, 0x00, 0x96, 0xC3, 0x14, 0x02, 0x10, 0x01, 0x00]) + bytes(6)
        status_ev = status_body + bytes([sum(status_body[4:]) & 0xFF])
        self.assertTrue(sony_inzone_h9.parse_status_event(status_ev))

        # Provider poll with mocked port enum & query
        prov = sony_inzone_h9.SonyInzoneH9Provider(
            enumerate_ports=lambda: [("pnp:usb\\vid_054c&pid_0e53\\inst1", "COM7")],
            query_port=lambda com: ("ok", (88, True)),
        )
        [st] = prov.poll()
        self.assertEqual((st.level, st.charging, st.online, st.kind), (88, True, True, "headset"))

        # Port normalization rejects unrelated VIDs
        self.assertIsNone(sony_inzone_h9.normalize_port_entry("USB\\VID_1234&PID_5678\\1", "", "COM3"))
        self.assertEqual(
            sony_inzone_h9.normalize_port_entry("USB\\VID_054C&PID_0E53&MI_03\\1234", "USB\\VID_054C&PID_0E53\\1234", "com5"),
            ("pnp:usb\\vid_054c&pid_0e53\\1234", "COM5"),
        )

    def test_hci_sequence_order_and_baud_fallback(self):
        calls = []

        def fake_exchange(cmd, ev_id, parser, transaction=1):
            calls.append((cmd, ev_id, transaction))
            if (cmd, ev_id) == (0x21, 0x01):
                return True
            if (cmd, ev_id) == (0x41, 0x02):
                return True
            if (cmd, ev_id, transaction) == (0x41, 0x04, 1):
                return None
            return (51, False)

        self.assertEqual(sony_inzone_h9.run_hci_sequence(fake_exchange), ("ok", (51, False)))
        self.assertEqual(calls, [(0x21, 0x01, 1), (0x41, 0x02, 1), (0x41, 0x04, 1), (0x41, 0x04, 2)])

        # Headset offline: link check answers 0 and no battery query is sent.
        calls.clear()

        def offline(cmd, ev_id, parser, transaction=1):
            calls.append((cmd, ev_id, transaction))
            return False if (cmd, ev_id) == (0x21, 0x01) else None

        self.assertEqual(sony_inzone_h9.run_hci_sequence(offline), ("offline", None))
        self.assertEqual(calls, [(0x21, 0x01, 1)])

        # A missing status init reply must not stop the battery query.
        calls.clear()

        def no_init_reply(cmd, ev_id, parser, transaction=1):
            calls.append((cmd, ev_id, transaction))
            if (cmd, ev_id) == (0x21, 0x01):
                return True
            if (cmd, ev_id) == (0x41, 0x02):
                return None
            return (77, True)

        self.assertEqual(sony_inzone_h9.run_hci_sequence(no_init_reply), ("ok", (77, True)))
        self.assertEqual(calls, [(0x21, 0x01, 1), (0x41, 0x02, 1), (0x41, 0x04, 1)])

        # 1. 115200 link check unanswered -> retries once at 460800 and succeeds.
        bauds = []
        active_baud = [0]

        def configure(baud):
            bauds.append(baud)
            active_baud[0] = baud
            return True

        def ex_460800_only(cmd, ev_id, parser, transaction=1):
            if active_baud[0] != 460800:
                return None
            if (cmd, ev_id) == (0x21, 0x01):
                return True
            if (cmd, ev_id) == (0x41, 0x04):
                return (62, False)
            return True

        res_460800 = sony_inzone_h9.query_with_baud_fallback(configure, ex_460800_only, sleep_fn=lambda _s: None)
        self.assertEqual(res_460800, ("ok", (62, False)))
        self.assertEqual(bauds, [115200, 460800])

        # 2. 115200 link check answers True (battery times out) -> must NOT fall back to 460800.
        bauds.clear()

        def ex_link_only(cmd, ev_id, parser, transaction=1):
            return True if (cmd, ev_id) == (0x21, 0x01) else None

        res_link = sony_inzone_h9.query_with_baud_fallback(configure, ex_link_only, sleep_fn=lambda _s: None)
        self.assertEqual(res_link, ("no_reply", None))
        self.assertEqual(bauds, [115200])

        # 3. 115200 link check answers False (offline) -> must NOT fall back to 460800.
        bauds.clear()

        def ex_offline(cmd, ev_id, parser, transaction=1):
            return False if (cmd, ev_id) == (0x21, 0x01) else None

        res_off = sony_inzone_h9.query_with_baud_fallback(configure, ex_offline, sleep_fn=lambda _s: None)
        self.assertEqual(res_off, ("offline", None))
        self.assertEqual(bauds, [115200])


if __name__ == "__main__":
    unittest.main()

"""Offline regression tests for 2026-12-11 Triage Wave 1:
- #2619 ROG Pelta wired USB-C (0B05:1B82): asus_headset PIDS, FF AA payload[5:7], _drain(), topology & CHARGING_TWINS
- #2717 VALKYRIE VK-87 / VK-87 Loki (05AC:024F "VK-87 Wireless Receiver"): aula_keyboard MI_03 + topology guard
- #2695 Jingzao JZ M5 (362D:D107 "Wireless Link-KM"): skn_ultralink_8k declarative family
- #2667/#2668 ATK RS8 Neo (373B:1255): pulsar exclusion + vgn_v4_keyboard 20B Wireless8K 0x66 framing
- #2675 HyperX Cloud III Wireless (03F0:05B7): noise flush, battery no_reply retry & 1-poll transient miss grace
"""
from __future__ import annotations

import pathlib
import sys
import types
import unittest
from unittest.mock import patch

ENGINE = pathlib.Path(__file__).resolve().parents[1]
TESTS = pathlib.Path(__file__).resolve().parent
for p in (str(TESTS), str(ENGINE)):
    if p not in sys.path:
        sys.path.insert(0, p)

import _hidstub  # noqa: F401
import families
import known_ids
import server
from providers import asus_headset as AH
from providers import aula_keyboard as AK
from providers import hyperx_cloud3 as HC3
from providers import pulsar as PU
from providers import vgn_v4_keyboard as VV4


class _DrainingPeltaDevice:
    def __init__(self, responses):
        self.responses = list(responses)
        self.writes = []
        self.nonblocking_calls = []
        self.closed = 0

    def open_path(self, _path):
        pass

    def set_nonblocking(self, on):
        self.nonblocking_calls.append(bool(on))

    def write(self, data):
        self.writes.append(list(data))
        return len(data)

    def read(self, _length, timeout_ms=None):
        if timeout_ms is None:
            # Nonblocking drain clears only pre-queued junk frames before returning [].
            if self.responses and self.responses[0] == "JUNK":
                self.responses.pop(0)
                return [0xCC, 0x09, 0x99] + [0] * 61
            return []
        if not self.responses:
            return []
        item = self.responses.pop(0)
        return list(item)

    def close(self):
        self.closed += 1


class _FakeW8K20Responder:
    """Simulated 20-byte Wireless8K keyboard dongle (reportId=9 + 19B body)."""

    def __init__(self, reply_inner: bytes, rid: int = 9):
        self.rid = rid
        self.reply_inner = reply_inner
        self.rx_frames, _ = VV4.w8k_split_frames(reply_inner, rid, start_sync=0, report_bytes=20)
        self.writes = []
        self.queue = []
        self.tx_reassembled = bytearray()
        self.tx_seen = set()
        self.rx_index = 0

    def open_path(self, _path):
        pass

    def write(self, data):
        pkt = bytes(data)
        self.writes.append(pkt)
        parsed = VV4.w8k_parse_frame(pkt, self.rid, report_bytes=20)
        if parsed is None:
            return len(pkt)
        _sync, total, cur, length, chunk, header4 = parsed
        if length > 0:
            if cur not in self.tx_seen:
                self.tx_seen.add(cur)
                self.tx_reassembled.extend(chunk)
            self.queue.append(VV4.w8k_make_ack(self.rid, header4, report_bytes=20))
            if cur == total and len(self.tx_seen) == total:
                self.rx_index = 0
                if self.rx_frames:
                    self.queue.append(self.rx_frames[0][3])
                    self.rx_index = 1
        elif length == 0:
            # Host ACKed one RX data chunk: push next RX chunk if any.
            if self.rx_index < len(self.rx_frames):
                self.queue.append(self.rx_frames[self.rx_index][3])
                self.rx_index += 1
        return len(pkt)

    def read(self, _length, timeout_ms=0):
        if timeout_ms == VV4.DRAIN_TIMEOUT_MS:
            return []
        if self.queue:
            return list(self.queue.pop(0))
        return []

    def close(self):
        pass


class _StatefulHyperXBus:
    def __init__(self, scripted_polls):
        # list of per-poll callbacks/dicts: path -> list of writes handled cleanly
        self.scripted = list(scripted_polls)
        self.poll_idx = -1
        self.writes = []

    def next_poll(self):
        self.poll_idx += 1
        return self.scripted[self.poll_idx]

    def device_class(self):
        bus = self

        class FakeDevice:
            def __init__(self):
                self.pending = []
                self.nonblocking = []

            def open_path(self, _path):
                pass

            def set_nonblocking(self, on):
                self.nonblocking.append(bool(on))

            def write(self, packet):
                pkt = list(packet)
                bus.writes.append((bus.poll_idx, pkt))
                plan = bus.scripted[bus.poll_idx]
                reply_list = plan(pkt)
                self.pending.extend(reply_list)
                return len(pkt)

            def error(self):
                return ""

            def read(self, _length, timeout_ms=None):
                if timeout_ms is None:
                    plan = bus.scripted[bus.poll_idx]
                    junk = getattr(plan, "junk", None)
                    if callable(junk):
                        return junk()
                    return []
                return list(self.pending.pop(0)) if self.pending else []

            def close(self):
                pass

        return FakeDevice


class Triage20261211Wave1Tests(unittest.TestCase):
    def test_rog_pelta_1b82_wired_poll_ffaa_and_charging_twins(self):
        self.assertEqual(AH.PIDS[0x1B82], "ROG Pelta")
        info = {
            "vendor_id": 0x0B05,
            "product_id": 0x1B82,
            "interface_number": 3,
            "usage_page": 0xFF00,
            "usage": 0x0001,
            "product_string": "ROG PELTA",
            "physical_id": r"pnp:usb\vid_0b05&pid_1b82\5&pelta_c",
            "path": rb"\\?\hid#vid_0b05&pid_1b82&mi_03&col02#8&pelta_c",
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"204": 64},
            "output_report_sizes": {"204": 64},
            "input_report_proof": "caps",
            "output_report_proof": "caps",
        }
        bat_ok = [0xCC, 0x12, 0x07, 0x00, 0x00, 0x05, 72] + [0] * 57
        chg_ok = [0xCC, 0x12, 0x08, 0x00, 0x00, 0x01] + [0] * 58
        dev_ok = _DrainingPeltaDevice(["JUNK", "JUNK", bat_ok, chg_ok])
        prov = AH.AsusHeadsetProvider()
        with patch.object(AH.hid, "device", return_value=dev_ok), \
             patch.object(AH.hidlist, "enumerate", return_value=[info]):
            out = prov.poll()
        self.assertEqual(len(out), 1)
        self.assertEqual((out[0].name, out[0].level, out[0].charging, out[0].charging_known),
                         ("ROG Pelta", 72, True, True))
        self.assertEqual(dev_ok.nonblocking_calls[:2], [True, False])

        # Payload error marker at [5:7] == FF AA must reject cleanly
        err_reply = [0xCC, 0x12, 0x07, 0x00, 0x00, 0xFF, 0xAA] + [0] * 57
        dev_err = _DrainingPeltaDevice([err_reply])
        prov_err = AH.AsusHeadsetProvider()
        with patch.object(AH.hid, "device", return_value=dev_err), \
             patch.object(AH.hidlist, "enumerate", return_value=[info]):
            self.assertEqual(prov_err.poll(), [])
        self.assertIn("DELTA II device error FF AA", prov_err.diagnostics())

        topo_src = (ENGINE / "topology.py").read_text(encoding="utf-8")
        self.assertIn("0x1B82", topo_src)
        self.assertEqual(server.CHARGING_TWINS[(0x0B05, 0x1B82)], (0x0B05, 0x1B84))

    def test_valkyrie_vk87_05ac_024f_mi03_only_and_topology(self):
        self.assertEqual(AK.VK87_PRODUCT, "VK-87 Wireless Receiver")
        self.assertIn("VK-87 Wireless Receiver", AK.SONIX_AA1018_FALLBACK_PRODUCTS)
        phys = r"pnp:usb\vid_05ac&pid_024f\5&vk87"
        mi03 = {
            "vendor_id": 0x05AC,
            "product_id": 0x024F,
            "interface_number": 3,
            "usage_page": 0xFF60,
            "usage": 0x0061,
            "product_string": "VK-87 Wireless Receiver",
            "physical_id": phys,
            "path": rb"\\?\hid#vid_05ac&pid_024f&mi_03#vk87",
            "input_report_length": 33,
            "output_report_length": 33,
            "input_report_sizes": {"0": 33},
            "output_report_sizes": {"0": 33},
        }
        mi04 = dict(
            mi03,
            interface_number=4,
            path=rb"\\?\hid#vid_05ac&pid_024f&mi_04#vk87",
            input_report_length=65,
            output_report_length=65,
            input_report_sizes={"0": 65},
            output_report_sizes={"0": 65},
        )
        rep_2001 = [0x20, 0x01, 0x00, 83] + [0] * 27
        rep_2001.append(sum(rep_2001) & 0xFF)
        opened = []

        class FakeVk87:
            def __init__(self, frames):
                self._frames = list(frames)
                self.writes = []

            def open_path(self, p):
                opened.append(p)
                if p == mi04["path"]:
                    raise AssertionError("MI_04 must never be opened")

            def write(self, pkt):
                self.writes.append(list(pkt))
                return len(pkt)

            def read(self, _n, _ms=0):
                return list(self._frames.pop(0)) if self._frames else []

            def close(self):
                pass

        fake_main = FakeVk87([rep_2001])
        prov = AK.AulaF108ProProvider()
        with patch("battery_hid.hid.device", return_value=fake_main), \
             patch("battery_hid.hidlist.enumerate", return_value=[mi04, mi03]):
            out = prov.poll()
        self.assertEqual(len(out), 1)
        self.assertEqual((out[0].name, out[0].level, out[0].kind), ("瓦尔基里 VK-87", 83, "keyboard"))
        self.assertEqual(opened, [mi03["path"]])
        self.assertEqual(fake_main.writes[0][:4], [0x00, 0x20, 0x01, 0x00])

        # Unlisted 05AC:024F product stays untouched
        unknown = dict(mi03, product_string="Unknown 05AC Keyboard")
        before_opened = len(opened)
        prov_unk = AK.AulaF108ProProvider()
        with patch("battery_hid.hid.device", side_effect=lambda: FakeVk87([])), \
             patch("battery_hid.hidlist.enumerate", return_value=[unknown]):
            self.assertEqual(prov_unk.poll(), [])
        self.assertEqual(len(opened), before_opened)

        topo_src = (ENGINE / "topology.py").read_text(encoding="utf-8")
        self.assertIn('"VK-87 Wireless Receiver"', topo_src)

    def test_jingzao_jzm5_362d_d107_skn_ultralink_family(self):
        skn = families.load()["skn_ultralink_8k"]
        match = skn.device_for(0x362D, 0xD107, "Wireless Link-KM")
        self.assertIsNotNone(match)
        self.assertEqual(match.name, "京造 JZ M5")
        self.assertIsNone(skn.device_for(0x362D, 0xD107, "Other Link Dongle"))

    def test_atk_rs8_neo_373b_1255_pulsar_exclusion_and_vgn_v4_20b_w8k(self):
        self.assertIn(0x1255, PU.ATK_DEDICATED_PIDS)
        self.assertEqual(server.PROVIDER_VIDS["vgn_v4_keyboard"], (0x391D, 0x373B, 0x372E))
        phys = r"pnp:usb\vid_373b&pid_1255\5&rs8_neo"
        compx_info = {
            "vendor_id": 0x373B,
            "product_id": 0x1255,
            "interface_number": 1,
            "usage_page": 0xFF02,
            "usage": 0x0002,
            "product_string": "ATK RS8 Neo",
            "physical_id": phys,
            "path": rb"\\?\hid#vid_373b&pid_1255&mi_01#rs8_ff02",
            "input_report_length": 17,
            "output_report_length": 17,
        }
        w8k_info20 = {
            "vendor_id": 0x373B,
            "product_id": 0x1255,
            "interface_number": 2,
            "usage_page": 0xFF60,
            "usage": 0x0061,
            "product_string": "ATK RS8 Neo",
            "physical_id": phys,
            "path": rb"\\?\hid#vid_373b&pid_1255&mi_02#rs8_ff60",
            "input_report_length": 20,
            "output_report_length": 20,
            "input_report_sizes": {"9": 20},
            "output_report_sizes": {"9": 20},
        }
        opened_pulsar = []

        class NeverOpen:
            def open_path(self, p):
                opened_pulsar.append(p)
                raise AssertionError("pulsar must never open 373B:1255")

        p_prov = PU.PulsarProvider()
        with patch.object(PU.hid, "device", side_effect=lambda: NeverOpen()), \
             patch.object(PU.hidlist, "enumerate", side_effect=lambda vid=0: [compx_info, w8k_info20] if vid == 0x373B else []), \
             patch.object(PU, "output_length", return_value=17):
            self.assertEqual(p_prov.poll(), [])
        self.assertEqual(opened_pulsar, [])

        # Length mismatch (64B instead of 20B) must fail closed for 373B:1255
        self.assertEqual(VV4.proven_report_id(w8k_info20), 9)
        self.assertIsNone(VV4.proven_report_id(dict(
            w8k_info20, input_report_length=64, output_report_length=64,
            input_report_sizes={"9": 64}, output_report_sizes={"9": 64},
        )))
        self.assertGreaterEqual(server.recognized_candidate_count("vgn_v4_keyboard", [w8k_info20]), 1)

        # Full 20B Wireless8K roundtrip without any 64B direct probe
        reply_body = bytearray(63)
        reply_body[0] = VV4.CMD_BATTERY
        reply_body[3] = 0x01
        reply_body[5] = 0x02
        reply_body[6] = 88
        reply_body[7] = 0x10
        reply_body[62] = VV4.calculate_crc(9, bytes(reply_body))
        reply_inner = bytes((9,)) + bytes(reply_body)

        fake_dongle = _FakeW8K20Responder(reply_inner, rid=9)
        v_prov = VV4.VgnV4KeyboardProvider()
        with patch.object(VV4.hid, "device", return_value=fake_dongle), \
             patch.object(VV4.hidlist, "enumerate", side_effect=lambda vid=0: [w8k_info20] if vid == 0x373B else []):
            out = v_prov.poll()

        self.assertEqual(len(out), 1)
        self.assertEqual((out[0].name, out[0].level, out[0].kind, out[0].charging_known),
                         ("ATK RS8 Neo", 88, "keyboard", False))
        self.assertEqual(bytes(fake_dongle.tx_reassembled), VV4.make_request(9))
        self.assertTrue(all(len(pkt) == 20 for pkt in fake_dongle.writes))

        topo_src = (ENGINE / "topology.py").read_text(encoding="utf-8")
        self.assertIn("attrs.vendor in (0x391D, 0x373B, 0x372E)", topo_src)

    def test_hyperx_cloud3_noise_drain_retry_and_transient_miss_grace(self):
        entry = {
            "product_id": 0x05B7,
            "path": rb"\\?\hid#vid_03f0&pid_05b7&mi_03&col01#cloud3",
            "physical_id": r"pnp:usb\vid_03f0&pid_05b7\5&cloud3",
            "interface_number": 3,
            "usage_page": HC3.USAGE_PAGE,
            "usage": HC3.USAGE,
        }
        bat_75 = [0x66, 0x89, 0x0E, 0xD7, 75] + [0] * 57
        bat_00 = [0x66, 0x89, 0x00, 0x00, 0x00] + [0] * 57
        chg_0 = [0x66, 0x8A, 0x00] + [0] * 59
        junk_pkt = [0x66, 0x09, 0x01] + [0] * 59

        # Subtest A: 12 unrelated frames before reply still succeed inside READ_ATTEMPTS=16
        def poll_noisy(pkt):
            if pkt[1] == HC3.CMD_BATTERY:
                return [junk_pkt] * 12 + [bat_75]
            return [chg_0]

        poll_noisy.junk_left = 4

        def junk_gen():
            if poll_noisy.junk_left > 0:
                poll_noisy.junk_left -= 1
                return junk_pkt
            return []

        poll_noisy.junk = junk_gen

        bus_a = _StatefulHyperXBus([poll_noisy])
        prov_a = HC3.HyperXCloud3Provider()
        with patch.object(HC3.hid, "device", bus_a.device_class()), \
             patch.object(HC3.hidlist, "enumerate", return_value=[entry]), \
             patch.object(HC3, "time", types.SimpleNamespace(sleep=lambda _s: None)):
            bus_a.next_poll()
            out_a = prov_a.poll()
        self.assertEqual(len(out_a), 1)
        self.assertEqual((out_a[0].level, out_a[0].online, out_a[0].cached, out_a[0].connection_known),
                         (75, True, False, True))

        # Subtest B: TRANSIENT_MISS_GRACE=2 keeps cached online across 2 consecutive no_reply polls, 3rd goes offline
        bus_b = _StatefulHyperXBus([
            lambda pkt: [bat_75] if pkt[1] == HC3.CMD_BATTERY else [chg_0],
            lambda _pkt: [],  # poll 2: retry happens and also gets no_reply -> grace 1/2
            lambda _pkt: [],  # poll 3: grace 2/2
            lambda _pkt: [],  # poll 4: grace exhausted -> offline
        ])
        prov_b = HC3.HyperXCloud3Provider()
        with patch.object(HC3.hid, "device", bus_b.device_class()), \
             patch.object(HC3.hidlist, "enumerate", return_value=[entry]), \
             patch.object(HC3, "time", types.SimpleNamespace(sleep=lambda _s: None)):
            bus_b.next_poll()
            p1 = prov_b.poll()
            bus_b.next_poll()
            p2 = prov_b.poll()
            bus_b.next_poll()
            p3 = prov_b.poll()
            bus_b.next_poll()
            p4 = prov_b.poll()
        self.assertEqual((p1[0].level, p1[0].cached, p1[0].online, p1[0].connection_known), (75, False, True, True))
        self.assertEqual((p2[0].level, p2[0].cached, p2[0].online, p2[0].connection_known), (75, True, True, False))
        self.assertEqual((p3[0].level, p3[0].cached, p3[0].online, p3[0].connection_known), (75, True, True, False))
        self.assertEqual(p4, [])
        self.assertEqual(len([w for idx, w in bus_b.writes if idx == 1 and w[1] == HC3.CMD_BATTERY]), 2)

        # Subtest C: explicit offline (66 89 00 00) from online state performs 1 read-only confirmation query (=2 writes) and emits explicit disconnected with 0 grace
        bus_c = _StatefulHyperXBus([
            lambda pkt: [bat_75] if pkt[1] == HC3.CMD_BATTERY else [chg_0],
            lambda pkt: [bat_00] if pkt[1] == HC3.CMD_BATTERY else [],
        ])
        prov_c = HC3.HyperXCloud3Provider()
        with patch.object(HC3.hid, "device", bus_c.device_class()), \
             patch.object(HC3.hidlist, "enumerate", return_value=[entry]), \
             patch.object(HC3, "time", types.SimpleNamespace(sleep=lambda _s: None)):
            bus_c.next_poll()
            self.assertEqual(len(prov_c.poll()), 1)
            bus_c.next_poll()
            off_c = prov_c.poll()
        self.assertEqual(len(off_c), 1)
        self.assertEqual((off_c[0].key, off_c[0].level, off_c[0].online, off_c[0].connection_known, off_c[0].charging_known),
                         ("hyperx:05b7", None, False, True, False))
        self.assertEqual(len([w for idx, w in bus_c.writes if idx == 1 and w[1] == HC3.CMD_BATTERY]), 2)

        # Subtest D: unplugging clears cache so replug without reply does not hold old cached online
        bus_d = _StatefulHyperXBus([
            lambda pkt: [bat_75] if pkt[1] == HC3.CMD_BATTERY else [chg_0],
            lambda _pkt: [],
        ])
        prov_d = HC3.HyperXCloud3Provider()
        with patch.object(HC3.hid, "device", bus_d.device_class()), \
             patch.object(HC3, "time", types.SimpleNamespace(sleep=lambda _s: None)):
            with patch.object(HC3.hidlist, "enumerate", return_value=[entry]):
                bus_d.next_poll()
                self.assertEqual(len(prov_d.poll()), 1)
            with patch.object(HC3.hidlist, "enumerate", return_value=[]):
                self.assertEqual(prov_d.poll(), [])
            with patch.object(HC3.hidlist, "enumerate", return_value=[entry]):
                bus_d.next_poll()
                self.assertEqual(prov_d.poll(), [])

        # Subtest E: receiver swap with different physical_id never attaches old reading
        entry_b = dict(
            entry,
            path=rb"\\?\hid#vid_03f0&pid_05b7&mi_03&col01#cloud3_other",
            physical_id=r"pnp:usb\vid_03f0&pid_05b7\5&cloud3_other",
        )
        bus_e = _StatefulHyperXBus([
            lambda pkt: [bat_75] if pkt[1] == HC3.CMD_BATTERY else [chg_0],
            lambda _pkt: [],
        ])
        prov_e = HC3.HyperXCloud3Provider()
        with patch.object(HC3.hid, "device", bus_e.device_class()), \
             patch.object(HC3, "time", types.SimpleNamespace(sleep=lambda _s: None)):
            with patch.object(HC3.hidlist, "enumerate", return_value=[entry]):
                bus_e.next_poll()
                self.assertEqual(len(prov_e.poll()), 1)
            with patch.object(HC3.hidlist, "enumerate", return_value=[entry_b]):
                bus_e.next_poll()
                self.assertEqual(prov_e.poll(), [])

        # Subtest F: alias invalid_reply beats no_reply regardless of order (no grace)
        bad_bat = [0x66, 0x89, 0x0E, 0xD7, 250] + [0] * 57
        alias_fcc = dict(
            entry,
            product_id=0x0FCC,
            path=rb"\\?\hid#vid_03f0&pid_0fcc&mi_03&col01#cloud3_alias",
            physical_id=r"pnp:usb\vid_03f0&pid_0fcc\5&cloud3_alias",
        )
        for order in ([entry, alias_fcc], [alias_fcc, entry]):
            bus_f = _StatefulHyperXBus([
                lambda pkt: [bat_75] if pkt[1] == HC3.CMD_BATTERY else [chg_0],
                lambda pkt: [bat_75] if pkt[1] == HC3.CMD_BATTERY else [chg_0],
                lambda pkt: [bad_bat] if b"0fcc" in pkt else [],  # unused placeholder replaced below
            ])
            prov_f = HC3.HyperXCloud3Provider()
            with patch.object(HC3.hid, "device", bus_f.device_class()), \
                 patch.object(HC3, "time", types.SimpleNamespace(sleep=lambda _s: None)), \
                 patch.object(HC3.hidlist, "enumerate", return_value=order):
                bus_f.next_poll()
                self.assertEqual(len(prov_f.poll()), 1)
            with patch.object(prov_f, "_query_ex", side_effect=[
                (None, "no_reply"),
                (None, "no_reply"),
                (bad_bat, "ok"),
            ]) if order[0]["product_id"] == 0x05B7 else patch.object(prov_f, "_query_ex", side_effect=[
                (bad_bat, "ok"),
                (None, "no_reply"),
                (None, "no_reply"),
            ]), patch.object(HC3.hidlist, "enumerate", return_value=order):
                self.assertEqual(prov_f.poll(), [])

    def test_known_ids_index_includes_20261211_wave1_entries(self):
        index = known_ids.build_index()
        for p in ("asus_headset", "vgn_v4_keyboard", "aula_keyboard", "families"):
            self.assertNotIn(p, index["unparsed"])
        entries = {(r["provider"], r["vendorId"], r["productId"]) for r in index["devices"]}
        self.assertIn(("asus_headset", 0x0B05, 0x1B82), entries)
        self.assertIn(("vgn_v4_keyboard", 0x391D, 0x2A03), entries)
        self.assertIn(("vgn_v4_keyboard", 0x373B, 0x1255), entries)
        self.assertIn(("families", 0x362D, 0xD107), entries)


if __name__ == "__main__":
    unittest.main()

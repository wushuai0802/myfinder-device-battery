"""Offline regression tests for 2026-12-03 Wave 1 device batch.

Covers:
1. AULA SC360SE / shared 249A:5C2F & 248A:5D2E (aula_sc360se.py):
   - Passive-first C0 01 notify (zero writes).
   - Active 00 10 read-only query -> 32B reply (online/asleep, percent, charging).
   - Accepts MI_02 FF01:0010 (#1385) and MI_02 0001:0000 (#1486/#1495).
   - Rejects wrong interface, ambiguous collection, unproven 33B reports, and stands
     aside when AULA SC360SE.exe is running.
2. METAPHYUNI / Mpanda P1 1K (3554:F5A2, #1451) in pulsar.py:
   - Exact user hardware capture 08 04 00 00 00 02 64 00 10 43 ... 90 -> 100%, 4163mV.
   - Strict FF02:0002 17B proof required; zero sends when unproven.
3. HyperX Cloud II Wireless Kingston (0951:1718, #1500) in hyperx_flight_s.py:
   - Exact FF13:0001 Output 06 -> Input 0B (0B 00 BB 02 ... <percent@7>) read-only query.
   - Rejects wrong report ID (0x06), wrong marker (!= 0xBB), and 0% placeholder.
4. ZhuAudio ZG4 (3654:5055, #1498) strict raw descriptor fallback in zhuaudio.py:
   - Accepts error-free proof="descriptor" with exact {"206":64}/{"205":64}, while
     still rejecting descriptor proofs accompanied by report_descriptor_error.
"""
from __future__ import annotations

import sys
import types
import unittest
from unittest.mock import patch

import _hidstub  # noqa: F401
from providers import aula_sc360se as sc
from providers import hyperx_flight_s as hxf
from providers import pulsar as P
from test_zhuaudio import P as ZhuP, connected as zhu_connected, entry as zhu_entry, fixture as zhu_fixture, reply as zhu_reply


def _sc_info(vid=0x249A, pid=0x5C2F, usage_page=0xFF01, usage=0x0010, **overrides):
    info = {
        "vendor_id": vid,
        "product_id": pid,
        "interface_number": 2,
        "usage_page": usage_page,
        "usage": usage,
        "product_string": "Wireless-Receiver",
        "physical_id": rf"pnp:usb\vid_{vid:04x}&pid_{pid:04x}\sample",
        "path": rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_02#sample".encode("ascii"),
        "input_report_length": 33,
        "output_report_length": 33,
        "input_report_sizes": {"0": 33},
        "output_report_sizes": {"0": 33},
    }
    info.update(overrides)
    return info



def _vendor_opt_out(*physicals):
    """#3416: the per-device user override that restores the old stand-aside."""
    import vendor_coexist
    vendor_coexist.reset()
    vendor_coexist.set_overrides({vendor_coexist.public_id(p): False for p in physicals})
    return vendor_coexist

class FakeScDevice:
    def __init__(self, reads=()):
        self._reads = list(reads)
        self.opened = []
        self.writes = []
        self.closed = 0

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def read(self, length, timeout_ms):
        return self._reads.pop(0) if self._reads else []

    def close(self):
        self.closed += 1


class AulaSc360SeTests(unittest.TestCase):
    def _poll(self, inventory, reads=(), running=False):
        dev = FakeScDevice(reads)
        fake_hid = types.SimpleNamespace(device=lambda: dev)
        fake_hidlist = types.SimpleNamespace(
            enumerate=lambda vid=0: [d for d in inventory if not vid or d.get("vendor_id") == vid]
        )
        with patch.dict(sys.modules, {"hid": fake_hid}), patch.object(sc, "hid", fake_hid), patch.object(sc, "hidlist", fake_hidlist):
            provider = sc.AulaSc360SeProvider(running=lambda names: running)
            statuses = provider.poll()
            return statuses, provider.diagnostics(), dev

    def test_passive_c0_01_push_reads_without_any_writes(self):
        push = [0xC0, 0x01, 78, 0x01] + [0] * 28
        statuses, _, dev = self._poll([_sc_info()], reads=[push])
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging, st.charging_known), ("2.4G 无线鼠标（249A）", 78, True, True))
        self.assertEqual((st.kind, st.source, st.verification_level), ("mouse", "aula_sc360se", "C"))
        self.assertEqual(dev.writes, [])
        self.assertEqual(dev.closed, 1)

    def test_active_00_10_query_reads_percent_charging_and_supports_0001_0000_collection(self):
        # Empty passive listen -> sends one 33B 00 10 query -> 32B reply (reply[1]=00, [12]=0, [13]=64, [14]=1)
        reply = [0] * 32
        reply[0] = 0x10
        reply[1] = 0x00
        reply[12] = 0x00  # not charging
        reply[13] = 64    # 64%
        reply[14] = 0x01  # online
        info_0001 = _sc_info(usage_page=0x0001, usage=0x0000, release_number=0x0184,
                             physical_id=r"pnp:usb\vid_249a&pid_5c2f&rev_0184\sample",
                             input_report_proof="descriptor", output_report_proof="descriptor")
        for bad in (dict(info_0001, input_report_sizes={}, input_report_proof="failed"),
                    dict(info_0001, output_report_sizes=None, output_report_proof="failed"),
                    dict(info_0001, input_report_length=32)):
            statuses, _, dev = self._poll([bad], reads=[[], reply])
            self.assertEqual((statuses, dev.opened, dev.writes), ([], [], []))
        statuses, _, dev = self._poll([info_0001], reads=[[], reply])
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging, statuses[0].charging_known), (64, False, True))
        self.assertEqual(len(dev.writes), 1)
        self.assertEqual(len(dev.writes[0]), 33)
        self.assertEqual(dev.writes[0][:2], bytes([0x00, 0x10]))
        self.assertEqual(dev.writes[0][32], 0x00)

    def test_wired_248a_5d2e_and_offline_sleep_handling(self):
        offline = [0] * 32
        offline[0] = 0x10
        offline[1] = 0x00
        offline[13] = 90
        offline[14] = 0x00  # offline / asleep
        statuses, diags, dev = self._poll([_sc_info(vid=0x248A, pid=0x5D2E)], reads=[[], offline])
        self.assertEqual(statuses, [])
        self.assertTrue(any("asleep" in d for d in diags))
        self.assertEqual(len(dev.writes), 1)

    def test_all_zero_and_noise_frames_are_ignored_not_asleep_or_reading(self):
        self.assertEqual(sc.parse_status_reply([0] * 32), ("ignored", None, False))
        noise = [0] * 32
        noise[0] = 0x99
        noise[12] = 0x00
        noise[13] = 55
        noise[14] = 0xFF  # invalid online byte
        self.assertEqual(sc.parse_status_reply(noise), ("ignored", None, False))

    def test_stands_aside_when_official_driver_running(self):
        # #3416: stand-aside is now the per-device opt-out (default reads with conflict backoff).
        coexist = _vendor_opt_out(_sc_info()["physical_id"])
        self.addCleanup(coexist.reset)
        statuses, diags, dev = self._poll([_sc_info()], reads=[], running=True)
        self.assertEqual(statuses, [])
        self.assertEqual(dev.opened, [])
        self.assertEqual(dev.writes, [])
        self.assertTrue(any("stepping aside" in d for d in diags))

    def test_rejects_wrong_interface_unproven_reports_or_ambiguous_collection(self):
        bad_inventories = [
            [_sc_info(interface_number=0)],
            [_sc_info(input_report_length=64, input_report_sizes=None)],
            [_sc_info(output_report_sizes={"1": 33})],
            [_sc_info(physical_id="collection:unresolved")],
            [_sc_info(usage_page=0xFF01, usage=0x0010), _sc_info(usage_page=0x0001, usage=0x0000)],
        ]
        for inv in bad_inventories:
            with self.subTest(inv=inv):
                statuses, _, dev = self._poll(inv)
                self.assertEqual(statuses, [])
                self.assertEqual(dev.opened, [])
                self.assertEqual(dev.writes, [])


class MpandaP1StrictPulsarTests(unittest.TestCase):
    def test_mpanda_p1_hardware_capture_checksum_and_reading(self):
        # Exact #1451 capture: 08 04 00 00 00 02 64 00 10 43 00 00 00 00 00 00 90
        frame = bytes.fromhex("0804000000026400104300000000000090")
        self.assertEqual(P.parse_fb49_power(frame), (100, False))
        self.assertEqual(P.parse_power(frame), (100, False))
        self.assertIn((0x3554, 0xF5A2), P.MPANDA_STRICT_IDS)
        self.assertIn(0xF5A2, P.PIDS[0x3554])
        self.assertEqual(P.PIDS[0x3554][0xF5A2], "玄熊猫 P1")

    def test_mpanda_ultra_4k_f5ac_strict_report8_enrollment_and_gates(self):
        # #2464 / #2743: 3554:F5AC ("MpandaMouse Ultra") strict MI_01 FF02:0002 17B/17B, no DPI, proven charging bit
        self.assertIn((0x3554, 0xF5AC), P.MPANDA_STRICT_IDS)
        self.assertIn((0x3554, 0xF5AC), P.STRICT_REPORT8_PREFIXES)
        self.assertNotIn((0x3554, 0xF5AC), P.DPI_MODELS)
        self.assertIn((0x3554, 0xF5AC), P.STRICT_CHARGING_PROVEN_IDS)
        self.assertIn("pulsar:3554f5ac:", P.STRICT_CHARGING_PROVEN_PREFIXES)
        self.assertEqual(P.PIDS[0x3554][0xF5AC], "玄熊猫 Ultra 4K")

        info = {
            "vendor_id": 0x3554,
            "product_id": 0xF5AC,
            "product_string": "MpandaMouse Ultra",
            "interface_number": 1,
            "usage_page": 0xFF02,
            "usage": 0x0002,
            "path": rb"\\?\hid#vid_3554&pid_f5ac&mi_01&col05#sample",
            "physical_id": r"pnp:usb\vid_3554&pid_f5ac\sample",
            "input_report_length": 17,
            "output_report_length": 17,
            "input_report_sizes": {"8": 17},
            "output_report_sizes": {"8": 17},
        }
        # Valid CompX 17B reply with #2743-verified byte[7]=0x01 -> charging_known=True
        frame = bytearray([0x08, 0x04, 0x00, 0x00, 0x00, 0x02, 78, 0x01, 0x0F, 0x50] + [0] * 6)
        frame.append(P.checksum(list(frame)))
        dev = FakeScDevice(reads=[b"", bytes(frame)])
        with patch.object(P.hid, "device", return_value=dev), \
             patch.object(P.hidlist, "enumerate", side_effect=lambda vid=0: [info] if vid in (0, 0x3554) else []):
            provider = P.PulsarProvider()
            statuses = provider.poll()
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging, st.charging_known, st.kind),
                         ("MpandaMouse Ultra", 78, True, True, "mouse"))
        self.assertIsNone(st.dpi)
        self.assertEqual(st.physical_id, info["physical_id"])
        self.assertEqual(dev.writes, [bytes(P.make_request())])

        # Reject unproven caps, wrong interface, or unresolved parent without opening device
        for bad in (
            dict(info, input_report_sizes={"8": 64}, input_report_length=64),
            dict(info, interface_number=2),
            dict(info, physical_id="collection:unresolved"),
        ):
            bad_dev = FakeScDevice()
            with patch.object(P.hid, "device", return_value=bad_dev), \
                 patch.object(P.hidlist, "enumerate", side_effect=lambda vid=0: [bad] if vid in (0, 0x3554) else []):
                self.assertEqual(P.PulsarProvider().poll(), [])
            self.assertEqual(bad_dev.opened, [])
            self.assertEqual(bad_dev.writes, [])


class HyperXCloud2KingstonTests(unittest.TestCase):
    def test_kingston_0951_1718_reads_battery_from_report_0b(self):
        info = {
            "vendor_id": 0x0951,
            "product_id": 0x1718,
            "usage_page": 0xFF13,
            "usage": 0x0001,
            "physical_id": r"pnp:usb\vid_0951&pid_1718\sample",
            "path": br"\\?\hid#vid_0951&pid_1718&mi_03#sample",
            "output_report_length": 62,
            "output_report_sizes": {"6": 62},
            "input_report_length": 64,
            "input_report_sizes": {"11": 64},
        }
        # HeadsetControl reply format: [0x0B, 0x00, 0xBB, 0x02, 0x00, 0x00, 0x00, 84, ...]
        reply = [0x0B, 0x00, 0xBB, 0x02, 0x00, 0x00, 0x00, 84] + [0] * 56
        dev = FakeScDevice(reads=[reply])
        with patch.object(hxf.hid, "device", return_value=dev), \
             patch.object(hxf, "hidlist", types.SimpleNamespace(enumerate=lambda vid=0: [info] if vid == 0x0951 else [])):
            provider = hxf.HyperXFlightSProvider()
            statuses = provider.poll()
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging_known), ("HyperX Cloud II Wireless (Kingston)", 84, False))
        self.assertEqual((st.kind, st.source, st.verification_level), ("headset", "hyperx_flight_s", "C"))
        self.assertEqual(len(dev.writes), 1)
        self.assertEqual(len(dev.writes[0]), 62)
        self.assertEqual(list(dev.writes[0][:16]), list(hxf.REQUEST_PREFIX))

    def test_kingston_rejects_wrong_header_or_zero_percent(self):
        sizes = {"11": 64, "6": 64}
        bad_marker = [0x0B, 0x00, 0xAA, 0x02, 0, 0, 0, 50] + [0] * 56
        bad_rid = [0x06, 0x00, 0xBB, 0x02, 0, 0, 0, 50] + [0] * 56
        zero_pct = [0x0B, 0x00, 0xBB, 0x02, 0, 0, 0, 0] + [0] * 56
        for raw in (bad_marker, bad_rid, zero_pct):
            self.assertIsNone(hxf.parse_reply(raw, sizes, input_max=64, pid=0x1718))

    def test_kingston_1718_preread_and_set_output_report_fallback(self):
        info = {
            "vendor_id": 0x0951,
            "product_id": 0x1718,
            "usage_page": 0xFF13,
            "usage": 0x0001,
            "physical_id": r"pnp:usb\vid_0951&pid_1718\kingston",
            "path": br"\\?\hid#vid_0951&pid_1718&mi_03#kingston",
            "output_report_length": 62,
            "output_report_sizes": {"6": 62},
            "input_report_length": 64,
            "input_report_sizes": {"11": 64, "6": 62},
        }
        reply = [0x0B, 0x00, 0xBB, 0x02, 0x00, 0x00, 0x00, 77] + [0] * 56

        class _KingstonDev(FakeScDevice):
            def __init__(self):
                super().__init__(reads=[reply])
                self.events = []

            def get_input_report(self, report_id, length):
                self.events.append(("get_input_report", report_id, length))
                raise OSError("not ready")

            def write(self, data):
                self.events.append(("write", len(data)))
                self.writes.append(bytes(data))
                return -1

            def set_output_report(self, data):
                self.events.append(("set_output_report", bytes(data)))
                return len(data)

        dev = _KingstonDev()
        with patch.object(hxf.hid, "device", return_value=dev), \
             patch.object(hxf, "hidlist", types.SimpleNamespace(enumerate=lambda vid=0: [info] if vid == 0x0951 else [])):
            provider = hxf.HyperXFlightSProvider()
            statuses = provider.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 77)
        self.assertEqual(dev.events[0], ("get_input_report", 6, 64))
        self.assertEqual(dev.events[1], ("write", 62))
        self.assertEqual(dev.events[2][0], "set_output_report")
        self.assertEqual(list(dev.events[2][1][:16]), list(hxf.REQUEST_PREFIX))
        self.assertEqual(len(dev.events[2][1]), 62)

    def test_flight_s_16ea_keeps_no_preread_and_no_control_fallback(self):
        info = {
            "vendor_id": 0x0951,
            "product_id": 0x16EA,
            "usage_page": 0xFF13,
            "usage": 0x0001,
            "physical_id": r"pnp:usb\vid_0951&pid_16ea\flights",
            "path": br"\\?\hid#vid_0951&pid_16ea&mi_03#flights",
            "output_report_length": 62,
            "output_report_sizes": {"6": 62},
            "input_report_length": 64,
            "input_report_sizes": {"11": 64, "6": 62},
        }

        class _FlightSDev(FakeScDevice):
            def __init__(self):
                super().__init__(reads=[])
                self.prereads = 0
                self.control_sends = 0

            def get_input_report(self, report_id, length):
                self.prereads += 1
                return []

            def write(self, data):
                self.writes.append(bytes(data))
                return -1

            def set_output_report(self, data):
                self.control_sends += 1
                return len(data)

        dev = _FlightSDev()
        with patch.object(hxf.hid, "device", return_value=dev), \
             patch.object(hxf, "hidlist", types.SimpleNamespace(enumerate=lambda vid=0: [info] if vid == 0x0951 else [])):
            provider = hxf.HyperXFlightSProvider()
            statuses = provider.poll()
        self.assertEqual(statuses, [])
        self.assertEqual(dev.prereads, 0)
        self.assertEqual(dev.control_sends, 0)
        self.assertEqual(len(dev.writes), 1)


class ZhuAudioDescriptorFallbackTests(unittest.TestCase):
    def test_zg4_accepts_error_free_descriptor_proof_for_issue_1498(self):
        info = zhu_entry(input_report_proof="descriptor", output_report_proof="descriptor")
        with zhu_fixture([zhu_connected(), zhu_reply()], [info]) as bus:
            statuses = ZhuP().poll()
            self.assertEqual(len(statuses), 1)
            self.assertEqual(statuses[0].level, 70)
            self.assertEqual(len(bus.opened), 1)

    def test_zg4_rejects_descriptor_proof_when_descriptor_error_present(self):
        info = zhu_entry(
            input_report_proof="descriptor",
            output_report_proof="descriptor",
            report_descriptor_error="descriptor_mismatch",
        )
        with zhu_fixture([zhu_connected(), zhu_reply()], [info]) as bus:
            self.assertEqual(ZhuP().poll(), [])
            self.assertEqual(bus.opened, [])


if __name__ == "__main__":
    unittest.main()

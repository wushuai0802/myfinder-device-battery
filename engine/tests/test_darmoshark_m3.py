"""Synthetic HID fixtures for Darmoshark M3 / M3S / N3 (248A:FF30, #689 / #978)."""
from contextlib import contextmanager
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import hid_guard
import known_ids
import server
from providers import darmoshark_m3 as D


def entry(physical=r"pnp:usb\vid_248a&pid_ff30\6&m3&0&1", **changes):
    info = {
        "vendor_id": 0x248A,
        "product_id": 0xFF30,
        "product_string": "RF Dongle",
        "manufacturer_string": "Darmoshark",
        "interface_number": 1,
        "usage_page": 0x008C,
        "usage": 0x0001,
        "input_report_length": 33,
        "output_report_length": 33,
        "feature_report_length": 1001,
        "input_report_sizes": {"84": 33},
        "feature_report_sizes": {"81": 21, "82": 65, "83": 1001},
        "path": b"\\\\?\\hid#vid_248a&pid_ff30&mi_01#synthetic",
        "physical_id": physical,
    }
    info.update(changes)
    return info


class FakeHid:
    def __init__(self, frames=(), *, drain=(), feature_result=None, read_ms=100):
        self.frames = list(frames)
        self.drain = list(drain)
        self.feature_result = feature_result
        self.read_ms = read_ms
        self.now = 0.0
        self.opened, self.closed, self.features, self.reads = [], [], [], []

    def device(self):
        bus = self

        class Handle:
            def open_path(self, path):
                self.path = path
                bus.opened.append(path)

            def send_feature_report(self, data):
                pkt = bytes(data)
                bus.features.append((self.path, pkt))
                if isinstance(bus.feature_result, Exception):
                    raise bus.feature_result
                return len(pkt) if bus.feature_result is None else bus.feature_result

            def write(self, *args):
                raise AssertionError("Darmoshark M3 must never call write()")

            def read(self, size, timeout):
                if timeout == 0:
                    raise AssertionError("blocking dev.read(len, 0) forbidden")
                if timeout == D.DRAIN_TIMEOUT_MS:
                    return bus.drain.pop(0) if bus.drain else b""
                bus.reads.append((self.path, size, timeout))
                bus.now += (min(bus.read_ms, timeout) if bus.frames else timeout) / 1000.0
                value = bus.frames.pop(0) if bus.frames else b""
                if isinstance(value, Exception):
                    raise value
                return value

            def close(self):
                bus.closed.append(self.path)

        return Handle()


@contextmanager
def fixture(frames=(), inventory=None, **kwargs):
    bus = FakeHid(frames, **kwargs)
    infos = [entry()] if inventory is None else inventory
    with patch.object(D.hid, "device", bus.device), \
            patch.object(D.hidlist, "enumerate", return_value=infos), \
            patch.object(D, "time", SimpleNamespace(monotonic=lambda: bus.now)):
        yield bus


class DarmosharkM3Tests(unittest.TestCase):
    def test_issue689_capture_reads_82_percent_and_skips_54_e4_empty_page(self):
        empty_page = bytes.fromhex("54e400000000000000000000000000000000000000") + bytes(12)
        status_82 = bytes.fromhex("54e3000102520007322e302e397200000000000000") + bytes(12)
        stale_frame = bytes.fromhex("54e3000102530007322e302e397200000000000000") + bytes(12)
        provider = D.DarmosharkM3Provider()
        with fixture([empty_page, status_82], drain=[stale_frame], feature_result=1001) as bus:
            statuses = provider.poll()
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual(
            (st.name, st.level, st.charging, st.charging_known, st.kind, st.verification_level),
            ("Darmoshark 2.4G Mouse", 82, False, False, "mouse", "C"),
        )
        self.assertEqual(bus.features, [(entry()["path"], D.SUBSCRIBE_REQUEST)])
        self.assertEqual(len(D.SUBSCRIBE_REQUEST), 21)
        self.assertEqual(D.SUBSCRIBE_REQUEST[:3], b"\x51\x0c\x02")
        self.assertEqual(bus.closed, bus.opened)
        self.assertEqual(provider.diagnostics(), [])

    def test_21_byte_input_proof_and_empty_manufacturer_allowed(self):
        status_83 = bytes.fromhex("54e3000102530007322e302e397200000000000000")
        inv = [entry(manufacturer_string="", input_report_sizes={"84": 21})]
        provider = D.DarmosharkM3Provider()
        with fixture([status_83], inv) as bus:
            statuses = provider.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 83)
        self.assertEqual(bus.closed, bus.opened)

    def test_rejects_zero_out_of_range_and_malformed_frames(self):
        bad_frames = [
            b"",
            bytes(20),
            bytes(34),
            bytes.fromhex("54e3000102000007322e302e397200000000000000"),  # 0% placeholder
            bytes.fromhex("54e3000102650007322e302e397200000000000000"),  # 101%
            bytes.fromhex("54e4000102520007322e302e397200000000000000"),  # empty subcmd
            bytes.fromhex("51e3000102520007322e302e397200000000000000"),  # wrong report id
        ]
        for frame in bad_frames:
            with self.subTest(frame=frame[:8].hex()):
                self.assertIsNone(D.parse_battery_frame(frame))

    def test_unproven_wrong_identity_or_ambiguous_collection_never_opens(self):
        bad_inventories = [
            [entry(product_string="Other Dongle")],
            [entry(manufacturer_string="OtherBrand")],
            [entry(interface_number=0)],
            [entry(usage_page=0xFF00, usage=1)],
            [entry(physical="collection:fallback")],
            [entry(physical=r"pnp:usb\vid_248a&pid_ff12\wired")],
            [entry(input_report_length=65)],
            [entry(feature_report_length=20)],
            [entry(feature_report_sizes={"81": 65})],
            [entry(feature_report_sizes=None)],
            [entry(input_report_sizes={"84": 65})],
            [entry(input_report_sizes=None)],
            [entry(path=b"a"), entry(path=b"b")],
        ]
        for inv in bad_inventories:
            with self.subTest(inv=inv), fixture([], inv) as bus:
                self.assertEqual(D.DarmosharkM3Provider().poll(), [])
                self.assertEqual(bus.opened, [])
                self.assertEqual(bus.features, [])

    def test_feature_failure_timeout_and_oserror_fail_closed_and_close_handle(self):
        provider = D.DarmosharkM3Provider()
        with fixture([], feature_result=-1) as bus:
            self.assertEqual(provider.poll(), [])
        self.assertEqual(provider.diagnostics(), ["Darmoshark M3 feature subscribe write failed"])
        self.assertEqual(bus.closed, bus.opened)

        provider2 = D.DarmosharkM3Provider()
        with fixture([], feature_result=OSError("io fail")) as bus2:
            self.assertEqual(provider2.poll(), [])
        self.assertEqual(provider2.diagnostics(), ["Darmoshark M3 battery I/O failed; connection unknown"])
        self.assertEqual(bus2.closed, bus2.opened)

        provider3 = D.DarmosharkM3Provider()
        with fixture([]) as bus3:
            self.assertEqual(provider3.poll(), [])
        self.assertEqual(provider3.diagnostics(), ["Darmoshark M3 no valid 54 E3 reply within deadline"])
        self.assertEqual(bus3.closed, bus3.opened)

        # If input queue never drains within MAX_DRAIN_READS, abort before sending subscribe.
        provider4 = D.DarmosharkM3Provider()
        flood = [bytes.fromhex("54e3000102520007322e302e397200000000000000")] * (D.MAX_DRAIN_READS + 2)
        with fixture([], drain=flood) as bus4:
            self.assertEqual(provider4.poll(), [])
        self.assertEqual(provider4.diagnostics(), ["Darmoshark M3 input queue did not drain"])
        self.assertEqual(bus4.features, [])
        self.assertEqual(bus4.closed, bus4.opened)

        # Validated 54 E3 status frame with level == 0 (mouse asleep/offline) stops immediately without 2.0s stall
        asleep_frame = bytes.fromhex("54e3000102000007322e302e397200000000000000") + bytes(12)
        trailing_frame = bytes.fromhex("54e400000000000000000000000000000000000000") + bytes(12)
        provider5 = D.DarmosharkM3Provider()
        with fixture([asleep_frame, trailing_frame], feature_result=1001) as bus5:
            self.assertEqual(provider5.poll(), [])
        self.assertEqual(len(bus5.reads), 1)
        self.assertLess(bus5.now, 0.25)
        self.assertEqual(provider5.diagnostics(), ["Darmoshark M3 mouse asleep/offline; no new reading"])
        self.assertEqual(bus5.closed, bus5.opened)

    def test_known_ids_and_server_candidate_wiring(self):
        index = known_ids.build_index()
        self.assertNotIn("darmoshark_m3", index["unparsed"])
        matches = [
            r for r in index["devices"]
            if r["provider"] == "darmoshark_m3"
        ]
        self.assertEqual(len(matches), 1)
        self.assertEqual((matches[0]["vendorId"], matches[0]["productId"]), (0x248A, 0xFF30))
        self.assertTrue(matches[0].get("requiresModelMatch"))
        self.assertEqual(server.recognized_candidate_count("darmoshark_m3", [entry()]), 1)
        self.assertEqual(
            server.recognized_candidate_count("darmoshark_m3", [entry(manufacturer_string="Other")]),
            0,
        )
        self.assertIn("darmoshark_m3", server.NO_CHARGING_EVIDENCE)
        self.assertIn("pmo_keyboard", server.NO_CHARGING_EVIDENCE)

    def test_shared_pid_product_string_gating_prevents_false_sibling_candidates(self):
        # Issue #1327: MCHOSE K99 V3 2.4G (3837:3033) must match ONLY mchose_k99v3, NOT mchose_glw_keyboard
        k99_info = {"vendor_id": 0x3837, "product_id": 0x3033, "product_string": "MCHOSE K99 V3 2.4G"}
        self.assertEqual(server.recognized_candidate_count("mchose_k99v3", [k99_info]), 1)
        self.assertEqual(server.recognized_candidate_count("mchose_glw_keyboard", [k99_info]), 0)

        g87_info = {"vendor_id": 0x3837, "product_id": 0x3033, "product_string": "MCHOSE G87 V2 2.4G"}
        self.assertEqual(server.recognized_candidate_count("mchose_glw_keyboard", [g87_info]), 1)
        self.assertEqual(server.recognized_candidate_count("mchose_k99v3", [g87_info]), 0)

        # Issue #3354/#3447: MCHOSE K87S 2.4G (3837:3033) must match ONLY mchose_k99v3, NOT mchose_glw_keyboard
        k87s_info = {"vendor_id": 0x3837, "product_id": 0x3033, "product_string": "MCHOSE K87S 2.4G"}
        self.assertEqual(server.recognized_candidate_count("mchose_k99v3", [k87s_info]), 1)
        self.assertEqual(server.recognized_candidate_count("mchose_glw_keyboard", [k87s_info]), 0)

        # Issue #966: AJAZZ AK980 PRO 2.4G (0C45:FEFE) must match ONLY ajazz_ak980, NOT aula_keyboard or eweadn_x87
        ak980_info = {
            "vendor_id": 0x0C45, "product_id": 0xFEFE, "product_string": "AJAZZ AK980 PRO 2.4G",
            "interface_number": 3, "usage_page": 0xFF60, "usage": 0x0061,
        }
        self.assertEqual(server.recognized_candidate_count("ajazz_ak980", [ak980_info]), 1)
        self.assertEqual(server.recognized_candidate_count("aula_keyboard", [ak980_info]), 0)
        self.assertEqual(server.recognized_candidate_count("eweadn_x87", [ak980_info]), 0)

        aula_f87_info = {"vendor_id": 0x0C45, "product_id": 0xFEFE, "product_string": "AULA F87ProV2D Dongle"}
        self.assertEqual(server.recognized_candidate_count("aula_keyboard", [aula_f87_info]), 1)
        self.assertEqual(server.recognized_candidate_count("eweadn_x87", [aula_f87_info]), 0)

        aula_f99_info = {"vendor_id": 0x05AC, "product_id": 0x024F, "product_string": "F99 MAX Dongle"}
        self.assertEqual(server.recognized_candidate_count("aula_keyboard", [aula_f99_info]), 1)
        self.assertEqual(server.recognized_candidate_count("mchose_by_keyboard", [aula_f99_info]), 0)
        other_05ac_info = {"vendor_id": 0x05AC, "product_id": 0x024F, "product_string": "MCHOSE 2.4G Wireless"}
        self.assertEqual(server.recognized_candidate_count("aula_keyboard", [other_05ac_info]), 0)
        self.assertEqual(server.recognized_candidate_count("mchose_by_keyboard", [other_05ac_info]), 1)
        yg98_05ac_info = {"vendor_id": 0x05AC, "product_id": 0x024F, "product_string": "2.4G Keyboard"}
        self.assertEqual(server.recognized_candidate_count("mchose_by_keyboard", [yg98_05ac_info]), 0)

    def test_casefold_grouping_inventory_nonfinite_clock_and_guard_isolation(self):
        # 1. Non-dict / unhashable / bool fields and control-char parent fail closed.
        for bad in (
            None,
            "junk",
            {"vendor_id": [0x248A], "product_id": 0xFF30, "usage_page": 0x008C, "usage": 1, "interface_number": 1, "product_string": "RF Dongle"},
            entry(usage=True),
            entry(product_id=[0xFF30]),
        ):
            self.assertFalse(D.matches_collection(bad))
        self.assertFalse(D.is_candidate_info(None))
        self.assertFalse(D.reports_proven(None))
        self.assertFalse(D._valid_parent(r"pnp:usb\vid_248a&pid_ff30\6&m3" + "\x07", 0xFF30))
        self.assertFalse(D._valid_parent(r"pnp:usb\vid_248a&pid_ff30\\" + "a" * 257, 0xFF30))

        # 2. Mixed-case duplicate physical_id collapses into one ambiguous group (zero I/O).
        dup_upper = entry(physical=r"PNP:USB\VID_248A&PID_FF30\6&M3&0&1", path=b"p1")
        dup_lower = entry(physical=r"pnp:usb\vid_248a&pid_ff30\6&m3&0&1", path=b"p2")
        with fixture(frames=[bytes([0x54, 0xE3, 0, 0, 0, 82]) + bytes(27)], inventory=[dup_upper, dup_lower]) as bus:
            self.assertEqual(D.DarmosharkM3Provider().poll(), [])
            self.assertEqual(bus.opened, [])

        # 3. NUL/blank paths and None enumerate fail closed with zero I/O.
        with fixture(inventory=[entry(path=b"bad\x00path"), entry(path=b"   ")]) as bus:
            self.assertEqual(D.DarmosharkM3Provider().poll(), [])
            self.assertEqual(bus.opened, [])
        with fixture(inventory=[]):
            with patch.object(D.hidlist, "enumerate", return_value=None):
                self.assertEqual(D.DarmosharkM3Provider().poll(), [])

        # 4. Non-finite monotonic clock still parses a valid reply without ValueError.
        good_frame = bytes([0x54, 0xE3, 0, 0, 0, 76]) + bytes(27)
        with fixture(frames=[good_frame], inventory=[entry()]) as bus:
            with patch.object(D, "time", SimpleNamespace(monotonic=lambda: float("nan"))):
                status, = D.DarmosharkM3Provider().poll()
            self.assertEqual(status.level, 76)

        # 5. HidWriteBlockedError on one receiver is isolated so sibling still reads; close ValueError is handled.
        e1 = entry(physical=r"pnp:usb\vid_248a&pid_ff30\6&m3&0&1", path=b"blocked-m3")
        e2 = entry(physical=r"pnp:usb\vid_248a&pid_ff30\6&m3&0&2", path=b"ok-m3")
        with fixture(frames=[good_frame], inventory=[None, "junk", e1, e2]):
            orig_open = D.hid_guard.open_device

            class NoisyCloseProxy:
                def __init__(self, inner):
                    self._inner = inner

                def open_path(self, path):
                    return self._inner.open_path(path)

                def send_feature_report(self, data):
                    return self._inner.send_feature_report(data)

                def read(self, size, timeout):
                    return self._inner.read(size, timeout)

                def close(self):
                    self._inner.close()
                    raise ValueError("already closed")

            def guarded_open(provider_name, allowed_paths=()):
                if b"blocked-m3" in allowed_paths:
                    raise hid_guard.HidWriteBlockedError("blocked path")
                return NoisyCloseProxy(orig_open(provider_name, allowed_paths=allowed_paths))

            with patch.object(D.hid_guard, "open_device", side_effect=guarded_open):
                statuses = D.DarmosharkM3Provider().poll()
            self.assertEqual([s.level for s in statuses], [76])


if __name__ == "__main__":
    unittest.main()

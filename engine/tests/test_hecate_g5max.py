import sys
from pathlib import Path
from types import SimpleNamespace
import unittest
from unittest.mock import patch


ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import _hidstub  # noqa: F401
from providers import hecate_g5max as HECATE


D0_PATH = b"\\\\?\\hid#vid_35bb&pid_a00b&mi_03&col03#x"
ED_PATH = b"\\\\?\\hid#vid_35bb&pid_a00b&mi_03&col04#x"
WAKE_FRAME = bytes([0xED, 0x01]) + bytes(62)
QUERY = bytes([0xD0, 0x35, 0xBB, 0x01, 0x00]) + bytes(59)
REPLY_68 = bytes([0xD0, 0x35, 0xBB, 0x0A, 0x00, 0x01, 0x44, 0x00]) + bytes(56)


class _RouterDevice:
    def __init__(self, endpoints):
        self.endpoints = endpoints
        self.opened = []
        self.current = None

    def open_path(self, path):
        self.opened.append(path)
        self.current = self.endpoints[path]

    def write(self, data):
        return self.current.write(bytes(data))

    def read(self, size, timeout_ms=0):
        return self.current.read(size, timeout_ms)

    def close(self):
        self.current = None


class _Endpoint:
    def __init__(self, *, reply_batches=None):
        self.reply_batches = list(reply_batches or [])
        self.writes = []

    def write(self, payload: bytes) -> int:
        self.writes.append(payload)
        return len(payload)

    def read(self, _size, _timeout_ms=0):
        if self.reply_batches:
            return self.reply_batches.pop(0)
        return b""


class HecateG5MaxReadOnlyTests(unittest.TestCase):
    PHYS = r"pnp:usb\vid_35bb&pid_a00b\4150353030353017"

    def _descriptors(self, pid=0xA00B, include_wake=True):
        report_id = "208" if pid in HECATE.WIRELESS_PIDS else "224"
        ctrl = {
            "vendor_id": 0x35BB,
            "product_id": pid,
            "path": b"\\\\?\\hid#vid_35bb&pid_a00b&mi_03&col03#x",
            "physical_id": self.PHYS, "interface_number": 3, "product_string": HECATE.WAKE_PRODUCT,
            "usage_page": 0xFF02,
            "usage": 0x0002,
            "input_report_sizes": {report_id: 64},
            "output_report_sizes": {report_id: 64},
        }
        items = [ctrl]
        if include_wake:
            items.append({
                "vendor_id": 0x35BB,
                "product_id": pid,
                "path": b"\\\\?\\hid#vid_35bb&pid_a00b&mi_03&col04#x",
                "physical_id": self.PHYS, "interface_number": 3, "product_string": HECATE.WAKE_PRODUCT,
                "usage_page": 0xFF02,
                "usage": 0x0002,
                "input_report_sizes": {"237": 64},
                "output_report_sizes": {"237": 64},
            })
        return items

    def test_wireless_reads_valid_reply_with_single_readonly_query(self):
        reply = bytes([0xD0, 0x35, 0xBB, 0x0A, 0x00, 0x01, 0x44, 0x00]) + bytes(56)
        ctrl_ep = _Endpoint(reply_batches=[reply])
        led_ep = _Endpoint()
        router = _RouterDevice({D0_PATH: ctrl_ep, ED_PATH: led_ep})

        prov = HECATE.HecateG5MaxProvider()
        with patch.object(HECATE.hidlist, "enumerate", return_value=self._descriptors()), \
             patch.object(HECATE.hid, "device", lambda: router):
            statuses = prov.poll()

        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging, statuses[0].charging_known), (68, False, True))
        self.assertEqual(ctrl_ep.writes, [bytes([0xD0, 0x35, 0xBB, 0x01, 0x00]) + bytes(59)])
        self.assertEqual(router.opened, [D0_PATH])
        self.assertEqual(led_ep.writes, [])

    def test_silent_non_a00b_pids_never_send_ed01_or_retry(self):
        invalid_echo = bytes([0x02, 0x35, 0xBB, 0x0A, 0x00, 0x01, 0x50, 0x00]) + bytes(56)
        for pid in sorted((HECATE.WIRELESS_PIDS | HECATE.WIRED_PIDS) - {HECATE.WAKE_PID}):
            report_byte = HECATE.REPORT_WIRELESS if pid in HECATE.WIRELESS_PIDS else HECATE.REPORT_WIRED
            for batches in ([], [invalid_echo]):
                ctrl_ep = _Endpoint(reply_batches=batches)
                led_ep = _Endpoint()
                router = _RouterDevice({D0_PATH: ctrl_ep, ED_PATH: led_ep})
                prov = HECATE.HecateG5MaxProvider()
                with self.subTest(pid=hex(pid), had_noise=bool(batches)), \
                     patch.object(HECATE.hidlist, "enumerate", return_value=self._descriptors(pid=pid)), \
                     patch.object(HECATE.hid, "device", lambda: router):
                    self.assertEqual(prov.poll(), [])
                self.assertEqual(len(ctrl_ep.writes), 1)
                self.assertEqual(ctrl_ep.writes[0][:5], bytes([report_byte, 0x35, 0xBB, 0x01, 0x00]))
                self.assertNotIn(ED_PATH, router.opened)
                self.assertEqual(led_ep.writes, [])
                self.assertIn("HECATE G5Max no battery reply within timeout", prov.diagnostics())

    def test_linked_zero_off_never_opens_led_or_reports_silent_diag(self):
        off_reply = bytes([0xD0, 0x35, 0xBB, 0x04, 0x00, 0x00, 68, 0x00]) + bytes(56)
        led_ep = _Endpoint()
        router = _RouterDevice({D0_PATH: _Endpoint(reply_batches=[off_reply]), ED_PATH: led_ep})
        prov = HECATE.HecateG5MaxProvider()
        with patch.object(HECATE.hidlist, "enumerate", return_value=self._descriptors()), \
             patch.object(HECATE.hid, "device", lambda: router):
            self.assertEqual(prov.poll(), [])
        self.assertEqual(router.opened, [D0_PATH])
        self.assertEqual(led_ep.writes, [])
        self.assertEqual(prov.diagnostics(), [])

    def test_guards_non_dict_entries_parent_control_chars_open_errors_and_parse_types(self):
        self.assertIsNone(HECATE.report_id_for_pid(True))
        self.assertIsNone(HECATE.parse_reply(bytes([0xD0, 0x35, 0xBB, 0x04, 0x00, 0x01, 50, 0x00]), True, 8))
        self.assertIsNone(HECATE.parse_reply(bytes([0xD0, 0x35, 0xBB, 0x04, 0x00, 0x01, 50, 0x00]), HECATE.REPORT_WIRELESS, True))
        with self.assertRaises(ValueError):
            HECATE.make_request(True, 64)

        for bad_phys in ("COLLECTION:fallback", "pnp:usb\\vid_35bb&pid_a00b\\bad\x00id"):
            descs = self._descriptors()
            for item in descs:
                item["physical_id"] = bad_phys
            prov = HECATE.HecateG5MaxProvider()
            with patch.object(HECATE.hidlist, "enumerate", return_value=descs):
                self.assertEqual(prov.poll(), [])
            self.assertIn("HECATE G5 Max physical parent unresolved", prov.diagnostics())

        reply = bytes([0xD0, 0x35, 0xBB, 0x0A, 0x00, 0x01, 77, 0x00]) + bytes(56)
        router = _RouterDevice({D0_PATH: _Endpoint(reply_batches=[reply]), ED_PATH: _Endpoint()})
        prov = HECATE.HecateG5MaxProvider()
        with patch.object(HECATE.hidlist, "enumerate", return_value=[None, "junk"] + self._descriptors()), \
             patch.object(HECATE.hid, "device", lambda: router):
            statuses = prov.poll()
        self.assertEqual([s.level for s in statuses], [77])

        # Padded hidapi write return (> len(req)) still reads normally on both query and wake paths.
        class _PaddedEndpoint(_Endpoint):
            def write(self, payload: bytes) -> int:
                self.writes.append(payload)
                return len(payload) + 1

        padded_ctrl = _PaddedEndpoint(reply_batches=[b"", reply])
        padded_led = _PaddedEndpoint()
        padded_router = _RouterDevice({D0_PATH: padded_ctrl, ED_PATH: padded_led})
        prov_pad = HECATE.HecateG5MaxProvider()
        with patch.object(HECATE.hidlist, "enumerate", return_value=self._descriptors()), \
             patch.object(HECATE.hid, "device", lambda: padded_router), \
             patch.object(HECATE.time, "sleep"):
            padded_statuses = prov_pad.poll()
        self.assertEqual([s.level for s in padded_statuses], [77])
        self.assertEqual(padded_led.writes, [WAKE_FRAME])

        # open_device ValueError is caught cleanly inside _exchange
        prov2 = HECATE.HecateG5MaxProvider()
        with patch.object(HECATE.hidlist, "enumerate", return_value=self._descriptors()), \
             patch.object(HECATE.hid_guard, "open_device", side_effect=ValueError("blocked_secret")):
            self.assertEqual(prov2.poll(), [])
        self.assertIn("HECATE G5 Max HID I/O failed", prov2.diagnostics())
        self.assertNotIn("blocked_secret", " ".join(prov2.diagnostics()))


class HecateG5MaxWakeFallbackTests(unittest.TestCase):
    PHYS = HecateG5MaxReadOnlyTests.PHYS

    def _run(self, prov, ctrl_batches, descriptors=None, now=1000.0):
        ctrl_ep = _Endpoint(reply_batches=ctrl_batches)
        led_ep = _Endpoint()
        router = _RouterDevice({D0_PATH: ctrl_ep, ED_PATH: led_ep})
        descriptors = descriptors or HecateG5MaxReadOnlyTests()._descriptors()
        with patch.object(HECATE.hidlist, "enumerate", return_value=descriptors), \
             patch.object(HECATE.hid, "device", lambda: router), \
             patch.object(HECATE.time, "sleep") as sleep, \
             patch.object(HECATE.time, "monotonic", return_value=now):
            statuses = prov.poll()
        return statuses, ctrl_ep, led_ep, sleep

    def test_2886_silent_receiver_reads_after_one_ed01_wake(self):
        # #2886 hardware: Col03 silent; ED 01 on Col04, then D0 35 BB 01 00 -> 68 %.
        prov = HECATE.HecateG5MaxProvider()
        statuses, ctrl_ep, led_ep, sleep = self._run(prov, [b"", REPLY_68])
        self.assertEqual([(s.level, s.charging) for s in statuses], [(68, False)])
        self.assertEqual(led_ep.writes, [WAKE_FRAME])
        self.assertEqual(ctrl_ep.writes, [QUERY, QUERY])
        sleep.assert_called_once_with(HECATE.WAKE_DELAY_S)
        self.assertIn("HECATE G5Max silent: sent one ED 01 wake on MI_03 Col04", prov.diagnostics())

    def test_wake_is_rate_limited_per_receiver(self):
        prov = HECATE.HecateG5MaxProvider()
        _, _, led1, _ = self._run(prov, [], now=1000.0)
        _, _, led2, _ = self._run(prov, [], now=1000.0 + HECATE.WAKE_COOLDOWN_S - 1)
        self.assertIn("HECATE G5Max ED 01 wake skipped: cooldown", prov.diagnostics())
        _, _, led3, _ = self._run(prov, [], now=1000.0 + HECATE.WAKE_COOLDOWN_S)
        self.assertEqual((led1.writes, led2.writes, led3.writes), ([WAKE_FRAME], [], [WAKE_FRAME]))

    def test_no_wake_when_reply_arrives_or_identity_differs(self):
        base = HecateG5MaxReadOnlyTests()._descriptors()
        variants = [
            [dict(d, product_string="HECATE G5 Max") for d in base],
            [base[0], dict(base[1], interface_number=4)],
            [base[0], dict(base[1], path=ED_PATH.replace(b"col04", b"col05"))],
            [base[0], dict(base[1], output_report_sizes={"237": 32})],
            [base[0], base[1], dict(base[1])],  # duplicate wake collection
        ]
        for descriptors in variants:
            prov = HECATE.HecateG5MaxProvider()
            with self.subTest(descriptors=descriptors):
                statuses, _, led_ep, _ = self._run(prov, [], descriptors=descriptors)
                self.assertEqual(statuses, [])
                self.assertEqual(led_ep.writes, [])
        # Frames that arrive but do not parse (echo / other report) are not "silent": no wake.
        echo = bytes([0x02, 0x35, 0xBB, 0x0A, 0x00, 0x01, 0x50, 0x00]) + bytes(56)
        for frames in ([echo], [QUERY[:64]], [echo, echo]):
            prov = HECATE.HecateG5MaxProvider()
            statuses, _, led_ep, _ = self._run(prov, list(frames))
            self.assertEqual((statuses, led_ep.writes), ([], []))
            self.assertIn("HECATE G5Max no battery reply within timeout", prov.diagnostics())
        prov = HECATE.HecateG5MaxProvider()
        statuses, _, led_ep, _ = self._run(prov, [REPLY_68])
        self.assertEqual(len(statuses), 1)
        self.assertEqual(led_ep.writes, [])


if __name__ == "__main__":
    unittest.main()

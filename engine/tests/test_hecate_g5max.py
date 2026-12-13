import sys
from pathlib import Path
from types import SimpleNamespace
import unittest
from unittest.mock import patch


ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

from providers import hecate_g5max as HECATE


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
            "path": b"col03-d0",
            "physical_id": self.PHYS,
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
                "path": b"col04-ed",
                "physical_id": self.PHYS,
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
        router = _RouterDevice({b"col03-d0": ctrl_ep, b"col04-ed": led_ep})

        prov = HECATE.HecateG5MaxProvider()
        with patch.object(HECATE.hidlist, "enumerate", return_value=self._descriptors()), \
             patch.object(HECATE.hid, "device", lambda: router):
            statuses = prov.poll()

        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging, statuses[0].charging_known), (68, False, True))
        self.assertEqual(ctrl_ep.writes, [bytes([0xD0, 0x35, 0xBB, 0x01, 0x00]) + bytes(59)])
        self.assertEqual(router.opened, [b"col03-d0"])
        self.assertEqual(led_ep.writes, [])
        self.assertFalse(hasattr(HECATE, "make_wake_request"))

    def test_silent_wireless_all_pids_and_bad_frames_never_send_ed01_or_retry(self):
        invalid_echo = bytes([0x02, 0x35, 0xBB, 0x0A, 0x00, 0x01, 0x50, 0x00]) + bytes(56)
        for pid in sorted(HECATE.WIRELESS_PIDS | HECATE.WIRED_PIDS):
            report_byte = HECATE.REPORT_WIRELESS if pid in HECATE.WIRELESS_PIDS else HECATE.REPORT_WIRED
            for batches in ([], [invalid_echo]):
                ctrl_ep = _Endpoint(reply_batches=batches)
                led_ep = _Endpoint()
                router = _RouterDevice({b"col03-d0": ctrl_ep, b"col04-ed": led_ep})
                prov = HECATE.HecateG5MaxProvider()
                with self.subTest(pid=hex(pid), had_noise=bool(batches)), \
                     patch.object(HECATE.hidlist, "enumerate", return_value=self._descriptors(pid=pid)), \
                     patch.object(HECATE.hid, "device", lambda: router):
                    self.assertEqual(prov.poll(), [])
                self.assertEqual(len(ctrl_ep.writes), 1)
                self.assertEqual(ctrl_ep.writes[0][:5], bytes([report_byte, 0x35, 0xBB, 0x01, 0x00]))
                self.assertNotIn(b"col04-ed", router.opened)
                self.assertEqual(led_ep.writes, [])
                self.assertIn("HECATE G5Max no battery reply within timeout", prov.diagnostics())

    def test_linked_zero_off_never_opens_led_or_reports_silent_diag(self):
        off_reply = bytes([0xD0, 0x35, 0xBB, 0x04, 0x00, 0x00, 68, 0x00]) + bytes(56)
        led_ep = _Endpoint()
        router = _RouterDevice({b"col03-d0": _Endpoint(reply_batches=[off_reply]), b"col04-ed": led_ep})
        prov = HECATE.HecateG5MaxProvider()
        with patch.object(HECATE.hidlist, "enumerate", return_value=self._descriptors()), \
             patch.object(HECATE.hid, "device", lambda: router):
            self.assertEqual(prov.poll(), [])
        self.assertEqual(router.opened, [b"col03-d0"])
        self.assertEqual(led_ep.writes, [])
        self.assertEqual(prov.diagnostics(), [])


if __name__ == "__main__":
    unittest.main()

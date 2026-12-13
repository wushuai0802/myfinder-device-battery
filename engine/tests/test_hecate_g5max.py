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
        self.current = None

    def open_path(self, path):
        self.current = self.endpoints[path]

    def write(self, data):
        return self.current.write(bytes(data))

    def read(self, size, timeout_ms=0):
        return self.current.read(size, timeout_ms)

    def close(self):
        self.current = None


class _Endpoint:
    def __init__(self, *, reply_batches=None, on_write=None):
        self.reply_batches = list(reply_batches or [])
        self.on_write = on_write
        self.writes = []

    def write(self, payload: bytes) -> int:
        self.writes.append(payload)
        if self.on_write is not None:
            self.on_write(payload)
        return len(payload)

    def read(self, _size, _timeout_ms=0):
        if self.reply_batches:
            return self.reply_batches.pop(0)
        return b""


class HecateG5MaxSilentWakeTests(unittest.TestCase):
    PHYS = r"pnp:usb\vid_35bb&pid_a00b\4150353030353017"

    def _descriptors(self, pid=0xA00B, include_wake=True):
        ctrl = {
            "vendor_id": 0x35BB,
            "product_id": pid,
            "path": b"col03-d0",
            "physical_id": self.PHYS,
            "usage_page": 0xFF02,
            "usage": 0x0002,
            "input_report_sizes": {"208" if pid == 0xA00B else "224": 64},
            "output_report_sizes": {"208" if pid == 0xA00B else "224": 64},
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

    def test_silent_wireless_wakes_once_with_ed01_and_retries(self):
        woke = [False]
        reply = bytes([0xD0, 0x35, 0xBB, 0x0A, 0x00, 0x01, 0x44, 0x00]) + bytes(56)
        ctrl_ep = _Endpoint(reply_batches=[b"", reply])
        led_ep = _Endpoint(on_write=lambda _p: woke.__setitem__(0, True))
        # Ensure second query only receives reply after wake ran.
        def _read_after_wake(self_ep):
            return reply if woke[0] else b""

        class _CtrlEp(_Endpoint):
            def read(self, _size, _timeout_ms=0):
                return _read_after_wake(self)

        ctrl_ep = _CtrlEp()
        router = _RouterDevice({b"col03-d0": ctrl_ep, b"col04-ed": led_ep})
        now = [100.0]
        sleeps = []

        def fake_monotonic():
            now[0] += 0.01
            return now[0]

        def fake_sleep(seconds):
            sleeps.append(seconds)
            now[0] += seconds

        prov = HECATE.HecateG5MaxProvider()
        with patch.object(HECATE.hidlist, "enumerate", return_value=self._descriptors()), \
             patch.object(HECATE.hid, "device", lambda: router), \
             patch.object(HECATE, "time", SimpleNamespace(monotonic=fake_monotonic, sleep=fake_sleep)):
            statuses = prov.poll()

        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging, statuses[0].charging_known), (68, False, True))
        self.assertEqual(len(ctrl_ep.writes), 2)
        self.assertEqual(len(led_ep.writes), 1)
        self.assertEqual(led_ep.writes[0], bytes([0xED, 0x01]) + bytes(62))
        self.assertEqual(sleeps, [HECATE.WAKE_DELAY_S])

        # Second poll within cooldown when silent must NOT emit ED 01 again.
        ctrl_ep_silent = _Endpoint(reply_batches=[])
        led_ep2 = _Endpoint()
        router2 = _RouterDevice({b"col03-d0": ctrl_ep_silent, b"col04-ed": led_ep2})
        now[0] += 30.0
        with patch.object(HECATE.hidlist, "enumerate", return_value=self._descriptors()), \
             patch.object(HECATE.hid, "device", lambda: router2), \
             patch.object(HECATE, "time", SimpleNamespace(monotonic=fake_monotonic, sleep=fake_sleep)):
            self.assertEqual(prov.poll(), [])
        self.assertEqual(led_ep2.writes, [])
        self.assertIn("HECATE G5Max no battery reply within timeout", prov.diagnostics())

        # After cooldown elapses, ED 01 fallback can run once more.
        now[0] += HECATE.WAKE_COOLDOWN_S + 5.0
        led_ep3 = _Endpoint()
        router3 = _RouterDevice({b"col03-d0": _Endpoint(), b"col04-ed": led_ep3})
        with patch.object(HECATE.hidlist, "enumerate", return_value=self._descriptors()), \
             patch.object(HECATE.hid, "device", lambda: router3), \
             patch.object(HECATE, "time", SimpleNamespace(monotonic=fake_monotonic, sleep=fake_sleep)):
            self.assertEqual(prov.poll(), [])
        self.assertEqual(len(led_ep3.writes), 1)

    def test_linked_zero_off_or_wired_never_wakes_led(self):
        off_reply = bytes([0xD0, 0x35, 0xBB, 0x04, 0x00, 0x00, 68, 0x00]) + bytes(56)
        led_ep = _Endpoint()
        router = _RouterDevice({b"col03-d0": _Endpoint(reply_batches=[off_reply]), b"col04-ed": led_ep})
        prov = HECATE.HecateG5MaxProvider()
        with patch.object(HECATE.hidlist, "enumerate", return_value=self._descriptors()), \
             patch.object(HECATE.hid, "device", lambda: router):
            self.assertEqual(prov.poll(), [])
        self.assertEqual(led_ep.writes, [])

        # Wired PID 0xA211 silent must also never send ED 01.
        led_ep_wired = _Endpoint()
        router_wired = _RouterDevice({b"col03-d0": _Endpoint(), b"col04-ed": led_ep_wired})
        with patch.object(HECATE.hidlist, "enumerate", return_value=self._descriptors(pid=0xA211)), \
             patch.object(HECATE.hid, "device", lambda: router_wired):
            self.assertEqual(prov.poll(), [])
        self.assertEqual(led_ep_wired.writes, [])


if __name__ == "__main__":
    unittest.main()

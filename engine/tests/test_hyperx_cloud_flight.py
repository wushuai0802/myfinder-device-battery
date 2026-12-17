"""Synthetic and live-protocol-shape tests for HyperX Cloud Flight Wireless."""
from __future__ import annotations

import os
import sys
import types
import unittest
from unittest.mock import patch

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import _hidstub  # noqa: F401
import hid_guard
from providers import hyperx_cloud_flight as P


def response(voltage, length=20):
    return [0x21, 0xFF, 0x05, voltage >> 8, voltage & 0xFF] + [0] * (length - 5)


def receiver(pid=0x1723, page=0xFF90, physical="receiver"):
    return {"vendor_id": P.VID, "product_id": pid, "path": physical.encode(),
            "physical_id": physical, "usage_page": page, "usage": P.USAGE,
            "input_report_length": 20, "output_report_length": 20,
            "input_report_sizes": {"33": 20}, "output_report_sizes": {"33": 20}}


class FakeDevice:
    def __init__(self, reply):
        self.reply = reply
        self.writes = []
        self.opened = []
        self.closed = False

    def open_path(self, path):
        self.opened.append(path)

    def write(self, packet):
        self.writes.append(list(packet))
        return len(packet)

    def read(self, length, timeout_ms):
        return self.reply

    def close(self):
        self.closed = True


class CloudFlightTests(unittest.TestCase):
    def setUp(self):
        self.saved_hid, self.saved_enumerate = P.hid, P.hidlist.enumerate

    def tearDown(self):
        P.hid, P.hidlist.enumerate = self.saved_hid, self.saved_enumerate

    def test_curve_and_charging_threshold(self):
        self.assertEqual(P.estimate_level(3648), 5)
        self.assertEqual(P.estimate_level(3958), 95)
        self.assertEqual(P.parse_reply(response(3800, 15)), (55, False))
        self.assertEqual(P.parse_reply(response(0x100B)), (100, False))
        self.assertEqual(P.parse_reply(response(0x100C)), (None, True))
        self.assertIsNone(P.parse_reply(response(3800, 14)))

    def test_poll_selects_ff90_collection_and_reads_both_pids(self):
        for pid, page in ((0x1723, 0xFF90), (0x16C4, 0xFF53)):
            with self.subTest(pid=pid):
                device = FakeDevice(response(3958))
                with patch.object(P.hid, "device", return_value=device), \
                        patch.object(P.hidlist, "enumerate", return_value=[receiver(pid, page)]):
                    found = P.HyperXCloudFlightProvider().poll()
                self.assertEqual([(d.level, d.kind, d.physical_id) for d in found],
                                 [(95, "headset", "receiver")])
                self.assertEqual(device.writes, [P.REQUEST])
                self.assertTrue(device.closed)

    def test_rejects_echo_zero_and_wrong_header(self):
        for raw in (P.REQUEST, response(0), [0x22] + response(3958)[1:], response(6000)):
            self.assertIsNone(P.parse_reply(raw))

    def test_unproven_reports_never_open(self):
        for mutate in (
            lambda d: d.pop("input_report_sizes"),
            lambda d: d.update(input_report_length=20.0),
            lambda d: d.update(output_report_sizes={"33": 20.0}),
            lambda d: d.update(input_report_sizes={"33": True}),
        ):
            device = FakeDevice(response(3958))
            info = receiver()
            mutate(info)
            with patch.object(P.hid, "device", return_value=device), \
                    patch.object(P.hidlist, "enumerate", return_value=[info]):
                self.assertEqual(P.HyperXCloudFlightProvider().poll(), [])
            self.assertEqual(device.opened, [])

    def test_ambiguous_or_unresolved_collections_never_open(self):
        for infos in ([receiver(), receiver()], [receiver(physical="")],
                      [receiver(physical="collection:unresolved")],
                      [receiver(), receiver(page=0x000C, physical="collection:unresolved")]):
            device = FakeDevice(response(3958))
            with patch.object(P.hid, "device", return_value=device), \
                    patch.object(P.hidlist, "enumerate", return_value=infos):
                self.assertEqual(P.HyperXCloudFlightProvider().poll(), [])
            self.assertEqual(device.opened, [])

    def test_skips_echo_and_unrelated_frame_before_battery_reply(self):
        device = FakeDevice(None)
        with patch.object(device, "read", side_effect=[P.REQUEST, [0x22] * 20, response(3958)]), \
                patch.object(P.hid, "device", return_value=device), \
                patch.object(P.hidlist, "enumerate", return_value=[receiver()]):
            self.assertEqual(P.HyperXCloudFlightProvider().poll()[0].level, 95)
        self.assertEqual(device.writes, [P.REQUEST])

    def test_io_error_is_redacted_and_handle_is_closed(self):
        device = FakeDevice(None)
        provider = P.HyperXCloudFlightProvider()
        with patch.object(device, "open_path", side_effect=OSError("private-device-path")), \
                patch.object(P.hid, "device", return_value=device), \
                patch.object(P.hidlist, "enumerate", return_value=[receiver()]):
            self.assertEqual(provider.poll(), [])
        self.assertTrue(device.closed)
        self.assertNotIn("private-device-path", " ".join(provider.diagnostics()))

    def test_charging_invalidates_previous_percentage(self):
        import server
        from providers.base import DeviceStatus
        status = DeviceStatus("flight", "Flight", None, True, source=P.HyperXCloudFlightProvider.name,
                              connection_known=True, charging_known=True, level_unavailable=True)
        result = server.normalise(status, {"percent": 95}, "2026-11-27T12:00:00Z")
        self.assertIsNone(result["percent"])
        self.assertTrue(result["charging"])

    def test_wrong_collection_is_never_written(self):
        device = FakeDevice(response(3800))
        info = {"product_id": 0x1723, "path": b"wrong", "usage_page": 0x000C, "usage": 1}
        with patch.object(P.hid, "device", return_value=device), \
                patch.object(P.hidlist, "enumerate", return_value=[info]):
            self.assertEqual(P.HyperXCloudFlightProvider().poll(), [])
        self.assertEqual(device.writes, [])

    def test_casefold_grouping_inventory_nonfinite_clock_and_guard_isolation(self):
        # 1. Mixed-case duplicate physical_id, uppercase COLLECTION:, NUL/blank paths, and None enumerate fail closed.
        dup_u = receiver(physical="RECEIVER")
        dup_l = receiver(physical="receiver")
        for inv in (
            [dup_u, dup_l],
            [receiver(physical="COLLECTION:x")],
            [{**receiver(), "path": b"bad\x00p"}],
            [{**receiver(), "path": b"   "}],
            None,
        ):
            device = FakeDevice(response(3800))
            with patch.object(P.hid, "device", return_value=device), \
                    patch.object(P.hidlist, "enumerate", return_value=inv):
                self.assertEqual(P.HyperXCloudFlightProvider().poll(), [])
            self.assertEqual(device.opened, [])

        # 2. Non-dict / unhashable inventory entries, non-finite clock, HidWriteBlockedError isolation, and close ValueError.
        r1 = receiver(physical="rx1")
        r2 = receiver(physical="rx2")

        class NoisyCloseDev(FakeDevice):
            def close(self):
                super().close()
                raise ValueError("closed")

        dev = NoisyCloseDev(response(3850))
        orig_open = P.hid_guard.open_device

        def guarded(name, allowed_paths=()):
            if b"rx1" in allowed_paths:
                raise hid_guard.HidWriteBlockedError("blocked")
            return orig_open(name, allowed_paths=allowed_paths)

        with patch.object(P.hid, "device", return_value=dev), \
                patch.object(P.hidlist, "enumerate", side_effect=lambda v: [None, "junk", {"vendor_id": P.VID, "product_id": [0x1723]}, r1, r2] if v == P.VID else []), \
                patch.object(P.hid_guard, "open_device", side_effect=guarded), \
                patch.object(P.time, "monotonic", return_value=float("nan")):
            statuses = P.HyperXCloudFlightProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertTrue(statuses[0].online)

        # 3. Padded hidapi write return (> len(REQUEST)) still reads normally and preserves original physical_id case.
        class PaddedWriteDev(FakeDevice):
            def write(self, data):
                self.writes.append(list(data))
                return len(data) + 1

        mixed_rx = receiver(physical="pnp:USB\\VID_0951\\MixedRx2")
        padded_dev = PaddedWriteDev(response(3850))
        with patch.object(P.hid, "device", return_value=padded_dev), \
                patch.object(P.hidlist, "enumerate", side_effect=lambda v: [mixed_rx] if v == P.VID else []):
            padded_statuses = P.HyperXCloudFlightProvider().poll()
        self.assertEqual(len(padded_statuses), 1)
        self.assertTrue(padded_statuses[0].online)
        self.assertEqual(padded_statuses[0].physical_id, "pnp:USB\\VID_0951\\MixedRx2")
        self.assertEqual(padded_statuses[0].key, "hyperx_cloud_flight:pnp:USB\\VID_0951\\MixedRx2")


if __name__ == "__main__":
    unittest.main()

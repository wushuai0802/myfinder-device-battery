"""Tests for providers/lamzu.py. No hardware is needed.

The fake dongle has the collections of a real LAMZU Maya X 8K Dongle (373E:001E)
from a diagnostics report, and answers the feature report exchange:
00 00 02 02 00 83 out, a1 00 02 02 00 83 <charging> <battery %> back.

Run from the repository root:

    python -m unittest discover -s tests
"""
import os
import sys
import time
import types
import unittest

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import _hidstub  # noqa: E402, F401

from providers import lamzu as L  # noqa: E402


class FakeCollection:
    """answer: None = never answers (asleep); else (charging, battery %)."""

    def __init__(self, answer=(0, 81)):
        self.answer = answer
        self.sent = []
        self.opened = 0

    def reply(self):
        if not self.sent or self.answer is None:
            return [0x00] * 65
        chg, batt = self.answer
        return [0x00, 0xA1, 0x00, 0x02, 0x02, 0x00, 0x83, chg, batt] + [0x00] * 56


def fake_device_class(cols):
    class FakeDevice:
        def open_path(self, path):
            self.c = cols[path]
            self.c.opened += 1

        def send_feature_report(self, data):
            self.c.sent.append(list(data))
            return len(data)

        def get_feature_report(self, report_id, n):
            return self.c.reply()

        def close(self):
            pass
    return FakeDevice


def maya_x_entries(pid=L.DONGLE, prefix=b"dongle"):
    # the collections of the LAMZU Maya X 8K Dongle in a real diagnostics report
    shape = [(0, 0x0001, 0x02), (1, 0x000C, 0x01), (1, 0x0001, 0x06), (1, 0x0001, 0x80),
             (1, 0xFFA0, 0x01), (1, 0xFFFF, 0x01), (2, 0xFFFF, 0x00)]
    return [{"product_id": pid, "interface_number": i, "usage_page": p, "usage": u,
             "path": prefix + b"-%d-%04x-%d" % (i, p, n), "product_string": "LAMZU Maya X 8K Dongle"}
            for n, (i, p, u) in enumerate(shape)]


class PollTest(unittest.TestCase):
    def setUp(self):
        self._saved = (L.hid.device, L.hidlist, L.time)
        L.time = types.SimpleNamespace(time=time.time, sleep=lambda s: None)
        self.provider = L.LamzuProvider()

    def tearDown(self):
        L.hid.device, L.hidlist, L.time = self._saved

    def poll(self, entries, cols):
        L.hid.device = fake_device_class(cols)
        L.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: list(entries))
        return self.provider.poll()

    def cols(self, entries, answer=(0, 81)):
        return {e["path"]: FakeCollection(answer) for e in entries}

    def test_dongle(self):
        entries = maya_x_entries()
        cols = self.cols(entries)
        res = self.poll(entries, cols)
        self.assertEqual([(r.key, r.name, r.level, r.charging, r.online, r.kind) for r in res],
                         [("lamzu", "LAMZU Maya X", 81, False, True, "mouse")])

    def test_only_interface_2_usage_page_ffff_gets_the_request(self):
        entries = maya_x_entries()
        cols = self.cols(entries)
        self.poll(entries, cols)
        touched = [n for n, e in enumerate(entries) if cols[e["path"]].opened]
        self.assertEqual(touched, [6])            # not the ffff:0001 one on interface 1
        self.assertEqual(cols[entries[6]["path"]].sent,
                         [[0x00, 0x00, 0x00, 0x02, 0x02, 0x00, 0x83] + [0x00] * 58])

    def test_no_such_collection_sends_nothing(self):
        entries = [e for e in maya_x_entries() if e["interface_number"] != 2]
        cols = self.cols(entries)
        self.assertEqual(self.poll(entries, cols), [])
        self.assertTrue(all(not c.opened for c in cols.values()))

    def test_charging(self):
        entries = maya_x_entries()
        res = self.poll(entries, self.cols(entries, answer=(1, 64)))
        self.assertEqual([(r.level, r.charging) for r in res], [(64, True)])

    def test_cable_is_asked_first_and_wins(self):
        dongle = maya_x_entries()
        cable = maya_x_entries(L.WIRED, b"cable")
        cols = {**self.cols(dongle, answer=(0, 70)), **self.cols(cable, answer=(1, 71))}
        res = self.poll(dongle + cable, cols)
        self.assertEqual([(r.level, r.charging) for r in res], [(71, True)])
        self.assertFalse(any(c.sent for p, c in cols.items() if p.startswith(b"dongle")))

    def test_sleeping_mouse_keeps_its_last_value_greyed(self):
        entries = maya_x_entries()
        cols = self.cols(entries)
        self.poll(entries, cols)
        for c in cols.values():
            c.answer = None
        res = self.poll(entries, cols)
        self.assertEqual([(r.level, r.online) for r in res], [(81, False)])
        self.provider._last = (81, False, time.time() - L.ASLEEP_KEEP)
        self.assertEqual(self.poll(entries, cols), [])

    def test_other_pids_are_ignored(self):
        e = [dict(maya_x_entries()[6], product_id=0x0010)]
        cols = self.cols(e)
        self.assertEqual(self.poll(e, cols), [])
        self.assertEqual(cols[e[0]["path"]].opened, 0)

    def test_0x37b0_maya_8k_2898_reads_and_wired_priority(self):
        dongle = [
            {"vendor_id": 0x37B0, "product_id": 0x0015, "interface_number": 0, "usage_page": 0x0001, "usage": 0x0002,
             "path": b"maya8k-0", "product_string": "LAMZU MAYA 8K Receiver"},
            {"vendor_id": 0x37B0, "product_id": 0x0015, "interface_number": 1, "usage_page": 0xFFA0, "usage": 0x0001,
             "path": b"maya8k-1a", "product_string": "LAMZU MAYA 8K Receiver"},
            {"vendor_id": 0x37B0, "product_id": 0x0015, "interface_number": 1, "usage_page": 0xFFFF, "usage": 0x0001,
             "path": b"maya8k-1b", "product_string": "LAMZU MAYA 8K Receiver"},
            {"vendor_id": 0x37B0, "product_id": 0x0015, "interface_number": 2, "usage_page": 0xFFFF, "usage": 0x0000,
             "feature_report_length": 65, "path": b"maya8k-2", "physical_id": r"pnp:usb\vid_37b0&pid_0015\rx",
             "product_string": "LAMZU MAYA 8K Receiver"},
        ]
        cols = self.cols(dongle, answer=(0, 77))
        res = self.poll(dongle, cols)
        self.assertEqual([(r.key, r.name, r.level, r.charging, r.online, r.kind, r.verification_level) for r in res],
                         [("lamzu:lamzu_maya", "LAMZU Maya", 77, False, True, "mouse", "C")])
        self.assertEqual([n for n, e in enumerate(dongle) if cols[e["path"]].opened], [3])
        self.assertIsNone(res[0].dpi_target)
        self.assertFalse(L._dpi_eligible(dongle[3]))

        # Sleep keepalive uses the per-key cache cleanly without clobbering legacy _last
        for c in cols.values():
            c.answer = None
        asleep_res = self.poll(dongle, cols)
        self.assertEqual([(r.key, r.level, r.online) for r in asleep_res],
                         [("lamzu:lamzu_maya", 77, False)])

        # Wired 37B0:0011 ("LAMZU Maya") beats 37B0:0015 dongle in the same logical group
        wired = [
            {"vendor_id": 0x37B0, "product_id": 0x0011, "interface_number": 2, "usage_page": 0xFFFF, "usage": 0x0000,
             "feature_report_length": 65, "path": b"maya-wired-2", "physical_id": r"pnp:usb\vid_37b0&pid_0011\cable",
             "product_string": "LAMZU MAYA"},
        ]
        cols2 = {**self.cols(dongle, answer=(0, 77)), **self.cols(wired, answer=(1, 78))}
        res2 = self.poll(dongle + wired, cols2)
        self.assertEqual([(r.key, r.name, r.level, r.charging) for r in res2],
                         [("lamzu:lamzu_maya", "LAMZU Maya", 78, True)])
        self.assertFalse(any(c.sent for p, c in cols2.items() if p.startswith(b"maya8k")))

    def test_0x37b0_dfu_bootloaders_ignored_and_coexists_with_0x373e(self):
        bootloaders = [
            {"vendor_id": 0x37B0, "product_id": pid, "interface_number": 2, "usage_page": 0xFFFF, "usage": 0x0000,
             "feature_report_length": 65, "path": f"bl-{pid}".encode()}
            for pid in (0x0002, 0x0004, 0x0008, 0x000A)
        ]
        cols_bl = self.cols(bootloaders)
        self.assertEqual(self.poll(bootloaders, cols_bl), [])
        self.assertTrue(all(c.opened == 0 for c in cols_bl.values()))

        # Coexistence of 0x373E Maya X and 0x37B0 Maya produces distinct non-overwriting statuses
        maya_x = dict(maya_x_entries()[6], vendor_id=0x373E)
        maya_aurora = {"vendor_id": 0x37B0, "product_id": 0x0015, "interface_number": 2, "usage_page": 0xFFFF,
                       "usage": 0x0000, "feature_report_length": 65, "path": b"maya8k-2",
                       "product_string": "LAMZU MAYA 8K Receiver"}
        both = [maya_x, maya_aurora]
        cols_both = {**self.cols([maya_x], answer=(0, 81)), **self.cols([maya_aurora], answer=(1, 55))}
        res_both = self.poll(both, cols_both)
        self.assertEqual({(r.key, r.name, r.level, r.charging) for r in res_both}, {
            ("lamzu", "LAMZU Maya X", 81, False),
            ("lamzu:lamzu_maya", "LAMZU Maya", 55, True),
        })

    def test_short_or_failed_feature_write_aborts_without_polling_stale_reply(self):
        entries = [dict(maya_x_entries()[6], vendor_id=0x373E)]
        gets = []

        class ShortWriteDev:
            def open_path(self, path):
                pass

            def send_feature_report(self, data):
                return -1

            def get_feature_report(self, report_id, length):
                gets.append((report_id, length))
                return [0x00, 0xA1, 0x00, 0x02, 0x02, 0x00, 0x83, 0, 99] + [0] * 56

            def close(self):
                pass

        L.hid.device = ShortWriteDev
        L.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: list(entries))
        self.assertEqual(self.provider.poll(), [])
        self.assertEqual(gets, [])
        self.assertTrue(any("short/failed" in line for line in self.provider.diagnostics()))

    def test_vendor_collection_requires_non_empty_path_and_poll_skips_non_dict(self):
        missing_path = {"vendor_id": 0x373E, "product_id": L.DONGLE, "interface_number": 2, "usage_page": 0xFFFF, "usage": 0}
        empty_path = dict(missing_path, path=b"")
        self.assertIsNone(L.vendor_collection([None, missing_path, empty_path]))
        self.assertEqual(self.poll([None, missing_path, empty_path], {}), [])

    def test_asleep_cache_uses_monotonic_clock_and_rejects_rollback_timestamp(self):
        clock = {"now": 500.0}
        L.time = types.SimpleNamespace(
            monotonic=lambda: clock["now"],
            time=lambda: 999999.0,
            sleep=lambda s: None,
        )
        entries = [dict(maya_x_entries()[6], vendor_id=0x373E)]
        cols = self.cols(entries, answer=(0, 74))
        res = self.poll(entries, cols)
        self.assertEqual([(r.level, r.online) for r in res], [(74, True)])
        cols[entries[0]["path"]].answer = None
        clock["now"] += 120.0
        res_asleep = self.poll(entries, cols)
        self.assertEqual([(r.level, r.online) for r in res_asleep], [(74, False)])
        clock["now"] = 400.0  # simulated backward clock jump never pins stale entry forever
        self.assertEqual(self.poll(entries, cols), [])

    def test_none_write_unhashable_inventory_none_usage_and_open_isolation(self):
        # None return from send_feature_report must abort immediately without polling replies.
        entries = [dict(maya_x_entries()[6], vendor_id=0x373E, usage=None)]
        gets = []

        class NoneWriteDev:
            def open_path(self, path):
                pass

            def send_feature_report(self, data):
                return None

            def get_feature_report(self, report_id, length):
                gets.append((report_id, length))
                return [0x00, 0xA1, 0x00, 0x02, 0x02, 0x00, 0x83, 0, 99] + [0] * 56

            def close(self):
                raise ValueError("close error")

        L.hid.device = NoneWriteDev
        L.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: list(entries))
        self.assertEqual(self.provider.poll(), [])
        self.assertEqual(gets, [])

        # None enumerate, unhashable path/pid, NUL path, and bool descriptor fields never crash poll().
        malformed = [
            {"vendor_id": 0x373E, "product_id": [L.DONGLE], "interface_number": 2, "usage_page": 0xFFFF, "path": b"ok"},
            {"vendor_id": 0x373E, "product_id": L.DONGLE, "interface_number": 2, "usage_page": 0xFFFF, "path": bytearray(b"unhashable")},
            {"vendor_id": 0x373E, "product_id": L.DONGLE, "interface_number": 2, "usage_page": 0xFFFF, "path": b"nul\x00path"},
            {"vendor_id": 0x373E, "product_id": L.DONGLE, "interface_number": True, "usage_page": 0xFFFF, "path": b"bool-if"},
        ]
        L.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: None)
        self.assertEqual(self.provider.poll(), [])
        self.assertEqual(self.poll(malformed, {}), [])

        # open_device() error on first device is isolated without aborting poll().
        L.hid.device = lambda: (_ for _ in ()).throw(OSError("open_device failed"))
        L.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: list(entries))
        self.assertEqual(self.provider.poll(), [])


if __name__ == "__main__":
    unittest.main()

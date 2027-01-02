"""Tests for providers/gwolves.py. No hardware is needed.

The fake receiver answers the feature report exchange of G-Wolves' web driver
(mouse.xyz): 00 00 02 02 00 83 out, a1 00 02 02 00 83 <charging> <battery %> back.
feature_length() is replaced, because the real one asks Windows for the report
sizes of real collections.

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

from providers import gwolves as G  # noqa: E402


class FakeCollection:
    """answer: None = never answers (asleep); else (charging, battery %)."""

    def __init__(self, feature_len, answer=(0, 77)):
        self.feature_len = feature_len
        self.answer = answer
        self.sent = []
        self.opened = 0

    def reply(self):
        if not self.sent or self.answer is None:
            return [0x00] * 65
        chg, batt = self.answer
        return [0x00, 0xA1, 0x00, 0x02, 0x02, 0x00, 0x83, chg, batt] + [0x00] * 56


class FakeBus:
    def __init__(self, cols):
        self.cols = cols

    def device_class(self):
        bus = self

        class FakeDevice:
            def open_path(self, path):
                self.c = bus.cols[path]
                self.c.opened += 1

            def send_feature_report(self, data):
                self.c.sent.append(list(data))
                return len(data)

            def get_feature_report(self, report_id, n):
                return self.c.reply()

            def close(self):
                pass

        return FakeDevice


def issue_82_entries(pid=G.RECEIVER, prefix=b"rx"):
    # the collections of the G-Wolves Receiver RS in the diagnostics of issue #82
    shape = [(0, 0x0001, 0x02), (1, 0xFF05, 0x00), (1, 0xFF03, 0x00), (1, 0x000C, 0x01),
             (1, 0x0001, 0x80), (1, 0xFF02, 0x02), (1, 0xFF04, 0x02), (1, 0xFF06, 0x02),
             (1, 0x0001, 0x02), (2, 0x0001, 0x06)]
    return [{"product_id": pid, "interface_number": i, "usage_page": p, "usage": u,
             "path": prefix + b"-%d-%04x-%d" % (i, p, n), "product_string": "G-Wolves Receiver RS"}
            for n, (i, p, u) in enumerate(shape)]


class ProviderTest(unittest.TestCase):
    def setUp(self):
        self._saved = (G.hid.device, G.hidlist, G.feature_length, G.time)
        G.time = types.SimpleNamespace(time=time.time, sleep=lambda s: None)
        self.provider = G.GWolvesProvider()

    def tearDown(self):
        G.hid.device, G.hidlist, G.feature_length, G.time = self._saved

    def poll(self, entries, cols):
        G.hid.device = FakeBus(cols).device_class()
        G.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: list(entries))
        G.feature_length = lambda path: cols[path].feature_len
        return self.provider.poll()


def receiver(entries, target_index, answer=(0, 77)):
    """Collections for `entries`: only entries[target_index] has the 65-byte feature report."""
    cols = {}
    for n, e in enumerate(entries):
        cols[e["path"]] = FakeCollection(G.FEATURE_LENGTH if n == target_index else
                                         (0 if n % 2 else 9), answer)
    return cols


class PollTest(ProviderTest):
    def test_receiver_issue_82(self):
        entries = issue_82_entries()
        cols = receiver(entries, 5)
        res = self.poll(entries, cols)
        self.assertEqual([(r.name, r.level, r.charging, r.online, r.kind) for r in res],
                         [("G-Wolves mouse", 77, False, True, "mouse")])
        target = cols[entries[5]["path"]]
        self.assertEqual(target.sent, [[0x00, 0x00, 0x00, 0x02, 0x02, 0x00, 0x83] + [0x00] * 58])

    def test_only_the_collection_with_the_64_byte_feature_report_gets_the_request(self):
        entries = issue_82_entries()
        for target in (0, 5, 7):                  # wherever Windows says the report is
            self.provider = G.GWolvesProvider()
            cols = receiver(entries, target)
            self.poll(entries, cols)
            sent = [n for n, e in enumerate(entries) if cols[e["path"]].sent]
            self.assertEqual(sent, [target])

    def test_no_such_collection_sends_nothing(self):
        entries = issue_82_entries()
        cols = receiver(entries, -99)
        self.assertEqual(self.poll(entries, cols), [])
        self.assertTrue(all(not c.sent and not c.opened for c in cols.values()))

    def test_the_collection_is_remembered(self):
        entries = issue_82_entries()
        cols = receiver(entries, 5)
        calls = []
        self.poll(entries, cols)
        G.feature_length = lambda path: calls.append(path) or cols[path].feature_len
        G.hid.device = FakeBus(cols).device_class()
        self.provider.poll()
        self.assertEqual(calls, [])

    def test_charging(self):
        entries = issue_82_entries()
        res = self.poll(entries, receiver(entries, 5, answer=(1, 64)))
        self.assertEqual([(r.level, r.charging) for r in res], [(64, True)])

    def test_sleeping_mouse_keeps_its_last_value_greyed(self):
        entries = issue_82_entries()
        cols = receiver(entries, 5)
        self.poll(entries, cols)
        for c in cols.values():
            c.answer = None
        res = self.poll(entries, cols)
        self.assertEqual([(r.level, r.online) for r in res], [(77, False)])
        self.provider._last = (77, False, time.time() - G.ASLEEP_KEEP)
        self.assertEqual(self.poll(entries, cols), [])

    def test_mouse_on_the_cable_names_the_model_and_wins(self):
        rx = issue_82_entries()
        cable = issue_82_entries(0x4219, b"cable")[:1]           # WARG on its cable
        cols = {**receiver(rx, 5, answer=(0, 70)), **receiver(cable, 0, answer=(1, 71))}
        res = self.poll(rx + cable, cols)
        self.assertEqual([(r.name, r.level, r.charging) for r in res], [("G-Wolves WARG", 71, True)])
        self.assertFalse(cols[rx[5]["path"]].sent)             # the receiver is not asked

    def test_reply_without_a1_is_not_a_level(self):
        self.assertEqual(G.parse_feature([0x00, 0x00, 0x00, 0x02, 0x02, 0x00, 0x83, 0, 50]),
                         (None, None))

    def test_other_vendors_ids_are_ignored(self):
        e = [dict(issue_82_entries()[5], product_id=0x3899)]    # a G-Wolves pid in no list
        cols = {e[0]["path"]: FakeCollection(G.FEATURE_LENGTH)}
        self.assertEqual(self.poll(e, cols), [])
        self.assertEqual(cols[e[0]["path"]].opened, 0)

    def test_short_or_failed_send_feature_report_aborts_without_reading(self):
        entries = issue_82_entries()
        cols = receiver(entries, 5)
        reads = [0]

        class ShortSendDev:
            def open_path(self, path):
                self.c = cols[path]

            def send_feature_report(self, data):
                self.c.sent.append(list(data))
                return 0

            def get_feature_report(self, report_id, n):
                reads[0] += 1
                return self.c.reply()

            def close(self):
                pass

        G.hid.device = ShortSendDev
        G.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: list(entries))
        G.feature_length = lambda path: cols[path].feature_len
        self.assertEqual(self.provider.poll(), [])
        self.assertEqual(reads[0], 0)
        self.assertTrue(any("short" in line for line in self.provider.diagnostics()))

    def test_asleep_keep_uses_monotonic_and_guards_clock_rollback(self):
        mono = [200.0]
        G.time = types.SimpleNamespace(time=lambda: 0.0, monotonic=lambda: mono[0], sleep=lambda s: None)
        entries = issue_82_entries()
        cols = receiver(entries, 5, answer=(0, 81))
        res = self.poll(entries, cols)
        self.assertEqual([(r.level, r.online) for r in res], [(81, True)])
        for c in cols.values():
            c.answer = None
        mono[0] = 210.0
        res = self.poll(entries, cols)
        self.assertEqual([(r.level, r.online) for r in res], [(81, False)])
        # Backward jump drops stale cached reading
        mono[0] = 100.0
        self.assertEqual(self.poll(entries, cols), [])

    def test_malformed_inventory_and_none_usage_fields_are_safe(self):
        entries = issue_82_entries()
        entries[5]["usage_page"] = None
        entries[5]["usage"] = None
        cols = receiver(entries, 5, answer=(0, 68))
        bad = [
            None,
            {"product_id": "3854", "path": b"bad-pid"},
            {"product_id": G.RECEIVER, "path": None},
            {"product_id": G.RECEIVER, "path": b""},
        ]
        res = self.poll(bad + entries, cols)
        self.assertEqual([(r.level, r.online) for r in res], [(68, True)])


class TableTest(unittest.TestCase):
    def test_warg_is_known(self):
        self.assertEqual(G.WIRED[0x4219], "G-Wolves WARG")
        self.assertEqual(G.RECEIVER, 0x3854)


class CompXReceiverTests(unittest.TestCase):
    def setUp(self):
        self._saved = (G.hid.device, G.hidlist, G.feature_length, G.time)
        self.now = [100.0]
        G.time = types.SimpleNamespace(time=lambda: 0.0, monotonic=lambda: self.now[0], sleep=lambda s: None)
        self.provider = G.GWolvesProvider()

    def tearDown(self):
        G.hid.device, G.hidlist, G.feature_length, G.time = self._saved

    @staticmethod
    def _rx_info(suffix, *, iface=1, up=0xFF02, u=0x0002, proven=True):
        info = {
            "vendor_id": G.GWOLVES_VID,
            "product_id": G.RECEIVER,
            "interface_number": iface,
            "usage_page": up,
            "usage": u,
            "product_string": "G-Wolves Receiver RS",
            "physical_id": rf"pnp:usb\vid_33e4&pid_3854\{suffix}",
            "path": rf"\\?\hid#vid_33e4&pid_3854&mi_{iface:02x}#{suffix}".encode("ascii"),
        }
        if proven:
            info.update(
                input_report_length=17,
                output_report_length=17,
                input_report_sizes={"8": 17},
                output_report_sizes={"8": 17},
            )
        return info

    @staticmethod
    def _reply(level, mv=4050):
        frame = [0x08, 0x04, 0x00, 0x00, 0x00, 0x02, level, 0x00, (mv >> 8) & 0xFF, mv & 0xFF, 0, 0, 0, 0, 0, 0]
        frame.append((0x55 - sum(frame)) & 0xFF)
        return bytes(frame)

    def test_two_compx_3854_receivers_poll_independently_and_sleep_per_parent(self):
        rx1 = self._rx_info("unit1")
        rx2 = self._rx_info("unit2")
        replies = {rx1["path"]: [self._reply(74)], rx2["path"]: [self._reply(42)]}
        writes = []

        class CompxBusDev:
            def __init__(self):
                self.path = b""
                self.wrote = False

            def open_path(self, path):
                self.path = path
                self.wrote = False

            def write(self, data):
                writes.append((self.path, bytes(data)))
                self.wrote = True
                return len(data)

            def read(self, n, timeout_ms=0):
                if not self.wrote:
                    return b""
                q = replies.get(self.path, [])
                return q.pop(0) if q else b""

            def close(self):
                pass

        G.hid.device = CompxBusDev
        G.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: [rx1, rx2])
        G.feature_length = lambda _path: 0

        res = self.provider.poll()
        self.assertEqual(len(res), 2)
        by_key = {st.key: st for st in res}
        self.assertEqual(by_key[r"gwolves:33e43854:pnp:usb\vid_33e4&pid_3854\unit1"].level, 74)
        self.assertEqual(by_key[r"gwolves:33e43854:pnp:usb\vid_33e4&pid_3854\unit2"].level, 42)
        self.assertTrue(all(not st.charging_known and st.online for st in res))
        self.assertEqual(len(writes), 2)

        # rx1 wakes with 76%, rx2 sleeps silently -> rx2 stays greyed out independently
        replies[rx1["path"]] = [self._reply(76)]
        replies[rx2["path"]] = []
        self.now[0] = 150.0
        res2 = {st.key: st for st in self.provider.poll()}
        self.assertEqual(res2[r"gwolves:33e43854:pnp:usb\vid_33e4&pid_3854\unit1"].level, 76)
        self.assertTrue(res2[r"gwolves:33e43854:pnp:usb\vid_33e4&pid_3854\unit1"].online)
        self.assertEqual(res2[r"gwolves:33e43854:pnp:usb\vid_33e4&pid_3854\unit2"].level, 42)
        self.assertFalse(res2[r"gwolves:33e43854:pnp:usb\vid_33e4&pid_3854\unit2"].online)

    def test_duplicate_or_unproven_compx_collection_and_guard_block_non_query_writes(self):
        import hid_guard

        dup1 = self._rx_info("dup")
        dup2 = dict(dup1, path=dup1["path"] + b"-b")
        unproven = self._rx_info("unp", proven=False)
        writes = []

        class NoIoDev:
            def open_path(self, path):
                raise AssertionError("unproven or duplicate collection must not be opened")

            def write(self, data):
                writes.append(data)
                return len(data)

            def read(self, n, timeout_ms=0):
                return b""

            def close(self):
                pass

        G.hid.device = NoIoDev
        G.feature_length = lambda _path: 0
        for inv in ([dup1, dup2], [unproven]):
            G.hidlist = types.SimpleNamespace(enumerate=lambda vid=0, items=inv: list(items))
            self.assertEqual(self.provider.poll(), [])
        self.assertEqual(writes, [])

        class RawCheck:
            def open_path(self, path):
                pass

            def write(self, data):
                return len(data)

            def send_feature_report(self, data):
                return len(data)

        dev = hid_guard.GuardedHidDevice(RawCheck(), hid_guard.policy_for("gwolves", allowed_paths=(b"p",)))
        dev.open_path(b"p")
        self.assertEqual(dev.write(bytes(G.compx_make_request())), 17)
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            dev.write(b"\x08\x07" + bytes(15))
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            dev.write(b"\x08\x04" + bytes(14) + b"\x00")

    def test_compx_wired_3619_issue_4885_reads_and_unplugs_cleanly(self):
        wired = {
            "vendor_id": G.GWOLVES_VID,
            "product_id": 0x3619,
            "interface_number": 1,
            "usage_page": 0xFF02,
            "usage": 0x0002,
            "product_string": "G-Wolves Fenrir Pro 8K Wireless Mouse-RS",
            "physical_id": r"pnp:usb\vid_33e4&pid_3619\fenrir-wired",
            "path": br"\\?\hid#vid_33e4&pid_3619&mi_01#fenrir-wired",
            "input_report_length": 17,
            "output_report_length": 17,
            "input_report_sizes": {"8": 17},
            "output_report_sizes": {"8": 17},
        }
        rx = self._rx_info("rx-silent")
        replies = {wired["path"]: [self._reply(82)], rx["path"]: []}

        class WiredAndRxDev:
            def __init__(self):
                self.path = b""
                self.wrote = False

            def open_path(self, path):
                self.path = path
                self.wrote = False

            def write(self, data):
                self.wrote = True
                return len(data)

            def read(self, n, timeout_ms=0):
                if not self.wrote:
                    return b""
                q = replies.get(self.path, [])
                return q.pop(0) if q else b""

            def close(self):
                pass

        G.hid.device = WiredAndRxDev
        G.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: [rx, wired])
        G.feature_length = lambda _path: 0

        res = self.provider.poll()
        self.assertEqual(len(res), 1)
        self.assertEqual((res[0].name, res[0].level, res[0].online, res[0].via),
                         ("G-Wolves Fenrir Pro 8K Wireless Mouse-RS", 82, True, "usb"))
        self.assertFalse(res[0].charging_known)

        # Unplugging wired 3619 removes its cache and lets live rx 3854 report normally.
        replies[rx["path"]] = [self._reply(79)]
        self.now[0] = 130.0
        G.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: [rx])
        res2 = self.provider.poll()
        self.assertEqual(len(res2), 1)
        self.assertEqual((res2[0].key, res2[0].level, res2[0].online),
                         (r"gwolves:33e43854:pnp:usb\vid_33e4&pid_3854\rx-silent", 79, True))

        # Unproven wired 3619 sends zero writes and is never opened.
        unproven = dict(wired, input_report_sizes=None, output_report_sizes=None)

        class NoOpenDev:
            def open_path(self, path):
                raise AssertionError("unproven wired 3619 must not be opened")

        G.hid.device = NoOpenDev
        G.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: [unproven])
        self.assertEqual(self.provider.poll(), [])


if __name__ == "__main__":
    unittest.main()

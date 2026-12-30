"""Tests for the hidlist fix, item 8 of the review in #62.

hidapi opens every device it lists to read its attributes, so a collection it could not open
at that moment is missing from the result - with the path set unchanged, so the short list
would be served from the cache until the device is replugged. A result shorter than the
vendor's present interfaces is now re-read: immediately once, then at most every SHORT_RETRY
so that a permanently unopenable collection cannot turn every call into an enumeration.

No hardware: hid.enumerate and interface_paths are stubbed.

Run from the repository root:

    python -m unittest discover -s tests
"""
import os
import sys
import types
import unittest

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import _hidstub  # noqa: E402, F401

from providers import hidlist  # noqa: E402

VID = 0x1532
PATHS = frozenset(r"\?\hid#vid_1532&pid_0000&col%d#{abcd}" % i for i in range(10))
ALL = sorted(PATHS)


class HidlistTest(unittest.TestCase):
    def setUp(self):
        self._saved = (hidlist.hid, hidlist.interface_paths, hidlist.SHORT_RETRY)
        self.enumerations = 0
        self.script = []

        def enum(vid=0):
            self.enumerations += 1
            got = self.script.pop(0) if self.script else ALL[:9]
            return [{"path": p, "product_id": vid} for p in got]

        hidlist.hid = types.SimpleNamespace(enumerate=enum)
        hidlist.interface_paths = lambda: PATHS
        hidlist._cache.clear()
        hidlist._short_at.clear()
        hidlist._stats.update({"hidapi": 0, "cached": 0, "skipped": 0, "short": 0})

    def tearDown(self):
        hidlist.hid, hidlist.interface_paths, hidlist.SHORT_RETRY = self._saved

    def test_a_short_list_is_re_read_and_the_missing_collection_comes_back(self):
        self.script = [ALL[:9], ALL]
        self.assertEqual(len(hidlist.enumerate(VID)), 9)
        self.assertEqual(len(hidlist.enumerate(VID)), 10)        # retried, complete now
        self.assertEqual(self.enumerations, 2)

    def test_a_permanently_short_list_is_re_read_once_then_rate_limited(self):
        self.script = [ALL[:9]]                                  # always short
        self.assertEqual(len(hidlist.enumerate(VID)), 9)
        self.assertEqual(len(hidlist.enumerate(VID)), 9)         # the immediate retry
        hidlist.SHORT_RETRY = 3600.0
        self.assertEqual(len(hidlist.enumerate(VID)), 9)         # rate-limited, served cached
        self.assertEqual(self.enumerations, 2)

    def test_a_complete_list_is_still_cached(self):
        self.script = [ALL]
        self.assertEqual(len(hidlist.enumerate(VID)), 10)
        self.assertEqual(len(hidlist.enumerate(VID)), 10)
        self.assertEqual(self.enumerations, 1)

    def test_paths_for_counts_the_vendors_present_interfaces(self):
        self.assertEqual(len(hidlist.paths_for(PATHS, VID)), 10)
        self.assertEqual(hidlist.paths_for(PATHS, 0x054C), [])

    def test_the_short_retry_is_well_clear_of_the_poll_interval(self):
        self.assertGreaterEqual(self._saved[2], 10.0)

    def test_short_retry_uses_monotonic_works_on_low_uptime_and_clears_on_replug(self):
        saved_time = hidlist.time
        try:
            mono = [5.0]  # < SHORT_RETRY (simulates freshly booted system)
            hidlist.time = types.SimpleNamespace(time=lambda: 0.0, monotonic=lambda: mono[0])
            self.script = [ALL[:9], ALL[:9], ALL[:9], ALL[:9], ALL]
            self.assertEqual(len(hidlist.enumerate(VID)), 9)
            # First short retry must run even when monotonic uptime < SHORT_RETRY
            self.assertEqual(len(hidlist.enumerate(VID)), 9)
            self.assertEqual(self.enumerations, 2)
            # Within SHORT_RETRY window, served from cache
            mono[0] = 20.0
            self.assertEqual(len(hidlist.enumerate(VID)), 9)
            self.assertEqual(self.enumerations, 2)
            # Simulate backward jump (now < last_short) -> must not stall indefinitely
            mono[0] = 1.0
            self.assertEqual(len(hidlist.enumerate(VID)), 9)
            self.assertEqual(self.enumerations, 3)
            # Disconnect + replug clears stale _short_at so fresh short read retries immediately
            hidlist.interface_paths = lambda: frozenset()
            self.assertEqual(hidlist.enumerate(VID), [])
            self.assertNotIn(VID, hidlist._short_at)
            hidlist.interface_paths = lambda: PATHS
            self.assertEqual(len(hidlist.enumerate(VID)), 9)
            self.assertEqual(len(hidlist.enumerate(VID)), 10)
            self.assertEqual(self.enumerations, 5)
            self.assertNotIn(VID, hidlist._short_at)
        finally:
            hidlist.time = saved_time

    def test_none_enumerate_result_and_invalid_guid_are_safe(self):
        hidlist.hid = types.SimpleNamespace(enumerate=lambda vid=0: None)
        self.assertEqual(hidlist.enumerate(VID), [])
        hidlist.interface_paths = lambda: None
        self.assertEqual(hidlist.enumerate(VID), [])
        self.assertIsNone(hidlist.windows_interface_paths(b"short"))

    def test_path_vid_cache_is_bounded_and_keeps_answers(self):
        saved_max = hidlist.PATH_VID_CACHE_MAX
        saved_cache = dict(hidlist._path_vid_cache)
        try:
            hidlist._path_vid_cache.clear()
            hidlist.PATH_VID_CACHE_MAX = 8
            for i in range(40):
                path = r"\?\hid#vid_%04x&pid_0001#x%d" % (0x1000 + i, i)
                self.assertEqual(hidlist._path_vids(path), frozenset({0x1000 + i}))
                self.assertLessEqual(len(hidlist._path_vid_cache), 8)
            self.assertEqual(hidlist._path_vids(r"\\?\hid#bthledevice#x_vid&0002054c&col1#y"),
                             frozenset({0x054C}))
            self.assertEqual(hidlist._path_vids(ALL[0]), frozenset({VID}))
        finally:
            hidlist.PATH_VID_CACHE_MAX = saved_max
            hidlist._path_vid_cache.clear()
            hidlist._path_vid_cache.update(saved_cache)


VID_B = 0x054C
MISSING = 0x9999
PATHS_B = frozenset(r"\?\hid#vid_054c&pid_05c4&col%d#{abcd}" % i for i in range(3))
PATHS_MIXED = PATHS | PATHS_B


class EnumerateManyTests(unittest.TestCase):
    def setUp(self):
        self._saved = (hidlist.hid, hidlist.interface_paths, hidlist.SHORT_RETRY)
        self._real_enumerate = hidlist.enumerate
        self._reset()

    def tearDown(self):
        hidlist.hid, hidlist.interface_paths, hidlist.SHORT_RETRY = self._saved

    def _reset(self):
        self.interface_reads = 0
        self.calls = []
        self.queues = {}
        self.default_rows = {
            VID: [{"path": p, "product_id": VID} for p in ALL],
            VID_B: [{"path": p, "product_id": VID_B} for p in sorted(PATHS_B)],
            0: [{"path": "zero", "product_id": 0}],
        }
        self.raise_for = set()

        def enum(vid=0):
            self.calls.append(vid)
            if vid in self.raise_for:
                raise OSError(f"enum failed {vid:04x}")
            queue = self.queues.get(vid)
            if queue:
                return queue.pop(0)
            return list(self.default_rows.get(vid, []))

        def paths():
            self.interface_reads += 1
            return PATHS_MIXED

        hidlist.hid = types.SimpleNamespace(enumerate=enum)
        hidlist.interface_paths = paths
        hidlist._cache.clear()
        hidlist._short_at.clear()
        hidlist._stats.update({"hidapi": 0, "cached": 0, "skipped": 0, "short": 0})

    def test_batch_reads_interface_paths_once_for_all_vendors(self):
        rows = hidlist.enumerate_many([VID, MISSING, VID_B, 0])
        self.assertEqual(self.interface_reads, 1)
        self.assertEqual(len(rows), 10 + 3 + 1)
        self.assertEqual([r["product_id"] for r in rows], [VID] * 10 + [VID_B] * 3 + [0])
        self.assertEqual(self.calls, [VID, VID_B, 0])       # MISSING never reaches hidapi
        self.assertEqual(hidlist.stats(), {"hidapi": 3, "cached": 0, "skipped": 1, "short": 0})

    def test_missing_vendor_never_reaches_hidapi_and_counts_skipped(self):
        self.assertEqual(hidlist.enumerate_many([MISSING]), [])
        self.assertEqual(self.calls, [])
        self.assertEqual(hidlist.stats(), {"hidapi": 0, "cached": 0, "skipped": 1, "short": 0})
        self.assertEqual(hidlist._cache[MISSING], (PATHS_MIXED, []))

    def test_short_list_is_not_re_read_again_within_the_same_round(self):
        short = [{"path": p, "product_id": VID} for p in ALL[:9]]
        self.queues[VID] = [short, short]
        self.assertEqual(len(hidlist.enumerate_many([VID, MISSING])), 9)
        self.assertEqual((self.interface_reads, self.calls), (1, [VID]))
        hidlist.SHORT_RETRY = 3600.0
        # Next round: the cached result is short, so it is re-read once now.
        self.assertEqual(len(hidlist.enumerate_many([VID, MISSING])), 9)
        self.assertEqual(self.calls, [VID, VID])
        # Within SHORT_RETRY: served from the cache; still one listing per round.
        self.assertEqual(len(hidlist.enumerate_many([VID, MISSING])), 9)
        self.assertEqual(self.calls, [VID, VID])
        self.assertEqual(self.interface_reads, 3)
        self.assertEqual(hidlist.stats(), {"hidapi": 2, "cached": 1, "skipped": 3, "short": 1})

    def test_matches_enumerate_one_by_one_across_rounds(self):
        rounds = [[VID, MISSING, VID_B, 0], [VID, VID_B], [MISSING, VID], [VID, VID]]
        short = [{"path": p, "product_id": VID} for p in ALL[:9]]

        def run(use_batch):
            self._reset()
            self.queues = {VID: [short, short, None]}
            seen = []
            for vids in rounds:
                if use_batch:
                    seen.append(hidlist.enumerate_many(vids))
                else:
                    rows = []
                    for vid in vids:
                        rows.extend(hidlist.enumerate(vid))
                    seen.append(rows)
                seen.append(dict(hidlist.stats()))
            seen.append(list(self.calls))
            return seen

        batch = run(True)
        one_by_one = run(False)
        self.assertEqual(batch, one_by_one)
        self.assertTrue(all(stats["hidapi"] > 0 for stats in batch[1::2][:-1]))

    def test_one_vendor_failure_is_reported_and_others_still_enumerate(self):
        self.raise_for.add(VID)
        failures = []
        rows = hidlist.enumerate_many([VID, VID_B], on_error=lambda vid, err: failures.append((vid, str(err))))
        self.assertEqual(failures, [(VID, f"enum failed {VID:04x}")])
        self.assertEqual(len(rows), 3)
        self.assertNotIn(VID, hidlist._cache)
        self.assertEqual(hidlist.stats()["hidapi"], 1)
        with self.assertRaises(OSError):
            hidlist.enumerate_many([VID])

    def test_without_cfgmgr32_the_batch_falls_back_to_hidapi_per_vendor(self):
        hidlist.interface_paths = lambda: None
        rows = hidlist.enumerate_many([VID, VID_B])
        self.assertEqual(len(rows), 13)
        self.assertEqual(self.calls, [VID, VID_B])
        self.assertEqual(hidlist.stats(), {"hidapi": 2, "cached": 0, "skipped": 0, "short": 0})
        self.assertEqual(hidlist._cache, {})

    def test_hid_none_returns_empty_without_listing_paths(self):
        hidlist.hid = None
        self.assertEqual(hidlist.enumerate_many([VID, VID_B]), [])
        self.assertEqual(self.interface_reads, 0)

    def test_a_replaced_enumerate_is_still_honoured(self):
        # Provider tests replace hidlist.enumerate; the batch helper must keep calling it.
        seen = []
        hidlist.enumerate = lambda vid=0: (seen.append(vid), [{"path": "x", "product_id": vid}])[1]
        self.addCleanup(setattr, hidlist, "enumerate", self._real_enumerate)
        rows = hidlist.enumerate_many([VID, VID_B])
        self.assertEqual(seen, [VID, VID_B])
        self.assertEqual([r["product_id"] for r in rows], [VID, VID_B])
        self.assertEqual(self.interface_reads, 0)


if __name__ == "__main__":
    unittest.main()

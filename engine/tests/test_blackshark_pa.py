"""Tests for the PA-protocol cache fix, item 4 of the review in #62.

A "PA" headset (BlackShark V2 Pro 2023, Barracuda) that is switched off must cost one probe
per poll instead of one per vendor collection - and the collection that gets remembered must
be the one that actually speaks the protocol. `read_battery` cannot say which of the two
"no reading" situations it is in unless it distinguishes them: an interface that opened but
never accepted a command (which is also what a wrong collection looks like) must not be
cached, only an interface that accepted a command with the headset staying silent.

No hardware: PASession is replaced by a stub whose write/query behaviour is scripted.

Run from the repository root:

    python -m unittest discover -s tests
"""
import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import _hidstub  # noqa: E402, F401

from providers import blackshark, razer  # noqa: E402


class StubSession:
    """One collection: whether it ever accepts a command, and what the battery query answers."""

    script = {}          # path -> (accepts, answer)

    def __init__(self, path, diag):
        if path == b"unopenable":
            raise OSError("cannot open")
        self.path, self.diag = path, diag
        self.accepts, self.answer = self.script.get(path, (True, None))

    def _write(self, frame):
        return self.accepts

    def query(self, cmd_id):
        return list(self.answer) if self.answer is not None else None

    def close(self):
        pass


class ReadBatteryTest(unittest.TestCase):
    def setUp(self):
        self._saved = (blackshark.PASession, blackshark.time.sleep, blackshark.WAKE_ATTEMPTS)
        blackshark.PASession = StubSession
        blackshark.time.sleep = lambda *_: None
        blackshark.WAKE_ATTEMPTS = 1

    def tearDown(self):
        blackshark.PASession, blackshark.time.sleep, blackshark.WAKE_ATTEMPTS = self._saved

    def test_a_collection_that_never_accepts_a_command_is_nowake(self):
        StubSession.script = {b"wrong": (False, None)}
        self.assertEqual(blackshark.read_battery(b"wrong", [])[0], "nowake")

    def test_a_collection_that_accepts_and_stays_silent_is_offline(self):
        StubSession.script = {b"right": (True, None)}
        self.assertEqual(blackshark.read_battery(b"right", [])[0], "offline")

    def test_a_reading_is_ok(self):
        StubSession.script = {b"right": (True, [77])}
        res, level, _ = blackshark.read_battery(b"right", [])
        self.assertEqual((res, level), ("ok", 77))

    def test_a_path_that_cannot_be_opened_is_fail(self):
        StubSession.script = {}
        self.assertEqual(blackshark.read_battery(b"unopenable", [])[0], "fail")


def iface(path, page, usage=0x0001):
    return {"path": path, "interface_number": 3, "usage_page": page, "usage": usage,
            "product_id": 0x0555, "vendor_id": 0x1532}


class PollPaTest(unittest.TestCase):
    def setUp(self):
        self._saved = blackshark.read_battery
        self.calls = []

    def tearDown(self):
        blackshark.read_battery = self._saved

    def script(self, mapping):
        def read(path, diag):
            self.calls.append(path)
            res, level = mapping[path]
            return res, level, False
        blackshark.read_battery = read

    def test_the_collection_that_speaks_is_remembered_and_the_walk_stops(self):
        a, b = iface(b"wrong", 0xFF00), iface(b"right", 0xFF14)
        mapping = {b"wrong": ("nowake", None), b"right": ("offline", None)}
        self.script(mapping)
        p = razer.RazerProvider()
        self.assertEqual(p._poll_pa(("k",), [a, b])[0], razer.STATUS_TIMEOUT)
        self.assertEqual(self.calls, [b"wrong", b"right"])       # wrong one tried, not remembered
        self.assertEqual(p._cache[("pa", "k")].path, b"right")
        self.calls.clear()
        self.assertIsNotNone(p._poll_pa(("k",), [a, b]))
        self.assertEqual(self.calls, [b"right"])                 # one probe per poll now

    def test_a_nowake_collection_is_never_cached(self):
        self.script({b"wrong": ("nowake", None)})
        p = razer.RazerProvider()
        self.assertEqual(p._poll_pa(("k",), [iface(b"wrong", 0xFF00)])[0], razer.STATUS_TIMEOUT)
        self.assertEqual(dict(p._cache), {})                     # "no link" is still shown

    def test_a_working_collection_is_still_reached_after_a_nowake_first(self):
        # the regression the suggested one-line fix would have introduced
        a, b = iface(b"wrong", 0xFF00), iface(b"right", 0xFF14)
        self.script({b"wrong": ("nowake", None), b"right": ("offline", None)})
        p = razer.RazerProvider()
        p._poll_pa(("k",), [a, b])
        self.script({b"wrong": ("nowake", None), b"right": ("ok", 78)})
        res, level, _ = p._poll_pa(("k",), [a, b])
        self.assertEqual((res, level), (razer.STATUS_OK, 78))

    def test_blackshark_v3_and_unknown_headsets_never_fallback_to_pa_probe(self):
        from unittest.mock import patch

        pa_calls = []

        def fake_pa(*args, **kwargs):
            pa_calls.append(args)
            return (razer.STATUS_OK, 50, False)

        entries = [
            {"vendor_id": 0x1532, "product_id": 0x0A55, "interface_number": 5,
             "usage_page": 0xFF14, "usage": 1, "path": b"bsv3-xbox",
             "product_string": "Razer BlackShark V3 Pro Xbox", "serial_number": "SN1"},
            {"vendor_id": 0x1532, "product_id": 0x0A58, "interface_number": 5,
             "usage_page": 0xFF14, "usage": 1, "path": b"bsv3-xbox-std",
             "product_string": "BlackShark V3 Xbox HID", "serial_number": "SN1B"},
            {"vendor_id": 0x1532, "product_id": 0x0576, "interface_number": 3,
             "usage_page": 0xFF14, "usage": 1, "path": b"bsv3-pc",
             "product_string": "Razer BlackShark V3 Pro", "serial_number": "SN2"},
            {"vendor_id": 0x1532, "product_id": 0x05FE, "interface_number": 3,
             "usage_page": 0xFF14, "usage": 1, "path": b"bs-future",
             "product_string": "Razer BlackShark Future Headset", "serial_number": "SN3"},
        ]
        p = razer.RazerProvider()
        with patch.object(razer.hidlist, "enumerate", return_value=entries), \
             patch.object(p, "_poll_pa", side_effect=fake_pa), \
             patch.object(p, "_poll_group", return_value=(razer.STATUS_TIMEOUT, None, None, None)), \
             patch.object(razer.razer_v4, "poll_devices", return_value=[]):
            out = p.poll()
        self.assertEqual(out, [])
        self.assertEqual(pa_calls, [])


class PASessionGuardsTest(unittest.TestCase):
    def test_short_write_rejection_bounded_query_and_candidate_guards(self):
        from unittest.mock import patch
        import hid_guard

        # 1. is_candidate rejects non-dict and non-int usage_page
        self.assertFalse(blackshark.is_candidate("bad"))
        self.assertFalse(blackshark.is_candidate({"usage_page": float(0xFF00)}))
        self.assertTrue(blackshark.is_candidate({"usage_page": 0xFF00}))

        # 2. _write rejects None, -1, 0, False, short counts, and HidWriteBlockedError, and accepts padded lengths
        class _Dev:
            def __init__(self, writes_ret):
                self._ret = list(writes_ret)
                self.writes = []
                self.reads = 0

            def open_path(self, _p):
                pass

            def write(self, data):
                self.writes.append(bytes(data))
                item = self._ret.pop(0)
                if isinstance(item, Exception):
                    raise item
                return item

            def read(self, _n, _t=0):
                self.reads += 1
                return [0x00] * 64

            def close(self):
                raise OSError("close boom")

        diag = []
        dev = _Dev([None, -1, 0, False, 10, hid_guard.HidWriteBlockedError("blocked"), blackshark.REPORT_LEN - 2, blackshark.REPORT_LEN + 1])
        with patch.object(blackshark.hid, "device", return_value=dev):
            sess = blackshark.PASession(b"bs-1", diag)
            frame = blackshark.frame_remote(True)
            for _ in range(7):
                self.assertFalse(sess._write(frame))
            self.assertTrue(sess._write(frame))
            sess.close()
        self.assertTrue(any("close: close boom" in line for line in diag))

        # 3. An unsuccessful wake write and a transient read error still allow the query to finish.
        diag2 = []
        dev2 = _Dev([64, 0, 64, 64])
        reply = [0] * blackshark.REPORT_LEN
        reply[0] = blackshark.REPORT_ID
        offset = blackshark.REPLY_CMD_OFF
        reply[offset:offset + 4] = [blackshark.CMD_BATTERY, 1, 1, 77]
        with patch.object(blackshark.hid, "device", return_value=dev2), \
                patch.object(blackshark.time, "sleep"), \
                patch.object(blackshark, "_monotonic_now", return_value=0.0), \
                patch.object(dev2, "read", side_effect=[[], OSError("transient"), reply]):
            sess2 = blackshark.PASession(b"bs-2", diag2)
            self.assertEqual(sess2.query(blackshark.CMD_BATTERY), [77])
        self.assertEqual(dev2.writes, [blackshark.frame_remote(True), blackshark.frame_remote(True),
                                       blackshark.frame_query(blackshark.CMD_BATTERY), blackshark.frame_remote(False)])
        self.assertTrue(any("read: transient" in line for line in diag2))

        noisy = _Dev([64, 64, 64, 64])
        with patch.object(blackshark.hid, "device", return_value=noisy), \
                patch.object(blackshark.time, "sleep"), \
                patch.object(blackshark, "_monotonic_now", return_value=0.0), \
                patch.object(blackshark, "ATTEMPTS", 1), \
                patch.object(noisy, "read", side_effect=lambda n, t: [] if t == 5 else [0] * n) as reads:
            self.assertIsNone(blackshark.PASession(b"bs-noise", []).query(blackshark.CMD_BATTERY))
        self.assertEqual(reads.call_count, 1 + blackshark.MAX_READS)

        # 4. read_battery maps HidWriteBlockedError from open_device to "fail"
        diag3 = []
        with patch.object(blackshark.hid_guard, "open_device", side_effect=hid_guard.HidWriteBlockedError("blocked")):
            self.assertEqual(blackshark.read_battery(b"bs-3", diag3), ("fail", None, False))


if __name__ == "__main__":
    unittest.main()

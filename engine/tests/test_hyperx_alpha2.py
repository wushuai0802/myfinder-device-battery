"""Tests for providers/hyperx_alpha2.py. No hardware is needed.

The two reply frames are the real ones from issue #26's captures, matched to what
NGENUITY displayed at the time (51 % and 67 %), and the collection list is the
station's own from the reporter's diagnostics. hid.device() and
hidlist.enumerate() are replaced - the real ones ask Windows about real devices.

Run it as:

    cd tests && python -m unittest discover -v
"""
import os
import sys
import types
import unittest

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import _hidstub  # noqa: E402, F401

from providers import hyperx_alpha2 as P  # noqa: E402

# 03F0:08BE as the reporter's diagnostics lists it (Controller half)
SHAPE = [
    (0, 0xFF13, 0x0001),
    (1, 0x0001, 0x0006),
    (2, 0xFF13, 0xFF00),
    (3, 0x0001, 0x0006),
    (3, 0x000C, 0x0001),
]

# the two captured replies, verbatim (64 bytes on the wire)
REPLY_51 = bytes.fromhex("51 02 33 00 1a 00 00 0f 01 01 0a".replace(" ", "")) + bytes(53)
REPLY_67 = bytes.fromhex("51 02 43 00 1a 00 86 0f 01 01 0a".replace(" ", "")) + bytes(53)
# the frame that is NOT the battery: byte-identical at both charge levels
KEEPALIVE = bytes([0xFF, 0x01]) + bytes(62)  # `ff 01` housekeeping frame
REPLY_61 = bytes.fromhex("61 02 5a 00 01 14 00 00 01 10 00 00 80 01 09 01 00 00 00 30".replace(" ", "")) + bytes(44)


class FakeDevice:
    """Read-by-read transcript: None means "nothing pending", like the real device."""

    def __init__(self, transcript):
        self.transcript = list(transcript)
        self.written = []

    def open_path(self, path):
        self.path = path

    def write(self, data):
        self.written.append(list(data))
        return len(data)

    def read(self, length, timeout_ms):
        item = self.transcript.pop(0) if self.transcript else None
        return [] if item is None else list(item)

    def close(self):
        pass


def infos_for(shape, pid=P.PID):
    return [{"path": bytes(f"p{i}", "ascii"), "product_id": pid,
             "interface_number": i, "usage_page": pg, "usage": u}
            for i, pg, u in shape]


class ReplyParsing(unittest.TestCase):
    def test_the_two_captured_levels(self):
        self.assertEqual(P.parse_reply(REPLY_51), (51, False))
        self.assertEqual(P.parse_reply(REPLY_67), (67, True))

    def test_the_constant_frame_is_not_a_reading(self):
        self.assertIsNone(P.parse_reply(REPLY_61))

    def test_level_above_100_is_refused(self):
        bad = bytearray(REPLY_51)
        bad[P.LEVEL_INDEX] = 0xFF
        self.assertIsNone(P.parse_reply(bytes(bad)))

    def test_short_reply_is_refused(self):
        self.assertIsNone(P.parse_reply(bytes.fromhex("51 02 33")))

    def test_request_shape(self):
        req = P.make_request()
        self.assertEqual(len(req), P.REQUEST_LEN)
        self.assertEqual(req[:2], [0x50, 0x02])
        self.assertEqual(set(req[2:]), {0})


class Polling(unittest.TestCase):
    def setUp(self):
        self._deadline = P.REPLY_DEADLINE_MS
        # None = the drain finds the queue empty; then one other frame, then the reply
        self.fake = FakeDevice([None, REPLY_61, REPLY_51])
        self._hid_device, self._enumerate = P.hid.device, P.hidlist.enumerate
        P.hid.device = lambda: self.fake
        P.hidlist.enumerate = lambda vid: infos_for(SHAPE)

    def tearDown(self):
        P.hid.device, P.hidlist.enumerate = self._hid_device, self._enumerate
        P.REPLY_DEADLINE_MS = self._deadline

    def test_survives_a_flooded_queue(self):
        """NGENUITY's keepalive traffic must not hide the reply."""
        P.REPLY_DEADLINE_MS = 2000
        self.fake.transcript = [None] + [KEEPALIVE] * 20 + [REPLY_51]
        devs = P.HyperXAlpha2Provider().poll()
        self.assertEqual(len(devs), 1)
        self.assertEqual(devs[0].level, 51)

    def test_drain_is_capped_and_the_reply_still_arrives(self):
        P.REPLY_DEADLINE_MS = 2000
        self.fake.transcript = [KEEPALIVE] * 100 + [REPLY_51]  # no gap: always more traffic
        devs = P.HyperXAlpha2Provider().poll()
        self.assertEqual([d.level for d in devs], [51])

    def test_only_keepalives_ends_in_no_reading(self):
        P.REPLY_DEADLINE_MS = 150
        self.fake.transcript = [None] + [KEEPALIVE] * 5000
        prov = P.HyperXAlpha2Provider()
        self.assertEqual(prov.poll(), [])
        self.assertTrue(any("no 51 02 reply" in line for line in prov.diagnostics()))

    def test_reads_the_level_from_the_controller_collection(self):
        devs = P.HyperXAlpha2Provider().poll()
        self.assertEqual(len(devs), 1)
        d = devs[0]
        self.assertEqual((d.level, d.charging, d.name), (51, False, "HyperX Cloud Alpha 2"))
        self.assertEqual(d.key, "hyperx:08be")
        # the request went to the ff13:ff00 collection (interface 2), not the first one
        self.assertEqual(self.fake.written, [P.make_request()])

    def test_ignores_the_chat_half(self):
        P.hidlist.enumerate = lambda vid: infos_for(SHAPE, pid=0x0ABE) + [
            {"path": b"chat", "product_id": 0x0ABE, "interface_number": 5,
             "usage_page": 0xFF13, "usage": 0x0001}]
        self.assertEqual(P.HyperXAlpha2Provider().poll(), [])

    def test_missing_collection_writes_nothing(self):
        P.hidlist.enumerate = lambda vid: [d for d in infos_for(SHAPE) if d["usage"] != 0xFF00]
        self.fake.written.clear()
        self.assertEqual(P.HyperXAlpha2Provider().poll(), [])
        self.assertEqual(self.fake.written, [])

    def test_reads_after_short_write_and_guards_malformed_inventory(self):
        from unittest.mock import patch

        for bad_written in (-1, 0, False, None, 10, len(P.make_request()) - 1):
            read_after_write = [0]

            class _ShortDev(FakeDevice):
                def __init__(self):
                    super().__init__([None, REPLY_51])
                    self._wrote = False

                def write(self, data):
                    self._wrote = True
                    return bad_written

                def read(self, length, timeout_ms):
                    if self._wrote:
                        read_after_write[0] += 1
                    return super().read(length, timeout_ms)

                def close(self):
                    raise OSError("close boom")

            P.hid.device = _ShortDev
            prov = P.HyperXAlpha2Provider()
            [st] = prov.poll()
            self.assertEqual((st.level, st.charging), (51, False))
            self.assertGreater(read_after_write[0], 0)
            diag = "\n".join(prov.diagnostics())
            self.assertIn("short/failed write", diag)
            self.assertIn("close: close boom", diag)

        # Malformed inventory + None usage formatting + None enumerate + open_device error
        prov = P.HyperXAlpha2Provider()
        self.assertIsNone(prov._pick(["bad", {"usage_page": None, "usage": None}]))
        self.assertTrue(any("None:None" in line for line in prov.diagnostics()))

        P.hidlist.enumerate = lambda vid: [
            "bad",
            {"product_id": [P.PID], "usage_page": P.USAGE_PAGE, "usage": P.USAGE, "path": b"p1"},
            {"product_id": P.PID, "usage_page": P.USAGE_PAGE, "usage": P.USAGE, "path": b"bad\x00p"},
        ]
        self.assertEqual(prov.poll(), [])

        P.hidlist.enumerate = lambda vid: None
        self.assertEqual(prov.poll(), [])

        P.hidlist.enumerate = lambda vid: infos_for(SHAPE)
        with patch.object(P.hid_guard, "open_device", side_effect=OSError("guard open fail")):
            self.assertEqual(prov.poll(), [])
            self.assertTrue(any("open: guard open fail" in line for line in prov.diagnostics()))


if __name__ == "__main__":
    unittest.main()

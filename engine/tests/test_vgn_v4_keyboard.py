"""Synthetic 64-byte Output/Input tests for VGN V98Pro V4 / TIMI (vendor-bytech SDK)."""
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
from providers import vgn_v4_keyboard as V

P = V.VgnV4KeyboardProvider


def entry(pid=0x2A03, rid=4, **changes):
    info = dict(
        vendor_id=V.VID,
        product_id=pid,
        usage_page=0xFF60,
        usage=0x0061,
        interface_number=3,
        path=rf"\\?\hid#vid_391d&pid_{pid:04x}&mi_03#synthetic".encode(),
        physical_id=rf"pnp:usb\vid_391d&pid_{pid:04x}\0001",
        product_string="VGN V98Pro V4 8K 2.4G Dongle",
        input_report_length=64,
        output_report_length=64,
        input_report_sizes={str(rid): 64},
        output_report_sizes={str(rid): 64},
    )
    info.update(changes)
    return info


def reply(level=85, flags=0x00, *, rid=4, cmd=0x87, param=0x00, total=0x01, cur=0x00, data_len=2):
    body = bytearray(63)
    body[0] = cmd
    body[1] = param
    body[3] = total
    body[4] = cur
    body[5] = data_len
    body[6] = level
    body[7] = flags
    body[62] = V.calculate_crc(rid, bytes(body))
    return bytes((rid,)) + bytes(body)


class FakeHid:
    def __init__(self, replies=(), write_result=None, fail=None, drain=()):
        self.replies = list(replies)
        self.drain = list(drain)
        self.write_result, self.fail = write_result, fail
        self.opened, self.writes, self.reads, self.drains, self.closed = [], [], [], [], []
        self.now = 0.0

    def device(self):
        bus = self

        class Handle:
            def open_path(self, path):
                self.path = path
                bus.opened.append(path)
                if bus.fail == "open":
                    raise OSError("open-fail")

            def write(self, packet):
                bus.writes.append((self.path, bytes(packet)))
                if bus.fail == "write":
                    raise OSError("write-fail")
                return len(packet) if bus.write_result is None else bus.write_result

            def read(self, length, timeout):
                if timeout == 0:
                    bus.drains.append(length)
                    return bus.drain.pop(0) if bus.drain else b""
                bus.reads.append((length, timeout))
                if bus.fail == "read":
                    raise OSError("read-fail")
                bus.now += 0.01
                return bus.replies.pop(0) if bus.replies else b""

            def send_feature_report(self, *args):
                raise AssertionError("feature write forbidden")

            def get_feature_report(self, *args):
                raise AssertionError("feature read forbidden")

            def close(self):
                bus.closed.append(self.path)

        return Handle()


def fixture(replies=(), inventory=None, **kwargs):
    inv = [entry()] if inventory is None else inventory

    class Ctx:
        def __enter__(self):
            self.bus = FakeHid(replies, **kwargs)
            self.patches = [
                patch.object(V, "hid", self.bus),
                patch.object(V.hidlist, "enumerate", return_value=inv),
                patch.object(V, "time", SimpleNamespace(monotonic=lambda: self.bus.now)),
            ]
            for item in self.patches:
                item.start()
            return self.bus

        def __exit__(self, *exc):
            for item in reversed(self.patches):
                item.stop()
            return False

    return Ctx()


class VgnV4KeyboardTests(unittest.TestCase):
    def test_request_frame_matches_vendor_bytech_64b_crc_protocol(self):
        # Independent check: rid=4, cmd=0x87, total=1 -> sum = 4 + 135 + 1 = 140 -> crc = 255 - 140 = 0x73.
        req = V.make_request(4)
        self.assertEqual(len(req), 64)
        self.assertEqual(list(req[:8]), [0x04, 0x87, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00])
        self.assertEqual(set(req[8:63]), {0})
        self.assertEqual(req[63], 0x73)
        self.assertEqual((sum(req) & 0xFF), 0xFF)

        # Also verify wrap-around report ID (rid=0x80 -> sum=0x80+0x88=0x108 -> %256=8 -> crc=247=0xF7).
        req_high = V.make_request(0x80)
        self.assertEqual(req_high[0], 0x80)
        self.assertEqual(req_high[63], 0xF7)
        with self.assertRaises(ValueError):
            V.make_request(0)

    def test_supported_pids_and_valid_reply_produce_reading_and_skip_bubble_events(self):
        for pid, name in V.PIDS.items():
            for physical in (
                rf"pnp:usb\vid_391d&pid_{pid:04x}\0001",
                rf"pnp:usb\vid_391d&pid_{pid:04x}&rev_0100\0001",
                rf"pnp:usb\vid_391d&pid_{pid:04x}&mi_03\0001",
            ):
                bubble = reply(level=99, rid=7, cmd=0xFE)
                valid = reply(level=72, flags=0x10, rid=7)
                with self.subTest(pid=pid, physical=physical), fixture(
                        [bubble, valid], [entry(pid, rid=7, physical_id=physical)]) as bus:
                    status, = P().poll()
                self.assertEqual((status.name, status.level, status.charging, status.kind, status.online),
                                 (name, 72, True, "keyboard", True))
                self.assertFalse(status.charging_known)
                self.assertTrue(status.connection_known)
                self.assertEqual(status.verification_level, "C")
                self.assertEqual(len(bus.writes), 1)
                self.assertEqual(bus.writes[0][1], V.make_request(7))
                self.assertEqual([length for length, _ in bus.reads], [64, 64])
                self.assertEqual(bus.opened, bus.closed)

    def test_inbound_checksum_not_strictly_required_matches_sdk_isValidResponse(self):
        # vendor-bytech SDK isValidResponse checks cmd/param/total/cur without verifying inbound CRC.
        raw = bytearray(reply(level=64, flags=0x00, rid=4))
        raw[63] ^= 0xFF
        self.assertEqual(V.parse_reply(bytes(raw), 4), (64, False))

    def test_stale_queued_replies_drained_before_query_write(self):
        stale = [reply(level=12, rid=4), reply(level=99, rid=4, cmd=0xFE)]
        with fixture([reply(level=81, rid=4)], drain=stale) as bus:
            status, = P().poll()
        self.assertEqual(status.level, 81)
        self.assertEqual(bus.drains, [64, 64, 64])
        self.assertEqual(len(bus.writes), 1)
        self.assertEqual(len(bus.reads), 1)

    def test_invalid_replies_bubbles_and_echo_rejected(self):
        for bad in (
            b"",
            bytes(64),
            V.make_request(4),
            reply(level=0),
            reply(level=101),
            reply(level=80, rid=5),  # wrong report ID
            reply(level=80, cmd=0xFE),  # bubble event
            reply(level=80, cmd=0x98),  # bubble event
            reply(level=80, cmd=0x94),  # bubble event
            reply(level=80, cmd=0x83),  # unrelated command
            reply(level=80, param=0x01),
            reply(level=80, total=0x02),
            reply(level=80, cur=0x01),
            reply(level=80, data_len=1),
            reply(level=80, data_len=57),
            reply(level=80)[:63],
        ):
            with self.subTest(bad=bad[:10]), fixture([bad]) as bus:
                self.assertEqual(P().poll(), [])
                self.assertEqual(len(bus.writes), 1)
                self.assertEqual(bus.opened, bus.closed)

    def test_unproven_descriptors_zero_rid_and_wrong_collections_never_open(self):
        for bad_inv in (
            [entry(product_id=0x2A01)],  # vgn_beiying, not v4
            [entry(usage_page=0xFF00, usage=0x0001)],
            [entry(rid=0)],  # unnumbered report ID 0 rejected by vendor-bytech Ot()
            [entry(input_report_length=65, output_report_length=65,
                   input_report_sizes={"4": 65}, output_report_sizes={"4": 65})],
            [entry(input_report_sizes=None)],
            [entry(output_report_sizes=None)],
            [entry(output_report_sizes={"4": 64, "5": 64})],  # ambiguous multiple output report IDs
            [entry(input_report_sizes={"5": 64}, output_report_sizes={"4": 64})],  # mismatched IDs
            [entry(physical_id="collection:unknown")],
            [entry(physical_id=r"pnp:usb\vid_391d&pid_2a04\0001")],  # mismatched PID parent
            [entry(), entry(path=b"dup")],
        ):
            with self.subTest(bad=bad_inv[0]), fixture([reply(80)], bad_inv) as bus:
                self.assertEqual(P().poll(), [])
                self.assertEqual(bus.opened, [])
                self.assertEqual(bus.writes, [])

    def test_io_and_short_write_failures_never_retry(self):
        with fixture([reply(80)], write_result=63) as bus:
            self.assertEqual(P().poll(), [])
        self.assertEqual(len(bus.writes), 1)
        self.assertEqual(bus.reads, [])
        self.assertEqual(bus.opened, bus.closed)

        for fail in ("open", "write", "read"):
            with self.subTest(fail=fail), fixture([reply(80)], fail=fail) as bus:
                self.assertEqual(P().poll(), [])
                self.assertEqual(bus.opened, bus.closed)


if __name__ == "__main__":
    unittest.main()

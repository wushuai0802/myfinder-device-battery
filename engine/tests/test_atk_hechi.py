"""Synthetic HID fixtures for ATK HECHI mouse receivers (373B:1196 / 1148)."""
from contextlib import contextmanager
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
from providers import atk_hechi as H


def entry(pid=0x1196, physical=r"pnp:usb\vid_373b&pid_1196\6&1234&0&1", **changes):
    info = {
        "vendor_id": 0x373B,
        "product_id": pid,
        "product_string": "Wireless mouse dongle 8k",
        "usage_page": 0xFFA0,
        "usage": 0x0002,
        "input_report_length": 64,
        "output_report_length": 64,
        "input_report_sizes": {"11": 64},
        "output_report_sizes": {"11": 64},
        "path": f"hechi-{pid:04x}".encode(),
        "physical_id": physical,
    }
    info.update(changes)
    return info


def hechi_reply(level=78, charge=0, full=0, connected=1, report_id=0x0B, cmd=0x13, size=64):
    frame = bytearray(size)
    frame[0] = report_id
    frame[1] = cmd
    frame[2] = 0x18  # length
    frame[3] = 0x00  # resultCode
    # baseOffset = 3 in payload -> frame[1 + 3 + offset] = frame[4 + offset]
    frame[4 + 13] = charge      # payload[16] / raw[17]
    frame[4 + 14] = level       # payload[17] / raw[18]
    frame[4 + 15] = full        # payload[18] / raw[19]
    frame[4 + 16] = connected   # payload[19] / raw[20]
    return bytes(frame)


class FakeHid:
    def __init__(self, frames=(), write_result=None, read_ms=10):
        self.frames = list(frames)
        self.write_result = write_result
        self.read_ms = read_ms
        self.now = 0.0
        self.opened, self.closed, self.writes, self.reads = [], [], [], []

    def device(self):
        bus = self

        class Handle:
            def open_path(self, path):
                self.path = path
                bus.opened.append(path)

            def write(self, data):
                bus.writes.append((self.path, bytes(data)))
                return len(data) if bus.write_result is None else bus.write_result

            def read(self, size, timeout):
                bus.reads.append((self.path, size, timeout))
                bus.now += (min(bus.read_ms, timeout) if bus.frames else timeout) / 1000
                value = bus.frames.pop(0) if bus.frames else b""
                if isinstance(value, Exception):
                    raise value
                return value

            def close(self):
                bus.closed.append(self.path)

        return Handle()


@contextmanager
def fixture(frames=(), inventory=None, **kwargs):
    bus = FakeHid(frames, **kwargs)
    infos = [entry()] if inventory is None else inventory
    with patch.object(H.hid, "device", bus.device), \
            patch.object(H.hidlist, "enumerate", return_value=infos), \
            patch.object(H, "time", SimpleNamespace(monotonic=lambda: bus.now)):
        yield bus


class AtkHechiTests(unittest.TestCase):
    def test_reads_valid_discharging_and_charging_replies_for_8k_and_1k(self):
        for pid, expected_name, level, charge in (
            (0x1196, "ATK A9 PRO MAX 8K", 86, 0),
            (0x1148, "ATK HECHI 1K Mouse", 100, 1),
        ):
            physical = rf"pnp:usb\vid_373b&pid_{pid:04x}&rev_0100\7&abcd&0&2"
            info = entry(pid=pid, physical=physical,
                         input_report_length=64,
                         input_report_sizes={"11": 64, "12": 64},
                         output_report_sizes={"11": 64})
            with self.subTest(pid=hex(pid)), fixture([b"\x0c" + bytes(63), hechi_reply(level=level, charge=charge)], [info]) as bus:
                provider = H.AtkHechiProvider()
                statuses = provider.poll()
            self.assertEqual(len(statuses), 1)
            status = statuses[0]
            self.assertEqual(status.name, expected_name)
            self.assertEqual(status.level, level)
            self.assertEqual(status.charging, bool(charge))
            self.assertTrue(status.online)
            self.assertTrue(status.connection_known)
            self.assertTrue(status.charging_known)
            self.assertEqual(status.kind, "mouse")
            self.assertEqual(status.verification_level, "C")
            self.assertEqual(bus.writes, [(info["path"], H.REQUEST)])
            self.assertEqual(bus.closed, bus.opened)

    def test_offline_mouse_stops_immediately_without_emitting_status(self):
        with fixture([hechi_reply(level=0, charge=0, connected=0), hechi_reply(level=90, connected=1)]) as bus:
            provider = H.AtkHechiProvider()
            self.assertEqual(provider.poll(), [])
        self.assertEqual(len(bus.reads), 1)
        self.assertIn("ATK HECHI mouse offline or asleep", provider.diagnostics())

    def test_malformed_zero_connected_frame_does_not_abort_valid_reply(self):
        malformed = hechi_reply(level=255, charge=9, connected=0)
        with fixture([malformed, hechi_reply(level=73, charge=0, connected=1)]) as bus:
            statuses = H.AtkHechiProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 73)
        self.assertEqual(len(bus.reads), 2)

    def test_rejects_request_echo_and_invalid_fields(self):
        bad_frames = [
            H.REQUEST,
            hechi_reply(level=0, connected=1),
            hechi_reply(level=101, connected=1),
            hechi_reply(level=50, charge=2, connected=1),
            hechi_reply(level=50, full=2, connected=1),
            hechi_reply(level=50, connected=2),
            hechi_reply(level=50, report_id=0x0A),
            hechi_reply(level=50, cmd=0x14),
            bytes(63),
        ]
        for frame in bad_frames:
            with self.subTest(frame=frame[:24]):
                self.assertIsNone(H.parse_reply(frame))

    def test_unproven_reports_unresolved_parent_or_duplicate_collection_never_open(self):
        bad_inventories = [
            [entry(input_report_sizes=None)],
            [entry(output_report_sizes={"11": 65})],
            [entry(input_report_sizes={"12": 64})],
            [entry(physical="collection:fallback")],
            [entry(physical=r"pnp:usb\vid_373b&pid_1148\wrong-pid")],
            [entry(usage_page=0xFF02, usage=0x0002)],
            [entry(path=b"a"), entry(path=b"b")],
        ]
        for inv in bad_inventories:
            with self.subTest(inv=inv), fixture([hechi_reply()], inv) as bus:
                provider = H.AtkHechiProvider()
                self.assertEqual(provider.poll(), [])
                self.assertEqual(bus.opened, [])
                self.assertEqual(bus.writes, [])

    def test_short_write_never_retries_and_io_error_does_not_leak(self):
        with fixture([hechi_reply()], write_result=10) as bus:
            provider = H.AtkHechiProvider()
            self.assertEqual(provider.poll(), [])
            self.assertEqual(len(bus.writes), 1)
            self.assertEqual(bus.reads, [])
            self.assertEqual(bus.closed, bus.opened)

        with fixture([OSError("secret_hid_path")]) as bus:
            provider = H.AtkHechiProvider()
            self.assertEqual(provider.poll(), [])
            self.assertNotIn("secret_hid_path", " ".join(provider.diagnostics()))
            self.assertEqual(bus.closed, bus.opened)

    def test_rejects_non_dict_entries_control_chars_float_sizes_and_value_errors(self):
        self.assertFalse(H.matches_collection(None))
        self.assertFalse(H.matches_collection("bad"))
        self.assertFalse(H.reports_proven(None))
        self.assertFalse(H.reports_proven(entry(input_report_sizes={"11": 64.0})))
        self.assertFalse(H.reports_proven(entry(output_report_sizes={"11": 64.0})))
        self.assertFalse(H._valid_parent("pnp:usb\\vid_373b&pid_1196\\abc\x00def", 0x1196))
        self.assertFalse(H._valid_parent("pnp:usb\\vid_373b&pid_1196\\abc", True))

        with fixture([hechi_reply(level=81, charge=0)], [None, "junk", entry()]) as bus:
            statuses = H.AtkHechiProvider().poll()
        self.assertEqual([s.level for s in statuses], [81])

        with fixture([ValueError("bad_read_value")]) as bus:
            provider = H.AtkHechiProvider()
            self.assertEqual(provider.poll(), [])
            self.assertNotIn("bad_read_value", " ".join(provider.diagnostics()))
            self.assertEqual(bus.closed, bus.opened)

        provider = H.AtkHechiProvider()
        self.assertIsNone(provider._read(b"p", True))


if __name__ == "__main__":
    unittest.main()

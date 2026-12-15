"""Synthetic HID fixtures for ATK HFD 2.4G keyboards (373B:111F / 114E)."""
from contextlib import contextmanager
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
from providers import atk_hfd_keyboard as K


def entry(pid=0x111F, physical=r"pnp:usb\vid_373b&pid_111f\6&5678&0&3", **changes):
    info = {
        "vendor_id": 0x373B,
        "product_id": pid,
        "product_string": "ATK A87Pro",
        "usage_page": 0xFF60,
        "usage": 0x0061,
        "input_report_length": 33,
        "output_report_length": 33,
        "input_report_sizes": {"0": 33},
        "output_report_sizes": {"0": 33},
        "path": f"hfd-{pid:04x}".encode(),
        "physical_id": physical,
    }
    info.update(changes)
    return info


def hfd_reply(level=72, charge=0, cmd=0x02, custom=0x96, subcmd=0x24, size=32):
    frame = bytearray(size)
    frame[0] = cmd
    frame[1] = custom
    frame[2] = subcmd
    frame[3] = level
    frame[4] = charge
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
    with patch.object(K.hid, "device", bus.device), \
            patch.object(K.hidlist, "enumerate", return_value=infos), \
            patch.object(K, "time", SimpleNamespace(monotonic=lambda: bus.now)):
        yield bus


class AtkHfdKeyboardTests(unittest.TestCase):
    def test_discharging_returns_exact_percentage_for_a87pro_and_a98(self):
        for pid, expected_name, level in (
            (0x111F, "ATK A87 PRO", 64),
            (0x114E, "ATK A98", 100),
        ):
            physical = rf"pnp:usb\vid_373b&pid_{pid:04x}&rev_0201\7&9999&0&4"
            sibling = entry(pid=pid, physical=physical, usage_page=0xFF59, usage=0x0061, path=b"ff59")
            target = entry(pid=pid, physical=physical)
            with self.subTest(pid=hex(pid)), fixture([bytes(32), hfd_reply(level=level, charge=0)], [sibling, target]) as bus:
                statuses = K.AtkHfdKeyboardProvider().poll()
            self.assertEqual(len(statuses), 1)
            status = statuses[0]
            self.assertEqual(status.name, expected_name)
            self.assertEqual(status.level, level)
            self.assertFalse(status.charging)
            self.assertFalse(status.level_unavailable)
            self.assertTrue(status.connection_known)
            self.assertTrue(status.charging_known)
            self.assertEqual(status.kind, "keyboard")
            self.assertEqual(status.verification_level, "C")
            self.assertEqual(bus.opened, [target["path"]])
            self.assertEqual(bus.writes, [(target["path"], K.REQUEST)])
            self.assertEqual(bus.reads[0][1], 32)
            self.assertEqual(bus.closed, bus.opened)

    def test_charging_hides_percentage_per_official_driver(self):
        with fixture([K.REQUEST[1:], hfd_reply(level=0, charge=0), hfd_reply(level=85, charge=1)]) as bus:
            statuses = K.AtkHfdKeyboardProvider().poll()
        self.assertEqual(len(statuses), 1)
        status = statuses[0]
        self.assertIsNone(status.level)
        self.assertTrue(status.charging)
        self.assertTrue(status.charging_known)
        self.assertTrue(status.level_unavailable)
        self.assertEqual(len(bus.reads), 3)
        self.assertEqual(bus.closed, bus.opened)

    def test_rejects_request_echo_and_invalid_replies(self):
        bad_frames = [
            K.REQUEST[1:],
            hfd_reply(level=0, charge=0),
            hfd_reply(level=101, charge=0),
            hfd_reply(level=50, charge=2),
            hfd_reply(level=50, cmd=0x03),
            hfd_reply(level=50, custom=0x95),
            hfd_reply(level=50, subcmd=0x25),
            bytes(33),
        ]
        for frame in bad_frames:
            with self.subTest(frame=frame[:8]):
                self.assertIsNone(K.parse_reply(frame))

    def test_never_opens_ff59_unproven_sizes_unresolved_parent_or_duplicates(self):
        bad_inventories = [
            [entry(usage_page=0xFF59, usage=0x0061)],
            [entry(input_report_length=65, input_report_sizes={"0": 65})],
            [entry(output_report_sizes={"0": 32})],
            [entry(input_report_sizes={"1": 33})],
            [entry(physical="collection:fallback")],
            [entry(physical=r"pnp:usb\vid_373b&pid_114e\mismatch")],
            [entry(path=b"a"), entry(path=b"b")],
        ]
        for inv in bad_inventories:
            with self.subTest(inv=inv), fixture([hfd_reply()], inv) as bus:
                self.assertEqual(K.AtkHfdKeyboardProvider().poll(), [])
                self.assertEqual(bus.opened, [])
                self.assertEqual(bus.writes, [])

    def test_short_write_never_retries_and_io_error_does_not_leak(self):
        with fixture([hfd_reply()], write_result=4) as bus:
            provider = K.AtkHfdKeyboardProvider()
            self.assertEqual(provider.poll(), [])
            self.assertEqual(len(bus.writes), 1)
            self.assertEqual(bus.reads, [])
            self.assertEqual(bus.closed, bus.opened)

        with fixture([OSError("private_path_token")]) as bus:
            provider = K.AtkHfdKeyboardProvider()
            self.assertEqual(provider.poll(), [])
            self.assertNotIn("private_path_token", " ".join(provider.diagnostics()))
            self.assertEqual(bus.closed, bus.opened)

    def test_guards_non_dict_float_sizes_malformed_list_frame_and_grace_eviction(self):
        self.assertFalse(K.matches_collection(None))
        self.assertFalse(K.reports_proven(None))
        self.assertFalse(K.reports_proven(entry(input_report_sizes={"0": 33.0})))
        self.assertFalse(K.reports_proven(entry(output_report_length=33.0)))
        self.assertFalse(K._valid_parent("pnp:usb\\vid_373b&pid_111f\\abc\x00def", 0x111F))
        self.assertFalse(K._valid_parent("pnp:usb\\vid_373b&pid_111f\\abc", True))

        # Out-of-range int in list frame must not raise ValueError from bytes(raw)
        corrupt_list = [0x02, 0x96, 0x24, 300, 0] + [0] * 27
        with fixture([corrupt_list, hfd_reply(level=66, charge=0)], [None, "junk", entry()]) as bus:
            statuses = K.AtkHfdKeyboardProvider().poll()
        self.assertEqual([s.level for s in statuses], [66])

        # ValueError during HID read is caught cleanly
        with fixture([ValueError("bad_value_secret")]) as bus:
            provider = K.AtkHfdKeyboardProvider()
            self.assertEqual(provider.poll(), [])
            self.assertNotIn("bad_value_secret", " ".join(provider.diagnostics()))
            self.assertEqual(bus.closed, bus.opened)

        # Transient miss grace evicts cached status once misses exceed TRANSIENT_MISS_GRACE
        provider = K.AtkHfdKeyboardProvider()
        with fixture([hfd_reply(level=58, charge=0)]):
            self.assertEqual([s.level for s in provider.poll()], [58])
        for _ in range(K.TRANSIENT_MISS_GRACE):
            with fixture([]):
                self.assertEqual([s.level for s in provider.poll()], [58])
        with fixture([]):
            self.assertEqual(provider.poll(), [])
        self.assertEqual(provider._last, {})


if __name__ == "__main__":
    unittest.main()

"""Synthetic HID fixtures for iKF LinkCodec headsets (38B1:3419 / 3412 / 341A / 3418)."""
from contextlib import contextmanager
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
from providers import ikf_headset as I


def entry(pid=0x3419, physical=r"pnp:usb\vid_38b1&pid_3419&mi_04\6&ikf&0&1", **changes):
    info = {
        "vendor_id": 0x38B1,
        "product_id": pid,
        "product_string": "iKF-V11 Pro 2.0",
        "usage_page": 0xFF00,
        "usage": 0x0001,
        "input_report_length": 64,
        "output_report_length": 64,
        "input_report_sizes": {"3": 64},
        "output_report_sizes": {"2": 64},
        "path": f"ikf-{pid:04x}".encode(),
        "physical_id": physical,
    }
    info.update(changes)
    return info


def ikf_battery_reply(left=85, right=0, case=0, charging=0, via_read_prop=True, report_id=0x03):
    if via_read_prop:
        app_body = bytes((0xFA, 0x0C, left, right, case, charging))
    else:
        app_body = bytes((0x0C, left, right, case, charging))
    app_frame = bytes((0xFF, 0x00, len(app_body))) + app_body + bytes((0xAA,))
    transport = bytes((0x55, 0x80, 0x00, len(app_frame) & 0xFF, (len(app_frame) >> 8) & 0xFF)) + app_frame
    transport = transport.ljust(63, b"\x00")
    return bytes((report_id,)) + transport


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
    with patch.object(I.hid, "device", bus.device), \
            patch.object(I.hidlist, "enumerate", return_value=infos), \
            patch.object(I, "time", SimpleNamespace(monotonic=lambda: bus.now)):
        yield bus


class IkfHeadsetTests(unittest.TestCase):
    def test_parses_linkcodec_read_prop_and_direct_battery_replies(self):
        for reply, expected in (
            (ikf_battery_reply(left=85, right=0, via_read_prop=True), 85),
            (ikf_battery_reply(left=0, right=62, via_read_prop=False), 62),
        ):
            sibling = entry(usage_page=0xFF02, usage=0x0002, path=b"ff02")
            target = entry()
            with self.subTest(expected=expected), fixture([bytes(64), reply], [sibling, target]) as bus:
                statuses = I.IkfHeadsetProvider().poll()
            self.assertEqual(len(statuses), 1)
            st = statuses[0]
            self.assertEqual(st.name, "iKF-V11 Pro 2.0")
            self.assertEqual(st.level, expected)
            self.assertEqual(st.kind, "headset")
            self.assertFalse(st.charging_known)
            self.assertEqual(bus.opened, [target["path"]])
            self.assertEqual(bus.writes, [(target["path"], I.REQUEST)])
            self.assertEqual(bus.closed, bus.opened)

    def test_rejects_echo_zero_and_invalid_frames(self):
        for frame in (
            I.REQUEST,
            bytes((0x03,)) + I.REQUEST[1:],
            ikf_battery_reply(left=0, right=0),
            ikf_battery_reply(left=101, right=0),
            bytes(64),
        ):
            with self.subTest(frame=frame[:16]):
                self.assertIsNone(I.parse_reply(frame))

    def test_unproven_reports_unresolved_parent_or_ff02_never_open(self):
        bad_inventories = [
            [entry(usage_page=0xFF02, usage=0x0002)],
            [entry(input_report_sizes=None)],
            [entry(output_report_sizes={"2": 32})],
            [entry(input_report_sizes={"4": 64})],
            [entry(physical="collection:fallback")],
            [entry(path=b"a"), entry(path=b"b")],
        ]
        for inv in bad_inventories:
            with self.subTest(inv=inv), fixture([ikf_battery_reply()], inv) as bus:
                self.assertEqual(I.IkfHeadsetProvider().poll(), [])
                self.assertEqual(bus.opened, [])
                self.assertEqual(bus.writes, [])

    def test_ikf_v11_turbo_341a_reads_ff00_and_skips_ff02(self):
        phys = r"pnp:usb\vid_38b1&pid_341a&mi_03\6&ikf_turbo&0&1"
        sibling_ff02 = entry(pid=0x341A, product_string="iKF-V11 Turbo", usage_page=0xFF02, usage=0x0002, path=b"ikf-341a-ff02", physical=phys)
        target_ff00 = entry(pid=0x341A, product_string="iKF-V11 Turbo", path=b"ikf-341a-ff00", physical=phys)
        with fixture([ikf_battery_reply(left=73, right=0)], [sibling_ff02, target_ff00]) as bus:
            statuses = I.IkfHeadsetProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].verification_level), ("iKF-V11 Turbo", 73, "C"))
        self.assertEqual(bus.opened, [b"ikf-341a-ff00"])
        self.assertEqual(bus.writes, [(b"ikf-341a-ff00", I.REQUEST)])

    def test_ikf_yingci_pro_3418_parses_official_hub_captured_replies(self):
        # Official iKF Hub 1.4.21, HidLog-2027-01-02.txt, 38B1:3418 "iKF-影刺 Pro"
        # (FF00:0001 Report 0x03, attribute 0x0C direct reply: level, 00, 00).
        for frame_hex, expected in (
            ("035580000800ff2c040c640000aa", 100),   # 00:17:27.684
            ("035580000800ff30040c5a0000aa", 90),    # 03:21:02.011
        ):
            with self.subTest(expected=expected):
                frame = bytes.fromhex(frame_hex).ljust(64, b"\x00")
                self.assertEqual(I.parse_reply(frame), expected)

    def test_ikf_yingci_pro_3418_reads_ff00_and_skips_ff02(self):
        phys = r"pnp:usb\vid_38b1&pid_3418&mi_04\4150354c30393601"
        sibling_ff02 = entry(pid=0x3418, product_string="iKF-影刺 Pro", usage_page=0xFF02, usage=0x0002, path=b"ikf-3418-ff02", physical=phys)
        target_ff00 = entry(pid=0x3418, product_string="iKF-影刺 Pro", path=b"ikf-3418-ff00", physical=phys)
        with fixture([ikf_battery_reply(left=90, right=0, via_read_prop=False)], [sibling_ff02, target_ff00]) as bus:
            statuses = I.IkfHeadsetProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].kind, statuses[0].verification_level), ("iKF-影刺 Pro", 90, "headset", "C"))
        self.assertFalse(statuses[0].charging_known)
        self.assertEqual(bus.opened, [b"ikf-3418-ff00"])
        self.assertEqual(bus.writes, [(b"ikf-3418-ff00", I.REQUEST)])


if __name__ == "__main__":
    unittest.main()

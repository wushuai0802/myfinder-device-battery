"""Synthetic receive-only HID fixtures for Sony DualSense / DualShock 4 gamepads."""
from contextlib import contextmanager
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch
import zlib

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
from providers import sony_gamepad as S


def _with_bt_crc(body_74: bytearray) -> bytes:
    assert len(body_74) == 74
    crc = zlib.crc32(bytes((S.PS_INPUT_CRC32_SEED,)) + bytes(body_74)) & 0xFFFFFFFF
    return bytes(body_74) + crc.to_bytes(4, "little")


def ds_usb_frame(cap=7, state=0) -> bytes:
    buf = bytearray(64)
    buf[0] = 0x01
    buf[53] = ((state & 0x0F) << 4) | (cap & 0x0F)
    return bytes(buf)


def ds_bt_frame(cap=5, state=1, bad_crc=False) -> bytes:
    buf = bytearray(74)
    buf[0] = 0x31
    buf[54] = ((state & 0x0F) << 4) | (cap & 0x0F)
    frame = _with_bt_crc(buf)
    if bad_crc:
        frame = frame[:-1] + bytes((frame[-1] ^ 0xFF,))
    return frame


def ds4_usb_frame(cap=8, cable=False) -> bytes:
    buf = bytearray(64)
    buf[0] = 0x01
    buf[30] = (0x10 if cable else 0x00) | (cap & 0x0F)
    return bytes(buf)


def ds4_bt_frame(cap=4, cable=False, bad_crc=False) -> bytes:
    buf = bytearray(74)
    buf[0] = 0x11
    buf[32] = (0x10 if cable else 0x00) | (cap & 0x0F)
    frame = _with_bt_crc(buf)
    if bad_crc:
        frame = frame[:-1] + bytes((frame[-1] ^ 0x01,))
    return frame


def entry(pid=0x0CE6, transport="usb", **changes):
    if transport == "usb":
        physical = rf"pnp:usb\vid_054c&pid_{pid:04x}\6&sony&0&1"
        sizes = {"1": 64}
        inp = 64
        path = f"usb-{pid:04x}".encode()
    else:
        physical = r"pnp:bthenum\{00001124-0000-1000-8000-00805f9b34fb}\8&sony&0&1"
        rid = "49" if pid in S.DUALSENSE_PIDS else "17"
        sizes = {"1": 10, rid: 78}
        inp = 78
        path = f"bt-{pid:04x}".encode()
    info = {
        "vendor_id": 0x054C,
        "product_id": pid,
        "usage_page": 0x0001,
        "usage": 0x0005,
        "input_report_length": inp,
        "input_report_sizes": sizes,
        "path": path,
        "physical_id": physical,
    }
    info.update(changes)
    return info


class FakeReadOnlyHid:
    """Exposes ONLY open_path/read/close; any accidental write/feature call raises AttributeError."""

    def __init__(self, frames=(), read_ms=5):
        self.frames = list(frames)
        self.read_ms = read_ms
        self.now = 0.0
        self.opened, self.closed, self.reads = [], [], []

    def device(self):
        bus = self

        class Handle:
            def open_path(self, path):
                self.path = path
                bus.opened.append(path)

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
    bus = FakeReadOnlyHid(frames, **kwargs)
    infos = [entry()] if inventory is None else inventory
    with patch.object(S.hid, "device", bus.device), \
            patch.object(S.hidlist, "enumerate", return_value=infos), \
            patch.object(S, "time", SimpleNamespace(monotonic=lambda: bus.now)):
        yield bus


class SonyGamepadTests(unittest.TestCase):
    def test_dualsense_usb_and_bt_parsing_with_zero_writes(self):
        cases = (
            (0x0CE6, "usb", ds_usb_frame(cap=7, state=0), "Sony DualSense", 75, False, ""),
            (0x0DF2, "usb", ds_usb_frame(cap=10, state=1), "Sony DualSense Edge", 100, True, ""),
            (0x0CE6, "usb", ds_usb_frame(cap=0, state=2), "Sony DualSense", 100, False, ""),
            (0x0CE6, "bluetooth", ds_bt_frame(cap=5, state=1), "Sony DualSense", 55, True, "bluetooth"),
            (0x0DF2, "bluetooth", ds_bt_frame(cap=0, state=0), "Sony DualSense Edge", 5, False, "bluetooth"),
        )
        for pid, transport, frame, name, level, charging, via in cases:
            with self.subTest(pid=hex(pid), transport=transport), \
                    fixture([b"\x01" + bytes(9), frame], [entry(pid, transport)]) as bus:
                statuses = S.SonyGamepadProvider().poll()
            self.assertEqual(len(statuses), 1)
            st = statuses[0]
            self.assertEqual((st.name, st.level, st.charging, st.kind, st.via),
                             (name, level, charging, "gamepad", via))
            self.assertTrue(st.charging_known)
            self.assertTrue(st.connection_known)
            self.assertEqual(st.verification_level, "C")
            self.assertEqual(bus.closed, bus.opened)

    def test_dualshock4_usb_and_bt_parsing(self):
        cases = (
            (0x05C4, "usb", ds4_usb_frame(cap=8, cable=False), 85, False, ""),
            (0x09CC, "usb", ds4_usb_frame(cap=10, cable=True), 100, True, ""),
            (0x09CC, "usb", ds4_usb_frame(cap=11, cable=True), 100, False, ""),
            (0x09CC, "bluetooth", ds4_bt_frame(cap=4, cable=False), 45, False, "bluetooth"),
            (0x05C4, "bluetooth", ds4_bt_frame(cap=10, cable=False), 100, False, "bluetooth"),
        )
        for pid, transport, frame, level, charging, via in cases:
            with self.subTest(pid=hex(pid), transport=transport), \
                    fixture([frame], [entry(pid, transport)]) as bus:
                statuses = S.SonyGamepadProvider().poll()
            self.assertEqual(len(statuses), 1)
            self.assertEqual((statuses[0].level, statuses[0].charging, statuses[0].via),
                             (level, charging, via))
            self.assertEqual(bus.closed, bus.opened)

    def test_rejects_bad_crc_error_states_and_minimal_bt_report(self):
        self.assertIsNone(S.parse_report(0x0CE6, "bluetooth", ds_bt_frame(cap=5, state=0, bad_crc=True)))
        self.assertIsNone(S.parse_report(0x09CC, "bluetooth", ds4_bt_frame(cap=5, cable=False, bad_crc=True)))
        self.assertIsNone(S.parse_report(0x0CE6, "usb", ds_usb_frame(cap=5, state=0xA)))
        self.assertIsNone(S.parse_report(0x0CE6, "usb", ds_usb_frame(cap=5, state=0xF)))
        self.assertIsNone(S.parse_report(0x0CE6, "usb", ds_usb_frame(cap=11, state=0)))
        self.assertIsNone(S.parse_report(0x09CC, "usb", ds4_usb_frame(cap=11, cable=False)))
        self.assertIsNone(S.parse_report(0x09CC, "usb", ds4_usb_frame(cap=14, cable=True)))
        self.assertIsNone(S.parse_report(0x0CE6, "bluetooth", b"\x01" + bytes(9)))

    def test_accepts_windows_zero_padded_bt_report_and_composite_usb_parent(self):
        # Windows ReadFile pads numbered BT reports up to InputReportByteLength (e.g. 547B on DS4).
        padded_ds4 = ds4_bt_frame(cap=6, cable=False) + bytes(547 - 78)
        self.assertEqual(S.parse_report(0x09CC, "bluetooth", padded_ds4), (65, False))
        dirty_pad = ds4_bt_frame(cap=6, cable=False) + b"\x01" + bytes(547 - 79)
        self.assertIsNone(S.parse_report(0x09CC, "bluetooth", dirty_pad))

        comp = entry(0x0CE6, "usb", physical_id=r"pnp:usb\vid_054c&pid_0ce6&mi_03\7&sony&0&1")
        with fixture([ds_usb_frame(cap=9, state=0)], [comp]) as bus:
            statuses = S.SonyGamepadProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 95)
        self.assertEqual(bus.closed, bus.opened)

    def test_unproven_reports_unresolved_parent_or_duplicates_never_open(self):
        bad_inventories = [
            [entry(0x0CE6, "usb", input_report_sizes=None)],
            [entry(0x0CE6, "usb", input_report_sizes={"1": 10})],
            [entry(0x0CE6, "bluetooth", input_report_sizes={"1": 10})],
            [entry(0x0CE6, "usb", physical_id="collection:fallback")],
            [entry(0x0CE6, "usb", usage_page=0xFF04, usage=0x0001)],
            [entry(0x0CE6, "usb", path=b"a"), entry(0x0CE6, "usb", path=b"b")],
        ]
        for inv in bad_inventories:
            with self.subTest(inv=inv), fixture([ds_usb_frame()], inv) as bus:
                self.assertEqual(S.SonyGamepadProvider().poll(), [])
                self.assertEqual(bus.opened, [])

    def test_windows_bt_collection_fallback_and_non_gamepad_candidate_gating(self):
        import server

        bt_path = (
            r"\\?\hid#{00001124-0000-1000-8000-00805f9b34fb}"
            r"_vid&0002054c_pid&0ce6#8&1234abcd&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}"
        )
        bt_entry = entry(
            0x0CE6,
            "bluetooth",
            path=bt_path.encode("utf-8"),
            physical_id="collection:" + bt_path.lower(),
        )
        with fixture([ds_bt_frame(cap=6, state=0)], [bt_entry]) as bus:
            statuses = S.SonyGamepadProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging, statuses[0].via), (65, False, "bluetooth"))
        self.assertEqual(bus.closed, bus.opened)

        # Non-gamepad 054C collection (e.g. consumer/audio or unparsed usage 0:0)
        # must not count as a sony_gamepad candidate or trigger unavailable health.
        non_gamepad = entry(0x0CE6, "usb", usage_page=0x000C, usage=0x0001)
        self.assertEqual(server.recognized_candidate_count("sony_gamepad", [non_gamepad]), 0)
        self.assertEqual(server.recognized_candidate_count("sony_gamepad", [entry(0x0CE6, "usb")]), 1)

        dispatched = []

        class FakeChild:
            def __init__(self):
                self._pending = None

            def start(self, command, budget):
                action = command["action"]
                if action == "topology":
                    self._pending = {"inventory": [non_gamepad]}
                elif action == "query":
                    dispatched.append((command["provider"], command.get("physicalId", "")))
                    self._pending = {"statuses": [], "checkedAtUtc": server.utcnow(), "candidateCount": 0}
                else:
                    self._pending = {}

            def result(self):
                res = self._pending
                self._pending = None
                return res

            def close(self):
                self._pending = None

        engine = server.BatteryEngine(process_factory=FakeChild)
        engine.providers = ["sony_gamepad"]
        try:
            with patch.object(engine._hidlist, "interface_paths", return_value=frozenset()):
                engine.poll(force=True)
        finally:
            engine.close()

        self.assertEqual([d for d in dispatched if d[0] == "sony_gamepad"], [])

    def test_guards_non_dict_entries_control_chars_float_sizes_crc_type_and_value_errors(self):
        self.assertIsNone(S._transport_from_info(None))
        self.assertIsNone(S._transport_from_info(entry(0x0CE6, "usb", physical_id="pnp:usb\\vid_054c&pid_0ce6\\bad\x00id")))
        self.assertFalse(S.matches_collection(None))
        self.assertFalse(S.reports_proven(None))
        self.assertFalse(S.reports_proven(entry(0x0CE6, "usb", input_report_sizes={"1": 64.0})))
        self.assertFalse(S.valid_bt_crc32("not-bytes"))
        self.assertIsNone(S.parse_report(True, "usb", ds_usb_frame()))

        with fixture([ds_usb_frame(cap=8, state=0)], [None, "junk", entry(0x0CE6, "usb")]):
            statuses = S.SonyGamepadProvider().poll()
        self.assertEqual([st.level for st in statuses], [85])

        with fixture([ValueError("read_secret")]) as bus:
            provider = S.SonyGamepadProvider()
            self.assertEqual(provider.poll(), [])
            self.assertNotIn("read_secret", " ".join(provider.diagnostics()))
            self.assertEqual(bus.closed, bus.opened)

        self.assertIsNone(S.SonyGamepadProvider()._listen(b"p", 0x0CE6, "usb", True))


if __name__ == "__main__":
    unittest.main()

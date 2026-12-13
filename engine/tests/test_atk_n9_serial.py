"""Synthetic serial fixtures for ATK N9 Ultra initial receiver (373B:1204)."""
import ctypes
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import diagnostics_projection
import known_ids
import server
from providers import atk_n9_serial as N


def make_frame(subcmd: int, value: int, *, length: int = 0x04, cmd: int = 0x00, ok: int = 0x00) -> bytes:
    buf = bytearray(N.FRAME_BYTES)
    buf[0] = length
    buf[1] = cmd
    buf[2] = subcmd
    buf[3] = ok
    buf[4] = value
    return bytes(buf)


class FakeSerialPort:
    def __init__(self, chunks, *, write_return=None, fail_read=None):
        self.chunks = list(chunks)
        self.write_return = write_return
        self.fail_read = fail_read
        self.writes = []
        self.purges = []
        self.closed = False

    def purge(self, *, rx: bool = True, tx: bool = False) -> None:
        self.purges.append((rx, tx))

    def write(self, data: bytes) -> int:
        self.writes.append(bytes(data))
        return len(data) if self.write_return is None else self.write_return

    def read(self, size: int) -> bytes:
        if self.fail_read is not None:
            raise self.fail_read
        if not self.chunks:
            return b""
        return self.chunks.pop(0)

    def close(self) -> None:
        self.closed = True


class AtkN9SerialTests(unittest.TestCase):
    def test_real_hardware_capture_skips_unsolicited_82_frame_and_reads_50_percent(self):
        # Exact 2026-12-01 Windows 11 COM4 hardware capture matching ATK HUB 50%.
        unsolicited_82 = make_frame(0x82, 0x00)
        status_online = make_frame(0x04, 0x01)
        battery_50 = make_frame(0x03, 0x32)
        port = FakeSerialPort([unsolicited_82 + status_online, battery_50])
        physical = r"pnp:usb\vid_373b&pid_1204\1120051301090303"
        opened = []

        def open_port(com_name):
            opened.append(com_name)
            return port

        provider = N.AtkN9SerialProvider(
            enumerate_ports=lambda: [(physical, "COM4")],
            open_port=open_port,
        )
        with patch.object(N.hidlist, "enumerate", return_value=[]):
            statuses = provider.poll()
        self.assertEqual(opened, ["COM4"])
        self.assertTrue(port.closed)
        self.assertEqual(port.writes, [N.STATUS_REQUEST, N.BATTERY_REQUEST])
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual(
            (st.name, st.level, st.charging, st.charging_known, st.online, st.kind, st.verification_level),
            ("ATK N9 Ultra", 50, False, False, True, "headset", "C"),
        )
        self.assertEqual(st.physical_id, physical)
        self.assertEqual(provider.diagnostics(), [])

    def test_fragmented_serial_reads_reassemble_cleanly(self):
        status_online = make_frame(0x04, 0x01)
        battery_85_charging = make_frame(0x03, 0x80 | 85)
        port = FakeSerialPort([
            status_online[:20],
            status_online[20:],
            battery_85_charging[:10],
            battery_85_charging[10:40],
            battery_85_charging[40:],
        ])
        provider = N.AtkN9SerialProvider(
            enumerate_ports=lambda: [(r"pnp:usb\vid_373b&pid_1204\abc", "COM7")],
            open_port=lambda _c: port,
        )
        with patch.object(N.hidlist, "enumerate", return_value=[]):
            status, = provider.poll()
        self.assertEqual((status.level, status.charging, status.charging_known), (85, True, False))
        self.assertTrue(port.closed)

    def test_disconnected_headset_skips_battery_query(self):
        port = FakeSerialPort([make_frame(0x04, 0x00)])
        provider = N.AtkN9SerialProvider(
            enumerate_ports=lambda: [(r"pnp:usb\vid_373b&pid_1204\abc", "COM4")],
            open_port=lambda _c: port,
        )
        with patch.object(N.hidlist, "enumerate", return_value=[]):
            self.assertEqual(provider.poll(), [])
        self.assertEqual(port.writes, [N.STATUS_REQUEST])
        self.assertEqual(provider.diagnostics(), ["N9 headset disconnected"])
        self.assertTrue(port.closed)

    def test_parser_rejects_invalid_headers_zero_and_out_of_range_and_forbids_write_cmds(self):
        for bad_subcmd in (0x00, 0x01, 0x02, 0x05, 0x20, 0x21, 0x82):
            with self.assertRaises(ValueError):
                N.build_request(bad_subcmd)

        self.assertIsNone(N.parse_status_frame(make_frame(0x82, 0x01)))
        self.assertIsNone(N.parse_status_frame(make_frame(0x04, 0x02)))
        self.assertIsNone(N.parse_status_frame(make_frame(0x04, 0x01, ok=0x01)))
        self.assertIsNone(N.parse_status_frame(bytes(63)))

        self.assertIsNone(N.parse_battery_frame(make_frame(0x03, 0x00)))
        self.assertIsNone(N.parse_battery_frame(make_frame(0x03, 0x80)))
        self.assertIsNone(N.parse_battery_frame(make_frame(0x03, 101)))
        self.assertIsNone(N.parse_battery_frame(make_frame(0x03, 0x80 | 101)))
        self.assertIsNone(N.parse_battery_frame(make_frame(0x04, 50)))
        self.assertIsNone(N.parse_battery_frame(make_frame(0x03, 50, cmd=0x03)))
        self.assertIsNone(N.parse_battery_frame(make_frame(0x03, 50, length=0x02)))

    def test_normalize_port_entry_accepts_only_exact_373b_1204_mi05_and_parent(self):
        ok = N.normalize_port_entry(
            r"USB\VID_373B&PID_1204&MI_05\7&337A8019&0&0005",
            r"USB\VID_373B&PID_1204\1120051301090303",
            "COM4",
        )
        self.assertEqual(ok, (r"pnp:usb\vid_373b&pid_1204\1120051301090303", "COM4"))

        bad_cases = [
            (r"USB\VID_C019&PID_0401&MI_01\7&2562A3A6&0&0001", r"USB\VID_C019&PID_0401\1", "COM3"),
            (r"USB\VID_373B&PID_1204&MI_03\7&337A8019&0&0003", r"USB\VID_373B&PID_1204\1", "COM4"),
            (r"USB\VID_373B&PID_1262&MI_05\7&337A8019&0&0005", r"USB\VID_373B&PID_1262\1", "COM4"),
            (r"USB\VID_373B&PID_1204&MI_05\7&337A8019&0&0005", r"USB\VID_373B&PID_1262\1", "COM4"),
            (r"USB\VID_373B&PID_1204&MI_05\7&337A8019&0&0005", r"USB\VID_373B&PID_1204\1", "COM0"),
            (r"USB\VID_373B&PID_1204&MI_05\7&337A8019&0&0005", r"USB\VID_373B&PID_1204\1", r"..\COM4"),
        ]
        for dev_id, parent_id, com_name in bad_cases:
            with self.subTest(dev_id=dev_id, com_name=com_name):
                self.assertIsNone(N.normalize_port_entry(dev_id, parent_id, com_name))

    def test_busy_ambiguous_missing_and_io_errors_fail_closed_with_short_diagnostics(self):
        # Busy port (ATK HUB open)
        provider_busy = N.AtkN9SerialProvider(
            enumerate_ports=lambda: [(r"pnp:usb\vid_373b&pid_1204\1", "COM4")],
            open_port=lambda _c: (_ for _ in ()).throw(N.SerialPortBusyError("busy")),
        )
        with patch.object(N.hidlist, "enumerate", return_value=[]):
            self.assertEqual(provider_busy.poll(), [])
        self.assertEqual(provider_busy.diagnostics(), ["N9 serial port busy (ATK HUB open?)"])

        # Ambiguous ports for same parent
        provider_amb = N.AtkN9SerialProvider(
            enumerate_ports=lambda: [
                (r"pnp:usb\vid_373b&pid_1204\1", "COM4"),
                (r"pnp:usb\vid_373b&pid_1204\1", "COM5"),
            ],
            open_port=lambda _c: (_ for _ in ()).throw(AssertionError("must not open ambiguous port")),
        )
        with patch.object(N.hidlist, "enumerate", return_value=[]):
            self.assertEqual(provider_amb.poll(), [])
        self.assertEqual(provider_amb.diagnostics(), ["N9 serial port ambiguous for parent"])

        # HID present but COM missing
        provider_missing = N.AtkN9SerialProvider(enumerate_ports=lambda: [])
        with patch.object(N.hidlist, "enumerate", return_value=[{"vendor_id": 0x373B, "product_id": 0x1204}]):
            self.assertEqual(provider_missing.poll(), [])
        self.assertEqual(provider_missing.diagnostics(), ["N9 serial port missing for 373B:1204"])

        # I/O error closes handle
        port_err = FakeSerialPort([], fail_read=OSError("read error"))
        provider_io = N.AtkN9SerialProvider(
            enumerate_ports=lambda: [(r"pnp:usb\vid_373b&pid_1204\1", "COM4")],
            open_port=lambda _c: port_err,
        )
        with patch.object(N.hidlist, "enumerate", return_value=[]):
            self.assertEqual(provider_io.poll(), [])
        self.assertTrue(port_err.closed)
        self.assertEqual(provider_io.diagnostics(), ["N9 serial I/O failed"])

        for diag_list in (
            provider_busy.diagnostics(),
            provider_amb.diagnostics(),
            provider_missing.diagnostics(),
            provider_io.diagnostics(),
        ):
            for msg in diag_list:
                self.assertLessEqual(len(msg), diagnostics_projection.READER_HEALTH_LIMIT)

    def test_win32_struct_sizes_and_registration_wiring(self):
        self.assertEqual(ctypes.sizeof(N._DCB), 28)
        self.assertEqual(ctypes.sizeof(N._COMMTIMEOUTS), 20)
        self.assertEqual(N._DCB_FLAGS_9600_8N1, 0x1011)

        index = known_ids.build_index()
        self.assertNotIn("atk_n9_serial", index["unparsed"])
        rows = [r for r in index["devices"] if r["provider"] == "atk_n9_serial"]
        self.assertEqual(len(rows), 4)
        self.assertEqual(
            {(r["vendorId"], r["productId"], r["kind"]) for r in rows},
            {(0x373B, pid, "headset") for pid in (0x1204, 0x1203, 0x11CB, 0x11CA)},
        )
        self.assertEqual(
            server.recognized_candidate_count("atk_n9_serial", [{"vendor_id": 0x373B, "product_id": 0x1204}]),
            1,
        )
        self.assertEqual(
            server.recognized_candidate_count("atk_n9_serial", [{"vendor_id": 0x373B, "product_id": 0x1262}]),
            0,
        )
        self.assertIn("atk_n9_serial", server.NO_CHARGING_EVIDENCE)
        self.assertIn("atk_n9_serial", diagnostics_projection.PROJECTED_DIAGNOSTIC_PROVIDERS)
        self.assertIn("atk_n9_serial", diagnostics_projection.FIXED_FIRST_DIAGNOSTIC_PROVIDERS)

    def test_scoped_poll_ignores_sibling_373b_keyboard_and_isolates_multiple_receivers(self):
        kbd_physical = r"pnp:usb\vid_373b&pid_11ba\kbd001"
        n9_a = r"pnp:usb\vid_373b&pid_1204\1120051301090303"
        n9_b = r"pnp:usb\vid_373b&pid_1204\2220051301090304"
        inventory = [
            {"vendor_id": 0x373B, "product_id": 0x11BA, "path": b"\\\\?\\hid#vid_373b&pid_11ba#kbd", "physical_id": kbd_physical},
            {"vendor_id": 0x373B, "product_id": 0x1204, "path": b"\\\\?\\hid#vid_373b&pid_1204#a", "physical_id": n9_a},
            {"vendor_id": 0x373B, "product_id": 0x1204, "path": b"\\\\?\\hid#vid_373b&pid_1204#b", "physical_id": n9_b},
        ]
        enum_calls = []
        opened = []

        def enum_ports():
            enum_calls.append(True)
            return [(n9_a, "COM4"), (n9_b, "COM5")]

        def open_port(com_name):
            opened.append(com_name)
            if com_name == "COM4":
                return FakeSerialPort([make_frame(0x04, 0x01), make_frame(0x03, 0x32)])
            if com_name == "COM5":
                return FakeSerialPort([make_frame(0x04, 0x01), make_frame(0x03, 0x3C)])
            raise AssertionError(f"unexpected COM port {com_name}")

        provider = N.AtkN9SerialProvider(enumerate_ports=enum_ports, open_port=open_port)

        # Sibling 373B:11BA keyboard poll must never enumerate or open N9 COM ports.
        self.assertEqual(server.scoped_poll(provider, inventory, kbd_physical), [])
        self.assertEqual(enum_calls, [])
        self.assertEqual(opened, [])
        self.assertEqual(provider.diagnostics(), [])

        # Receiver A poll opens only COM4 (50%), never COM5.
        statuses_a = server.scoped_poll(provider, inventory, n9_a)
        self.assertEqual(opened, ["COM4"])
        self.assertEqual(len(statuses_a), 1)
        self.assertEqual((statuses_a[0].level, statuses_a[0].physical_id), (50, n9_a))

        # Receiver B poll opens only COM5 (60%), never COM4.
        statuses_b = server.scoped_poll(provider, inventory, n9_b)
        self.assertEqual(opened, ["COM4", "COM5"])
        self.assertEqual(len(statuses_b), 1)
        self.assertEqual((statuses_b[0].level, statuses_b[0].physical_id), (60, n9_b))

    def test_engine_isolated_poll_only_dispatches_atk_n9_serial_to_373b_1204(self):
        kbd_physical = r"pnp:usb\vid_373b&pid_11ba\kbd001"
        n9_physical = r"pnp:usb\vid_373b&pid_1204\1120051301090303"
        inventory = [
            {"vendor_id": 0x373B, "product_id": 0x11BA, "path": b"\\\\?\\hid#vid_373b&pid_11ba#kbd",
             "usage_page": 0xFF60, "usage": 0x0061, "product_string": "RS7 V2 Ultra", "physical_id": kbd_physical},
            {"vendor_id": 0x373B, "product_id": 0x1204, "path": b"\\\\?\\hid#vid_373b&pid_1204#n9",
             "usage_page": 0xFF02, "usage": 0x0002, "product_string": "ATK N9 Ultra dongle", "physical_id": n9_physical},
        ]
        dispatched = []

        class FakeChild:
            def __init__(self):
                self._pending = None

            def start(self, command, budget):
                action = command["action"]
                if action == "topology":
                    self._pending = {"inventory": inventory}
                elif action == "query":
                    dispatched.append((command["provider"], command.get("physicalId", "")))
                    self._pending = {"statuses": [], "checkedAtUtc": server.utcnow(), "candidateCount": 1}
                else:
                    self._pending = {}

            def result(self):
                res = self._pending
                self._pending = None
                return res

            def close(self):
                self._pending = None

        engine = server.BatteryEngine(process_factory=FakeChild)
        engine.providers = ["atk_n9_serial"]
        try:
            with patch.object(engine._hidlist, "interface_paths", return_value=frozenset()):
                engine.poll(force=True)
        finally:
            engine.close()

        n9_dispatched = [item for item in dispatched if item[0] == "atk_n9_serial"]
        self.assertEqual(n9_dispatched, [("atk_n9_serial", n9_physical)])


if __name__ == "__main__":
    unittest.main()

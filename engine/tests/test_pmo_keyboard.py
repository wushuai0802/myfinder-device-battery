"""Synthetic HID fixtures for PMO RDR keyboards (36B0:3002 & USB siblings)."""
from contextlib import contextmanager
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import hid_guard
from providers import pmo_keyboard as P


def entry(pid=0x3002, physical=r"pnp:usb\vid_36b0&pid_3002\6&pmo&0&1", **changes):
    info = {
        "vendor_id": 0x36B0,
        "product_id": pid,
        "product_string": "Wireless 2.4G Dongle",
        "usage_page": 0xFF60,
        "usage": 0x0061,
        "input_report_length": 65,
        "output_report_length": 65,
        "input_report_sizes": {"0": 65},
        "output_report_sizes": {"0": 65},
        "path": f"pmo-{pid:04x}".encode(),
        "physical_id": physical,
    }
    info.update(changes)
    return info


def rdr_reply(cmd, payload=b"", offset=0, status=0x55, payload_bytes=64):
    buf = bytearray(payload_bytes)
    buf[0] = 0xAA
    buf[1] = cmd
    buf[2] = offset & 0xFF
    buf[3] = (offset >> 8) & 0xFF
    buf[7] = status
    buf[8:8 + len(payload)] = payload
    return bytes(buf)


def dev_info_payload(kb_type=101, payload_len=56):
    e = bytearray(payload_len)
    e[11] = kb_type
    return bytes(e)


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
                if timeout == 0:
                    raise AssertionError("blocking dev.read(len, 0) forbidden")
                if timeout == P.DRAIN_TIMEOUT_MS:
                    return b""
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
    with patch.object(P.hid, "device", bus.device), \
            patch.object(P.hidlist, "enumerate", return_value=infos), \
            patch.object(P, "time", SimpleNamespace(monotonic=lambda: bus.now)):
        yield bus


class PmoKeyboardTests(unittest.TestCase):
    def test_unknown_receiver_start_backoff_and_replug(self):
        provider = P.PmoKeyboardProvider()
        inventory = [entry()]
        with fixture(inventory=inventory) as bus:
            for attempt, delay in enumerate((60, 300, 1800, 1800), 1):
                self.assertEqual(provider.poll(), [])
                self.assertIn(f"冷却 {delay} 秒", " ".join(provider.diagnostics()))
                bus.now += delay - 0.5
                self.assertEqual(provider.poll(), [])
                self.assertEqual(len(bus.opened), attempt)
                bus.now += 0.5
            inventory.clear()
            provider.poll()
            inventory.append(entry())
            provider.poll()
            self.assertEqual([data[2] for _, data in bus.writes], [P.CMD_START_COMM] * 5)
            self.assertIn("冷却 60 秒", " ".join(provider.diagnostics()))

    def test_receiver_3002_identifies_aurora80_queries_battery_and_always_stops_comm(self):
        provider = P.PmoKeyboardProvider()
        frames = [
            rdr_reply(P.CMD_START_COMM),
            rdr_reply(P.CMD_GET_DEVICEINFO, dev_info_payload(101)),
            rdr_reply(P.CMD_GET_BATTERY_STATUS, bytes((76, 1))),
        ]
        with fixture(frames) as bus:
            statuses = provider.poll()
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging, st.kind), ("PMO Aurora 80", 76, True, "keyboard"))
        self.assertFalse(st.charging_known)
        cmds = [w[1][2] for w in bus.writes]
        self.assertEqual(cmds, [P.CMD_START_COMM, P.CMD_GET_DEVICEINFO, P.CMD_GET_BATTERY_STATUS, P.CMD_STOP_COMM])
        self.assertEqual(bus.closed, bus.opened)

        # Second poll reuses cached model name and skips CMD_GET_DEVICEINFO.
        frames2 = [
            rdr_reply(P.CMD_START_COMM),
            rdr_reply(P.CMD_GET_BATTERY_STATUS, bytes((75, 0))),
        ]
        with fixture(frames2) as bus2:
            statuses2 = provider.poll()
        self.assertEqual(len(statuses2), 1)
        self.assertEqual((statuses2[0].name, statuses2[0].level, statuses2[0].charging), ("PMO Aurora 80", 75, False))
        self.assertEqual([w[1][2] for w in bus2.writes], [P.CMD_START_COMM, P.CMD_GET_BATTERY_STATUS, P.CMD_STOP_COMM])

    def test_non_pmo_3002_is_rejected_and_remembered_without_battery_query(self):
        provider = P.PmoKeyboardProvider()
        frames = [
            rdr_reply(P.CMD_START_COMM),
            rdr_reply(P.CMD_GET_DEVICEINFO, dev_info_payload(250)),
        ]
        with fixture(frames) as bus:
            self.assertEqual(provider.poll(), [])
        cmds = [w[1][2] for w in bus.writes]
        self.assertEqual(cmds, [P.CMD_START_COMM, P.CMD_GET_DEVICEINFO, P.CMD_STOP_COMM])

        # Remembered on subsequent polls: zero I/O until unplug.
        with fixture([]) as bus2:
            self.assertEqual(provider.poll(), [])
            self.assertEqual(bus2.opened, [])
            self.assertEqual(bus2.writes, [])

    def test_unproven_or_rainyrt_257b_never_opens(self):
        bad_inventories = [
            [entry(input_report_length=257, output_report_length=257,
                   input_report_sizes={"0": 257}, output_report_sizes={"0": 257})],
            [entry(input_report_length=33, output_report_length=65,
                   input_report_sizes={"0": 33}, output_report_sizes={"0": 65})],
            [entry(input_report_sizes=None)],
            [entry(physical="collection:fallback")],
            [entry(path=b"a"), entry(path=b"b")],
        ]
        for inv in bad_inventories:
            with self.subTest(inv=inv), fixture([], inv) as bus:
                self.assertEqual(P.PmoKeyboardProvider().poll(), [])
                self.assertEqual(bus.opened, [])
                self.assertEqual(bus.writes, [])

    def test_wave75_33b_24g_capture_falls_back_to_echoed_vid_pid(self):
        # Exact #1288/#1289 real-hardware 33B/32B capture: Wave75 36B0:3002 reading 89%.
        info_33 = entry(
            input_report_length=33,
            output_report_length=33,
            input_report_sizes={"0": 33},
            output_report_sizes={"0": 33},
        )
        start_reply = bytes.fromhex("aa 10 00 00 1a 00 00 55") + bytes(24)
        devinfo_reply = bytes.fromhex(
            "aa 12 00 00 1a 00 00 55 aa bb b0 36 09 30 02 01 03 01 00 00"
        ) + bytes(12)
        bat_reply = bytes.fromhex("aa 30 00 00 18 00 00 55 59 00") + bytes(22)
        provider = P.PmoKeyboardProvider()
        with fixture([start_reply, devinfo_reply, bat_reply], [info_33]) as bus:
            statuses = provider.poll()
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging, st.kind, st.verification_level),
                         ("PMO Wave75", 89, False, "keyboard", "C"))
        self.assertTrue(all(len(pkt) == 33 for _, pkt in bus.writes))
        self.assertEqual([pkt[2] for _, pkt in bus.writes],
                         [P.CMD_START_COMM, P.CMD_GET_DEVICEINFO, P.CMD_GET_BATTERY_STATUS, P.CMD_STOP_COMM])
        self.assertEqual(bus.writes[1][1][5], 0x1A)
        self.assertEqual(bus.writes[2][1][5], 0x18)
        self.assertTrue(all(size == 32 for _, size, _ in bus.reads))

        # Unknown VID/PID echo with keyboardType=0 must still reject.
        unknown_reply = bytes.fromhex(
            "aa 12 00 00 1a 00 00 55 aa bb b0 36 ff 99 02 01 03 01 00 00"
        ) + bytes(12)
        self.assertIsNone(P.parse_device_info_model(unknown_reply, payload_bytes=32))

    def test_p75_33b_24g_capture_keyboard_type_02_echo_fallback_and_charging_unknown(self):
        # Exact #1330 real-hardware 33B/32B capture: PMO P75 36B0:3002 with
        # keyboardType=0x02, echoed PID 0x302B, and frame[9]=0x01 while unplugged.
        info_33 = entry(
            input_report_length=33,
            output_report_length=33,
            input_report_sizes={"0": 33},
            output_report_sizes={"0": 33},
        )
        start_reply = bytes.fromhex("aa 10 00 00 1a 00 00 55") + bytes(24)
        devinfo_reply = bytes.fromhex(
            "aa 12 00 00 1a 00 00 55 aa bb b0 36 2b 30 15 01 03 01 00 02 80 01 01 15 5a 09 01 01 04 21 6c 09"
        )
        bat_reply = bytes.fromhex("aa 30 00 00 18 00 00 55 64 01") + bytes(22)
        provider = P.PmoKeyboardProvider()
        with fixture([start_reply, devinfo_reply, bat_reply], [info_33]) as bus:
            statuses = provider.poll()
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging, st.charging_known, st.kind, st.verification_level),
                         ("PMO P75", 100, True, False, "keyboard", "C"))
        self.assertEqual([pkt[2] for _, pkt in bus.writes],
                         [P.CMD_START_COMM, P.CMD_GET_DEVICEINFO, P.CMD_GET_BATTERY_STATUS, P.CMD_STOP_COMM])
        self.assertEqual(provider.diagnostics(), [])

        # keyboardType=0x02 with unknown echoed PID or missing AA BB must still reject.
        bad_pid = bytes.fromhex(
            "aa 12 00 00 1a 00 00 55 aa bb b0 36 99 99 15 01 03 01 00 02"
        ) + bytes(12)
        bad_magic = bytes.fromhex(
            "aa 12 00 00 1a 00 00 55 00 00 b0 36 2b 30 15 01 03 01 00 02"
        ) + bytes(12)
        self.assertIsNone(P.parse_device_info_model(bad_pid, payload_bytes=32))
        self.assertIsNone(P.parse_device_info_model(bad_magic, payload_bytes=32))

    def test_casefold_grouping_inventory_nonfinite_clock_and_guard_isolation(self):
        # 1. Non-dict / unhashable / bool inventory fields & control-char parent fail closed.
        for bad in (
            None,
            "junk",
            {"vendor_id": [0x36B0], "product_id": 0x3002, "usage_page": 0xFF60, "usage": 0x0061},
            entry(product_id=[0x3002]),
            entry(usage=True),
        ):
            self.assertFalse(P.matches_collection(bad))
        self.assertIsNone(P.proven_report_bytes(None))
        self.assertFalse(P._valid_parent(r"pnp:usb\vid_36b0&pid_3002\6&pmo" + "\x07", 0x3002))
        self.assertFalse(P._valid_parent(r"pnp:usb\vid_36b0&pid_3002\\" + "a" * 257, 0x3002))

        # 2. Mixed-case duplicate physical_id collapses into one ambiguous group (zero I/O).
        dup_u = entry(physical=r"PNP:USB\VID_36B0&PID_3002\6&PMO&0&1", path=b"p1")
        dup_l = entry(physical=r"pnp:usb\vid_36b0&pid_3002\6&pmo&0&1", path=b"p2")
        with fixture([], [dup_u, dup_l]) as bus:
            self.assertEqual(P.PmoKeyboardProvider().poll(), [])
            self.assertEqual(bus.opened, [])

        # 3. NUL/blank paths and None enumerate fail closed with zero I/O.
        with fixture([], [entry(path=b"bad\x00path"), entry(path=b"   ")]) as bus:
            self.assertEqual(P.PmoKeyboardProvider().poll(), [])
            self.assertEqual(bus.opened, [])
        with fixture([], []):
            with patch.object(P.hidlist, "enumerate", return_value=None):
                self.assertEqual(P.PmoKeyboardProvider().poll(), [])

        # 4. Non-finite monotonic clock still returns valid reading without ValueError.
        frames = [
            rdr_reply(P.CMD_START_COMM),
            rdr_reply(P.CMD_GET_DEVICEINFO, dev_info_payload(101)),
            rdr_reply(P.CMD_GET_BATTERY_STATUS, bytes([78, 0])),
        ]
        with fixture(frames, [entry()]) as bus:
            with patch.object(P, "time", SimpleNamespace(monotonic=lambda: float("nan"))):
                status, = P.PmoKeyboardProvider().poll()
            self.assertEqual((status.name, status.level), ("PMO Aurora 80", 78))

        # 5. HidWriteBlockedError on one keyboard is isolated so sibling still reads; close ValueError handled.
        e1 = entry(pid=0x3004, physical=r"pnp:usb\vid_36b0&pid_3004\6&pmo&0&1", path=b"blocked-pmo")
        e2 = entry(pid=0x3004, physical=r"pnp:usb\vid_36b0&pid_3004\6&pmo&0&2", path=b"ok-pmo")
        frames2 = [
            rdr_reply(P.CMD_START_COMM),
            rdr_reply(P.CMD_GET_BATTERY_STATUS, bytes([83, 0])),
        ]
        with fixture(frames2, [None, "junk", e1, e2]):
            orig_open = P.hid_guard.open_device

            class NoisyCloseProxy:
                def __init__(self, inner):
                    self._inner = inner

                def open_path(self, path):
                    return self._inner.open_path(path)

                def write(self, data):
                    return self._inner.write(data)

                def read(self, size, timeout):
                    return self._inner.read(size, timeout)

                def close(self):
                    self._inner.close()
                    raise ValueError("closed")

            def guarded_open(provider_name, allowed_paths=()):
                if b"blocked-pmo" in allowed_paths:
                    raise hid_guard.HidWriteBlockedError("blocked path")
                return NoisyCloseProxy(orig_open(provider_name, allowed_paths=allowed_paths))

            with patch.object(P.hid_guard, "open_device", side_effect=guarded_open):
                statuses = P.PmoKeyboardProvider().poll()
            self.assertEqual([(s.name, s.level) for s in statuses], [("PMO Aurora 80", 83)])


if __name__ == "__main__":
    unittest.main()

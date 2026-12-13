"""Offline regression tests for sweep vgn_v4_keyboard candidates: 372E:10E5, 372E:10FE."""
from __future__ import annotations

from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parent.parent
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))
if str(ENGINE / "tests") not in sys.path:
    sys.path.insert(0, str(ENGINE / "tests"))

import _hidstub  # noqa: F401,E402
import hid_guard  # noqa: E402
import server  # noqa: E402
from providers import eweadn_x98_8k as X98  # noqa: E402
from providers import vgn_v4_keyboard as V  # noqa: E402

P = V.VgnV4KeyboardProvider

EXPECTED_REQ_RID9 = bytes.fromhex(
    "09 87 00 00 01 00 00 " + ("00 " * 56) + "6E"
)
EXPECTED_REQ_RID4 = bytes.fromhex(
    "04 87 00 00 01 00 00 " + ("00 " * 56) + "73"
)


def gravastar_entry(pid=0x10E5, rid=9, **changes):
    info = {
        "vendor_id": 0x372E,
        "product_id": pid,
        "usage_page": 0xFF60,
        "usage": 0x0061,
        "interface_number": 2,
        "path": rf"\\?\hid#vid_372e&pid_{pid:04x}&mi_02#k98pro".encode(),
        "physical_id": rf"pnp:usb\vid_372e&pid_{pid:04x}\0001",
        "product_string": "GravaStar Mercury K98 PRO",
        "input_report_length": 64,
        "output_report_length": 64,
        "input_report_sizes": {str(rid): 64},
        "output_report_sizes": {str(rid): 64},
    }
    info.update(changes)
    return info


def reply_packet(
    level=84,
    flags=0x00,
    *,
    rid=9,
    cmd=0x87,
    param=0x00,
    total=0x01,
    cur=0x00,
    data_len=2,
):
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


class FakeWiredHid:
    """Mock HID bus enforcing non-blocking timeouts and no feature calls."""

    def __init__(self, replies=(), write_result=None, fail=None, drain=()):
        self.replies = list(replies)
        self.drain = list(drain)
        self.write_result = write_result
        self.fail = fail
        self.opened = []
        self.writes = []
        self.reads = []
        self.drains = []
        self.closed = []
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
                pkt = bytes(packet)
                bus.writes.append((self.path, pkt))
                if bus.fail == "write":
                    raise OSError("write-fail")
                return len(pkt) if bus.write_result is None else bus.write_result

            def read(self, length, timeout):
                if timeout == 0:
                    raise AssertionError("blocking dev.read(len, 0) forbidden")
                if timeout == V.DRAIN_TIMEOUT_MS:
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


def poll_with_inventory(inventory, *, replies=(), write_result=None, fail=None, drain=()):
    bus = FakeWiredHid(replies=replies, write_result=write_result, fail=fail, drain=drain)
    provider = P()
    with patch.object(V.hid, "device", bus.device), \
         patch.object(V.hidlist, "enumerate", side_effect=lambda vid=0: [d for d in inventory if d.get("vendor_id") == vid]), \
         patch.object(V, "time", SimpleNamespace(monotonic=lambda: bus.now)):
        statuses = provider.poll()
    return statuses, bus, provider


class SweepVgnV4KeyboardTests(unittest.TestCase):
    def test_exact_wired_request_bytes_and_device_tables(self):
        self.assertEqual(V.GRAVASTAR_VID, 0x372E)
        self.assertEqual(V.GRAVASTAR_PIDS[(0x372E, 0x10E5)], "GravaStar Mercury K98 PRO")
        self.assertEqual(V.GRAVASTAR_PIDS[(0x372E, 0x10FE)], "GravaStar Mercury K98 PRO")
        self.assertNotIn((0x372E, 0x10E5), V.W8K_20B_DEVICES)
        self.assertNotIn((0x372E, 0x10FE), V.W8K_20B_DEVICES)
        self.assertEqual(V.make_request(9), EXPECTED_REQ_RID9)
        self.assertEqual(V.make_request(4), EXPECTED_REQ_RID4)
        self.assertEqual(len(EXPECTED_REQ_RID9), 64)
        self.assertEqual(sum(EXPECTED_REQ_RID9) & 0xFF, 0xFF)
        self.assertEqual(sum(EXPECTED_REQ_RID4) & 0xFF, 0xFF)

    def test_collection_and_identity_gating_rejects_mismatch_with_zero_io(self):
        for pid in (0x10E5, 0x10FE):
            bad_inventories = (
                # Wrong collection (e.g. FF00:0001 Feature or standard keyboard 0001:0006)
                [gravastar_entry(pid=pid, usage_page=0xFF00, usage=0x0001)],
                [gravastar_entry(pid=pid, usage_page=0x0001, usage=0x0006)],
                # Wrong PID (2.4G dongle 106C, headset 10BB, unknown 9999)
                [gravastar_entry(pid=0x106C, physical_id=r"pnp:usb\vid_372e&pid_106c\0001")],
                [gravastar_entry(pid=0x10BB, physical_id=r"pnp:usb\vid_372e&pid_10bb\0001")],
                [gravastar_entry(pid=0x9999, physical_id=r"pnp:usb\vid_372e&pid_9999\0001")],
                # Unproven / zero / wrong-length reports (including 20B / 63B / 65B)
                [gravastar_entry(pid=pid, rid=0)],
                [gravastar_entry(pid=pid, input_report_length=20, output_report_length=20,
                                 input_report_sizes={"9": 20}, output_report_sizes={"9": 20})],
                [gravastar_entry(pid=pid, input_report_length=63, output_report_length=63,
                                 input_report_sizes={"9": 63}, output_report_sizes={"9": 63})],
                [gravastar_entry(pid=pid, input_report_length=65, output_report_length=65,
                                 input_report_sizes={"9": 65}, output_report_sizes={"9": 65})],
                [gravastar_entry(pid=pid, input_report_sizes=None)],
                [gravastar_entry(pid=pid, output_report_sizes=None)],
                [gravastar_entry(pid=pid, output_report_sizes={"9": 64, "10": 64})],
                [gravastar_entry(pid=pid, input_report_sizes={"10": 64}, output_report_sizes={"9": 64})],
                # Unresolved or mismatched physical USB parent
                [gravastar_entry(pid=pid, physical_id="collection:unresolved")],
                [gravastar_entry(pid=pid, physical_id=r"pnp:usb\vid_372e&pid_106c\0001")],
                [gravastar_entry(pid=pid, physical_id=rf"pnp:usb\vid_391d&pid_{pid:04x}\0001")],
                # Ambiguous duplicate FF60:0061 collection on same physical device
                [gravastar_entry(pid=pid), gravastar_entry(pid=pid, path=rb"\\?\hid#vid_372e&col02#dup")],
                # Empty path
                [gravastar_entry(pid=pid, path=b"")],
            )
            for inv in bad_inventories:
                with self.subTest(pid=hex(pid), case=inv[0]):
                    statuses, bus, _ = poll_with_inventory(inv, replies=[reply_packet(80)])
                    self.assertEqual(statuses, [])
                    self.assertEqual(bus.opened, [])
                    self.assertEqual(bus.writes, [])
                    self.assertEqual(bus.reads, [])

    def test_valid_battery_and_charging_reply_for_10e5_and_10fe(self):
        cases = (
            (0x10E5, 9, EXPECTED_REQ_RID9, 86, 0x00, False),
            (0x10E5, 9, EXPECTED_REQ_RID9, 100, 0x11, True),
            (0x10FE, 9, EXPECTED_REQ_RID9, 47, 0x20, True),
            (0x10FE, 4, EXPECTED_REQ_RID4, 15, 0x00, False),
        )
        for pid, rid, expected_req, level, flags, expected_charging in cases:
            with self.subTest(pid=hex(pid), rid=rid, level=level, flags=hex(flags)):
                inv = [
                    gravastar_entry(pid=pid, rid=rid, usage_page=0x0001, usage=0x0006,
                                    path=rf"\\?\hid#vid_372e&pid_{pid:04x}&mi_00#kbd".encode()),
                    gravastar_entry(pid=pid, rid=rid),
                ]
                bubble = reply_packet(level=99, rid=rid, cmd=0xFE)
                valid = reply_packet(level=level, flags=flags, rid=rid)
                statuses, bus, provider = poll_with_inventory(inv, replies=[bubble, valid])
                self.assertEqual(len(statuses), 1)
                status = statuses[0]
                self.assertEqual(status.name, "GravaStar Mercury K98 PRO")
                self.assertEqual(status.level, level)
                self.assertEqual(status.charging, expected_charging)
                self.assertTrue(status.online)
                self.assertEqual(status.kind, "keyboard")
                self.assertEqual(status.source, "vgn_v4_keyboard")
                self.assertTrue(status.connection_known)
                self.assertFalse(status.charging_known)
                self.assertEqual(status.verification_level, "C")
                # Strictly single direct 64B write, no Wireless8K 0x66 fallback
                self.assertEqual(len(bus.writes), 1)
                self.assertEqual(bus.writes[0][1], expected_req)
                self.assertEqual(bus.opened, bus.closed)
                self.assertEqual(provider.diagnostics(), [])
                self.assertGreaterEqual(server.recognized_candidate_count("vgn_v4_keyboard", inv), 1)

    def test_dual_link_coexistence_with_eweadn_x98_106c(self):
        # Issue #1281 reports 372E:10E5 wired alongside 372E:106C 2.4G receiver.
        wired_info = gravastar_entry(pid=0x10E5, rid=9)
        dongle_info = {
            "vendor_id": 0x372E,
            "product_id": 0x106C,
            "usage_page": 0xFF60,
            "usage": 0x0061,
            "interface_number": 2,
            "path": rb"\\?\hid#vid_372e&pid_106c&mi_02#rx",
            "physical_id": r"pnp:usb\vid_372e&pid_106c\0002",
            "product_string": "8K Wireless Receiver",
            "input_report_length": 20,
            "output_report_length": 20,
            "input_report_sizes": {"9": 20},
            "output_report_sizes": {"9": 20},
        }
        self.assertTrue(V.matches_collection(wired_info))
        self.assertFalse(V.matches_collection(dongle_info))
        self.assertTrue(X98.matches_collection(dongle_info))
        self.assertFalse(X98.matches_collection(wired_info))

        statuses, bus, _ = poll_with_inventory([wired_info, dongle_info], replies=[reply_packet(73, 0x10, rid=9)])
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 73)
        self.assertEqual(bus.opened, [wired_info["path"]])

    def test_invalid_frames_echo_gcome_and_asleep_zero_rejected(self):
        gcome_echo = bytes([0x09, 0x55, 0x05, 0x00, 0x38, 0x38]) + bytes(57) + bytes([0x2C])
        w8k_20b_frame = bytes([0x09, 0x66, 0x01, 0x01, 0x0E]) + bytes(15)
        bad_frames = (
            b"",
            bytes(64),
            EXPECTED_REQ_RID9,
            gcome_echo,
            w8k_20b_frame,
            reply_packet(level=0, rid=9),
            reply_packet(level=101, rid=9),
            reply_packet(level=80, rid=4),
            reply_packet(level=80, rid=9, cmd=0xFE),
            reply_packet(level=80, rid=9, cmd=0x98),
            reply_packet(level=80, rid=9, cmd=0x94),
            reply_packet(level=80, rid=9, cmd=0x83),
            reply_packet(level=80, rid=9, param=0x01),
            reply_packet(level=80, rid=9, total=0x02),
            reply_packet(level=80, rid=9, cur=0x01),
            reply_packet(level=80, rid=9, data_len=1),
            reply_packet(level=80, rid=9, data_len=57),
            reply_packet(level=80, rid=9)[:63],
        )
        for pid in (0x10E5, 0x10FE):
            inv = [gravastar_entry(pid=pid, rid=9)]
            for bad in bad_frames:
                with self.subTest(pid=hex(pid), bad=bad[:8]):
                    statuses, bus, provider = poll_with_inventory(inv, replies=[bad])
                    self.assertEqual(statuses, [])
                    self.assertEqual(len(bus.writes), 1)
                    self.assertEqual(bus.opened, bus.closed)
                    self.assertTrue(provider.diagnostics())

            # Short write & transport I/O errors fail closed without retries
            statuses_sw, bus_sw, provider_sw = poll_with_inventory(inv, replies=[reply_packet(80)], write_result=63)
            self.assertEqual(statuses_sw, [])
            self.assertEqual(len(bus_sw.writes), 1)
            self.assertEqual(bus_sw.reads, [])
            self.assertEqual(bus_sw.opened, bus_sw.closed)
            self.assertEqual(provider_sw.diagnostics(), ["VGN V4 short/failed battery query write"])

    def test_guarded_hid_handle_scopes_path_for_372e(self):
        inv = [gravastar_entry(pid=0x10E5, rid=9)]
        opened_guards = []
        orig_open = hid_guard.open_device

        def spy_open(name, **kwargs):
            guard = orig_open(name, **kwargs)
            opened_guards.append((name, kwargs, guard))
            return guard

        bus = FakeWiredHid(replies=[reply_packet(66, 0x00, rid=9)])
        with patch.object(V.hid, "device", bus.device), \
             patch.object(V.hidlist, "enumerate", side_effect=lambda vid=0: [d for d in inv if d.get("vendor_id") == vid]), \
             patch.object(V.hid_guard, "open_device", side_effect=spy_open):
            statuses = P().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(len(opened_guards), 1)
        self.assertEqual(opened_guards[0][0], "vgn_v4_keyboard")
        self.assertEqual(opened_guards[0][1].get("allowed_paths"), (inv[0]["path"],))
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            opened_guards[0][2].open_path(b"other-path")


if __name__ == "__main__":
    unittest.main()

"""Synthetic 64-byte Output/Input & Wireless8K 0x66 framing tests for VGN V98Pro V4 / TIMI."""
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import server
from providers import vgn_v4_keyboard as V

P = V.VgnV4KeyboardProvider


def entry(pid=0x200B, rid=9, **changes):
    info = dict(
        vendor_id=V.VID,
        product_id=pid,
        usage_page=0xFF60,
        usage=0x0061,
        interface_number=3,
        path=rf"\\?\hid#vid_391d&pid_{pid:04x}&mi_03#synthetic".encode(),
        physical_id=rf"pnp:usb\vid_391d&pid_{pid:04x}\0001",
        product_string="VGN V98Pro V4 8K 2.4G Dongle" if pid in V.WIRELESS_8K_PIDS else "VGN V98Pro V4",
        input_report_length=64,
        output_report_length=64,
        input_report_sizes={str(rid): 64},
        output_report_sizes={str(rid): 64},
    )
    info.update(changes)
    return info


def reply_body(level=85, flags=0x00, *, rid=9, cmd=0x87, param=0x00, total=0x01, cur=0x00, data_len=2):
    body = bytearray(63)
    body[0] = cmd
    body[1] = param
    body[3] = total
    body[4] = cur
    body[5] = data_len
    body[6] = level
    body[7] = flags
    body[62] = V.calculate_crc(rid, bytes(body))
    return bytes(body)


def reply(level=85, flags=0x00, *, rid=9, cmd=0x87, param=0x00, total=0x01, cur=0x00, data_len=2):
    return bytes((rid,)) + reply_body(
        level=level, flags=flags, rid=rid, cmd=cmd, param=param, total=total, cur=cur, data_len=data_len
    )


def w8k_packet_frames(inner: bytes, rid=9, start_sync=0):
    frames, end_sync = V.w8k_split_frames(inner, rid, start_sync=start_sync)
    return [pkt for _, _, _, pkt in frames], end_sync


class FakeHid:
    """Mock HID backend that strictly forbids blocking dev.read(n, 0)."""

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


class FakeWireless8KBus:
    """Interactive Wireless8K 0x66 dongle emulator validating framing, checksums, and ACKs."""

    def __init__(self, *, rid=9, reply_payloads=None, drop_ack_on_frame=None, drop_all_acks=False,
                 corrupt_rx_frame=None, drain=()):
        self.rid = rid
        self.reply_payloads = list(reply_payloads if reply_payloads is not None else [reply_body(77, 0x10, rid=rid)])
        self.drop_ack_on_frame = drop_ack_on_frame
        self.drop_all_acks = drop_all_acks
        self.corrupt_rx_frame = corrupt_rx_frame
        self.drain = list(drain)
        self.opened, self.closed, self.writes, self.reads, self.drains = [], [], [], [], []
        self.direct_probes = []
        self.received_inners = []
        self.host_acks_received = 0
        self.now = 0.0
        self._rx_chunks = []
        self._queue = []
        self._dongle_sync = 0
        self._dropped_once = False

    def device(self):
        bus = self

        class Handle:
            def open_path(self, path):
                self.path = path
                bus.opened.append(path)

            def write(self, packet):
                pkt = bytes(packet)
                bus.writes.append((self.path, pkt))
                parsed = V.w8k_parse_frame(pkt, bus.rid)
                if parsed is None:
                    # A direct 64-byte getBatteryStatus probe. This emulated dongle
                    # only speaks the framed 0x66 transport, so accept the write
                    # and stay silent; the provider must fall back to framing.
                    if pkt == V.make_request(bus.rid):
                        bus.direct_probes.append(pkt)
                        return len(pkt)
                    raise AssertionError(f"host wrote invalid 0x66 frame: {pkt[:12].hex(' ')}")
                sync_flag, total, current, length, chunk, header4 = parsed
                if length == 0:
                    bus.host_acks_received += 1
                    return len(pkt)
                if bus.drop_all_acks:
                    return len(pkt)
                if bus.drop_ack_on_frame == current and not bus._dropped_once:
                    bus._dropped_once = True
                    return len(pkt)
                bus._queue.append(V.w8k_make_ack(bus.rid, header4))
                if current == 1:
                    bus._rx_chunks = []
                if current == len(bus._rx_chunks) + 1:
                    bus._rx_chunks.append(chunk)
                if current == total and len(bus._rx_chunks) == total:
                    combined = b"".join(bus._rx_chunks)
                    bus._rx_chunks = []
                    bus.received_inners.append(combined)
                    if combined == V.make_request(bus.rid):
                        for payload in bus.reply_payloads:
                            frames, bus._dongle_sync = w8k_packet_frames(
                                payload, rid=bus.rid, start_sync=bus._dongle_sync
                            )
                            if bus.corrupt_rx_frame is not None and 1 <= bus.corrupt_rx_frame <= len(frames):
                                bad = bytearray(frames[bus.corrupt_rx_frame - 1])
                                bad[10] ^= 0xFF
                                frames[bus.corrupt_rx_frame - 1] = bytes(bad)
                            bus._queue.extend(frames)
                return len(pkt)

            def read(self, length, timeout):
                if timeout == 0:
                    raise AssertionError("blocking dev.read(len, 0) forbidden")
                if timeout == V.DRAIN_TIMEOUT_MS:
                    bus.drains.append(length)
                    return bus.drain.pop(0) if bus.drain else b""
                bus.reads.append((length, timeout))
                if bus._queue:
                    bus.now += 0.005
                    return bus._queue.pop(0)
                bus.now += timeout / 1000.0
                return b""

            def send_feature_report(self, *args):
                raise AssertionError("feature write forbidden")

            def get_feature_report(self, *args):
                raise AssertionError("feature read forbidden")

            def close(self):
                bus.closed.append(self.path)

        return Handle()


def fixture(replies=(), inventory=None, *, bus=None, **kwargs):
    inv = [entry()] if inventory is None else inventory

    class Ctx:
        def __enter__(self):
            self.bus = FakeHid(replies, **kwargs) if bus is None else bus
            self.patches = [
                patch.object(V.hid, "device", self.bus.device),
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
        # rid=4, cmd=0x87, total=1 -> sum = 4 + 135 + 1 = 140 -> crc = 255 - 140 = 0x73.
        req = V.make_request(4)
        self.assertEqual(len(req), 64)
        self.assertEqual(list(req[:8]), [0x04, 0x87, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00])
        self.assertEqual(set(req[8:63]), {0})
        self.assertEqual(req[63], 0x73)
        self.assertEqual((sum(req) & 0xFF), 0xFF)

        req_9 = V.make_request(9)
        self.assertEqual(req_9[0], 9)
        self.assertEqual(req_9[63], 0x6E)
        with self.assertRaises(ValueError):
            V.make_request(0)

    def test_wireless8k_0x66_frame_split_parse_and_ack(self):
        inner = V.make_request(9)
        frames, end_sync = V.w8k_split_frames(inner, 9, start_sync=0)
        self.assertEqual(len(frames), 5)
        self.assertEqual(end_sync, 5)
        self.assertEqual([len(pkt) for _, _, _, pkt in frames], [64] * 5)
        # Verify frame 1 bit-packing: total=5, cur=1, len=14, sync=1 -> b1=0x05, b2=0x01, b3=0x8E
        s1, t1, c1, pkt1 = frames[0]
        self.assertEqual((s1, t1, c1), (1, 5, 1))
        self.assertEqual(list(pkt1[:5]), [0x09, 0x66, 0x05, 0x01, 0x8E])
        # Round-trip all 5 frames through parser and reconstruct exact inner payload
        rebuilt = bytearray()
        for expected_sync, expected_total, expected_cur, pkt in frames:
            parsed = V.w8k_parse_frame(pkt, 9)
            self.assertIsNotNone(parsed)
            rx_sync, rx_total, rx_cur, rx_len, chunk, header4 = parsed
            self.assertEqual((rx_sync, rx_total, rx_cur), (expected_sync, expected_total, expected_cur))
            self.assertEqual(rx_len, len(chunk))
            ack = V.w8k_make_ack(9, header4)
            ack_parsed = V.w8k_parse_frame(ack, 9)
            self.assertEqual(ack_parsed[:4], (expected_sync, expected_total, expected_cur, 0))
            rebuilt.extend(chunk)
        self.assertEqual(bytes(rebuilt), inner)

    def test_wired_pids_use_direct_64b_path_and_skip_bubble_events(self):
        for pid in sorted(V.WIRED_PIDS):
            name = V.PIDS[pid]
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

    def test_direct_reply_firmware_skips_0x66_framing(self):
        # Real 391D:2A03 samples answer the inner getBatteryStatus report directly.
        # The direct probe must win without any 0x66 frame or ACK handshake.
        for pid in sorted(V.WIRELESS_8K_PIDS):
            provider = P()
            with self.subTest(pid=pid), fixture(
                    replies=[reply(88, 0x10, rid=9)],
                    inventory=[entry(pid, rid=9)]) as bus:
                status, = provider.poll()
            self.assertEqual((status.level, status.charging), (88, True))
            self.assertEqual(bus.writes, [(bus.opened[0], V.make_request(9))])
            self.assertEqual(provider.diagnostics(), [])

    def test_wireless8k_24g_pids_use_0x66_framing_and_ack_handshake(self):
        for pid in sorted(V.WIRELESS_8K_PIDS):
            name = V.PIDS[pid]
            # Test both 63B raw un body (standard hi -> In callback) and 64B leading-rid variant.
            for payload in (reply_body(88, 0x10, rid=9), reply(88, 0x10, rid=9)):
                bus = FakeWireless8KBus(rid=9, reply_payloads=[payload])
                with self.subTest(pid=pid, payload_len=len(payload)), fixture(
                        inventory=[entry(pid, rid=9)], bus=bus):
                    status, = P().poll()
                self.assertEqual((status.name, status.level, status.charging, status.kind, status.online),
                                 (name, 88, True, "keyboard", True))
                self.assertFalse(status.charging_known)
                self.assertTrue(status.connection_known)
                self.assertEqual(status.verification_level, "C")
                self.assertEqual(bus.received_inners, [V.make_request(9)])
                self.assertEqual(bus.host_acks_received, 5)
                self.assertEqual(bus.direct_probes, [V.make_request(9)])
                self.assertEqual(bus.opened, bus.closed)

    def test_wireless8k_skips_bubble_packet_retries_dropped_ack_and_advances_sync(self):
        bubble = reply_body(99, rid=9, cmd=0xFE)
        real = reply_body(63, 0x00, rid=9)
        bus = FakeWireless8KBus(rid=9, reply_payloads=[bubble, real], drop_ack_on_frame=2)
        provider = P()
        with fixture(inventory=[entry(0x2A03, rid=9)], bus=bus):
            status1, = provider.poll()
        self.assertEqual((status1.level, status1.charging), (63, False))
        # Frame 2 was retried once -> 6 TX frames + 10 host ACKs (5 for bubble + 5 for real)
        # = 16 writes, plus one direct 64-byte probe before the framed fallback.
        self.assertEqual(bus.host_acks_received, 10)
        self.assertEqual(len(bus.writes), 17)
        self.assertEqual(bus.direct_probes, [V.make_request(9)])

        # Second poll advances syncFlag so frame 1 starts at sync=6 instead of repeating 1.
        bus2 = FakeWireless8KBus(rid=9, reply_payloads=[reply_body(62, 0x00, rid=9)])
        with fixture(inventory=[entry(0x2A03, rid=9)], bus=bus2):
            status2, = provider.poll()
        self.assertEqual(status2.level, 62)
        first_tx_parsed = V.w8k_parse_frame(bus2.writes[1][1], 9)
        self.assertEqual(first_tx_parsed[0], 6)

    def test_wireless8k_ack_timeout_and_corrupt_rx_checksum_fail_closed(self):
        bus_timeout = FakeWireless8KBus(rid=9, drop_all_acks=True)
        provider = P()
        with fixture(inventory=[entry(0x2A03, rid=9)], bus=bus_timeout):
            self.assertEqual(provider.poll(), [])
        self.assertEqual(provider.diagnostics(), [
            "VGN V4 8K frame ACK timeout",
            "VGN V4 direct 64B probe also returned no reply",
        ])
        self.assertEqual(len(bus_timeout.writes), V.W8K_MAX_FRAME_ATTEMPTS + 1)
        self.assertEqual(bus_timeout.opened, bus_timeout.closed)

        # Verify FIXED_FIRST_DIAGNOSTIC_PROVIDERS projects the actual ACK timeout as errorCode
        engine = server.BatteryEngine([], include_native=True)
        self.addCleanup(engine.close)
        engine._accept("vgn_v4_keyboard|r1", "vgn_v4_keyboard", [], server.utcnow(),
                       "pnp:usb\\vid_391d&pid_2a03\\1", 1, diagnostics=provider.diagnostics())
        self.assertEqual(engine._snapshot()["health"][0]["errorCode"], "VGN V4 8K frame ACK timeout")

        bus_corrupt = FakeWireless8KBus(rid=9, corrupt_rx_frame=3)
        provider2 = P()
        with fixture(inventory=[entry(0x2A03, rid=9)], bus=bus_corrupt):
            self.assertEqual(provider2.poll(), [])
        self.assertEqual(provider2.diagnostics(), [
            "VGN V4 no valid battery reply within deadline",
            "VGN V4 direct 64B probe also returned no reply",
        ])
        self.assertEqual(bus_corrupt.opened, bus_corrupt.closed)

    def test_direct_probe_short_write_and_asleep_zero_level_fail_closed_without_0x66_spam(self):
        # 1) Short write on 2.4G direct probe must NOT fall through to 5 Wireless8K 0x66 writes
        provider_short = P()
        with fixture(replies=[], inventory=[entry(0x2A03, rid=9)], write_result=12) as bus_short:
            self.assertEqual(provider_short.poll(), [])
        self.assertEqual(len(bus_short.writes), 1)
        self.assertEqual(provider_short.diagnostics(), ["VGN V4 short/failed battery query write"])
        self.assertEqual(bus_short.opened, bus_short.closed)

        # 2) Valid 0x87 battery reply reporting level == 0 (keyboard asleep) stops immediately without 0x66 spam
        provider_asleep = P()
        with fixture(replies=[reply(level=0, flags=0x00, rid=9)], inventory=[entry(0x2A03, rid=9)]) as bus_asleep:
            self.assertEqual(provider_asleep.poll(), [])
        self.assertEqual(len(bus_asleep.writes), 1)
        self.assertEqual(len(bus_asleep.reads), 1)
        self.assertEqual(provider_asleep.diagnostics(), ["VGN V4 keyboard asleep/offline; no new reading"])
        self.assertEqual(bus_asleep.opened, bus_asleep.closed)

    def test_inbound_checksum_not_strictly_required_matches_sdk_isValidResponse(self):
        raw = bytearray(reply(level=64, flags=0x00, rid=4))
        raw[63] ^= 0xFF
        self.assertEqual(V.parse_reply(bytes(raw), 4), (64, False))

    def test_stale_queued_replies_drained_before_query_write_without_zero_timeout(self):
        stale = [reply(level=12, rid=4), reply(level=99, rid=4, cmd=0xFE)]
        with fixture([reply(level=81, rid=4)], [entry(0x200B, rid=4)], drain=stale) as bus:
            status, = P().poll()
        self.assertEqual(status.level, 81)
        self.assertEqual(bus.drains, [64, 64, 64])
        self.assertEqual(len(bus.writes), 1)
        self.assertEqual(len(bus.reads), 1)

    def test_invalid_replies_bubbles_and_echo_rejected(self):
        for bad in (
            b"",
            bytes(64),
            V.make_request(9),
            reply(level=0),
            reply(level=101),
            reply(level=80, rid=5),
            reply(level=80, cmd=0xFE),
            reply(level=80, cmd=0x98),
            reply(level=80, cmd=0x94),
            reply(level=80, cmd=0x83),
            reply(level=80, param=0x01),
            reply(level=80, total=0x02),
            reply(level=80, cur=0x01),
            reply(level=80, data_len=1),
            reply(level=80, data_len=57),
            reply(level=80)[:63],
        ):
            with self.subTest(bad=bad[:10]), fixture([bad], [entry(0x200B, rid=9)]) as bus:
                self.assertEqual(P().poll(), [])
                self.assertEqual(len(bus.writes), 1)
                self.assertEqual(bus.opened, bus.closed)

    def test_unproven_descriptors_zero_rid_and_wrong_collections_never_open(self):
        for bad_inv in (
            [entry(product_id=0x2A01)],
            [entry(usage_page=0xFF00, usage=0x0001)],
            [entry(rid=0)],
            [entry(input_report_length=65, output_report_length=65,
                   input_report_sizes={"9": 65}, output_report_sizes={"9": 65})],
            [entry(input_report_sizes=None)],
            [entry(output_report_sizes=None)],
            [entry(output_report_sizes={"9": 64, "10": 64})],
            [entry(input_report_sizes={"10": 64}, output_report_sizes={"9": 64})],
            [entry(physical_id="collection:unknown")],
            [entry(pid=0x2A03, physical_id=r"pnp:usb\vid_391d&pid_2a04\0001")],
            [entry(), entry(path=b"dup")],
        ):
            with self.subTest(bad=bad_inv[0]), fixture([reply(80)], bad_inv) as bus:
                self.assertEqual(P().poll(), [])
                self.assertEqual(bus.opened, [])
                self.assertEqual(bus.writes, [])

    def test_io_and_short_write_failures_never_retry(self):
        with fixture([reply(80)], [entry(0x200B, rid=9)], write_result=63) as bus:
            self.assertEqual(P().poll(), [])
        self.assertEqual(len(bus.writes), 1)
        self.assertEqual(bus.reads, [])
        self.assertEqual(bus.opened, bus.closed)

        for fail in ("open", "write", "read"):
            with self.subTest(fail=fail), fixture([reply(80)], [entry(0x200B, rid=9)], fail=fail) as bus:
                self.assertEqual(P().poll(), [])
                self.assertEqual(bus.opened, bus.closed)

    def test_server_snapshot_sorts_active_health_ahead_of_no_devices(self):
        engine = server.BatteryEngine()
        try:
            for idx in range(90):
                engine.health[f"idle_{idx:02d}"] = {
                    "provider": f"idle_{idx:02d}",
                    "readerId": f"id-{idx:02d}",
                    "state": "no_devices",
                    "deviceCount": 0,
                    "scope": "provider",
                }
            engine.health["vgn_v4_keyboard|pnp:usb\\vid_391d&pid_2a03\\1"] = {
                "provider": "vgn_v4_keyboard",
                "readerId": "id-vgn",
                "state": "timeout",
                "deviceCount": 0,
                "errorCode": "timeout",
                "scope": "device",
            }
            snap = engine._snapshot(1, 1, True)
            self.assertEqual(snap["health"][0]["provider"], "vgn_v4_keyboard")
            self.assertEqual(snap["health"][0]["state"], "timeout")
            self.assertEqual(len(snap["health"]), 91)
        finally:
            engine.close()

    def test_hygiene_ast_guard_catches_blocking_zero_timeout_reads(self):
        tools_dir = Path(__file__).resolve().parents[2] / "tools"
        sys.path.insert(0, str(tools_dir))
        try:
            import check_code_hygiene as hygiene
            errs = []
            hygiene.check_provider_zero_timeout_reads(
                "dev.read(max(a, b),\n    0)\ndev.read(64, timeout_ms=0)\ndev.read(64, 1)\n",
                Path("engine/providers/sample.py"),
                errs,
            )
            self.assertEqual(len(errs), 2)
        finally:
            if str(tools_dir) in sys.path:
                sys.path.remove(str(tools_dir))

    def test_casefold_grouping_inventory_nonfinite_clock_and_guard_isolation(self):
        # None enumerate / non-dict / unhashable / NUL-path / mixed-case dup never open
        with patch.object(V.hidlist, "enumerate", return_value=None):
            self.assertEqual(P().poll(), [])

        bad_inv = [
            None,
            "bad",
            {"vendor_id": V.VID, "product_id": [0x2A03]},
            entry(0x200B, path=b"bad\x00path"),
            entry(0x200B, path="   "),
            entry(0x200B, physical_id=r"pnp:usb\vid_391d&pid_200b\u1" + "\x07"),
            # Mixed-case duplicate parent collapses into one ambiguous group
            entry(0x200B, physical_id=r"pnp:usb\vid_391d&pid_200b\dup", path=b"p1"),
            entry(0x200B, physical_id=r"PNP:USB\VID_391D&PID_200B\DUP", path=b"p2"),
        ]
        with patch.object(V.hidlist, "enumerate", side_effect=lambda v: bad_inv if v == V.VID else []), \
             patch.object(V.hid_guard, "open_device") as open_mock:
            self.assertEqual(P().poll(), [])
            open_mock.assert_not_called()

        # Non-finite monotonic clock aborts cleanly without raising ValueError from math.ceil(nan)
        with fixture([reply(80, rid=9)], [entry(0x200B, rid=9)]) as bus, \
             patch.object(V.time, "monotonic", return_value=float("nan")):
            prov_nan = P()
            self.assertEqual(prov_nan.poll(), [])
            self.assertTrue(any("non-finite monotonic clock" in d for d in prov_nan.diagnostics()))
        self.assertEqual(bus.opened, bus.closed)

        # HidWriteBlockedError on first keyboard does not abort sibling keyboard
        e1 = entry(0x200B, rid=9, physical_id=r"pnp:usb\vid_391d&pid_200b\u1", path=b"vgn-u1")
        e2 = entry(0x200B, rid=9, physical_id=r"pnp:usb\vid_391d&pid_200b\u2", path=b"vgn-u2")
        real_open = V.hid_guard.open_device

        def _flaky_open(name, allowed_paths=()):
            if allowed_paths == (b"vgn-u1",):
                raise V.hid_guard.HidWriteBlockedError("blocked")
            return real_open(name, allowed_paths=allowed_paths)

        with fixture([reply(79, rid=9)], [e1, e2]) as bus_iso, \
             patch.object(V.hid_guard, "open_device", side_effect=_flaky_open):
            res_iso = P().poll()
        self.assertEqual(len(res_iso), 1)
        self.assertEqual(res_iso[0].level, 79)
        self.assertEqual(bus_iso.opened, [b"vgn-u2"])


if __name__ == "__main__":
    unittest.main()

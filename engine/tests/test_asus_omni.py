"""Synthetic offline OMNI fixtures, not captured hardware replies."""
from contextlib import contextmanager
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ENGINE))
sys.path.insert(0, str(ENGINE / "tests"))
import _hidstub  # noqa: F401 -- before importing any provider
from providers import asus_omni as A

P = A.AsusOmniProvider
# Independent literal oracle; never built from provider constants/functions.
REQUEST = bytes.fromhex("03 12 07") + bytes(61)


def entry(physical="receiver-a", **changes):
    info = dict(vendor_id=0x0B05, product_id=0x1ACE, interface_number=2,
                usage_page=0xFF01, usage=1, physical_id=physical,
                path=(r"\\?\hid#vid_0b05&pid_1ace&mi_02&col03#" + physical).encode(),
                input_report_length=64, output_report_length=64,
                input_report_sizes={"3": 64}, output_report_sizes={"3": 64},
                input_report_proof="caps", output_report_proof="caps")
    info.update(changes)
    return info


def speednova_entry(physical="receiver-a", **changes):
    info = entry(physical)
    info.update(product_id=0x1AD0, path=info["path"].replace(b"pid_1ace", b"pid_1ad0", 1))
    info.update(changes)
    return info


def reply(level=77, charging=0):
    frame = [0] * 64
    frame[:3] = [3, 0x12, 7]
    # Adjacent bytes deliberately differ from the battery/charging fields.
    frame[4], frame[5], frame[6], frame[9], frame[10] = 31, level, 91, 0, charging
    return frame


class FakeBus:
    def __init__(self, frames, error_at="", error_type=OSError, written=64):
        self.frames = list(frames)
        self.error_at, self.error_type, self.written = error_at, error_type, written
        self.calls, self.opened, self.closed, self.writes, self.reads = [], [], [], [], []
        self.forbidden = []

    def fail(self, stage):
        if self.error_at == stage:
            raise self.error_type("synthetic-private-detail")

    def device(self):
        self.calls.append("device")
        self.fail("device")
        bus = self

        class Device:
            path = None

            def open_path(self, path):
                self.path = path
                bus.calls.append("open_path")
                bus.opened.append(path)
                bus.fail("open")

            def write(self, data):
                bus.calls.append("write")
                bus.writes.append((self.path, bytes(data)))
                bus.fail("write")
                return bus.written

            def read(self, length, timeout):
                bus.calls.append("read")
                bus.reads.append((self.path, length, timeout))
                bus.fail("read")
                return bus.frames.pop(0) if bus.frames else []

            def close(self):
                bus.calls.append("close")
                bus.closed.append(self.path)
                bus.fail("close")

            def __getattr__(self, name):
                def forbidden(*args, **kwargs):
                    bus.forbidden.append(name)
                    raise AssertionError("unexpected HID method: " + name)
                return forbidden

        return Device()


@contextmanager
def fixture(frames=(), inventory=None, **options):
    bus = FakeBus(frames, **options)
    with patch.object(A.hid, "device", bus.device), \
            patch.object(A.hidlist, "enumerate", return_value=[entry()] if inventory is None else inventory):
        try:
            yield bus
        finally:
            if bus.forbidden:
                raise AssertionError("forbidden HID calls: " + repr(bus.forbidden))
            for _, data in bus.writes:
                if (data != REQUEST or len(data) != 64
                        or data.startswith(bytes.fromhex("01 A0"))
                        or data.startswith(bytes.fromhex("03 7D"))):
                    raise AssertionError("only the literal battery query is allowed")
            if any((length, timeout) != (64, 300) for _, length, timeout in bus.reads):
                raise AssertionError("unexpected read budget")


class AsusOmniTests(unittest.TestCase):
    def test_ff_aa_history_expires_and_clears_on_removal(self):
        asleep = reply()
        asleep[1:3] = [0xFF, 0xAA]
        provider = P()
        for remove in (False, True):
            with fixture([reply(63)]), patch.object(A.time, "monotonic", return_value=10):
                fresh, = provider.poll()
            with fixture([asleep]), patch.object(A.time, "monotonic", return_value=309):
                cached, = provider.poll()
            self.assertEqual((fresh.level, cached.level, cached.online, cached.cached), (63, 63, False, True))
            self.assertFalse(cached.charging_known)
            if remove:
                with fixture(inventory=[]), patch.object(A.time, "monotonic", return_value=309):
                    self.assertEqual(provider.poll(), [])
            with fixture([asleep]), patch.object(A.time, "monotonic", return_value=310 if remove else 311):
                self.assertEqual(provider.poll(), [])

    def rejected(self, infos, reason):
        with fixture([reply()], infos) as bus:
            provider = P()
            self.assertEqual(provider.poll(), [])
            self.assertEqual(bus.calls, [])
            self.assertEqual(provider.diagnostics(), [reason])

    def test_exact_request_reply_fields_and_grade_c_mouse(self):
        self.assertEqual(bytes(A.make_request()), REQUEST)
        for container in (bytes, bytearray, list, tuple):
            for level, charging in ((1, 0), (77, 1), (100, 2), (85, 255)):
                with self.subTest(container=container, level=level, charging=charging), \
                        fixture([container(reply(level, charging))]) as bus:
                    self.assertEqual(A.parse_reply(container(reply(level, charging))), (level, charging > 0, ""))
                    status, = P().poll()
                    self.assertEqual((status.name, status.level, status.charging, status.source, status.kind),
                                     ("ROG OMNI 接收器（鼠标）", level, charging > 0, "asus_omni", "mouse"))
                    self.assertTrue(status.connection_known and status.charging_known)
                    self.assertEqual((status.physical_id, status.verification_level), ("receiver-a", "C"))
                    self.assertFalse(status.cached)
                    self.assertIsNone(status.dpi)
                    self.assertEqual(bus.writes, [(entry()["path"], REQUEST)])
                    self.assertEqual(bus.reads, [(entry()["path"], 64, 300)])
                    self.assertEqual(bus.calls, ["device", "open_path", "write", "read", "close"])

    def test_speednova_reads_only_the_proven_mouse_path(self):
        target = speednova_entry()
        siblings = [
            speednova_entry(usage_page=page, path=target["path"].replace(b"col03", route))
            for page, route in ((0xFF00, b"col02"), (0xFF02, b"col01"), (0xFFC0, b"col04"))
        ]
        # The prefix is from the upstream Harpe II Ace capture (HaloBattery PR #364).
        capture_prefix = bytes.fromhex("03 12 07 00 00 35 02 14 FD 0E 00 00")
        with fixture([capture_prefix + bytes(52)], siblings + [target]) as bus:
            status, = P().poll()
            self.assertEqual((status.name, status.kind, status.level, status.charging),
                             ("ROG SPEEDNOVA 8K 接收器（鼠标）", "mouse", 53, False))
            self.assertEqual((status.physical_id, status.verification_level), ("receiver-a", "C"))
            self.assertEqual(bus.opened, [target["path"]])
            self.assertEqual(bus.closed, [target["path"]])
            self.assertEqual(bus.writes, [(target["path"], REQUEST)])
            self.assertEqual(bus.reads, [(target["path"], 64, 300)])

    def test_speednova_requires_proven_reports_and_unique_route(self):
        target = speednova_entry()
        cases = [
            ([speednova_entry(input_report_sizes=None)], "OMNI report 03/64 unproven; not opened"),
            ([speednova_entry(output_report_sizes={"3": 65}, output_report_length=65)],
             "OMNI report 03/64 unproven; not opened"),
            ([speednova_entry(usage_page=0xFF00, path=target["path"].replace(b"col03", b"col02"))],
             "OMNI collection mismatch; not opened"),
            ([target, entry()], "OMNI collection ambiguous; not opened"),
            ([speednova_entry(product_id=0x1C69)], "OMNI identity mismatch; not opened"),
        ]
        for inventory, reason in cases:
            with self.subTest(reason=reason):
                self.rejected(inventory, reason)

    def test_charging_depends_only_on_byte10(self):
        frame = reply(charging=0)
        frame[9] = 255
        self.assertEqual(A.parse_reply(frame), (77, False, ""))

    def test_wrong_vid_pid_and_noninteger_identity_never_open(self):
        cases = [dict(vendor_id=0x0B06), dict(product_id=0x1ACF)]
        for field in ("vendor_id", "product_id"):
            cases += [{field: n} for n in (None, True, "0B05", [], {}, float(entry()[field]))]
        for changes in cases:
            with self.subTest(changes=changes):
                self.rejected([entry(**changes)], "OMNI identity mismatch; not opened")

    def test_exact_route_and_usage_no_other_collection_fallback(self):
        cases = [dict(usage_page=page) for page in (0xFF00, 0xFF02, 0xFFC0, 0x0059, 1)]
        cases += [dict(usage=value) for value in (0, 2, True, 1.0, None)]
        cases += [dict(interface_number=n) for n in (0, 1, 3, True, 2.0, None)]
        cases += [dict(path=entry()["path"].replace(old, new)) for old, new in (
            (b"mi_02", b"mi_01"), (b"col03", b"col01"), (b"col03", b"col02"),
            (b"col03", b"col030"), (b"col03", b"col03suffix"))]
        cases += [dict(path=value) for value in (None, b"", " ", b"bad\xff", 64, [], {},
                   b"mi_02&col03", b"hid#vendor#instance&mi_02&col03", entry()["path"] + b"\0")]
        for changes in cases:
            with self.subTest(changes=changes):
                self.rejected([entry(**changes)], "OMNI collection mismatch; not opened")
        # The presence of every alternative route cannot rescue a missing Col03.
        self.rejected([entry(usage_page=page) for page in (0xFF00, 0xFF02, 0xFFC0, 0x0059)],
                      "OMNI collection mismatch; not opened")

    def test_route_case_insensitive_bytes_or_string(self):
        for path in (entry()["path"].upper(), entry()["path"].decode().upper()):
            with fixture([reply()], [entry(path=path)]) as bus:
                self.assertEqual(len(P().poll()), 1)
                self.assertEqual(bus.opened, [path])

    def test_missing_fields_never_open(self):
        for field in entry():
            info = entry()
            del info[field]
            with self.subTest(field=field), fixture([reply()], [info]) as bus:
                provider = P()
                self.assertEqual(provider.poll(), [])
                self.assertEqual(bus.calls, [])
                self.assertTrue(provider.diagnostics())

    def test_parent_must_be_proven_and_nonempty(self):
        for physical in (None, "", " ", 1, True, [], {}, "collection:x", "COLLECTION:x"):
            with self.subTest(physical=physical):
                self.rejected([entry(physical_id=physical)], "OMNI USB parent unproven; not opened")

    def test_each_input_output_id_length_and_proof_gate_never_uses_maximum_alone(self):
        cases = []
        for direction in ("input", "output"):
            cases += [{direction + "_report_length": n} for n in (None, 0, 63, 4097, True, "64", 64.0)]
            cases += [{direction + "_report_sizes": sizes} for sizes in (
                None, {}, [], {3: 64}, {"03": 64}, {"3": 63}, {"3": 65}, {"4": 64},
                {"3": True}, {"3": 64.0}, {"3": "64"}, {"3": 64, "4": 65}, {"3": 64, "raw": 2})]
            cases += [{direction + "_report_proof": proof} for proof in (None, "failed", "maximum", [], {})]
            cases += [{direction + "_report_sizes": None, direction + "_report_proof": "descriptor",
                       "declared_report_sizes": {direction: {"3": 64}}}]
        for changes in cases:
            with self.subTest(changes=changes):
                self.rejected([entry(**changes)], "OMNI report 03/64 unproven; not opened")

    def test_other_proven_ids_do_not_replace_or_change_report03_length(self):
        info = entry(input_report_length=96, input_report_sizes={"3": 64, "4": 96},
                     output_report_length=96, output_report_sizes={"3": 64, "5": 96})
        for proof in ("caps", "descriptor"):
            info.update(input_report_proof=proof, output_report_proof=proof)
            with fixture([reply()], [info]) as bus:
                self.assertEqual(len(P().poll()), 1)
                self.assertEqual(bus.reads, [(info["path"], 64, 300)])

    def test_ambiguous_routes_refused_even_if_one_lacks_proof(self):
        for changes in ({}, dict(input_report_sizes=None), dict(output_report_sizes={"4": 64})):
            with self.subTest(changes=changes):
                self.rejected([entry(), entry(path=entry()["path"] + b"-second", **changes)],
                              "OMNI collection ambiguous; not opened")

    def test_valid_route_does_not_open_alternative_collections(self):
        infos = [entry()]
        infos += [entry(usage_page=page, path=entry()["path"].replace(b"col03", b"col02"))
                  for page in (0xFF00, 0xFF02, 0xFFC0, 0x0059)]
        with fixture([reply()], infos) as bus:
            self.assertEqual(len(P().poll()), 1)
            self.assertEqual(bus.opened, [entry()["path"]])

    def test_skip_other_reports_until_reads_two_three_or_four(self):
        other = reply()
        other[1:3] = [0x12, 8]
        for index in (2, 3, 4):
            with self.subTest(index=index), fixture([other] * (index - 1) + [reply()]) as bus:
                self.assertEqual(len(P().poll()), 1)
                self.assertEqual(len(bus.reads), index)
                self.assertEqual(len(bus.writes), 1)

    def test_fifth_packet_cannot_be_read_and_request_is_not_retried(self):
        other = reply()
        other[0] = 2
        with fixture([other] * 4 + [reply()]) as bus:
            provider = P()
            self.assertEqual(provider.poll(), [])
            self.assertEqual(provider.diagnostics(), ["OMNI no echo within read limit"])
            self.assertEqual((len(bus.reads), len(bus.writes), len(bus.frames)), (4, 1, 1))

    def test_timeout_stops_immediately_even_with_a_later_valid_frame(self):
        for timeout in ([], None, b""):
            with self.subTest(timeout=timeout), fixture([timeout, reply()]) as bus:
                provider = P()
                self.assertEqual(provider.poll(), [])
                self.assertEqual(provider.diagnostics(), ["OMNI no echo within read limit"])
                self.assertEqual((len(bus.reads), len(bus.writes), len(bus.frames)), (1, 1, 1))

    def test_device_error_empty_and_zero_or_out_of_range_never_create_reading(self):
        error, empty = reply(), reply()
        error[1:3], empty[1:4] = [0xFF, 0xAA], [0, 0, 0]
        cases = [(error, "OMNI mouse offline/asleep (FF AA)"), (empty, "OMNI empty reply or asleep; no new reading"),
                 ([0] * 64, "OMNI empty reply or asleep; no new reading"),
                 (reply(0, 0), "OMNI zero battery; no new reading"),
                 (reply(0, 1), "OMNI zero battery; no new reading"),
                 (reply(101), "OMNI battery out of range"), (reply(255), "OMNI battery out of range")]
        for frame, reason in cases:
            with self.subTest(reason=reason, frame=frame), fixture([frame, reply()]) as bus:
                self.assertIsNone(A.parse_reply(frame))
                provider = P()
                self.assertEqual(provider.poll(), [])
                expected = [reason, "OMNI empty reply or asleep; no new reading"] if frame is error else [reason]
                self.assertEqual(provider.diagnostics(), expected)
                self.assertEqual((len(bus.reads), len(bus.writes), len(bus.frames)), (1, 1, 1))

    def test_short_long_wrong_id_and_nonbyte_frames_skipped_not_coerced(self):
        wrong_id = reply()
        wrong_id[0] = 0
        frames = [reply()[:-1], reply() + [0], wrong_id, 64, True, "x" * 64, {}, object()]
        for offset in range(64):
            for value in (None, True, False, -1, 256, 77.0, "77", [], {}):
                frame = reply()
                frame[offset] = value
                frames.append(frame)
        for frame in frames:
            with self.subTest(frame=frame), fixture([frame, reply()]) as bus:
                self.assertIsNone(A.parse_reply(frame))
                self.assertEqual(len(P().poll()), 1)
                self.assertEqual((len(bus.reads), len(bus.writes)), (2, 1))
        for length in (1, 63, 65):
            frame = (reply() + [0])[:length]
            with self.subTest(length=length), fixture([frame] * 4) as bus:
                self.assertEqual(P().poll(), [])
                self.assertEqual((len(bus.reads), len(bus.writes)), (4, 1))

    def test_short_or_noninteger_write_is_failure_without_read_or_resend(self):
        for written in (None, 0, -1, 63, 65, True, 64.0):
            with self.subTest(written=written), fixture([reply()], written=written) as bus:
                provider = P()
                self.assertEqual(provider.poll(), [])
                self.assertEqual(provider.diagnostics(), ["OMNI battery query write failed; no retry"])
                self.assertEqual((len(bus.writes), len(bus.reads)), (1, 0))

    def test_backend_exceptions_fixed_private_safe_diagnostics_and_close(self):
        reasons = {"device": "OMNI open failed", "open": "OMNI open failed",
                   "write": "OMNI battery query write failed; no retry",
                   "read": "OMNI input read failed", "close": "OMNI HID handle close failed"}
        for stage, reason in reasons.items():
            for error_type in (OSError, ValueError, RuntimeError, TypeError):
                with self.subTest(stage=stage, error_type=error_type), \
                        fixture([reply()], error_at=stage, error_type=error_type) as bus:
                    provider = P()
                    self.assertEqual([s.level for s in provider.poll()], [77] if stage == "close" else [])
                    self.assertEqual(provider.diagnostics(), [reason])
                    self.assertEqual(bus.opened, bus.closed)
                    self.assertLessEqual(len(bus.writes), 1)
                    self.assertNotIn("synthetic-private-detail", str(provider.diagnostics()))

    def test_missing_backend_and_failed_enumeration_do_not_query(self):
        with patch.object(A, "hid", None), patch.object(A.hidlist, "enumerate") as enum:
            provider = P()
            self.assertEqual(provider.poll(), [])
            self.assertEqual(provider.diagnostics(), ["OMNI HID backend unavailable"])
            enum.assert_not_called()
        with fixture() as bus, patch.object(A.hidlist, "enumerate", side_effect=RuntimeError("private")):
            provider = P()
            self.assertEqual(provider.poll(), [])
            self.assertEqual(provider.diagnostics(), ["OMNI enumeration failed"])
            self.assertEqual(bus.calls, [])

    def test_two_parents_two_cards_and_one_request_each_per_poll(self):
        infos = [entry("one"), entry("two")]
        provider = P()
        for _ in range(2):
            with fixture([reply(77), reply(77, 1)], infos) as bus:
                statuses = provider.poll()
                self.assertEqual([s.level for s in statuses], [77, 77])
                self.assertEqual([s.physical_id for s in statuses], ["one", "two"])
                self.assertEqual(len({s.key for s in statuses}), 2)
                self.assertEqual(bus.opened, bus.closed)
                self.assertEqual(bus.writes, [(i["path"], REQUEST) for i in infos])

    def test_malformed_inventory_control_chars_and_negative_clock_skew_guards(self):
        self.assertFalse(A._receiver(None))
        self.assertFalse(A._collection(None))
        self.assertFalse(A._reports(None))
        self.assertFalse(A._collection(entry(path=entry()["path"] + b"\r\n")))
        self.assertFalse(A._collection(entry(product_id=float(0x1ACE))))

        self.rejected([entry(physical_id="receiver\na")], "OMNI USB parent unproven; not opened")

        with fixture([reply(77)], [None, "bad", entry()]) as bus:
            statuses = P().poll()
            self.assertEqual([s.level for s in statuses], [77])
            self.assertEqual(bus.opened, [entry()["path"]])

        # Negative monotonic skew discards stale asleep cache rather than treating it as fresh
        asleep = reply()
        asleep[1:3] = [0xFF, 0xAA]
        provider = P()
        with fixture([reply(63)]), patch.object(A.time, "monotonic", return_value=100):
            self.assertEqual([s.level for s in provider.poll()], [63])
        with fixture([asleep]), patch.object(A.time, "monotonic", return_value=50):
            self.assertEqual(provider.poll(), [])


def pair_entry(physical="receiver-a", **changes):
    info = dict(
        vendor_id=0x0B05,
        product_id=0x1ACE,
        interface_number=2,
        usage_page=0xFF02,
        usage=1,
        physical_id=physical,
        path=(r"\\?\hid#vid_0b05&pid_1ace&mi_02&col01#" + physical).encode(),
        input_report_length=64,
        output_report_length=64,
        input_report_sizes={"1": 64},
        output_report_sizes={"1": 64},
        input_report_proof="caps",
        output_report_proof="caps",
    )
    info.update(changes)
    return info


def make_pair_reply(*pids):
    frame = [0] * 64
    frame[0], frame[1] = 0x01, 0xA0
    for idx, pid in enumerate(pids):
        off = 5 + idx * 4
        frame[off], frame[off + 1] = pid & 0xFF, (pid >> 8) & 0xFF
    return frame


class AsusOmniDpiTests(unittest.TestCase):
    @staticmethod
    def _omni_bus(pair_pids=(0x1C0E,), level=86, charging=1, stages=(400, 800, 1600),
                  active_stage=2, stage_count_byte=3, write_return_for_stage=None):
        state = {
            "pair_pids": list(pair_pids),
            "active": active_stage,
            "stages": list(stages),
            "writes": [],
            "opened": [],
            "closed": [],
        }

        def factory():
            class Dev:
                path = None
                queue = []

                def open_path(self, path):
                    self.path = path
                    state["opened"].append(path)

                def write(self, data):
                    b = bytes(data)
                    state["writes"].append((self.path, b))
                    if len(b) == 64 and b[:2] == b"\x01\xA0":
                        self.queue = [make_pair_reply(*state["pair_pids"])]
                        return 64
                    if len(b) == 64 and b[:3] == b"\x03\x12\x07":
                        self.queue = [reply(level, charging)]
                        return 64
                    if len(b) == 64 and b[:3] == b"\x03\x12\x00":
                        f = [0] * 64
                        f[0], f[1], f[2] = 0x03, 0x12, 0x00
                        f[11] = 0
                        f[12] = state["active"]
                        f[19] = stage_count_byte
                        self.queue = [f]
                        return 64
                    if len(b) == 64 and b[:4] == b"\x03\x12\x04\x02":
                        f = [0] * 64
                        f[0], f[1], f[2], f[3] = 0x03, 0x12, 0x04, 0x02
                        for i, dpi in enumerate(state["stages"]):
                            raw = (dpi - 50) // 50
                            off = 5 + i * 4
                            f[off], f[off + 1] = raw & 0xFF, raw >> 8
                            f[off + 2], f[off + 3] = raw & 0xFF, raw >> 8
                        self.queue = [f]
                        return 64
                    if len(b) == 64 and b[:5] == b"\x03\x51\x31\x09\x00":
                        if write_return_for_stage is not None:
                            return write_return_for_stage
                        state["active"] = b[5]
                        f = [0] * 64
                        f[0], f[1], f[2], f[3], f[4], f[5] = 0x03, 0x51, 0x31, 0x09, 0x00, b[5]
                        self.queue = [f]
                        return 64
                    return 0

                def read(self, length, timeout):
                    return self.queue.pop(0) if self.queue else []

                def close(self):
                    state["closed"].append(self.path)

            return Dev()

        return factory, state

    def test_pair_parser_handles_combo_duplicate_unknown_and_truncated(self):
        self.assertEqual(A.parse_omni_mouse_pid(make_pair_reply(0x1C0E)), 0x1C0E)
        # Keyboard (0x1C12) + paired OMNI mouse (0x1C0E) returns exact mouse PID
        self.assertEqual(A.parse_omni_mouse_pid(make_pair_reply(0x1C12, 0x1C0E)), 0x1C0E)
        self.assertIsNone(A.parse_omni_mouse_pid(make_pair_reply()))
        self.assertIsNone(A.parse_omni_mouse_pid(make_pair_reply(0x1C6B)))
        self.assertIsNone(A.parse_omni_mouse_pid(make_pair_reply(0x1C0E, 0x1C0E)))
        non_zero_tail = [0xFF] * 64
        non_zero_tail[0], non_zero_tail[1] = 0x01, 0xA0
        self.assertIsNone(A.parse_omni_mouse_pid(non_zero_tail))

    def test_paired_keris_ii_origin_upgrades_name_and_reads_dynamic_dpi_without_extra_diag(self):
        inv = [pair_entry(), entry()]
        factory, state = self._omni_bus(pair_pids=(0x1C0E,), level=86, charging=1,
                                        stages=(400, 800, 1600), active_stage=2, stage_count_byte=3)
        provider = P()
        with patch.object(A.hid, "device", factory), patch.object(A.hidlist, "enumerate", return_value=inv):
            status, = provider.poll()
        self.assertEqual(status.name, "ROG Keris II Origin")
        self.assertEqual((status.level, status.charging, status.verification_level), (86, True, "C"))
        self.assertEqual(status.dpi["stages"], [400, 800, 1600])
        self.assertEqual(status.dpi["current"], 800)
        self.assertEqual(status.dpi["activeStageIndex"], 1)
        self.assertEqual((status.dpi["minDpi"], status.dpi["maxDpi"], status.dpi["stepDpi"]), (100, 42000, 50))
        self.assertTrue(status.dpi["canSet"] and not status.dpi["canEditValue"])
        self.assertEqual(status.dpi_target["pair_pid"], 0x1C0E)
        self.assertEqual(provider.diagnostics(), [])
        self.assertEqual(state["opened"], state["closed"])

    def test_missing_col01_proof_or_unknown_pair_falls_back_cleanly(self):
        unproven = [pair_entry(input_report_sizes={"3": 64}, input_report_length=64), entry()]
        factory1, state1 = self._omni_bus(pair_pids=(0x1C0E,))
        prov1 = P()
        with patch.object(A.hid, "device", factory1), patch.object(A.hidlist, "enumerate", return_value=unproven):
            st1, = prov1.poll()
        self.assertEqual(st1.name, "ROG OMNI 接收器（鼠标）")
        self.assertIsNone(st1.dpi)
        self.assertIsNone(st1.dpi_target)
        self.assertEqual(prov1.diagnostics(), [])
        self.assertEqual(len(state1["writes"]), 1)

        unknown = [pair_entry(), entry()]
        factory2, state2 = self._omni_bus(pair_pids=(0x1C6B,))
        prov2 = P()
        with patch.object(A.hid, "device", factory2), patch.object(A.hidlist, "enumerate", return_value=unknown):
            st2, = prov2.poll()
        self.assertEqual(st2.name, "ROG OMNI 接收器（鼠标）")
        self.assertIsNone(st2.dpi)
        self.assertEqual(prov2.diagnostics(), [])
        self.assertEqual(len(state2["writes"]), 2)

    def test_read_dpi_disabled_still_names_mouse_but_skips_dpi_queries(self):
        inv = [pair_entry(), entry()]
        factory, state = self._omni_bus(pair_pids=(0x1C0E,))
        provider = P()
        provider._read_dpi_enabled = False
        with patch.object(A.hid, "device", factory), patch.object(A.hidlist, "enumerate", return_value=inv):
            status, = provider.poll()
        self.assertEqual(status.name, "ROG Keris II Origin")
        self.assertIsNone(status.dpi)
        self.assertEqual(len(state["writes"]), 2)

    def test_set_device_dpi_stage_switch_mismatch_and_red_line_1(self):
        inv = [pair_entry(), entry()]
        factory, state = self._omni_bus(pair_pids=(0x1C0E,), stages=(400, 800, 1600),
                                        active_stage=2, stage_count_byte=3)
        provider = P()
        with patch.object(A.hid, "device", factory), patch.object(A.hidlist, "enumerate", return_value=inv):
            status, = provider.poll()
        token = status.dpi["targetToken"]
        target = status.dpi_target

        # 1. Happy path stage switch 800 -> 1600 (stage 3)
        with patch.object(A.hid, "device", factory):
            res = provider.set_device_dpi(inv, target, 1600, 800, token)
        self.assertEqual((res["success"], res["confirmedDpi"], res["outcomeUnknown"], res["error"]),
                         (True, 1600, False, None))
        self.assertEqual(res["dpi"]["activeStageIndex"], 2)
        self.assertTrue(any(w[1][:6] == b"\x03\x51\x31\x09\x00\x03" for w in state["writes"]))

        # 2. Live pair_pid mismatch blocks before touching Col03
        factory_mismatch, state_mismatch = self._omni_bus(pair_pids=(0x1B65,), stages=(400, 800, 1600),
                                                          active_stage=3, stage_count_byte=3)
        with patch.object(A.hid, "device", factory_mismatch):
            bad = provider.set_device_dpi(inv, target, 800, 1600, token)
        self.assertEqual((bad["success"], bad["error"], bad["outcomeUnknown"]),
                         (False, "dpi_target_changed", False))
        self.assertEqual(len(state_mismatch["writes"]), 1)

        # 3. Red-Line-1: zero/negative/bool write fails closed (outcomeUnknown=False); partial write stays unknown
        next_token = res["dpi"]["targetToken"]
        for zero_ret in (0, -1, False):
            factory_zero, _ = self._omni_bus(pair_pids=(0x1C0E,), stages=(400, 800, 1600),
                                             active_stage=3, stage_count_byte=3, write_return_for_stage=zero_ret)
            with patch.object(A.hid, "device", factory_zero):
                r_zero = provider.set_device_dpi(inv, res["dpi_target"] if "dpi_target" in res else target,
                                                 800, 1600, next_token)
            self.assertEqual((r_zero["success"], r_zero["error"], r_zero["outcomeUnknown"]),
                             (False, "dpi_write_failed", False), zero_ret)

        factory_part, _ = self._omni_bus(pair_pids=(0x1C0E,), stages=(400, 800, 1600),
                                         active_stage=3, stage_count_byte=3, write_return_for_stage=12)
        with patch.object(A.hid, "device", factory_part):
            r_part = provider.set_device_dpi(inv, target, 800, 1600, next_token)
        self.assertEqual((r_part["success"], r_part["error"], r_part["outcomeUnknown"]),
                         (False, "dpi_readback_unconfirmed", True))


if __name__ == "__main__":
    unittest.main()

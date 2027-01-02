"""Synthetic BITMOUSE fixtures from ATK Hub 3.2.31; no vendor execution."""
from contextlib import contextmanager
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import battery_hid as H
from providers import pulsar as P
from test_new_brands import FakeHid
import test_pulsar as L

REQUEST = [0x08, 0x7D, 0x72, 0x02, 0x00, 0x01, 0x07, 0x01] + [0] * 56
CHARGING_REQUEST = [0x08, 0x85, 0x72, 0x02, 0x00, 0x01, 0x0F, 0x01] + [0] * 56


def entry(physical="nano-a", report_id=8, length=64, **changes):
    info = dict(vendor_id=0x373B, product_id=0x1216, usage_page=0xFF05, usage=1,
                input_report_length=length, output_report_length=64,
                input_report_sizes={str(report_id): length}, output_report_sizes={"8": 64},
                path=(physical + "-ff05").encode(), physical_id=physical,
                product_string="NK mouse NANO dongle", serial_number="shared")
    info.update(changes)
    return info


def reply(level=73, report_id=8, length=64, status=0, command=7, data_length=1):
    payload = [0x72, status, 0, 1, command, data_length, level] + [0] * (length - 8)
    return ([report_id] if report_id else []) + payload


@contextmanager
def fixture(frames=(), inventory=None, **kwargs):
    bus = FakeHid(frames, **kwargs)
    infos = [entry()] if inventory is None else inventory
    with patch.object(H, "hid", bus), patch.object(P, "hid", bus), \
            patch.object(H.hidlist, "enumerate", side_effect=lambda vid=0: [
                d for d in infos if not vid or d["vendor_id"] == vid]), \
            patch.object(H, "time", SimpleNamespace(monotonic=lambda: bus.now)), \
            patch.object(P, "output_length", side_effect=AssertionError("legacy probe")), \
            patch.object(P, "_capture_dpi", side_effect=AssertionError("DPI query")):
        yield bus


class AtkNanoTests(unittest.TestCase):
    def test_public_proof_failures_do_not_add_io(self):
        cases = [([entry(input_report_sizes=None)], "NANO input report unproven"),
                 ([entry(input_report_sizes={"256": 64})], "NANO input report ID invalid"),
                 ([entry(path=b"")], "NANO collection missing or ambiguous"),
                 ([entry(), entry(path=b"duplicate")], "NANO input report unproven"),
                 ([entry(usage_page=0xFFB1)], "NANO input report unproven"),
                 ([entry(output_report_sizes={"8": 63})], "NANO report IDs/lengths unproven"),
                 ([entry(physical_id="collection:unresolved")], "NANO physical parent unproven")]
        for infos, reason in cases:
            with self.subTest(reason=reason, infos=infos), fixture([reply()], infos) as bus:
                provider = P.PulsarProvider()
                self.assertEqual(provider.poll(), [])
            self.assertEqual((bus.opened, bus.writes, bus.reads, bus.closed), ([], [], [], []))
            self.assertEqual(provider.reader_diagnostics(), [reason])

    def test_public_query_failures_keep_one_request_and_existing_reads(self):
        cases = [({}, [], ["NANO no valid battery reply"], 1, 1),
                 ({}, [reply(length=8)], ["NANO input report length rejected",
                                         "NANO no valid battery reply"], 1, 2),
                 ({}, [reply(command=0)], ["NANO battery reply rejected",
                                          "NANO no valid battery reply"], 1, 2),
                 ({"write_result": 63}, [], ["NANO query write short/failed"], 1, 0),
                 ({"error_at": "open"}, [], ["NANO battery I/O failed"], 0, 0),
                 ({"error_at": "write"}, [], ["NANO battery I/O failed"], 1, 0),
                 ({"error_at": "read"}, [], ["NANO battery I/O failed"], 1, 1)]
        for options, frames, reasons, writes, reads in cases:
            with self.subTest(options=options, reasons=reasons), fixture(frames, **options) as bus:
                provider = P.PulsarProvider()
                self.assertEqual(provider.poll(), [])
            self.assertEqual(bus.writes, [(entry()["path"], REQUEST)] * writes)
            self.assertEqual(len(bus.reads), reads)
            self.assertEqual(bus.opened, bus.closed)
            self.assertEqual(provider.reader_diagnostics(), reasons)

    def test_public_enumeration_and_close_failures_use_existing_operations(self):
        with fixture() as bus:
            enumerate_infos = H.hidlist.enumerate
            nano_enumerations = []

            def enumerate_once_then_fail(vid=0):
                if vid == 0x373B:
                    nano_enumerations.append(vid)
                    if len(nano_enumerations) == 2:
                        raise OSError("PRIVATE enumeration exception")
                return enumerate_infos(vid)

            with patch.object(H.hidlist, "enumerate", side_effect=enumerate_once_then_fail):
                provider = P.PulsarProvider()
                self.assertEqual(provider.poll(), [])
            self.assertEqual(len(nano_enumerations), 2)
            self.assertEqual((bus.opened, bus.writes, bus.reads), ([], [], []))
            self.assertEqual(provider.reader_diagnostics(), ["NANO enumeration failed"])

        with fixture([reply()]) as bus:
            make_device = bus.device

            def close_failing_device():
                dev = make_device()
                close = dev.close

                def fail_close():
                    close()
                    raise OSError("PRIVATE close exception")

                dev.close = fail_close
                return dev

            with patch.object(bus, "device", side_effect=close_failing_device):
                provider = P.PulsarProvider()
                status, = provider.poll()
            self.assertEqual(status.level, 73)
            self.assertEqual(bus.writes, [(entry()["path"], REQUEST), (entry()["path"], CHARGING_REQUEST)])
            self.assertEqual(len(bus.reads), 2)
            self.assertEqual(bus.opened, bus.closed)
            self.assertEqual(provider.reader_diagnostics(), ["NANO handle close failed"])

    def test_public_diagnostics_clear_on_success_including_zero(self):
        provider = P.PulsarProvider()
        for level in (73, 0):
            with fixture():
                self.assertEqual(provider.poll(), [])
            self.assertEqual(provider.reader_diagnostics(), ["NANO no valid battery reply"])
            with fixture([reply(level)]) as bus:
                status, = provider.poll()
            self.assertEqual(status.level, level)
            self.assertEqual(provider.reader_diagnostics(), [])
            self.assertEqual(bus.writes, [(entry()["path"], REQUEST), (entry()["path"], CHARGING_REQUEST)])
            self.assertIsNone(status.dpi)
            self.assertIsNone(status.dpi_target)

    def test_public_projection_whitelists_fixed_text_and_reads_diagnostics_once(self):
        private = "PRIVATE path serial product exception packet 08 7D 72"
        proof = "report IDs/lengths unknown or incompatible: nothing sent"
        lines = [private, None, 73, "battery I/O failed; connection unknown " + private,
                 "NANO requires one proven input report: nothing sent " + private,
                 proof + "; " + private, "missing or ambiguous eligible collection: nothing sent",
                 "battery I/O failed; connection unknown"]
        with fixture([reply()]) as bus, patch.object(P, "AtkNanoProvider") as factory:
            nano = factory.return_value
            nano.poll.return_value = []
            nano.diagnostics.return_value = lines
            provider = P.PulsarProvider()
            self.assertEqual(provider.poll(), [])
        factory.assert_called_once_with()
        nano.poll.assert_called_once_with()
        nano.diagnostics.assert_called_once_with()
        self.assertEqual((bus.opened, bus.writes, bus.reads), ([], [], []))
        self.assertEqual(provider.reader_diagnostics(), ["NANO report IDs/lengths unproven",
                         "NANO collection missing or ambiguous", "NANO battery I/O failed"])
        self.assertIn(private, provider.diagnostics())  # Private logs stay separate.
        self.assertNotIn(private, repr(provider.reader_diagnostics()))

    def test_mixed_inventory_keeps_legacy_diagnostics_and_exact_io_trace(self):
        # The NANO branch must not alter another model's diagnostics, probes,
        # requests, reads or DPI, even when both readers share a parent poll.
        legacy = L.diagnostic_info()
        legacy_script = L.length_calls(legacy, 17, 17) + L.battery_calls(
            legacy, [L.reply(61)], True)
        for nano_frames, nano_reasons in (([], ["NANO no valid battery reply"]),
                                          ([reply(0)], [])):
            nano = entry()
            nano_script = [(("device",), None), (("open", nano["path"]), None),
                           (("write", tuple(REQUEST)), 64),
                           (("read", 64, 1000), nano_frames[0] if nano_frames else [])]
            if nano_frames:
                nano_script += [(("write", tuple(CHARGING_REQUEST)), 64),
                                (("read", 64, 250), [])]
            nano_script += [(("close",), None)]
            for mixed in (False, True):
                infos = [nano, legacy] if mixed else [legacy]
                script = legacy_script + (nano_script if mixed else [])
                with self.subTest(mixed=mixed, nano_reasons=nano_reasons), \
                        L.diagnostic_hid(infos, script), \
                        patch.object(H, "time", SimpleNamespace(monotonic=lambda: 0)), \
                        patch.object(P, "_capture_dpi", return_value=(None, None)) as dpi:
                    provider = P.PulsarProvider()
                    statuses = provider.poll()
                self.assertEqual([s.level for s in statuses],
                                 ([61, 0] if nano_frames else [61]) if mixed else [61])
                self.assertEqual(provider.reader_diagnostics(),
                                 ["valid battery reply"] + (nano_reasons if mixed else []))
                dpi.assert_called_once_with(legacy, provider._dpi_cache)

    def test_exact_request_and_descriptor_selected_input_id(self):
        self.assertEqual(P.make_nano_request(), REQUEST)
        self.assertEqual(REQUEST[1], sum(REQUEST[2:]) & 255)
        for report_id in (0, 1, 8, 85, 255):
            for length in (8, 32, 64):
                for level in (0, 73, 100):
                    info = entry(report_id=report_id, length=length)
                    with self.subTest(id=report_id, length=length, level=level), fixture(
                            [reply(level, report_id, length)], [info]) as bus:
                        status, = P.PulsarProvider().poll()
                    self.assertEqual((status.level, status.kind, status.verification_level),
                                     (level, "mouse", "C"))
                    self.assertEqual(status.name, "ATK / VXE NANO receiver")
                    self.assertFalse(status.charging_known)
                    self.assertTrue(status.connection_known)
                    self.assertIsNone(status.dpi)
                    self.assertIsNone(status.dpi_target)
                    self.assertEqual(bus.writes, [(info["path"], REQUEST), (info["path"], CHARGING_REQUEST)])
                    self.assertEqual(bus.reads[0][0], length - (report_id == 0))
                    self.assertEqual(bus.opened, bus.closed)

    def test_missing_ambiguous_or_incompatible_descriptors_never_open(self):
        changes = [dict(input_report_length=n) for n in (None, True, 0, 7, 65)]
        changes += [dict(output_report_length=n) for n in (None, True, 0, 63, 65)]
        changes += [dict(input_report_sizes=s) for s in (
            None, {}, {"8": 63}, {"8": True}, {"8": 64, "9": 64},
            {"-1": 64}, {"256": 64}, {"08": 64}, {8: 64}, {"x": 64})]
        changes += [dict(output_report_sizes=s) for s in (
            None, {}, {"0": 64}, {"8": 63}, {"8": True}, {"8": 64, "9": 65})]
        for change in changes:
            with self.subTest(change=change), fixture([reply()], [entry(**change)]) as bus:
                self.assertEqual(P.PulsarProvider().poll(), [])
            self.assertEqual(bus.opened, [])
            self.assertEqual(bus.writes, [])

    def test_exact_identity_collection_and_uniqueness_without_fallback(self):
        changes = [dict(vendor_id=0), dict(product_id=0x1217), dict(usage=2),
                   dict(path=b""), dict(physical_id="collection:unresolved")]
        changes += [dict(usage_page=page) for page in (1, 0xFF02, 0xFF04, 0xFFB1, 0xFFB3)]
        inventories = [[entry(**change)] for change in changes]
        inventories += [[entry(), entry(path=b"ambiguous")],
                        [entry(input_report_sizes=None), entry(usage_page=0xFF02, usage=2,
                                                               path=b"legacy-fallback")]]
        for inventory in inventories:
            with self.subTest(inventory=inventory), fixture([reply()], inventory) as bus:
                self.assertEqual(P.PulsarProvider().poll(), [])
            self.assertEqual(bus.opened, [])
            self.assertEqual(bus.writes, [])

    def test_bad_replies_never_become_readings(self):
        frames = [[], REQUEST, reply(report_id=9), reply(length=8), reply(length=65),
                  reply(-1), reply(101), reply(255), reply(command=0), reply(command=15),
                  reply(status=1), reply(status=2), reply(status=0x73), reply(status=255),
                  reply(data_length=0), reply(data_length=58)]
        for frame in frames:
            with self.subTest(frame=frame[:8]), fixture([frame]) as bus:
                self.assertEqual(P.PulsarProvider().poll(), [])
            self.assertEqual(bus.writes, [(entry()["path"], REQUEST)])
            self.assertEqual(bus.opened, bus.closed)

    def test_only_battery_query_despite_other_reports_and_firmware_collections(self):
        commands = (1, 2, 3, 5, 6, 10, 11, 12, 13, 15, 19, 20, 21, 22, 24,
                    27, 31, 33, 34, 37, 39, 0x82, 0x83, 0x85, 0xAA, 0xAB,
                    0xAC, 0xAE, 0xAF, 0xB7)
        infos = [entry(usage_page=0xFFB1, path=b"dfu-control"),
                 entry(usage_page=0xFFB3, path=b"dfu-data"), entry()]
        with fixture([reply(command=cmd) for cmd in commands] + [reply(62)], infos) as bus:
            status, = P.PulsarProvider().poll()
        self.assertEqual(status.level, 62)
        self.assertEqual(bus.opened, [entry()["path"]])
        self.assertEqual(bus.writes, [(entry()["path"], REQUEST), (entry()["path"], CHARGING_REQUEST)])

    def test_silence_and_streams_are_bounded_without_retry(self):
        for frames in ([], [reply(command=0)] * 100):
            for read_ms in (0, 240):
                with self.subTest(read_ms=read_ms), fixture(frames, read_ms=read_ms) as bus:
                    self.assertEqual(P.PulsarProvider().poll(), [])
                self.assertLessEqual(bus.now, 1.001)
                self.assertLessEqual(len(bus.reads), 32)
                self.assertEqual(bus.writes, [(entry()["path"], REQUEST)])
                self.assertEqual(bus.opened, bus.closed)

    def test_short_writes_and_io_errors_close_without_retry(self):
        cases = [dict(write_result=n) for n in (-1, 0, 63)]
        cases += [dict(error_at=where) for where in ("open", "write", "read")]
        for case in cases:
            with self.subTest(case=case), fixture([reply()], **case) as bus:
                self.assertEqual(P.PulsarProvider().poll(), [])
            self.assertLessEqual(len(bus.writes), 1)
            self.assertEqual(bus.opened, bus.closed)

    def test_two_receivers_keep_separate_identity_and_input_contracts(self):
        infos = [entry("one", report_id=0, length=8), entry("two", report_id=85)]
        with fixture([reply(20, 0, 8), [], reply(90, 85), []], infos):
            first = P.PulsarProvider().poll()
        with fixture([reply(90, 85), [], reply(20, 0, 8), []], list(reversed(infos))):
            second = P.PulsarProvider().poll()
        self.assertEqual([s.level for s in first], [20, 90])
        self.assertEqual(len({s.key for s in first}), 2)
        self.assertEqual({s.key for s in first}, {s.key for s in second})

    def test_11dc_8k_nano_uses_bitmouse_path_and_supports_confirmed_windows_report(self):
        info = entry("nk8k-a", product_id=0x11DC, product_string="NK_MOUSE_8K_NANO_DONGLE")
        with fixture([reply(77), reply(0, command=0x0F)], [info]) as bus:
            status, = P.PulsarProvider().poll()
        self.assertEqual((status.level, status.kind, status.verification_level, status.name,
                          status.charging, status.charging_known),
                         (77, "mouse", "C", "ATK / VXE 8K NANO receiver", False, True))
        self.assertIsNone(status.dpi)
        self.assertEqual(bus.writes, [(info["path"], REQUEST), (info["path"], CHARGING_REQUEST)])
        # Confirmed repeated-Input-08 Windows report path works on 373B:11DC as on 373B:1216.
        confirmed = entry(
            "nk8k-confirmed",
            product_id=0x11DC,
            product_string="NK_MOUSE_8K_NANO_DONGLE",
            input_report_sizes=None,
            output_report_sizes={"8": 64},
            input_report_length=64,
            output_report_length=64,
            report_descriptor_error="collection maximum mismatch",
            declared_report_sizes={"input": {"8": 127}, "output": {"8": 64}, "feature": {}},
            nano_windows_report_confirmed=True,
        )
        with fixture([reply(64)], [confirmed]) as bus:
            status, = P.PulsarProvider().poll()
        self.assertEqual((status.level, status.name), (64, "ATK / VXE 8K NANO receiver"))
        # Unproven 11DC must never fall back to legacy FF02 CompX.
        unproven = [entry("nk8k-b", product_id=0x11DC, input_report_sizes=None),
                    entry("nk8k-b", product_id=0x11DC, usage_page=0xFF02, usage=2, path=b"nk8k-ff02")]
        with fixture([reply()], unproven) as bus:
            provider = P.PulsarProvider()
            self.assertEqual(provider.poll(), [])
        self.assertEqual((bus.opened, bus.writes, bus.reads), ([], [], []))
        self.assertEqual(provider.reader_diagnostics(), ["NANO input report unproven"])

    def test_12f5_dongle_m1_uses_bitmouse_path_and_never_falls_back_to_compx(self):
        info = entry("m1-a", product_id=0x12F5, product_string="Wireless mouse 8k dongle-M1")
        with fixture([reply(84)], [info]) as bus:
            status, = P.PulsarProvider().poll()
        self.assertEqual((status.level, status.kind, status.verification_level, status.name),
                         (84, "mouse", "C", "ATK 8K dongle-M1"))
        self.assertFalse(status.charging_known)
        self.assertIsNone(status.dpi)
        self.assertEqual(bus.writes, [(info["path"], REQUEST), (info["path"], CHARGING_REQUEST)])
        # Unproven 12F5 must never fall back to legacy FF02 CompX even if an FF02 collection exists.
        unproven = [entry("m1-b", product_id=0x12F5, input_report_sizes=None),
                    entry("m1-b", product_id=0x12F5, usage_page=0xFF02, usage=2, path=b"m1-ff02")]
        with fixture([reply()], unproven) as bus:
            provider = P.PulsarProvider()
            self.assertEqual(provider.poll(), [])
        self.assertEqual((bus.opened, bus.writes, bus.reads), ([], [], []))
        self.assertEqual(provider.reader_diagnostics(), ["NANO input report unproven"])

    def test_1216_confirmed_windows_repeated_63b_input_08_reads_and_keeps_gates(self):
        # Exact #1174 hardware descriptor & reply shape (63%)
        confirmed = entry(
            "nano-1174",
            input_report_sizes=None,
            output_report_sizes={"8": 64},
            input_report_length=64,
            output_report_length=64,
            report_descriptor_error="collection maximum mismatch",
            declared_report_sizes={"input": {"8": 127}, "output": {"8": 64}, "feature": {}},
            nano_windows_report_confirmed=True,
        )
        snapshot = dict(confirmed)
        with fixture([reply(63)], [confirmed]) as bus:
            status, = P.PulsarProvider().poll()
        self.assertEqual((status.level, status.name), (63, "ATK / VXE NANO receiver"))
        self.assertEqual(confirmed, snapshot)  # caller's inventory dict is never mutated
        self.assertEqual(bus.writes, [(confirmed["path"], REQUEST), (confirmed["path"], CHARGING_REQUEST)])

        # Without explicit confirmation or with wrong PID/declared sizes, fail closed
        for bad in (
            dict(confirmed, nano_windows_report_confirmed=False),
            dict(confirmed, product_id=0x12F5),
            dict(confirmed, declared_report_sizes={"input": {"8": 128}, "output": {"8": 64}}),
            dict(confirmed, input_report_sizes={"8": 64}),
        ):
            with self.subTest(bad=bad), fixture([reply(63)], [bad]) as bad_bus:
                if bad.get("input_report_sizes") is None:
                    self.assertEqual(P.PulsarProvider().poll(), [])
                    self.assertEqual(bad_bus.opened, [])

    def test_charging_query_0x0f_parses_known_values_and_degrades_gracefully(self):
        self.assertEqual(P.make_nano_charging_request(), CHARGING_REQUEST)
        self.assertEqual(CHARGING_REQUEST[1], sum(CHARGING_REQUEST[2:]) & 255)
        # Golden vector comparison against 0x07: only checksum (byte 1) and opcode (byte 6) differ.
        diffs = [(i, REQUEST[i], CHARGING_REQUEST[i]) for i in range(64) if REQUEST[i] != CHARGING_REQUEST[i]]
        self.assertEqual(diffs, [(1, 0x7D, 0x85), (6, 0x07, 0x0F)])
        # Out-of-order / late frame isolation between 0x07 and 0x0F.
        self.assertIsNone(P.parse_nano_reply(reply(1, command=0x0F), 8))
        self.assertIsNone(P.parse_nano_charging_reply(reply(1, command=0x07), 8))
        for val, expected in ((0, False), (1, True)):
            with self.subTest(charging_val=val), fixture(
                    [reply(57), reply(val, command=0x0F)]) as bus:
                provider = P.PulsarProvider()
                status, = provider.poll()
            self.assertEqual((status.level, status.charging, status.charging_known),
                             (57, expected, True))
            self.assertEqual(provider.reader_diagnostics(), [])
            self.assertEqual(bus.writes, [(entry()["path"], REQUEST), (entry()["path"], CHARGING_REQUEST)])

        # Multi-receiver sequential poll must never leak charging_known across receivers.
        infos = [entry("one"), entry("two", product_id=0x12F5, product_string="Wireless mouse 8k dongle-M1")]
        with fixture([reply(57), reply(1, command=0x0F), reply(84), []], infos):
            statuses = P.PulsarProvider().poll()
        self.assertEqual([(s.level, s.charging, s.charging_known) for s in statuses],
                         [(57, True, True), (84, False, False)])

        # Invalid/error/out-of-range 0x0F replies degrade gracefully to charging_known=False
        # without dropping the valid 0x07 battery reading or emitting error diagnostics.
        for bad_charge in (
            [],
            reply(2, command=0x0F),
            reply(255, command=0x0F),
            reply(1, command=0x0F, status=0xFF),
            reply(1, command=0x0F, data_length=0),
            reply(1, command=0x07),
        ):
            with self.subTest(bad_charge=bad_charge[:8]), fixture(
                    [reply(63), bad_charge]) as bus:
                provider = P.PulsarProvider()
                status, = provider.poll()
            self.assertEqual((status.level, status.charging, status.charging_known),
                             (63, False, False))
            self.assertEqual(provider.reader_diagnostics(), [])

        # When 0x07 fails, 0x0F is never sent.
        with fixture([]) as bus:
            self.assertEqual(P.PulsarProvider().poll(), [])
        self.assertEqual(bus.writes, [(entry()["path"], REQUEST)])

    def test_1300_atk_a9_plus_nk_wired_nano_reads_battery_and_charging(self):
        confirmed = entry(
            "a9-plus-wired",
            product_id=0x1300,
            product_string="ATK A9 PLUS 2.0 NK",
            input_report_sizes=None,
            output_report_sizes={"8": 64},
            input_report_length=64,
            output_report_length=64,
            report_descriptor_error="collection maximum mismatch",
            declared_report_sizes={"input": {"8": 127}, "output": {"8": 64}, "feature": {}},
            nano_windows_report_confirmed=True,
        )
        self.assertTrue(P.atk_nano_windows_report_candidate(confirmed))
        with fixture([reply(77), reply(1, command=0x0F)], [confirmed]) as bus:
            status, = P.PulsarProvider().poll()
        self.assertEqual((status.level, status.charging, status.charging_known, status.name),
                         (77, True, True, "ATK A9 Plus NK"))
        self.assertEqual(bus.writes, [(confirmed["path"], REQUEST), (confirmed["path"], CHARGING_REQUEST)])


if __name__ == "__main__":
    unittest.main()

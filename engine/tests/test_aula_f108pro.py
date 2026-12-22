"""Synthetic AULA F108 Pro 2.4 GHz readonly battery fixtures."""
from contextlib import contextmanager
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ENGINE))
sys.path.insert(0, str(ENGINE / "tests"))
import _hidstub  # noqa: F401
import battery_hid as H
from providers import aula_keyboard as F
from test_new_brands import FakeHid


def entry(physical="f108-receiver", **changes):
    info = dict(vendor_id=F.F108_VID, product_id=F.F108_PID,
                product_string=F.F108_PRODUCT, interface_number=3,
                usage_page=0xFF60, usage=0x0061,
                input_report_length=33, output_report_length=33,
                input_report_sizes={"0": 33}, output_report_sizes={"0": 33},
                physical_id=physical, path=(physical + "-ff60").encode(),
                serial_number="synthetic-private-serial")
    info.update(changes)
    return info


def reply(level=68):
    payload = [0x20, 0x01, 0x00, level] + [0] * 27
    payload.append(sum(payload) & 0xFF)
    return payload


@contextmanager
def fixture(frames=(), inventory=None, **kwargs):
    bus = FakeHid(frames, **kwargs)
    with patch.object(H, "hid", bus), \
            patch.object(H.hidlist, "enumerate",
                         return_value=[entry()] if inventory is None else inventory), \
            patch.object(H, "time", SimpleNamespace(monotonic=lambda: bus.now)):
        yield bus


class AulaF108ProTests(unittest.TestCase):
    def test_public_owner_reads_one_valid_packet(self):
        with fixture([reply()]) as bus:
            statuses = F.AulaKeyboardProvider().poll()
        status, = statuses
        self.assertEqual((status.name, status.level, status.kind, status.source),
                         ("AULA F108 Pro", 68, "keyboard", "aula_keyboard"))
        self.assertFalse(status.charging_known)
        self.assertEqual([packet for _, packet in bus.writes],
                         [F.F108_REQUEST])
        self.assertEqual(bus.opened, bus.closed)

    def test_sleep_echo_zero_and_malformed_packets_are_ignored(self):
        echo = F.F108_REQUEST[1:]
        sleep = [0x20, 0x01, 0x00, 0] + [0] * 27
        sleep.append(sum(sleep) & 0xFF)
        malformed = [0] * 31
        with fixture([sleep, echo, [0] * 32, malformed, reply(42)]) as bus:
            status, = F.AulaKeyboardProvider().poll()
        self.assertEqual(status.level, 42)
        self.assertEqual(len(bus.writes), 1)

    def test_checksum_and_length_fail_closed(self):
        bad_checksum = reply()
        bad_checksum[-1] ^= 1
        for frame in (bad_checksum, reply()[:-1]):
            with self.subTest(frame=frame), fixture([frame]) as bus:
                self.assertEqual(F.AulaKeyboardProvider().poll(), [])
                self.assertEqual(len(bus.writes), 1)
                self.assertEqual(bus.opened, bus.closed)

    def test_wrong_product_parent_and_collection_proofs_never_write(self):
        cases = [
            [entry(product_string="F108 Pro Dongle")],
            [entry(physical="")],
            [entry(physical="collection:unknown")],
            [entry(), entry(path=b"duplicate")],
            [entry(input_report_sizes=None)],
            [entry(output_report_sizes=None)],
            [entry(input_report_sizes={"0": 32})],
            [entry(output_report_sizes={"0": 33, "1": 33})],
            [entry(input_report_length=32)],
            [entry(output_report_length=32)],
        ]
        for inventory in cases:
            with self.subTest(inventory=inventory), fixture([reply()], inventory) as bus:
                self.assertEqual(F.AulaKeyboardProvider().poll(), [])
                self.assertEqual((bus.opened, bus.writes), ([], []))

    def test_silence_has_no_output_retry(self):
        with fixture([]) as bus:
            self.assertEqual(F.AulaKeyboardProvider().poll(), [])
        self.assertEqual(len(bus.writes), 1)
        self.assertEqual(bus.writes[0][1], F.F108_REQUEST)

    def test_f99_protocol_is_not_sent_to_f108_product(self):
        with fixture([reply()], [entry()]) as bus:
            F.AulaKeyboardProvider().poll()
        self.assertEqual([packet for _, packet in bus.writes],
                         [F.F108_REQUEST])

    def test_generic_24g_dongle_reads_mi03_and_ignores_mi04(self):
        mi03 = entry(product_string=F.F108_GENERIC, interface_number=3, path=b"f108-mi03")
        mi04 = entry(product_string=F.F108_GENERIC, interface_number=4,
                     input_report_length=65, output_report_length=65,
                     input_report_sizes={"0": 65}, output_report_sizes={"0": 65},
                     path=b"f108-mi04")
        # Real PR #1146 Windows 11 capture: 100% (0x64), checksum 0x85.
        capture = [0x20, 0x01, 0x00, 0x64] + [0] * 27 + [0x85]
        with fixture([capture], [mi04, mi03]) as bus:
            status, = F.AulaKeyboardProvider().poll()
        self.assertEqual((status.name, status.level, status.kind, status.source),
                         (F.F108_GENERIC_NAME, 100, "keyboard", "aula_keyboard"))
        self.assertFalse(status.charging_known)
        self.assertEqual(bus.opened, [b"f108-mi03"])
        self.assertEqual([packet for _, packet in bus.writes], [F.F108_REQUEST])
        self.assertEqual(bus.opened, bus.closed)

    def test_generic_24g_dongle_with_mi04_sibling_falls_back_to_aa1018(self):
        mi03 = entry(product_string=F.F108_GENERIC, interface_number=3, path=b"zh980-mi03")
        mi04 = entry(product_string=F.F108_GENERIC, interface_number=4,
                     input_report_length=65, output_report_length=65,
                     input_report_sizes={"0": 65}, output_report_sizes={"0": 65},
                     path=b"zh980-mi04")
        aa_reply = [0x55, 0x10, 0x18, 0] + [0] * 28
        aa_reply[25] = 76
        with fixture([[], aa_reply], [mi04, mi03]) as bus:
            status, = F.AulaKeyboardProvider().poll()
        self.assertEqual((status.name, status.level, status.kind, status.source),
                         (F.F108_GENERIC_NAME, 76, "keyboard", "aula_keyboard"))
        self.assertFalse(status.charging_known)
        self.assertEqual(bus.opened, [b"zh980-mi03"])
        self.assertEqual([packet for _, packet in bus.writes], [F.F108_REQUEST, F.make_request()])
        self.assertEqual(bus.opened, bus.closed)

    def test_generic_24g_dongle_without_mi04_sibling_does_not_fallback_to_aa1018(self):
        mi03 = entry(product_string=F.F108_GENERIC, interface_number=3, path=b"generic-only-mi03")
        with fixture([[]], [mi03]) as bus:
            self.assertEqual(F.AulaKeyboardProvider().poll(), [])
        self.assertEqual(bus.opened, [b"generic-only-mi03"])
        self.assertEqual([packet for _, packet in bus.writes], [F.F108_REQUEST])
        self.assertEqual(bus.opened, bus.closed)

    def test_generic_24g_dongle_bad_interface_duplicate_or_mixed_products_never_write(self):
        def base(**kw):
            params = dict(product_string=F.F108_GENERIC, interface_number=3)
            params.update(kw)
            return entry(**params)
        cases = [
            [base(interface_number=4)],
            [base(interface_number=-1)],
            [base(interface_number=True)],
            [base(interface_number="3")],
            [base(input_report_length=65, output_report_length=65,
                  input_report_sizes={"0": 65}, output_report_sizes={"0": 65})],
            [base(input_report_sizes=None)],
            [base(path=b"mi03-a"), base(path=b"mi03-b")],
            [base(path=b"mi03-a"), base(path=b"mi03-unproven", input_report_sizes=None)],
            [base(path=b"mi03-a"), entry(path=b"f108pro")],
        ]
        for inventory in cases:
            with self.subTest(inventory=inventory), fixture([reply(100)], inventory) as bus:
                self.assertEqual(F.AulaKeyboardProvider().poll(), [])
                self.assertEqual((bus.opened, bus.writes), ([], []))

    def test_padded_primary_query_reads_battery_without_fallback(self):
        info = entry(product_string="GS3104T-PRO 2.4G")
        with fixture([reply(68)], [info], write_result=64) as bus:
            status, = F.AulaF108ProProvider().poll()
        self.assertEqual(status.level, 68)
        self.assertEqual([packet for _, packet in bus.writes], [F.F108_REQUEST])

    def test_aa1018_after_short_or_unanswered_padded_primary_write(self):
        info = entry(product_string="GS3104T-PRO 2.4G")
        aa_reply = [0x55, 0x10, 0x18, 0] + [0] * 28
        aa_reply[25] = 76
        for first, second in ((32, 33), (64, 33), (64, 64)):
            with self.subTest(first=first, second=second):
                frames = [aa_reply] if first == 32 else [[], aa_reply]
                with fixture(frames, [info]) as bus:
                    handle = bus.device()
                    counts = iter((first, second))
                    write = handle.write

                    def counted_write(data):
                        write(data)
                        return next(counts)

                    handle.write = counted_write
                    bus.device = lambda: handle
                    provider = F.AulaF108ProProvider()
                    status, = provider.poll()
                self.assertEqual(status.level, 76)
                self.assertEqual([packet for _, packet in bus.writes], [F.F108_REQUEST, F.make_request()])
                self.assertEqual(len(bus.reads), len(frames))
                self.assertFalse(any("short/failed" in d for d in provider.diagnostics()))

    def test_f108_zero_write_keeps_only_the_aa1018_fallback(self):
        class ShortWriteDev:
            def __init__(self):
                self.writes = []
                self.reads = 0

            def write(self, data):
                self.writes.append(list(data))
                return 0  # short write

            def read(self, length, timeout_ms=0):
                self.reads += 1
                return []

        dev = ShortWriteDev()
        info = entry(product_string="GS3104T-PRO 2.4G", interface_number=3)
        provider = F.AulaF108ProProvider()
        self.assertIsNone(provider._query(dev, info))
        # As before #2978: a failed 20 01 write still allows the one AA 10 18 00 fallback,
        # whose own failed write then ends the poll without any read.
        self.assertEqual(len(dev.writes), 2)
        self.assertEqual(dev.writes[0], F.F108_REQUEST)
        self.assertEqual(dev.writes[1], list(F.make_request()))
        self.assertEqual(dev.reads, 0)
        self.assertTrue(any("short/failed" in d for d in provider.diagnostics()))

    def test_aa1018_short_write_records_diagnostic_and_rejects_bool(self):
        for ret in (0, 32, -1, True, None):
            class BadFallbackDev:
                def write(self, data):
                    return ret

                def read(self, length, timeout_ms=0):
                    raise AssertionError("must not read after short/failed write")

            provider = F.AulaF108ProProvider()
            self.assertIsNone(provider._query_aa1018(BadFallbackDev()))
            self.assertTrue(any("short/failed" in d for d in provider.diagnostics()))

    def test_malformed_non_dict_entries_and_f99_oserror_do_not_crash_or_skip_rk(self):
        self.assertIsNone(F.AulaF108ProProvider()._pick([None, "bad", 42]))
        self.assertIsNone(F.RkSonix33Provider()._pick([None, "bad", 42]))
        self.assertIsNone(F.AulaKeyboardProvider()._pick([None, "bad", 42]))

        rk_entry = {
            "vendor_id": F.RK_SONIX_VID,
            "product_id": F.RK_SONIX_PID,
            "usage_page": 0xFF60,
            "usage": 0x0061,
            "interface_number": F.RK_SONIX_INTERFACE,
            "product_string": F.RK_SONIX_PRODUCT,
            "path": b"rk-mi01",
            "physical_id": "pnp:usb\\vid_342d&pid_e487\\rk1",
            "input_report_length": 33,
            "output_report_length": 33,
            "input_report_sizes": {"0": 33},
            "output_report_sizes": {"0": 33},
        }
        from unittest.mock import patch

        def enum_side_effect(vid):
            if vid == F.F99_VID:
                raise OSError("f99 bus error")
            if vid == F.RK_SONIX_VID:
                return [None, "bad", dict(rk_entry)]
            return [None, "bad"]

        # Verify AulaKeyboardProvider.poll() still polls RkSonix33Provider when F99_VID enumeration raises OSError.
        with fixture([reply(88)], []) as bus:
            with patch.object(F.hidlist, "enumerate", side_effect=enum_side_effect), \
                    patch("battery_hid.hidlist.enumerate", side_effect=enum_side_effect):
                statuses = F.AulaKeyboardProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level), (F.RK_SONIX_NAME, 88))
        self.assertEqual(bus.opened, [b"rk-mi01"])


if __name__ == "__main__":
    unittest.main()

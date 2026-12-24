"""Offline AULA 2.4 GHz receiver contracts; zero tails below are real padding."""
from contextlib import contextmanager
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ENGINE))
sys.path.insert(0, str(ENGINE / "tests"))
import _hidstub  # noqa: F401 -- before importing any provider
import battery_hid as H
from providers import aula_keyboard as K, aula_mouse as M
from test_new_brands import FakeHid
from types import SimpleNamespace

# Independent complete requests: no use of make_request().
MOUSE_REQUEST = bytes.fromhex(
    "04 00 00 1A 00 00 00 00  00 00 00 00 00 00 00 00 "
    "00 00 00 00 00 00 00 00  00 00 00 00 00 00 00 00 "
    "00 00 00 00 00 00 00 00  00 00 00 00 00 00 00 00 "
    "00 00 00 00 00 00 00 00  00 00 00 00 00 00 00 00")
KEYBOARD_REQUEST = bytes.fromhex(
    "00 AA 10 18 00 00 00 00  00 00 00 00 00 00 00 00 "
    "00 00 00 00 00 00 00 00  00 00 00 00 00 00 00 00 "
    "00")
# Hardware captures, 2026-11-18: complete frames as received.
MOUSE_CAPTURE = bytes.fromhex(
    "04 00 00 1A 00 00 00 00  50 00 00 00 00 00 00 00 "
    "00 00 00 00 00 00 00 00  00 00 00 00 00 00 00 00 "
    "00 00 00 00 00 00 00 00  00 00 00 00 00 00 00 00 "
    "00 00 00 00 00 00 00 00  00 00 00 00 00 00 00 00")
# Same mouse on the charging cable: [9] = 01, percentage raised to 82.
MOUSE_CHARGING = bytes.fromhex(
    "04 00 00 1A 00 00 00 00  52 01 00 00 00 00 00 00 "
    "00 00 00 00 00 00 00 00  00 00 00 00 00 00 00 00 "
    "00 00 00 00 00 00 00 00  00 00 00 00 00 00 00 00 "
    "00 00 00 00 00 00 00 00  00 00 00 00 00 00 00 00")
KEYBOARD_CAPTURE = bytes.fromhex(
    "55 10 18 00 00 00 00 00  00 00 00 12 A6 38 11 27 "
    "66 01 00 00 66 01 00 00  02 30 00 00 00 00 00 00")
MODULES = {M.AulaMouseProvider: M, K.AulaKeyboardProvider: K}


def entry(factory, physical="receiver-a", **changes):
    info = dict(vendor_id=factory.vid, product_id=next(iter(factory.pids)),
                interface_number=MODULES[factory].INTERFACE,
                product_string=MODULES[factory].PRODUCT,
                usage_page=factory.collection[0], usage=factory.collection[1],
                input_report_length=factory.input_bounds[0],
                output_report_length=factory.output_bytes,
                input_report_sizes={str(factory.input_id): factory.input_bounds[0]},
                output_report_sizes={str(factory.output_id): factory.output_bytes},
                physical_id=physical, path=(physical + "-vendor").encode(),
                serial_number="shared-private-serial")
    info.update(changes)
    return info


def reply(factory, level=50, charging=0, **changes):
    frame = list(MOUSE_CAPTURE if factory is M.AulaMouseProvider else KEYBOARD_CAPTURE)
    frame[8 if factory is M.AulaMouseProvider else 25] = level
    if factory is M.AulaMouseProvider:
        frame[9] = charging
    for offset, value in changes.items():
        frame[int(offset)] = value
    return frame


@contextmanager
def fixture(factory, frames=(), inventory=None, **kwargs):
    bus = FakeHid(frames, **kwargs)
    with patch.object(H, "hid", bus), \
            patch.object(H.hidlist, "enumerate",
                         return_value=[entry(factory)] if inventory is None else inventory), \
            patch.object(H, "time", SimpleNamespace(monotonic=lambda: bus.now)):
        yield bus


class AulaTests(unittest.TestCase):
    def test_only_exact_request_is_written(self):
        for factory, request, length in (
                (M.AulaMouseProvider, MOUSE_REQUEST, 64),
                (K.AulaKeyboardProvider, KEYBOARD_REQUEST, 33)):
            with self.subTest(provider=factory.name), fixture(
                    factory, [reply(factory)]) as bus:
                status, = factory().poll()
                self.assertEqual(status.level, 50)
                self.assertEqual(bus.writes, [(entry(factory)["path"], list(request))])
                self.assertEqual(bus.reads[0][0], length - (factory.input_id == 0))
                self.assertEqual((status.source, status.kind, status.verification_level),
                                 (factory.name, "mouse" if factory is M.AulaMouseProvider else "keyboard", "C"))
                charging_known = factory is M.AulaMouseProvider
                self.assertEqual((status.charging, status.charging_known), (False, charging_known))
                self.assertTrue(status.online and status.connection_known)
                self.assertEqual(bus.opened, bus.closed)

    def test_hardware_captures_parse_for_every_byte_container(self):
        self.assertEqual(M.parse_reply(MOUSE_CAPTURE), (80, False, ""))
        self.assertEqual(M.parse_reply(MOUSE_CHARGING), (82, True, ""))
        self.assertEqual(K.parse_reply(KEYBOARD_CAPTURE), (48, False, ""))
        for container in (bytes, bytearray, list, tuple):
            self.assertEqual(M.parse_reply(container(MOUSE_CAPTURE)), (80, False, ""))
            self.assertEqual(M.parse_reply(container(MOUSE_CHARGING)), (82, True, ""))
            self.assertEqual(K.parse_reply(container(KEYBOARD_CAPTURE)), (48, False, ""))

    def test_mouse_charging_follows_the_cable_and_rejects_unknown_states(self):
        # Nine unplugged, nine charging, nine unplugged again, 2026-11-18.
        for _ in range(9):
            with fixture(M.AulaMouseProvider, [MOUSE_CAPTURE]) as bus:
                status, = M.AulaMouseProvider().poll()
                self.assertEqual((status.level, status.charging, status.charging_known),
                                 (80, False, True))
                self.assertEqual(len(bus.writes), 1)
            with fixture(M.AulaMouseProvider, [MOUSE_CHARGING]) as bus:
                status, = M.AulaMouseProvider().poll()
                self.assertEqual((status.level, status.charging, status.charging_known),
                                 (82, True, True))
                self.assertEqual(len(bus.writes), 1)
        for value in (2, 3, 255):
            self.assertIsNone(M.parse_reply(reply(M.AulaMouseProvider, charging=value)))

    def test_identical_identity_outside_the_exact_product_never_opens(self):
        for factory in (M.AulaMouseProvider, K.AulaKeyboardProvider):
            module = MODULES[factory]
            other = module.PRODUCT[:-1]
            bad = [dict(product_string=other), dict(product_string=""),
                   dict(product_string=(" " + module.PRODUCT)),
                   dict(interface_number=module.INTERFACE + 1), dict(interface_number=-1),
                   dict(interface_number=True), dict(interface_number=str(module.INTERFACE)),
                   dict(vendor_id=0), dict(product_id=0), dict(usage_page=1), dict(usage=1)]
            for changes in bad:
                with self.subTest(provider=factory.name, changes=changes), fixture(
                        factory, [reply(factory)], [entry(factory, **changes)]) as bus:
                    self.assertEqual(factory().poll(), [])
                    self.assertEqual((bus.opened, bus.writes), ([], []))

    def test_missing_or_ambiguous_parent_and_duplicate_collection_never_open(self):
        for factory in (M.AulaMouseProvider, K.AulaKeyboardProvider):
            bad = [dict(physical_id=""), dict(physical_id="collection:private-path"),
                   dict(path=b""), dict(path=None)]
            for changes in bad:
                with self.subTest(provider=factory.name, changes=changes), fixture(
                        factory, [reply(factory)], [entry(factory, **changes)]) as bus:
                    self.assertEqual(factory().poll(), [])
                    self.assertEqual(bus.opened, [])
            infos = [entry(factory), entry(factory, path=b"second-collection")]
            with fixture(factory, [reply(factory)], infos) as bus:
                self.assertEqual(factory().poll(), [])
                self.assertEqual((bus.opened, bus.writes), ([], []))

    def test_unproven_report_map_never_sends(self):
        for factory in (M.AulaMouseProvider, K.AulaKeyboardProvider):
            key = str(factory.input_id)
            for changes in (dict(input_report_sizes=None), dict(output_report_sizes=None),
                            dict(input_report_sizes={}), dict(output_report_sizes={}),
                            dict(input_report_sizes={key: 1}), dict(output_report_sizes={key: 1}),
                            dict(output_report_sizes={key: 64, "5": 64}),
                            dict(input_report_length=32), dict(output_report_length=32)):
                with self.subTest(provider=factory.name, changes=changes), fixture(
                        factory, [reply(factory)], [entry(factory, **changes)]) as bus:
                    self.assertEqual(factory().poll(), [])
                    self.assertEqual((bus.opened, bus.writes), ([], []))

    def test_wrong_frames_never_become_a_reading(self):
        invalid = [None, True, 64, "x", {i: 0 for i in range(40)}, object(),
                   [], [0] * 64, MOUSE_CAPTURE[:-1], MOUSE_CAPTURE + b"\x00", list(MOUSE_REQUEST)]
        for frame in invalid:
            with self.subTest(frame=frame):
                self.assertIsNone(M.parse_reply(frame))
        for offset, value in ((0, 0), (1, 1), (3, 0x1B), (8, 101), (8, 255), (8, -1), (8, True),
                              (9, 2), (9, 255), (9, -1), (9, True)):
            self.assertIsNone(M.parse_reply(reply(M.AulaMouseProvider, **{str(offset): value})))

        invalid = [None, True, 32, "x", [], [0] * 32, KEYBOARD_CAPTURE[:-1],
                   KEYBOARD_CAPTURE + b"\x00"]
        for frame in invalid:
            with self.subTest(frame=frame):
                self.assertIsNone(K.parse_reply(frame))
        for offset, value in ((0, 0x54), (1, 0x11), (2, 0x19), (3, 0x18),
                              (25, 101), (25, 255), (25, -1), (25, True)):
            self.assertIsNone(K.parse_reply(reply(K.AulaKeyboardProvider, **{str(offset): value})))

    def test_stale_page_reply_is_rejected_and_not_repeated(self):
        stale = reply(K.AulaKeyboardProvider, **{"3": 0x18})
        self.assertIsNone(K.parse_reply(stale))
        with fixture(K.AulaKeyboardProvider, [stale]) as bus:
            self.assertEqual(K.AulaKeyboardProvider().poll(), [])
            self.assertEqual(len(bus.writes), 1)

    def test_silence_repeats_once_for_keyboard_and_never_for_mouse(self):
        with fixture(K.AulaKeyboardProvider, []) as bus:
            self.assertEqual(K.AulaKeyboardProvider().poll(), [])
            self.assertEqual(len(bus.writes), 2)
            self.assertEqual(bus.opened, bus.closed)
        with fixture(M.AulaMouseProvider, []) as bus:
            self.assertEqual(M.AulaMouseProvider().poll(), [])
            self.assertEqual(len(bus.writes), 1)

    def test_silence_then_reply_uses_the_repeat_without_a_stale_diagnostic(self):
        # An empty frame ends the first read loop without consuming the reply,
        # so the repeat is the only attempt that can see it.
        frames = [[], reply(K.AulaKeyboardProvider, 47)]
        with fixture(K.AulaKeyboardProvider, frames) as bus:
            provider = K.AulaKeyboardProvider()
            status, = provider.poll()
            self.assertEqual(status.level, 47)
            self.assertEqual(len(bus.writes), 2)
            self.assertEqual(provider.diagnostics(), [])
            self.assertEqual(bus.opened, bus.closed)

    def test_short_write_stops_before_reading(self):
        for factory in (M.AulaMouseProvider, K.AulaKeyboardProvider):
            with self.subTest(provider=factory.name), fixture(
                    factory, [reply(factory)], write_result=32) as bus:
                self.assertEqual(factory().poll(), [])
                self.assertEqual((len(bus.writes), len(bus.reads)), (1, 0))
                self.assertEqual(bus.opened, bus.closed)

    def test_io_errors_close_without_exposing_the_path(self):
        for factory in (M.AulaMouseProvider, K.AulaKeyboardProvider):
            for stage in ("open", "write", "read"):
                with self.subTest(provider=factory.name, stage=stage), fixture(
                        factory, [reply(factory)], error_at=stage) as bus:
                    provider = factory()
                    self.assertEqual(provider.poll(), [])
                    self.assertEqual(bus.opened, bus.closed)
                    self.assertIn("battery I/O failed; connection unknown", provider.diagnostics())
                    self.assertNotIn("private-path", " ".join(provider.diagnostics()))

    def test_close_failure_keeps_the_measurement(self):
        for factory in (M.AulaMouseProvider, K.AulaKeyboardProvider):
            with self.subTest(provider=factory.name), fixture(factory, [reply(factory)]) as bus:
                original = bus.device

                def device():
                    handle = original()
                    close = handle.close

                    def failed_close():
                        close()
                        raise OSError("private-path")

                    handle.close = failed_close
                    return handle

                with patch.object(bus, "device", side_effect=device):
                    provider = factory()
                    self.assertEqual([s.level for s in provider.poll()], [50])
                self.assertEqual(provider.diagnostics(), ["HID handle close failed"])
                self.assertEqual(bus.opened, bus.closed)

    def test_two_receivers_keep_separate_keys(self):
        factory = M.AulaMouseProvider
        infos = [entry(factory, "one"), entry(factory, "two", path=b"other-receiver")]
        with fixture(factory, [reply(factory, 40), reply(factory, 70)], infos) as bus:
            statuses = factory().poll()
            self.assertEqual(sorted(s.level for s in statuses), [40, 70])
            self.assertEqual(len({s.key for s in statuses}), 2)
            self.assertEqual(bus.opened, [infos[0]["path"], infos[1]["path"]])

    def test_mini60_he_pro_reads_once_rejects_zero_and_isolates_shared_0c45_fefe(self):
        mini_entry = entry(K.AulaKeyboardProvider, product_string=K.MINI60_PRODUCT)
        # Contributor live sample (#901): 76%, byte 26 (payload[18]) = 0x02 ignored.
        mini_reply = reply(K.AulaKeyboardProvider, level=76, **{"26": 0x02})
        with fixture(K.AulaKeyboardProvider, [mini_reply], [mini_entry]) as bus:
            status, = K.AulaKeyboardProvider().poll()
            self.assertEqual(status.name, "AULA MINI 60 HE PRO")
            self.assertEqual(status.level, 76)
            self.assertFalse(status.charging)
            self.assertFalse(status.charging_known)
            self.assertEqual(status.verification_level, "C")
            self.assertEqual(len(bus.writes), 1)
            self.assertEqual(bus.writes[0][1], list(KEYBOARD_REQUEST))
        # Silence must NOT repeat write or probe 0xA0.
        with fixture(K.AulaKeyboardProvider, [], [mini_entry]) as bus:
            self.assertEqual(K.AulaKeyboardProvider().poll(), [])
            self.assertEqual(len(bus.writes), 1)
        # Level 0 (asleep/all-zero payload) must not emit a 0% reading.
        zero_reply = reply(K.AulaKeyboardProvider, level=0)
        with fixture(K.AulaKeyboardProvider, [zero_reply], [mini_entry]) as bus:
            provider = K.AulaKeyboardProvider()
            self.assertEqual(provider.poll(), [])
            self.assertEqual(len(bus.writes), 1)
            self.assertIn("device asleep/offline; no new reading; connection unknown",
                          provider.diagnostics())
        # Shared 0C45:FEFE belonging to EWEADN X87 ("2.4G Dongle") must never be opened.
        x87_entry = entry(K.AulaKeyboardProvider, product_string="2.4G Dongle")
        with fixture(K.AulaKeyboardProvider, [mini_reply], [x87_entry]) as bus:
            self.assertEqual(K.AulaKeyboardProvider().poll(), [])
            self.assertEqual((bus.opened, bus.writes), ([], []))

    def test_langtu_t87_issue4000_reads_once_on_mi03_only(self):
        good = entry(K.AulaKeyboardProvider, product_string="Langtu T87-2.4G")
        with fixture(K.AulaKeyboardProvider, [reply(K.AulaKeyboardProvider, level=58)], [good]) as bus:
            status, = K.AulaKeyboardProvider().poll()
            self.assertEqual((status.name, status.level, status.charging_known, status.verification_level),
                             ("狼途 T87", 58, False, "C"))
            self.assertEqual([w[1] for w in bus.writes], [list(KEYBOARD_REQUEST)])
        for replies in ([], [reply(K.AulaKeyboardProvider, level=0)]):  # silent, asleep
            with self.subTest(replies=len(replies)), fixture(K.AulaKeyboardProvider, replies, [good]) as bus:
                self.assertEqual(K.AulaKeyboardProvider().poll(), [])
                self.assertEqual(len(bus.writes), 1)
        for over in ({"interface_number": 4}, {"product_string": "Langtu T88-2.4G"},
                     {"input_report_sizes": None}, {"output_report_sizes": {"0": 65}}):
            with self.subTest(over=over), fixture(
                    K.AulaKeyboardProvider, [reply(K.AulaKeyboardProvider, level=58)], [{**good, **over}]) as bus:
                self.assertEqual(K.AulaKeyboardProvider().poll(), [])
                self.assertEqual((bus.opened, bus.writes), ([], []))

    def test_sibling_mi04_65b_collection_and_mixed_case_mini60_product(self):
        # Sonix receivers expose MI_03 (33B) + MI_04 (65B junk) under the same FF60:0061 collection.
        for prod, expected_name in (
            (K.PRODUCT, "AULA F87ProV2"),
            ("MINI 60 HE Pro Dongle", "AULA MINI 60 HE PRO"),
        ):
            mi03 = entry(K.AulaKeyboardProvider, product_string=prod, interface_number=3, path=b"receiver-a-mi03")
            mi04 = entry(
                K.AulaKeyboardProvider,
                product_string=prod,
                interface_number=4,
                input_report_length=65,
                output_report_length=65,
                input_report_sizes={"0": 65},
                output_report_sizes={"0": 65},
                path=b"receiver-a-mi04",
            )
            with self.subTest(product=prod), fixture(
                    K.AulaKeyboardProvider, [reply(K.AulaKeyboardProvider, level=83)], [mi04, mi03]) as bus:
                status, = K.AulaKeyboardProvider().poll()
                self.assertEqual((status.name, status.level), (expected_name, 83))
                self.assertEqual(bus.opened, [b"receiver-a-mi03"])
                self.assertEqual(len(bus.writes), 1)
        # Mixed product strings across MI_03/MI_04 on the same receiver must still fail closed.
        mixed = [
            entry(K.AulaKeyboardProvider, product_string="MINI 60 HE Pro Dongle", interface_number=3, path=b"m3"),
            entry(K.AulaKeyboardProvider, product_string="2.4G Dongle", interface_number=4, path=b"m4"),
        ]
        with fixture(K.AulaKeyboardProvider, [reply(K.AulaKeyboardProvider, level=83)], mixed) as bus:
            self.assertEqual(K.AulaKeyboardProvider().poll(), [])
            self.assertEqual((bus.opened, bus.writes), ([], []))

    def test_aula_keyboard_diagnostics_projection_issue1363(self):
        import diagnostics_projection as dp
        import server
        self.assertIn("aula_keyboard", server.READER_DIAGNOSTICS)
        self.assertIn("aula_keyboard", dp.PROJECTED_DIAGNOSTIC_PROVIDERS)
        for raw, expected in (
            ("device asleep/offline; no new reading; connection unknown", "device asleep/offline"),
            ("no valid reply within deadline/read limit; connection unknown", "no valid battery reply"),
            ("single unnumbered report 0/33 not proven: nothing sent", "report 0/33 unproven"),
            ("unverified AULA keyboard interface/product: nothing sent", "AULA interface/product unverified"),
            ("unverified AULA F108 product: nothing sent", "AULA F108 product unverified"),
            ("unverified AULA F99 product: nothing sent", "AULA F99 product unverified"),
        ):
            with self.subTest(raw=raw):
                health = {"provider": "aula_keyboard", "state": "unavailable", "reason": "no_measurement"}
                dp.apply_reader_diagnostics(health, "aula_keyboard", False, [raw], [])
                self.assertEqual(health.get("diagnosticSummary"), expected)
                self.assertLessEqual(len(health["diagnosticSummary"]), dp.READER_HEALTH_LIMIT)

    def test_aula_keyboard_type_casefold_none_inventory_and_subprovider_isolation(self):
        # is_candidate_info rejects unhashable/bool/non-str descriptors cleanly
        self.assertFalse(K.is_candidate_info({"vendor_id": K.VID, "product_id": [0xFEFE], "product_string": K.PRODUCT}))
        self.assertFalse(K.is_candidate_info({"vendor_id": K.F108_VID, "product_id": K.F108_PID, "product_string": ["bad"]}))
        self.assertFalse(K.is_candidate_info({"vendor_id": True, "product_id": K.F108_PID, "product_string": K.F108_PRODUCT}))

        # Uppercase COLLECTION: physical parent is rejected case-insensitively
        bad_parent = entry(K.AulaKeyboardProvider, physical_id="COLLECTION:upper")
        with fixture(K.AulaKeyboardProvider, [reply(K.AulaKeyboardProvider, 75)], [bad_parent]) as bus:
            self.assertEqual(K.AulaKeyboardProvider().poll(), [])
            self.assertEqual((bus.opened, bus.writes), ([], []))

        # None returned by sub-provider hidlist.enumerate() or sub-provider OSError does not abort sibling results
        good_entry = entry(K.AulaKeyboardProvider, product_string=K.PRODUCT)
        f99_trigger = {"vendor_id": K.F99_VID, "product_id": K.F108_PID, "product_string": "F99 MAX Dongle"}

        def _enum_side(vid=0):
            if vid == K.VID:
                return [good_entry]
            if vid == K.F99_VID:
                return [f99_trigger]
            return None

        with fixture(K.AulaKeyboardProvider, [reply(K.AulaKeyboardProvider, 68)], [good_entry]) as bus, \
             patch.object(K.hidlist, "enumerate", side_effect=_enum_side), \
             patch.object(K, "AulaF99MaxProvider", side_effect=OSError("f99 crash")):
            prov = K.AulaKeyboardProvider()
            res = prov.poll()
        self.assertEqual(len(res), 1)
        self.assertEqual(res[0].level, 68)
        self.assertTrue(any("F99 MAX poll failed" in d for d in prov.diagnostics()))


if __name__ == "__main__":
    unittest.main()

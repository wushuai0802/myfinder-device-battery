"""Synthetic AULA F87 Pro V2 C / HFD 0C45:FEFC dongle fixtures; no real HID, vendor code or network."""
from pathlib import Path
import sys
import unittest
from unittest.mock import Mock, patch

ENGINE = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ENGINE))
sys.path.insert(0, str(ENGINE / "tests"))
import _hidstub  # noqa: F401,E402 -- keep providers importable without hidapi

import battery_hid  # noqa: E402
import hid_guard  # noqa: E402
import known_ids  # noqa: E402
from providers import aula_f87v2c as A  # noqa: E402
from providers import hidlist  # noqa: E402
from providers.aula_f87v2c import (  # noqa: E402
    AulaF87V2CProvider,
    is_candidate_info,
    make_dongle_request,
    parse_dongle_reply,
)


def wired_info(**over):
    base = dict(
        vendor_id=0x38A6,
        product_id=0x2712,
        usage_page=0xFF68,
        usage=0x0061,
        interface_number=2,
        input_report_length=65,
        output_report_length=65,
        input_report_sizes={"0": 65},
        output_report_sizes={"0": 65},
        product_string="AULA F87ProV2C",
        physical_id="pnp:usb\\vid_38a6&pid_2712\\receiver-a",
        path=b"receiver-a-ff68",
    )
    base.update(over)
    return base


def dongle_frame(level=100):
    data = bytearray(32)
    data[0:4] = b"\x55\x10\x18\x00"
    data[12:16] = b"\xA6\x38\x12\x27"
    data[25] = level
    return bytes(data)


def dongle_info(**over):
    base = dict(
        vendor_id=0x0C45,
        product_id=0xFEFC,
        usage_page=0xFF80,
        usage=0x0001,
        interface_number=2,
        input_report_length=33,
        output_report_length=33,
        input_report_sizes={"0": 33},
        output_report_sizes={"0": 33},
        product_string="AULA F87ProV2C Dongle",
        physical_id="pnp:usb\\vid_0c45&pid_fefc\\dongle-b",
        path=b"dongle-b-ff80",
    )
    base.update(over)
    return base


class FakeDevice:
    def __init__(self, packets=()):
        self.packets = list(packets)
        self.writes = []
        self.opened = None
        self.closed = False

    def open_path(self, path):
        self.opened = path

    def write(self, data):
        self.writes.append(list(data))
        return len(data)

    def read(self, size, timeout):
        assert timeout > 0
        return list(self.packets.pop(0)) if self.packets else []

    def close(self):
        self.closed = True


class FrameTests(unittest.TestCase):
    def test_request_is_exact_read_only_frame(self):
        self.assertEqual(
            make_dongle_request(),
            [0x00, 0xAA, 0x10, 0x18, 0x00] + [0] * 28,
        )
        self.assertEqual(len(make_dongle_request()), 33)

    def test_dongle_reply_levels(self):
        for level in (1, 16, 100):
            with self.subTest(level=level):
                self.assertEqual(parse_dongle_reply(dongle_frame(level)), (level, False, ""))
        self.assertIsNone(parse_dongle_reply(dongle_frame(0)))

    def test_dongle_rev0113_identity_2478_capture(self):
        # Exact 32-byte hardware capture from #2478 (0C45:FEFC rev 0113, identity 38A6:2738, 77%)
        capture = bytes.fromhex(
            "55 10 18 00 00 00 00 00 00 00 00 12 A6 38 38 27"
            "67 01 00 00 66 01 00 00 02 4D 00 00 00 00 00 00"
        )
        self.assertEqual(parse_dongle_reply(capture), (77, False, ""))

        # Unlisted PID on the same VID must remain rejected
        unknown_pid = bytearray(capture)
        unknown_pid[14:16] = b"\x99\x27"
        self.assertIsNone(parse_dongle_reply(bytes(unknown_pid)))

    def test_list_payloads_are_accepted_like_cython_hidapi(self):
        self.assertEqual(parse_dongle_reply(list(dongle_frame())), (100, False, ""))

    def test_dongle_rejects_malformed_frames(self):
        frames = [
            dongle_frame()[:-1],
            dongle_frame() + b"\x00",
            dongle_frame(0),
            bytes(dongle_frame()[:4]) + b"\x00" * 28,
            None,
            [],
            dongle_frame()[:16],
        ]
        bad = bytearray(dongle_frame())
        bad[13] = 0x39
        frames.append(bytes(bad))
        for frame in frames:
            with self.subTest(frame=frame):
                self.assertIsNone(parse_dongle_reply(frame))


class ProviderGateTests(unittest.TestCase):
    def setUp(self):
        self.provider = AulaF87V2CProvider()

    def test_identity_constants(self):
        self.assertEqual(self.provider.name, "aula_f87v2c")
        self.assertEqual(self.provider.vid, 0x0C45)
        self.assertEqual(self.provider.pids, {0xFEFC: "AULA F87 Pro V2 C"})
        self.assertEqual(self.provider.kind, "keyboard")
        self.assertFalse(self.provider.charging_known)
        self.assertEqual(self.provider.verification_level, "C")

    def test_dongle_is_selected_and_wired_38a6_is_retired(self):
        selected = self.provider._pick([dongle_info()])
        self.assertEqual(selected["path"], b"dongle-b-ff80")
        self.assertEqual(self.provider._mode, "B")

        for item in (wired_info(), wired_info(product_id=0x273B, product_string="AULA NOVA98")):
            with self.subTest(item=item):
                self.assertFalse(is_candidate_info(item))
                self.assertIsNone(self.provider._pick([item]))

        never_open = Mock(side_effect=AssertionError("wired 38A6 must not be opened"))
        with patch.object(hidlist, "enumerate", side_effect=lambda vid=0: [wired_info()] if vid == 0x38A6 else []), \
                patch.object(battery_hid.hid, "device", never_open):
            self.assertEqual(AulaF87V2CProvider().poll(), [])
        self.assertEqual(never_open.call_count, 0)

    def test_gate_rejects_dongle_defects(self):
        defects = [
            dongle_info(product_string="Generic 2.4G Receiver"),
            dongle_info(product_string=""),
            dongle_info(product_string="AULA F87ProV2C"),
            dongle_info(interface_number=4),
            dongle_info(interface_number="2"),
            dongle_info(output_report_length=64),
            dongle_info(usage_page=0xFF68),
            dongle_info(input_report_sizes=None),
            dongle_info(output_report_sizes=None),
            dongle_info(input_report_sizes={"0": 32}),
            dongle_info(output_report_sizes={"1": 33}),
            dongle_info(vendor_id=0x1234),
            dongle_info(physical_id="pnp:usb\\vid_38a6&pid_2712\\wrong"),
            dongle_info(path=b""),
        ]
        for candidate in defects:
            with self.subTest(candidate=candidate):
                provider = AulaF87V2CProvider()
                self.assertIsNone(provider._pick([candidate]))
                self.assertTrue(provider.diagnostics())
                self.assertNotIn(candidate["physical_id"], " ".join(provider.diagnostics()))

    def test_gate_rejects_ambiguity(self):
        provider = AulaF87V2CProvider()
        self.assertIsNone(provider._pick([dongle_info(), dongle_info(path=b"second")]))

    def test_poll_end_to_end_dongle_and_known_ids(self):
        dev_b = FakeDevice([dongle_frame(100)])

        def enum_by_vid(vid=0):
            if vid == 0x0C45:
                return [dongle_info()]
            return []

        factory = Mock(return_value=dev_b)
        with patch.object(hidlist, "enumerate", side_effect=enum_by_vid), \
                patch.object(battery_hid.hid, "device", factory):
            statuses = AulaF87V2CProvider().poll()

        self.assertEqual(len(statuses), 1)
        sb = statuses[0]
        self.assertEqual(sb.physical_id, "pnp:usb\\vid_0c45&pid_fefc\\dongle-b")
        self.assertEqual((sb.name, sb.level, sb.charging, sb.charging_known, sb.verification_level),
                         ("AULA F87 Pro V2 C", 100, False, False, "C"))
        self.assertEqual(dev_b.writes, [make_dongle_request()])
        self.assertTrue(dev_b.closed)

        index = known_ids.build_index()
        self.assertNotIn("aula_f87v2c", index["unparsed"])
        rows = {(r["vendorId"], r["productId"]): r for r in index["devices"]
                if r["provider"] == "aula_f87v2c"}
        self.assertEqual(set(rows), {(0x0C45, 0xFEFC)})
        self.assertTrue(rows[(0x0C45, 0xFEFC)].get("requiresModelMatch"))

        import server
        self.assertEqual(server.recognized_candidate_count("aula_f87v2c", [wired_info()]), 0)
        self.assertEqual(server.recognized_candidate_count("aula_f87v2c", [dongle_info()]), 1)
        self.assertEqual(server.recognized_candidate_count("aula_f87v2c", [dongle_info(product_string="Other Dongle")]), 0)

    def test_poll_dongle_rev0113_and_identity_mismatch_diagnostic_2478(self):
        capture = bytes.fromhex(
            "55 10 18 00 00 00 00 00 00 00 00 12 A6 38 38 27"
            "67 01 00 00 66 01 00 00 02 4D 00 00 00 00 00 00"
        )
        dev_ok = FakeDevice([capture])
        with patch.object(hidlist, "enumerate", side_effect=lambda vid=0: [dongle_info()] if vid == 0x0C45 else []), \
                patch.object(battery_hid.hid, "device", return_value=dev_ok):
            statuses = AulaF87V2CProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].verification_level),
                         ("AULA F87 Pro V2 C", 77, "C"))

        unknown = bytearray(capture)
        unknown[14:16] = b"\x99\x27"
        dev_bad = FakeDevice([bytes(unknown)])
        provider = AulaF87V2CProvider()
        with patch.object(hidlist, "enumerate", side_effect=lambda vid=0: [dongle_info()] if vid == 0x0C45 else []), \
                patch.object(battery_hid.hid, "device", return_value=dev_bad):
            statuses_bad = provider.poll()
        self.assertEqual(statuses_bad, [])
        self.assertIn("unexpected device identity 38A6:2799", provider.diagnostics())

    def test_casefold_grouping_inventory_nonfinite_clock_and_guard_isolation(self):
        # 1. Non-dict / bool / non-str fields & control-char parent fail closed.
        self.assertFalse(is_candidate_info(None))
        self.assertFalse(is_candidate_info(dongle_info(vendor_id=True)))
        self.assertFalse(is_candidate_info(dongle_info(product_string=123)))
        self.assertIsNone(AulaF87V2CProvider()._match(dongle_info(usage=True)))
        self.assertFalse(A._valid_parent(r"pnp:usb\vid_0c45&pid_fefc\dongle" + "\x07", 0x0C45, 0xFEFC))
        self.assertFalse(A._valid_parent(r"pnp:usb\vid_0c45&pid_fefc\\" + "a" * 257, 0x0C45, 0xFEFC))

        # 2. Mixed-case duplicate physical_id collapses into one ambiguous group (zero I/O).
        dup_u = dongle_info(physical_id=r"PNP:USB\VID_0C45&PID_FEFC\DONGLE-B", path=b"p1")
        dup_l = dongle_info(physical_id=r"pnp:usb\vid_0c45&pid_fefc\dongle-b", path=b"p2")
        opened = []
        with patch.object(hidlist, "enumerate", return_value=[dup_u, dup_l]), \
                patch.object(battery_hid.hid, "device", side_effect=lambda: opened.append(1) or FakeDevice()):
            self.assertEqual(AulaF87V2CProvider().poll(), [])
        self.assertEqual(opened, [])

        # 3. NUL/blank paths and None enumerate fail closed with zero I/O.
        with patch.object(hidlist, "enumerate", return_value=[dongle_info(path=b"bad\x00p"), dongle_info(path=b"   ")]), \
                patch.object(battery_hid.hid, "device", side_effect=lambda: opened.append(1) or FakeDevice()):
            self.assertEqual(AulaF87V2CProvider().poll(), [])
        self.assertEqual(opened, [])
        with patch.object(hidlist, "enumerate", return_value=None):
            self.assertEqual(AulaF87V2CProvider().poll(), [])

        # 4. Non-finite monotonic clock and non-sequence read returns fail closed / recover safely.
        dev_ok = FakeDevice([dongle_frame(68)])
        with patch.object(hidlist, "enumerate", return_value=[dongle_info()]), \
                patch.object(battery_hid.hid, "device", return_value=dev_ok), \
                patch.object(A.time, "monotonic", return_value=float("nan")):
            status, = AulaF87V2CProvider().poll()
        self.assertEqual(status.level, 68)

        class RawReturnDevice(FakeDevice):
            def read(self, size, timeout):
                return self.packets.pop(0) if self.packets else []

        dev_int = RawReturnDevice([12345, dongle_frame(61)])
        with patch.object(hidlist, "enumerate", return_value=[dongle_info()]), \
                patch.object(battery_hid.hid, "device", return_value=dev_int):
            status2, = AulaF87V2CProvider().poll()
        self.assertEqual(status2.level, 61)

        # 5. HidWriteBlockedError on one dongle is isolated so sibling still reads; close ValueError handled.
        d1 = dongle_info(physical_id=r"pnp:usb\vid_0c45&pid_fefc\dongle-1", path=b"blocked-aula")
        d2 = dongle_info(physical_id=r"pnp:usb\vid_0c45&pid_fefc\dongle-2", path=b"ok-aula")
        dev_sib = FakeDevice([dongle_frame(74)])
        orig_open = A.hid_guard.open_device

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
            if b"blocked-aula" in allowed_paths:
                raise hid_guard.HidWriteBlockedError("blocked path")
            return NoisyCloseProxy(orig_open(provider_name, allowed_paths=allowed_paths))

        with patch.object(hidlist, "enumerate", return_value=[None, "junk", d1, d2]), \
                patch.object(battery_hid.hid, "device", return_value=dev_sib), \
                patch.object(A.hid_guard, "open_device", side_effect=guarded_open):
            statuses = AulaF87V2CProvider().poll()
        self.assertEqual([s.level for s in statuses], [74])

    def test_issue3279_mi03_dongle_and_38a6_2747_identity(self):
        # #3279: 0C45:FEFC rev 0116 exposes FF80:0001 on MI_03 alongside sibling MI_04 FF70:0071 65/65B.
        mi03 = dongle_info(interface_number=3, path=b"dongle-mi03-ff80")
        sibling_mi04 = dongle_info(
            interface_number=4,
            usage_page=0xFF70,
            usage=0x0071,
            input_report_length=65,
            output_report_length=65,
            input_report_sizes={"0": 65},
            output_report_sizes={"0": 65},
            path=b"dongle-mi04-ff70",
        )
        frame_2747 = bytearray(dongle_frame(83))
        frame_2747[12:16] = bytes((0xA6, 0x38, 0x47, 0x27))  # 38A6:2747
        self.assertEqual(parse_dongle_reply(bytes(frame_2747)), (83, False, ""))

        dev = FakeDevice([bytes(frame_2747)])
        with patch.object(hidlist, "enumerate", side_effect=lambda vid=0: [sibling_mi04, mi03] if vid == 0x0C45 else []), \
                patch.object(battery_hid.hid, "device", return_value=dev):
            statuses = AulaF87V2CProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 83)
        self.assertEqual(dev.opened, b"dongle-mi03-ff80")
        self.assertEqual(dev.writes, [make_dongle_request()])

        # Unlisted identity on MI_03 must still be rejected with diagnostic.
        bad_id = bytearray(frame_2747)
        bad_id[12:16] = bytes((0xA6, 0x38, 0x99, 0x27))
        bad_dev = FakeDevice([bytes(bad_id)])
        prov_bad = AulaF87V2CProvider()
        with patch.object(hidlist, "enumerate", side_effect=lambda vid=0: [mi03] if vid == 0x0C45 else []), \
                patch.object(battery_hid.hid, "device", return_value=bad_dev):
            self.assertEqual(prov_bad.poll(), [])
        self.assertTrue(any("unexpected device identity 38A6:2799" in d for d in prov_bad.diagnostics()))


if __name__ == "__main__":
    unittest.main()

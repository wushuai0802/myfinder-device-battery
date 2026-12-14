"""Offline regression tests for sweep pulsar candidates: 3554:F502, 3554:F54B, 3554:FB29."""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parent.parent
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))
if str(ENGINE / "tests") not in sys.path:
    sys.path.insert(0, str(ENGINE / "tests"))

import _hidstub  # noqa: F401,E402
import known_ids  # noqa: E402
import server  # noqa: E402
from providers import pulsar as P  # noqa: E402

POWER_REQUEST = bytes.fromhex("08 04 00 00 00 00 00 00 00 00 00 00 00 00 00 00 49")


def _compx_reply(
    level: int,
    *,
    charging: int = 0,
    mv: int = 3980,
    length_field: int = 0x02,
    header: int = 0x08,
    command: int = 0x04,
    status: int = 0x00,
    addr: tuple[int, int] = (0x00, 0x00),
    break_checksum: bool = False,
) -> bytes:
    frame = [
        header,
        command,
        status,
        addr[0],
        addr[1],
        length_field,
        level,
        charging,
        (mv >> 8) & 0xFF,
        mv & 0xFF,
        0,
        0,
        0,
        0,
        0,
        0,
    ]
    cksum = (0x55 - sum(frame)) % 256
    if break_checksum:
        cksum ^= 0x01
    return bytes(frame + [cksum])


def _compx_infos(
    pid: int,
    product_string: str,
    *,
    usage_page: int = 0xFF02,
    usage: int = 0x0002,
    interface_number: int = 1,
    physical_id: str | None = None,
    input_length: int | None = 17,
    output_length: int | None = 17,
    input_sizes: dict[str, int] | None = None,
    output_sizes: dict[str, int] | None = None,
) -> list[dict]:
    phys = physical_id if physical_id is not None else rf"pnp:usb\vid_3554&pid_{pid:04x}\0001"
    in_sizes = {"8": 17} if input_sizes is None else input_sizes
    out_sizes = {"8": 17} if output_sizes is None else output_sizes
    control = {
        "vendor_id": 0x3554,
        "product_id": pid,
        "product_string": product_string,
        "manufacturer_string": "Compx",
        "interface_number": interface_number,
        "usage_page": usage_page,
        "usage": usage,
        "path": rf"\\?\hid#vid_3554&pid_{pid:04x}&mi_{interface_number:02x}&col05#0001".encode(),
        "physical_id": phys,
        "input_report_length": input_length,
        "output_report_length": output_length,
        "input_report_sizes": in_sizes,
        "output_report_sizes": out_sizes,
    }
    sibling = {
        "vendor_id": 0x3554,
        "product_id": pid,
        "product_string": product_string,
        "manufacturer_string": "Compx",
        "interface_number": 1,
        "usage_page": 0xFF04,
        "usage": 0x0002,
        "path": rf"\\?\hid#vid_3554&pid_{pid:04x}&mi_01&col06#0001".encode(),
        "physical_id": phys,
        "input_report_length": 0,
        "output_report_length": 0,
        "feature_report_length": 8,
    }
    return [sibling, control]


class _FakeCompXDevice:
    def __init__(self, reads=()):
        self.reads = list(reads)
        self.opened: list[bytes] = []
        self.writes: list[bytes] = []
        self.closed = 0

    def open_path(self, path: bytes) -> None:
        self.opened.append(path)

    def write(self, data) -> int:
        raw = bytes(data)
        self.writes.append(raw)
        return len(raw)

    def read(self, length: int, timeout_ms: int = 0):
        return self.reads.pop(0) if self.reads else b""

    def close(self) -> None:
        self.closed += 1


class SweepPulsarCandidatesTests(unittest.TestCase):
    def test_cataloged_in_pids_and_known_ids_with_strict_sets(self):
        self.assertIn((0x3554, 0xF502), P.VGN_F1_WIRED_STRICT_IDS)
        self.assertIn((0x3554, 0xF502), P.STRICT_REPORT8_PREFIXES)
        self.assertNotIn((0x3554, 0xF502), P.STRICT_CHARGING_PROVEN_IDS)
        self.assertNotIn((0x3554, 0xF502), P.DPI_MODELS)

        self.assertIn((0x3554, 0xFB29), P.AKKO_STRICT_IDS)
        self.assertIn((0x3554, 0xFB29), P.STRICT_REPORT8_PREFIXES)
        self.assertNotIn((0x3554, 0xFB29), P.STRICT_CHARGING_PROVEN_IDS)
        self.assertNotIn((0x3554, 0xFB29), P.DPI_MODELS)

        self.assertIn((0x3554, 0xF54B), P.GRAVASTAR_DPI_BATTERY_IDS)
        self.assertIn((0x3554, 0xF54B), P.DPI_MODELS)

        for pid in (0xF502, 0xF54B, 0xFB29):
            self.assertIn(pid, P.PIDS[0x3554])

        index = {(d["provider"], d["vendorId"], d["productId"]): d for d in known_ids.build_index()["devices"]}
        self.assertEqual(index[("pulsar", 0x3554, 0xF502)]["kind"], "mouse")
        self.assertEqual(index[("pulsar", 0x3554, 0xF54B)]["kind"], "mouse")
        self.assertEqual(index[("pulsar", 0x3554, 0xFB29)]["kind"], "mouse")

    def test_f502_and_fb29_reject_unproven_or_mismatched_collections_with_zero_io(self):
        for pid, prod in ((0xF502, "VGN F1 PRO"), (0xFB29, "Akko Gaming Mouse")):
            base = _compx_infos(pid, prod)
            bad_cases = [
                ("missing_ff02", _compx_infos(pid, prod, usage_page=0xFF03, usage=0x0000)),
                ("wrong_usage", _compx_infos(pid, prod, usage_page=0xFF02, usage=0x0001)),
                ("wrong_iface", _compx_infos(pid, prod, interface_number=2)),
                ("bad_physical", _compx_infos(pid, prod, physical_id="collection:unresolved")),
                ("wrong_in_sizes", _compx_infos(pid, prod, input_sizes={"7": 17})),
                ("wrong_out_sizes", _compx_infos(pid, prod, output_sizes={"8": 64})),
                ("empty_sizes", _compx_infos(pid, prod, input_sizes={}, output_sizes={})),
                ("wrong_out_len", _compx_infos(pid, prod, output_length=64)),
                ("duplicate_ff02", base + [dict(base[1], path=rb"\\?\hid#dup#0002")]),
                (
                    "sibling_parent_mismatch",
                    [dict(base[0], physical_id=r"pnp:usb\vid_3554&pid_f502\other"), base[1]],
                ),
            ]
            for label, infos in bad_cases:
                with self.subTest(pid=hex(pid), case=label):
                    dev = _FakeCompXDevice()
                    with patch.object(P.hidlist, "enumerate", side_effect=lambda vid=0, rows=infos: rows if vid in (0, 0x3554) else []), \
                         patch.object(P.hid, "device", return_value=dev), \
                         patch.object(P, "output_length", side_effect=AssertionError("strict_r8 must not probe output_length")):
                        self.assertEqual(P.PulsarProvider().poll(), [])
                    self.assertEqual(dev.opened, [])
                    self.assertEqual(dev.writes, [])

    def test_f54b_rejects_missing_duplicate_and_wrong_length_collections_with_zero_io(self):
        pid, prod = 0xF54B, "2.4G Wireless Receiver"
        base = _compx_infos(pid, prod)
        bad_cases = [
            ("wrong_collection_even_17b", [dict(base[0], input_report_length=17, output_report_length=17,
                                                input_report_sizes={"8": 17}, output_report_sizes={"8": 17})]),
            ("wrong_in_sizes", _compx_infos(pid, prod, input_sizes={"7": 17})),
            ("wrong_out_sizes", _compx_infos(pid, prod, output_sizes={"8": 64})),
            ("empty_sizes", _compx_infos(pid, prod, input_sizes={}, output_sizes={})),
            ("wrong_out_len", _compx_infos(pid, prod, output_length=64)),
            ("duplicate_ff02", base + [dict(base[1], path=rb"\\?\hid#dup#0002")]),
        ]
        for label, infos in bad_cases:
            with self.subTest(case=label):
                dev = _FakeCompXDevice()
                with patch.object(P.hidlist, "enumerate", side_effect=lambda vid=0, rows=infos: rows if vid in (0, 0x3554) else []), \
                     patch.object(P.hid, "device", return_value=dev), \
                     patch.object(P, "output_length", return_value=17):
                    self.assertEqual(P.PulsarProvider().poll(), [])
                self.assertEqual(dev.opened, [])
                self.assertEqual(dev.writes, [])

        # Also reject wrong HidP output_length when report size maps are absent
        # (an unknown/None length is accepted as in v1.4.4-beta.1; see test_f54b_unknown_length_*).
        for bad_len in (0, 8, 16, 18, 64):
            with self.subTest(bad_len=bad_len):
                no_maps = [
                    {
                        "vendor_id": 0x3554,
                        "product_id": pid,
                        "product_string": prod,
                        "usage_page": 0xFF02,
                        "usage": 0x0002,
                        "path": rb"\\?\hid#vid_3554&pid_f54b&mi_01&col05#0001",
                    }
                ]
                dev = _FakeCompXDevice()
                with patch.object(P.hidlist, "enumerate", side_effect=lambda vid=0, rows=no_maps: rows if vid in (0, 0x3554) else []), \
                     patch.object(P.hid, "device", return_value=dev), \
                     patch.object(P, "output_length", return_value=bad_len):
                    self.assertEqual(P.PulsarProvider().poll(), [])
                self.assertEqual(dev.opened, [])
                self.assertEqual(dev.writes, [])

    def test_f54b_probe_failure_and_conflicting_descriptor_never_open(self):
        rows = _compx_infos(0xF54B, "2.4G Wireless Receiver")
        for changes in (dict(input_report_sizes=None, output_report_sizes=None,
                             input_report_length=None, output_report_length=None),
                        dict(report_descriptor_error="conflict")):
            control = dict(rows[1], **changes)
            dev = _FakeCompXDevice()
            with patch.object(P.hidlist, "enumerate", side_effect=lambda vid=0: [control] if vid == 0x3554 else []), \
                 patch.object(P.hid, "device", return_value=dev), \
                 patch.object(P, "output_length", side_effect=OSError("no caps")):
                self.assertEqual(P.PulsarProvider().poll(), [])
            self.assertEqual((dev.opened, dev.writes), ([], []))

    def test_f54b_unknown_length_without_maps_is_selected_like_beta1(self):
        rows = _compx_infos(0xF54B, "2.4G Wireless Receiver")
        control = dict(rows[1], input_report_sizes=None, output_report_sizes=None,
                       input_report_length=None, output_report_length=None)
        with patch.object(P, "output_length", return_value=None):
            self.assertIs(P._pick_gravastar_control([control]), control)
        with patch.object(P, "output_length", return_value=P.PAYLOAD_LEN):
            self.assertIs(P._pick_gravastar_control([control]), control)

    def test_f502_f54b_fb29_send_exact_readonly_query_and_decode_valid_replies(self):
        cases = (
            (0xF502, "VGN F1 PRO", "VGN F1 PRO", True, 95, 2),
            (0xF502, "2.4G Wireless Receiver", "VGN F1 Pro", True, 60, 4),
            (0xF54B, "2.4G Wireless Receiver", "GravaStar Mercury 2.4G 接收器", False, 75, 2),
            (0xFB29, "Akko Gaming Mouse", "Akko Pulse01 (wired)", True, 45, 2),
            (0xFB29, "Akko Gaming Mouse", "Akko Pulse01 (wired)", True, 80, 4),
        )
        for pid, prod, expected_name, has_phys, level, length_field in cases:
            with self.subTest(pid=hex(pid), prod=prod, level=level, length_field=length_field):
                infos = _compx_infos(pid, prod)
                # Include an ignored 0x0A event before the valid 0x04 battery reply.
                event_frame = _compx_reply(100, command=0x0A)
                reply_frame = _compx_reply(level, charging=1, mv=4050, length_field=length_field)
                dev = _FakeCompXDevice(reads=[b"", event_frame, reply_frame])
                provider = P.PulsarProvider()
                with patch.object(P.hidlist, "enumerate", side_effect=lambda vid=0, rows=infos: rows if vid in (0, 0x3554) else []), \
                     patch.object(P.hid, "device", return_value=dev), \
                     patch.object(P, "output_length", return_value=None):
                    statuses = provider.poll()
                self.assertEqual(len(statuses), 1)
                st = statuses[0]
                self.assertEqual(dev.writes, [POWER_REQUEST])
                self.assertEqual(dev.opened, [infos[1]["path"]])
                self.assertEqual(dev.closed, 1)
                self.assertEqual((st.name, st.level, st.charging, st.charging_known, st.online, st.kind),
                                 (expected_name, level, False, False, True, "mouse"))
                if has_phys:
                    self.assertEqual(st.physical_id, infos[1]["physical_id"])
                    self.assertEqual(st.key, f"pulsar:3554{pid:04x}:{infos[1]['physical_id']}")
                else:
                    self.assertEqual(st.physical_id, "")
                    self.assertEqual(st.key, f"pulsar:3554{pid:04x}")
                self.assertIsNone(st.dpi)
                self.assertIn("4050 mV", "\n".join(provider.diagnostics()))

                # Normalised public output preserves Grade C and chargingKnown=False.
                pub = server.normalise(st, None, server.utcnow())
                self.assertEqual(pub["verificationLevel"], "C")
                self.assertFalse(pub["chargingKnown"])
                self.assertIsNone(pub["charging"])

                # Silent sleep keeps last reading greyed out with charging_known=False.
                sleep_dev = _FakeCompXDevice(reads=[b"", b""])
                with patch.object(P.hidlist, "enumerate", side_effect=lambda vid=0, rows=infos: rows if vid in (0, 0x3554) else []), \
                     patch.object(P.hid, "device", return_value=sleep_dev):
                    kept = provider.poll()
                self.assertEqual(len(kept), 1)
                self.assertEqual((kept[0].level, kept[0].online, kept[0].wake_on_input, kept[0].charging_known),
                                 (level, False, True, False))

                # Unplug clears the cached card.
                with patch.object(P.hidlist, "enumerate", return_value=[]):
                    self.assertEqual(provider.poll(), [])

    def test_bad_frames_echoes_and_bad_checksums_are_rejected(self):
        bad_frames = [
            ("empty", b""),
            ("request_echo", POWER_REQUEST),
            ("short", _compx_reply(50)[:-1]),
            ("overlong", _compx_reply(50) + b"\x00"),
            ("bad_checksum", _compx_reply(50, break_checksum=True)),
            ("bad_header", _compx_reply(50, header=0x07)),
            ("wrong_cmd", _compx_reply(50, command=0x03)),
            ("nonzero_status", _compx_reply(50, status=0x01)),
            ("level_over_100", _compx_reply(101)),
            ("level_255", _compx_reply(255)),
        ]
        for parser in (P.parse_fb49_power, P.parse_gravastar_power):
            for label, frame in bad_frames:
                with self.subTest(parser=parser.__name__, case=label):
                    self.assertIsNone(parser(frame))
        # parse_fb49_power additionally rejects non-zero address bytes and unexpected length_field.
        self.assertIsNone(P.parse_fb49_power(_compx_reply(50, addr=(0x00, 0x01))))
        self.assertIsNone(P.parse_fb49_power(_compx_reply(50, length_field=0x00)))
        self.assertIsNone(P.parse_fb49_power(_compx_reply(50, length_field=0x06)))

        # End-to-end poll rejects bad frames without accepting false readings.
        for pid, prod in ((0xF502, "VGN F1 PRO"), (0xF54B, "2.4G Wireless Receiver"), (0xFB29, "Akko Gaming Mouse")):
            infos = _compx_infos(pid, prod)
            for label, frame in (
                ("echo", POWER_REQUEST),
                ("bad_checksum", _compx_reply(70, break_checksum=True)),
                ("level_101", _compx_reply(101)),
            ):
                with self.subTest(pid=hex(pid), case=label):
                    dev = _FakeCompXDevice(reads=[b"", frame])
                    with patch.object(P.hidlist, "enumerate", side_effect=lambda vid=0, rows=infos: rows if vid in (0, 0x3554) else []), \
                         patch.object(P.hid, "device", return_value=dev):
                        self.assertEqual(P.PulsarProvider().poll(), [])
                    self.assertEqual(dev.writes, [POWER_REQUEST])
                    self.assertEqual(dev.closed, 1)


if __name__ == "__main__":
    unittest.main()

"""Offline sweep verification tests for Waizowl OGM 8K / Darmoshark 2.4G receivers (incl. 1915:0805 M3 Ultra)."""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401, E402
import families  # noqa: E402
from families import runner  # noqa: E402
from providers import families as provider_module  # noqa: E402

EXPECTED_REQUEST = bytes([0x00, 0x41, 0x00, 0x81, 0x01]) + bytes(59) + bytes([0xDE])


class _FakeHidDevice:
    def __init__(self, replies=(), *, fail: bool = False):
        self.replies = list(replies)
        self.fail = fail
        self.opened: list[bytes] = []
        self.writes: list[bytes] = []
        self.closed = 0

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        if self.fail:
            raise OSError("device gone")
        raw = bytes(data)
        self.writes.append(raw)
        return len(raw)

    def read(self, length, timeout):
        return self.replies.pop(0) if self.replies else []

    def close(self):
        self.closed += 1


def _row(
    *,
    vendor_id: int = 0x1915,
    product_id: int = 0x0805,
    product_string: str = "8K NRF Receiver",
    usage_page: int = 0xFF0A,
    usage: int = 0x0001,
    interface_number: int = 2,
    path: bytes = b"\\\\?\\hid#vid_1915&pid_0805&mi_02#unit1",
    physical_id: str = r"pnp:usb\vid_1915&pid_0805\unit1",
    input_report_length: int = 65,
    output_report_length: int = 65,
    input_report_sizes: dict[str, int] | None = None,
    output_report_sizes: dict[str, int] | None = None,
) -> dict:
    return {
        "vendor_id": vendor_id,
        "product_id": product_id,
        "product_string": product_string,
        "usage_page": usage_page,
        "usage": usage,
        "interface_number": interface_number,
        "path": path,
        "physical_id": physical_id,
        "input_report_length": input_report_length,
        "output_report_length": output_report_length,
        "input_report_sizes": {"0": 65} if input_report_sizes is None else input_report_sizes,
        "output_report_sizes": {"0": 65} if output_report_sizes is None else output_report_sizes,
    }


def _receiver_inventory(
    pid: int = 0x0805,
    product: str = "8K NRF Receiver",
    *,
    include_ff0a: bool = True,
    tag: str = "u1",
) -> list[dict]:
    """Build multi-collection HID inventory matching #1625 (1915:0805) and sibling receivers."""
    physical = rf"pnp:usb\vid_1915&pid_{pid:04x}\{tag}"
    rows = [
        _row(
            product_id=pid, product_string=product, usage_page=0x0001, usage=0x0002,
            interface_number=0, path=rf"\\?\hid#vid_1915&pid_{pid:04x}&mi_00#{tag}".encode(),
            physical_id=physical, input_report_length=8, output_report_length=0,
            input_report_sizes={"0": 8}, output_report_sizes={},
        ),
        _row(
            product_id=pid, product_string=product, usage_page=0x0001, usage=0x0006,
            interface_number=1, path=rf"\\?\hid#vid_1915&pid_{pid:04x}&mi_01&col01#{tag}".encode(),
            physical_id=physical, input_report_length=8, output_report_length=1,
            input_report_sizes={"0": 8}, output_report_sizes={"0": 1},
        ),
        _row(
            product_id=pid, product_string=product, usage_page=0x0001, usage=0x0080,
            interface_number=1, path=rf"\\?\hid#vid_1915&pid_{pid:04x}&mi_01&col02#{tag}".encode(),
            physical_id=physical, input_report_length=2, output_report_length=0,
            input_report_sizes={"1": 2}, output_report_sizes={},
        ),
        _row(
            product_id=pid, product_string=product, usage_page=0x000C, usage=0x0001,
            interface_number=1, path=rf"\\?\hid#vid_1915&pid_{pid:04x}&mi_01&col03#{tag}".encode(),
            physical_id=physical, input_report_length=3, output_report_length=0,
            input_report_sizes={"2": 3}, output_report_sizes={},
        ),
    ]
    if include_ff0a:
        rows.append(
            _row(
                product_id=pid, product_string=product, usage_page=0xFF0A, usage=0x0001,
                interface_number=2, path=rf"\\?\hid#vid_1915&pid_{pid:04x}&mi_02#{tag}".encode(),
                physical_id=physical, input_report_length=65, output_report_length=65,
                input_report_sizes={"0": 65}, output_report_sizes={"0": 65},
            )
        )
    return rows


def _sum_a1(frame: bytearray) -> bytes:
    frame[63] = (0xA1 - sum(frame[:63])) & 0xFF
    return bytes(frame)


def _dms_v2_reply(
    level: int,
    *,
    state: int = 0,
    op: int = 0x41,
    subcmd: int = 0x01,
    opcode: int = 0x8C,
    connected: int = 0x01,
    pid: int = 0x0805,
) -> bytes:
    rep = bytearray(64)
    rep[0] = op
    rep[2] = opcode
    rep[3] = subcmd
    rep[4] = connected
    rep[6] = 0x15  # little-endian 0x1915
    rep[7] = 0x19
    rep[8] = pid & 0xFF
    rep[9] = (pid >> 8) & 0xFF
    rep[10] = state
    rep[11] = level
    return _sum_a1(rep)


def _legacy_reply(
    level: int,
    *,
    state: int = 0,
    op: int = 0x41,
    subcmd: int = 0x01,
    opcode: int = 0x8C,
    profile: int = 0,
) -> bytes:
    rep = bytearray(64)
    rep[0] = op
    rep[2] = opcode
    rep[3] = subcmd
    rep[5] = state
    rep[6] = level
    rep[7] = profile
    return _sum_a1(rep)


def _poll(rows: list[dict], device: _FakeHidDevice):
    provider = provider_module.FamiliesProvider(running=lambda _names: False)
    with patch.object(
        provider_module.hidlist,
        "enumerate",
        side_effect=lambda vid=0: [r for r in rows if r["vendor_id"] == vid],
    ), patch.object(provider_module.hid, "device", return_value=device):
        return provider.poll(), provider


class WaizowlOgm8kFamilyTests(unittest.TestCase):
    def test_collection_identity_selection_and_zero_writes_on_mismatch(self):
        loaded = families.builtin_families()
        fam = loaded["waizowl_ogm_8k"]
        self.assertEqual(fam.level, "C")
        self.assertEqual(fam.kind, "mouse")
        self.assertTrue(fam.prefer_product_name)
        self.assertEqual(
            {(d.vendor_id, d.product_id): d.name for d in fam.devices},
            {
                (0x1915, 0x0723): "Darmoshark N5 / M3 PRO 鼠标",
                (0x1915, 0x0725): "Darmoshark M3 PRO (2.4G)",
                (0x1915, 0x0728): "Waizowl OGM 8K",
                (0x1915, 0x0734): "Darmoshark M3 PRO (4K)",
                (0x1915, 0x0805): "Darmoshark M3 Ultra (8K)",
            },
        )
        self.assertIn(0x1915, families.vendor_ids())
        self.assertTrue(families.wants_caps(0x1915, 0x0805, 0xFF0A, 0x0001))
        self.assertFalse(families.wants_caps(0x1915, 0x0805, 0x0001, 0x0002))
        self.assertEqual(
            families.listed_fallback_directions(0x1915, 0x0805, 0xFF0A, 0x0001),
            ("input", "output"),
        )

        # Selects solely the FF0A:0001 collection from a full #1625 Windows inventory.
        chosen, notes = families.select(_receiver_inventory(0x0805, "8K NRF Receiver"))
        self.assertEqual(notes, [])
        self.assertEqual(len(chosen), 1)
        self.assertEqual(chosen[0][0].id, "waizowl_ogm_8k")
        self.assertEqual((chosen[0][2]["usage_page"], chosen[0][2]["usage"]), (0xFF0A, 0x0001))

        # Zero opens and zero writes for non-matching collections, unknown PIDs,
        # unproven reports, unresolved USB parents, or duplicate FF0A:0001 ambiguity.
        unproven_none = _row(product_id=0x0805)
        unproven_none["input_report_sizes"] = None
        unproven_none["output_report_sizes"] = None

        mismatch_cases = [
            ("missing_ff0a", _receiver_inventory(0x0805, "8K NRF Receiver", include_ff0a=False)),
            ("wrong_usage", [_row(product_id=0x0805, usage_page=0xFF0A, usage=0x0002)]),
            ("wrong_page", [_row(product_id=0x0805, usage_page=0xFF0B, usage=0x0001)]),
            ("unknown_pid_0804", [_row(product_id=0x0804, product_string="8K NRF Receiver")]),
            ("wrong_vendor", [_row(vendor_id=0x1916, product_id=0x0805)]),
            ("wrong_input_len_64", [_row(product_id=0x0805, input_report_length=64, input_report_sizes={"0": 64})]),
            ("wrong_output_len_64", [_row(product_id=0x0805, output_report_length=64, output_report_sizes={"0": 64})]),
            ("wrong_report_id_1", [_row(product_id=0x0805, output_report_sizes={"1": 65})]),
            ("extra_report_id_in_collection", [_row(product_id=0x0805, input_report_sizes={"0": 65, "1": 65})]),
            ("unproven_caps", [unproven_none]),
            ("unresolved_parent", [_row(product_id=0x0805, physical_id="collection:1915:0805")]),
            (
                "duplicate_ff0a_ambiguous",
                [
                    _row(product_id=0x0805, path=b"ff0a-a"),
                    _row(product_id=0x0805, path=b"ff0a-b"),
                ],
            ),
        ]
        for label, inv in mismatch_cases:
            with self.subTest(case=label):
                dev = _FakeHidDevice(replies=[_dms_v2_reply(88, state=1)])
                statuses, _ = _poll(inv, dev)
                self.assertEqual(statuses, [])
                self.assertEqual(dev.opened, [])
                self.assertEqual(dev.writes, [])

    def test_valid_dms_v2_and_legacy_replies_and_exact_request_bytes(self):
        self.assertEqual(len(EXPECTED_REQUEST), 65)
        self.assertEqual(sum(EXPECTED_REQUEST[1:]) & 0xFF, 0xA1)

        cases = [
            # (pid, product_str, expected_name, reply, level, charging, charging_known)
            (0x0805, "8K NRF Receiver", "8K NRF Receiver", _dms_v2_reply(1, state=0), 1, False, True),
            (0x0805, "8K NRF Receiver", "8K NRF Receiver", _dms_v2_reply(87, state=0), 87, False, True),
            (0x0805, "8K NRF Receiver", "8K NRF Receiver", _dms_v2_reply(64, state=1), 64, True, True),
            (0x0805, "8K NRF Receiver", "8K NRF Receiver", _dms_v2_reply(100, state=2), 100, False, True),
            # Official dms_v2 Ut.getPower() normalizes state==3 to 0 (not charging).
            (0x0805, "8K NRF Receiver", "8K NRF Receiver", _dms_v2_reply(73, state=3), 73, False, True),
            # Blank product_string falls back to the catalog device name.
            (0x0805, "", "Darmoshark M3 Ultra (8K)", _dms_v2_reply(52, state=1, op=0x01), 52, True, True),
            # Legacy dms v1 / Waizowl OGM 8K keeps charging unknown so Waizowl byte[5] is never misread.
            (0x0728, "OGM 8K", "OGM 8K", _legacy_reply(94, state=1), 94, False, False),
            (0x0734, "8KP NRF Dongle", "8KP NRF Dongle", _legacy_reply(63, state=3), 63, False, False),
        ]
        for pid, product, expected_name, reply, expected_level, expected_charging, expected_known in cases:
            with self.subTest(pid=hex(pid), level=expected_level, charging=expected_charging):
                dev = _FakeHidDevice(replies=[reply])
                statuses, _ = _poll(_receiver_inventory(pid, product), dev)
                self.assertEqual(len(dev.writes), 1)
                self.assertEqual(dev.writes[0], EXPECTED_REQUEST)
                self.assertEqual(len(statuses), 1)
                st = statuses[0]
                self.assertEqual(st.name, expected_name)
                self.assertEqual(st.level, expected_level)
                self.assertIs(st.charging, expected_charging)
                self.assertIs(st.charging_known, expected_known)
                self.assertEqual(st.kind, "mouse")
                self.assertEqual(st.source, "families")
                self.assertEqual(st.model_source, "family:waizowl_ogm_8k")
                self.assertEqual(st.verification_level, "C")
                self.assertEqual(dev.closed, 1)

    def test_rejects_bad_checksum_headers_sleeping_zero_echo_and_silent(self):
        fam = families.builtin_families()["waizowl_ogm_8k"]
        read = fam.reads[0]

        bad_checksum = bytearray(_dms_v2_reply(80, state=1))
        bad_checksum[63] ^= 0x01

        missing_checksum = bytearray(_dms_v2_reply(80, state=1))
        missing_checksum[63] = 0x00

        wrong_op = _sum_a1(bytearray(_dms_v2_reply(80, state=1, op=0x42)))
        wrong_subcmd = _sum_a1(bytearray(_dms_v2_reply(80, state=1, subcmd=0x02)))

        # Sleeping/offline mouse: dms_v2 byte[11] == 0 must stay offline and must NOT fall back to byte[6] == 0x15 (21%).
        v2_zero_asleep = _dms_v2_reply(0, state=0, connected=0)
        v2_over_100 = _dms_v2_reply(101, state=0)
        legacy_zero_asleep = _legacy_reply(0, state=0)
        legacy_over_100 = _legacy_reply(101, state=0)

        bad_frames = [
            ("bad_checksum", bytes(bad_checksum)),
            ("missing_checksum_zero_trailer", bytes(missing_checksum)),
            ("short_frame_63B", _dms_v2_reply(80)[:63]),
            ("short_frame_16B", _dms_v2_reply(80)[:16]),
            ("long_frame_65B", b"\x00" + _dms_v2_reply(80)),
            ("wrong_op_byte0", wrong_op),
            ("wrong_subcmd_byte3", wrong_subcmd),
            ("dms_v2_zero_asleep_no_fallback_to_21", v2_zero_asleep),
            ("dms_v2_over_100", v2_over_100),
            ("legacy_zero_asleep", legacy_zero_asleep),
            ("legacy_over_100", legacy_over_100),
        ]
        for label, frame in bad_frames:
            with self.subTest(case=label):
                dev = _FakeHidDevice(replies=[frame])
                outcome = runner.run(dev, fam, read)
                self.assertEqual(outcome.kind, "rejected")
                self.assertIsNone(outcome.level)

                statuses, _ = _poll(_receiver_inventory(0x0805, "8K NRF Receiver"), _FakeHidDevice(replies=[frame]))
                self.assertEqual(statuses, [])

        # Request echo is ignored and silent sleeping receiver yields no reading.
        echo_payload = EXPECTED_REQUEST[1:]
        statuses_echo, _ = _poll(_receiver_inventory(0x0805, "8K NRF Receiver"), _FakeHidDevice(replies=[echo_payload]))
        self.assertEqual(statuses_echo, [])
        statuses_silent, _ = _poll(_receiver_inventory(0x0805, "8K NRF Receiver"), _FakeHidDevice(replies=[]))
        self.assertEqual(statuses_silent, [])


if __name__ == "__main__":
    unittest.main()

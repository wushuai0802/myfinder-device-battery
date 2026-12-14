"""Offline regression tests for LeadJoy Xeno Pro / TianJian Pro (4131:830A)."""
from __future__ import annotations

from contextlib import contextmanager
from dataclasses import replace
import importlib.util
from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import _hidstub  # noqa: E402, F401
from battery_hid import report_descriptor_proof  # noqa: E402
import catalog  # noqa: E402
import diagnostics_projection  # noqa: E402
import hid_guard  # noqa: E402
import known_ids  # noqa: E402
from providers import leadjoy_zhiwan as LJ  # noqa: E402
import server  # noqa: E402


EXPECTED_QUERY = bytes.fromhex("00 A5 08 CC 81 A1 63 0E 0C") + bytes(56)
# Live capture from JMechan/wirebatt (4131:830A FF80):
# {"c": 14, "e": 0, "r": {"mb": 74, "sb": 0, "cs": 0}}, checksum 0x66.
LIVE_CAPTURE_26B = bytes.fromhex(
    "A5 1A CC 83 A1 63 0E A1 65 00 A1 72 83 A2 6D 62 4A A2 73 62 00 A2 63 73 00 66"
)


def _pad64(frame: bytes) -> bytes:
    assert len(frame) <= 64
    return frame + bytes(64 - len(frame))


def _pad65(frame: bytes, *, report_id: int = 0x00) -> bytes:
    assert len(frame) <= 64
    return bytes((report_id,)) + frame + bytes(64 - len(frame))


def _zhiwan_frame(inner: bytes) -> bytes:
    body = bytes((0xA5, len(inner) + 4, 0xCC)) + inner
    return body + bytes((sum(body) & 0xFF,))


def _leadjoy_zhiwan_write_validator(frame: bytes):
    if frame != EXPECTED_QUERY:
        return "LeadJoy zhiwan non-readonly command forbidden (allowlist: 65B 00 A5 08 CC 81 A1 63 0E 0C)"
    return None


def _proposed_capability() -> hid_guard.ProviderWriteCapability:
    return replace(
        hid_guard.QUERY_OUTPUT,
        write_validator=_leadjoy_zhiwan_write_validator,
        feature_validator=hid_guard._forbid_feature_write("LeadJoy zhiwan"),
    )


@contextmanager
def _with_leadjoy_guard_capability():
    if "leadjoy_zhiwan" in hid_guard.PROVIDER_WRITE_CAPABILITIES:
        yield
        return
    extended = dict(hid_guard.PROVIDER_WRITE_CAPABILITIES)
    extended["leadjoy_zhiwan"] = _proposed_capability()
    with patch.object(hid_guard, "PROVIDER_WRITE_CAPABILITIES", extended):
        yield


def _xeno_pro_inventory(
    *,
    vid: int = 0x4131,
    pid: int = 0x830A,
    product: str = "Hid Gamepade",
    manufacturer: str = "LiteEMF",
    physical: str | None = None,
    mi03_iface: int = 3,
    mi03_page: int = 0xFF80,
    mi03_usage: int = 0x0001,
    in_len: int = 65,
    out_len: int = 65,
    in_sizes: dict | None = None,
    out_sizes: dict | None = None,
    proof: str = "valid",
    path: object = None,
    include_mi03: bool = True,
    duplicate_mi03: bool = False,
) -> list[dict]:
    """Build real Issue #2765 composite HID inventory for 4131:830A."""
    phys = physical if physical is not None else rf"pnp:usb\vid_{vid:04x}&pid_{pid:04x}\6&1a2b3c4d&0&4"
    common = {
        "vendor_id": vid,
        "product_id": pid,
        "product_string": product,
        "manufacturer_string": manufacturer,
        "release_number": 0x0100,
        "physical_id": phys,
    }
    mi03_path = (
        rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_{mi03_iface:02x}#7&xeno&0&0000#{{4d1e55b2-f16f-11cf-88cb-001111000030}}".encode()
        if path is None
        else path
    )
    rows = [
        dict(
            common,
            interface_number=0,
            usage_page=0x0001,
            usage=0x0005,
            path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_00#7&xeno&0&0001".encode(),
            input_report_length=16,
            output_report_length=0,
            input_report_sizes={"0": 16},
        ),
        dict(
            common,
            interface_number=1,
            usage_page=0x0001,
            usage=0x0006,
            path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_01&col01#7&xeno&0&0002".encode(),
            input_report_length=18,
            output_report_length=2,
            input_report_sizes={"3": 18},
            output_report_sizes={"3": 2},
        ),
        dict(
            common,
            interface_number=1,
            usage_page=0x000C,
            usage=0x0001,
            path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_01&col02#7&xeno&0&0003".encode(),
            input_report_length=5,
            output_report_length=0,
            input_report_sizes={"8": 5},
        ),
        dict(
            common,
            interface_number=2,
            usage_page=0x0001,
            usage=0x0002,
            path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_02#7&xeno&0&0004".encode(),
            input_report_length=7,
            output_report_length=0,
            input_report_sizes={"4": 7},
        ),
    ]
    if include_mi03:
        mi03 = dict(
            common,
            interface_number=mi03_iface,
            usage_page=mi03_page,
            usage=mi03_usage,
            path=mi03_path,
            input_report_length=in_len,
            output_report_length=out_len,
            input_report_sizes={"0": 65} if in_sizes is None and in_len == 65 else in_sizes,
            output_report_sizes={"0": 65} if out_sizes is None and out_len == 65 else out_sizes,
        )
        if proof == "missing_sizes":
            mi03.pop("input_report_sizes", None)
            mi03.pop("output_report_sizes", None)
        elif proof == "missing_in_sizes":
            mi03.pop("input_report_sizes", None)
        elif proof == "missing_out_sizes":
            mi03.pop("output_report_sizes", None)
        rows.insert(0, mi03)
        if duplicate_mi03:
            rows.append(dict(mi03, path=mi03_path + b"_dup"))
    return rows


class _FakeZhiwanDevice:
    def __init__(self, replies=(), *, stale_frames=(), short_write: bool = False,
                 raise_write: bool = False, raise_read: bool = False):
        self._stale = list(stale_frames)
        self._replies = list(replies)
        self.short_write = short_write
        self.raise_write = raise_write
        self.raise_read = raise_read
        self.opened: list[object] = []
        self.writes: list[bytes] = []
        self.reads: list[tuple[int, int]] = []
        self.closed = 0
        self._written = False
        self.now = 0.0

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        frame = bytes(data)
        self.writes.append(frame)
        if self.raise_write:
            raise OSError("HID write failed")
        if self.short_write:
            return len(frame) - 1
        self._written = True
        return len(frame)

    def read(self, length, timeout_ms=0):
        assert length == 65
        assert timeout_ms >= 1
        self.reads.append((length, timeout_ms))
        if not self._written:
            return self._stale.pop(0)[:length] if self._stale else b""
        if self.raise_read:
            raise OSError("HID read failed")
        if self._replies:
            item = self._replies.pop(0)
            if isinstance(item, Exception):
                raise item
            self.now += 0.01
            return item[:length]
        self.now += timeout_ms / 1000.0
        return b""

    def send_feature_report(self, _data):
        raise AssertionError("leadjoy_zhiwan must never send Feature reports")

    def get_feature_report(self, _rid, _length):
        raise AssertionError("leadjoy_zhiwan must never read Feature reports")

    def close(self):
        self.closed += 1


class SweepNew4131Tests(unittest.TestCase):
    def test_collection_identity_selection_and_zero_writes_on_mismatch(self):
        # Raw HID descriptor proof for unnumbered 65B Report 0x00 on FF80:0001.
        desc = bytes([
            0x06, 0x80, 0xFF,        # Usage Page (0xFF80)
            0x09, 0x01,              # Usage (0x0001)
            0xA1, 0x01,              # Collection (Application)
            0x15, 0x00, 0x26, 0xFF, 0x00, 0x75, 0x08, 0x95, 0x40,
            0x09, 0x01, 0x81, 0x02,  # Input (64 bytes -> 65 with Report ID 0)
            0x09, 0x01, 0x91, 0x02,  # Output (64 bytes -> 65 with Report ID 0)
            0xC0,
        ])
        parsed, reason = report_descriptor_proof(desc, target=(0xFF80, 0x0001))
        self.assertIsNone(reason)
        self.assertEqual(parsed, {(0xFF80, 0x0001): {"input": {"0": 65}, "output": {"0": 65}, "feature": {}}})

        inv = _xeno_pro_inventory()
        matched = [row for row in inv if LJ.matches_collection(row)]
        self.assertEqual(len(matched), 1)
        self.assertEqual(matched[0]["interface_number"], 3)
        self.assertEqual((matched[0]["usage_page"], matched[0]["usage"]), (0xFF80, 0x0001))
        self.assertTrue(LJ.reports_proven(matched[0]))

        bad_cases = [
            ("wrong_vid", _xeno_pro_inventory(vid=0x2DC8)),
            ("r20_standby_4131_8008", _xeno_pro_inventory(pid=0x8008)),
            ("other_4131_3519", _xeno_pro_inventory(pid=0x3519)),
            ("only_std_hid_no_mi03", _xeno_pro_inventory(include_mi03=False)),
            ("wrong_interface_mi00", _xeno_pro_inventory(mi03_iface=0)),
            ("wrong_interface_mi02", _xeno_pro_inventory(mi03_iface=2)),
            ("wrong_interface_minus1", _xeno_pro_inventory(mi03_iface=-1)),
            ("wrong_usage_page_ff00", _xeno_pro_inventory(mi03_page=0xFF00, mi03_usage=0x0001)),
            ("wrong_usage_0002", _xeno_pro_inventory(mi03_page=0xFF80, mi03_usage=0x0002)),
            ("missing_both_report_sizes", _xeno_pro_inventory(proof="missing_sizes")),
            ("missing_input_report_sizes", _xeno_pro_inventory(proof="missing_in_sizes")),
            ("missing_output_report_sizes", _xeno_pro_inventory(proof="missing_out_sizes")),
            ("wrong_input_len_64", _xeno_pro_inventory(in_len=64, in_sizes={"0": 64})),
            ("wrong_output_len_64", _xeno_pro_inventory(out_len=64, out_sizes={"0": 64})),
            ("wrong_output_len_66", _xeno_pro_inventory(out_len=66, out_sizes={"0": 66})),
            ("wrong_input_report_id_1", _xeno_pro_inventory(in_sizes={"1": 65})),
            ("wrong_output_report_id_1", _xeno_pro_inventory(out_sizes={"1": 65})),
            ("mixed_report_ids", _xeno_pro_inventory(in_sizes={"0": 65, "1": 65})),
            ("duplicate_mi03", _xeno_pro_inventory(duplicate_mi03=True)),
            ("unresolved_collection_parent", _xeno_pro_inventory(physical="collection:unresolved")),
            ("mismatched_parent_pid_8008", _xeno_pro_inventory(physical=r"pnp:usb\vid_4131&pid_8008\5&1234")),
            ("empty_path", _xeno_pro_inventory(path=b"")),
            ("nul_path", _xeno_pro_inventory(path=b"\\\\?\\hid#vid_4131&pid_830a&mi_03#bad\x00path")),
            ("mi02_path_mismatch", _xeno_pro_inventory(path=br"\\?\hid#vid_4131&pid_830a&mi_02#7&xeno&0&0000")),
            ("other_pid_path_mismatch", _xeno_pro_inventory(path=br"\\?\hid#vid_4131&pid_8008&mi_03#7&xeno&0&0000")),
            ("bool_usage_true", _xeno_pro_inventory(mi03_usage=True)),
            ("unhashable_product_id", [dict(_xeno_pro_inventory()[0], product_id=[0x830A])]),
            ("float_vendor_id", [dict(_xeno_pro_inventory()[0], vendor_id=float(0x4131))]),
            ("none_inventory", None),
        ]
        for label, bad_inv in bad_cases:
            with self.subTest(label=label):
                prov = LJ.LeadJoyZhiwanProvider()
                with patch.object(LJ.hidlist, "enumerate", return_value=bad_inv), \
                        patch.object(LJ.hid_guard, "open_device") as mock_open:
                    self.assertEqual(prov.poll(), [])
                mock_open.assert_not_called()

    def test_request_bytes_reply_parsing_and_end_to_end_poll(self):
        self.assertEqual(LJ.make_battery_request(), EXPECTED_QUERY)
        self.assertEqual(len(LJ.BATTERY_REQUEST), 65)

        # 1. Live wirebatt capture (26B raw, 64B padded, 27B RID-prefixed, 65B RID-prefixed).
        for variant in (
            LIVE_CAPTURE_26B,
            _pad64(LIVE_CAPTURE_26B),
            bytes((0x00,)) + LIVE_CAPTURE_26B,
            _pad65(LIVE_CAPTURE_26B),
        ):
            reading = LJ.parse_battery_reply(variant)
            self.assertIsNotNone(reading)
            self.assertEqual(reading.master_battery, 74)
            self.assertEqual(reading.slave_battery, 0)
            self.assertEqual(reading.percentage, 74)
            self.assertFalse(reading.charging)
            self.assertTrue(reading.charging_known)
            self.assertFalse(reading.sleeping)

        # 2. Slave battery (2.4G controller) takes priority over master, bool cs=true (0xC3).
        slave_charging = _zhiwan_frame(bytes([
            0x83, 0xA1, ord("c"), 0x0E, 0xA1, ord("e"), 0x00, 0xA1, ord("r"), 0x83,
            0xA2, ord("m"), ord("b"), 0x64,
            0xA2, ord("s"), ord("b"), 80,
            0xA2, ord("c"), ord("s"), 0xC3,
        ]))
        r_slave = LJ.parse_battery_reply(_pad64(slave_charging))
        self.assertEqual((r_slave.percentage, r_slave.charging, r_slave.charging_known, r_slave.sleeping),
                         (80, True, True, False))

        # 3. Full (100% + integer cs=1) and alternative 'd' map / uint8 (0xCC) / long keys.
        full_d = _zhiwan_frame(bytes([
            0x82, 0xA1, ord("c"), 0x0E, 0xA1, ord("d"), 0x83,
            0xAE, *b"master_battery", 0xCC, 100,
            0xAD, *b"slave_battery", 0x00,
            0xAB, *b"is_charging", 0x01,
        ]))
        r_full = LJ.parse_battery_reply(_pad65(full_d))
        self.assertEqual((r_full.percentage, r_full.charging, r_full.charging_known, r_full.sleeping),
                         (100, True, True, False))

        # 4. Absent 'e' and absent 'cs' -> charging_known=False.
        no_cs = _zhiwan_frame(bytes([
            0x82, 0xA1, ord("c"), 0x0E, 0xA1, ord("r"), 0x81, 0xA2, ord("s"), ord("b"), 45,
        ]))
        r_nocs = LJ.parse_battery_reply(no_cs)
        self.assertEqual((r_nocs.percentage, r_nocs.charging, r_nocs.charging_known, r_nocs.sleeping),
                         (45, False, False, False))

        # 5. Sleeping (mb=0, sb=0, cs=0) and dead-battery charging (mb=0, sb=0, cs=1).
        sleeping = _zhiwan_frame(bytes([
            0x83, 0xA1, ord("c"), 0x0E, 0xA1, ord("e"), 0x00, 0xA1, ord("r"), 0x83,
            0xA2, ord("m"), ord("b"), 0x00, 0xA2, ord("s"), ord("b"), 0x00, 0xA2, ord("c"), ord("s"), 0x00,
        ]))
        r_sleep = LJ.parse_battery_reply(_pad64(sleeping))
        self.assertTrue(r_sleep.sleeping)
        self.assertIsNone(r_sleep.percentage)

        dead_charging = _zhiwan_frame(bytes([
            0x83, 0xA1, ord("c"), 0x0E, 0xA1, ord("e"), 0x00, 0xA1, ord("r"), 0x83,
            0xA2, ord("m"), ord("b"), 0x00, 0xA2, ord("s"), ord("b"), 0x00, 0xA2, ord("c"), ord("s"), 0x01,
        ]))
        r_dead = LJ.parse_battery_reply(_pad64(dead_charging))
        self.assertFalse(r_dead.sleeping)
        self.assertIsNone(r_dead.percentage)
        self.assertTrue(r_dead.charging)

        # 6. End-to-end poll: drains stale frames, skips echoed request & unrelated command, decodes live capture.
        inv = _xeno_pro_inventory()
        mi03_path = inv[0]["path"]
        unrelated_cmd = _zhiwan_frame(bytes([
            0x83, 0xA1, ord("c"), 0x01, 0xA1, ord("e"), 0x00, 0xA1, ord("r"), 0x80,
        ]))
        fake = _FakeZhiwanDevice(
            stale_frames=[_pad64(LIVE_CAPTURE_26B)],
            replies=[
                EXPECTED_QUERY[1:],        # echoed request skipped
                _pad64(unrelated_cmd),     # unrelated identity/status packet skipped
                _pad64(LIVE_CAPTURE_26B),  # valid 0x0E response (74%)
            ],
        )
        prov = LJ.LeadJoyZhiwanProvider()
        with _with_leadjoy_guard_capability(), \
                patch.object(LJ.hidlist, "enumerate", return_value=inv), \
                patch.object(LJ.hid, "device", return_value=fake), \
                patch.object(LJ, "time", SimpleNamespace(monotonic=lambda: fake.now)):
            statuses = prov.poll()

        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual(fake.opened, [mi03_path])
        self.assertEqual(fake.writes, [EXPECTED_QUERY])
        self.assertEqual(fake.closed, 1)
        self.assertEqual(st.name, "LeadJoy 天剑 Pro / Xeno Pro")
        self.assertEqual(st.kind, "gamepad")
        self.assertEqual(st.source, "leadjoy_zhiwan")
        self.assertEqual(st.level, 74)
        self.assertFalse(st.charging)
        self.assertTrue(st.charging_known)
        self.assertTrue(st.online)
        self.assertTrue(st.connection_known)
        self.assertEqual(st.verification_level, "C")
        self.assertTrue(st.unconfirmed)

        norm = server.normalise(st, None, server.utcnow())
        self.assertEqual(norm["name"], "LeadJoy 天剑 Pro / Xeno Pro")
        self.assertEqual(norm["percent"], 74)
        self.assertEqual(norm["kind"], "gamepad")
        self.assertIs(norm["charging"], False)
        self.assertIs(norm["chargingKnown"], True)
        self.assertTrue(norm["online"])
        self.assertTrue(norm["unconfirmed"])
        self.assertEqual(norm["verificationLevel"], catalog.verification_for("leadjoy_zhiwan")[0])

        # 7. Sleeping response clears stale previous percentage cleanly.
        fake_sleep = _FakeZhiwanDevice(replies=[_pad64(sleeping)])
        prov_sleep = LJ.LeadJoyZhiwanProvider()
        with _with_leadjoy_guard_capability(), \
                patch.object(LJ.hidlist, "enumerate", return_value=inv), \
                patch.object(LJ.hid, "device", return_value=fake_sleep), \
                patch.object(LJ, "time", SimpleNamespace(monotonic=lambda: fake_sleep.now)):
            [st_sleep] = prov_sleep.poll()
        self.assertFalse(st_sleep.online)
        self.assertIsNone(st_sleep.level)
        self.assertTrue(st_sleep.level_unavailable)
        norm_sleep = server.normalise(st_sleep, norm, server.utcnow())
        self.assertFalse(norm_sleep["online"])
        self.assertEqual(norm_sleep["connectionState"], "disconnected")
        self.assertIsNone(norm_sleep["percent"])

        # 8. Dead battery while charging emits online=True, charging=True, level=None.
        fake_dead = _FakeZhiwanDevice(replies=[_pad64(dead_charging)])
        with _with_leadjoy_guard_capability(), \
                patch.object(LJ.hidlist, "enumerate", return_value=inv), \
                patch.object(LJ.hid, "device", return_value=fake_dead), \
                patch.object(LJ, "time", SimpleNamespace(monotonic=lambda: fake_dead.now)):
            [st_dead] = LJ.LeadJoyZhiwanProvider().poll()
        norm_dead = server.normalise(st_dead, norm, server.utcnow())
        self.assertTrue(norm_dead["online"])
        self.assertIs(norm_dead["charging"], True)
        self.assertIs(norm_dead["chargingKnown"], True)
        self.assertIsNone(norm_dead["percent"])

        # 9. Full 65-byte Report 0x00 prefixed reply with 64-byte frame_len must not be truncated by dev.read().
        pad_str = b"p" * 41
        full64_inner = bytes([
            0x83,
            0xA1, ord("c"), 0x0E,
            0xA1, ord("r"), 0x82,
            0xA2, ord("m"), ord("b"), 88,
            0xA2, ord("c"), ord("s"), 0x01,
            0xA1, ord("p"), 0xD9, len(pad_str),
        ]) + pad_str
        full64_frame = _zhiwan_frame(full64_inner)
        self.assertEqual(len(full64_frame), 64)
        self.assertEqual(full64_frame[1], 64)
        report65 = _pad65(full64_frame)
        self.assertEqual(len(report65), 65)
        fake_65 = _FakeZhiwanDevice(stale_frames=[report65], replies=[report65])
        with _with_leadjoy_guard_capability(), \
                patch.object(LJ.hidlist, "enumerate", return_value=inv), \
                patch.object(LJ.hid, "device", return_value=fake_65), \
                patch.object(LJ, "time", SimpleNamespace(monotonic=lambda: fake_65.now)):
            [st_65] = LJ.LeadJoyZhiwanProvider().poll()
        self.assertEqual((st_65.level, st_65.charging, st_65.charging_known, st_65.online), (88, True, True, True))
        self.assertTrue(all(length == 65 for length, _timeout in fake_65.reads))

    def test_rejects_bad_frames_checksum_msgpack_and_io_errors(self):
        bad_chk = bytearray(LIVE_CAPTURE_26B)
        bad_chk[-1] ^= 0xFF

        bad_hdr = bytearray(LIVE_CAPTURE_26B)
        bad_hdr[0] = 0xAA
        bad_hdr[-1] = sum(bad_hdr[:-1]) & 0xFF

        bad_magic = bytearray(LIVE_CAPTURE_26B)
        bad_magic[2] = 0xAA
        bad_magic[-1] = sum(bad_magic[:-1]) & 0xFF

        bad_len_too_big = bytearray(LIVE_CAPTURE_26B)
        bad_len_too_big[1] = 65
        bad_len_too_big[-1] = sum(bad_len_too_big[:-1]) & 0xFF

        bad_len_too_small = bytearray(LIVE_CAPTURE_26B)
        bad_len_too_small[1] = 4
        bad_len_too_small[-1] = sum(bad_len_too_small[:-1]) & 0xFF

        # Trailing garbage inside checksummed msgpack region (valid checksum, invalid msgpack length).
        trailing_garbage = bytearray(LIVE_CAPTURE_26B[:-1]) + bytes((0x00,))
        trailing_garbage[1] = len(trailing_garbage) + 1
        trailing_garbage.append(sum(trailing_garbage) & 0xFF)

        wrong_cmd = _zhiwan_frame(bytes([
            0x83, 0xA1, ord("c"), 0x0D, 0xA1, ord("e"), 0x00, 0xA1, ord("r"), 0x83,
            0xA2, ord("m"), ord("b"), 74, 0xA2, ord("s"), ord("b"), 0, 0xA2, ord("c"), ord("s"), 0,
        ]))
        missing_cmd = _zhiwan_frame(bytes([
            0x82, 0xA1, ord("e"), 0x00, 0xA1, ord("r"), 0x82, 0xA2, ord("m"), ord("b"), 74, 0xA2, ord("c"), ord("s"), 0,
        ]))
        proto_err = _zhiwan_frame(bytes([
            0x83, 0xA1, ord("c"), 0x0E, 0xA1, ord("e"), 0x01, 0xA1, ord("r"), 0x81, 0xA2, ord("m"), ord("b"), 74,
        ]))
        non_map_root = _zhiwan_frame(bytes([0x91, 0x0E]))
        non_map_r = _zhiwan_frame(bytes([0x82, 0xA1, ord("c"), 0x0E, 0xA1, ord("r"), 0xC0]))
        missing_batt = _zhiwan_frame(bytes([
            0x83, 0xA1, ord("c"), 0x0E, 0xA1, ord("e"), 0x00, 0xA1, ord("r"), 0x81, 0xA2, ord("c"), ord("s"), 0,
        ]))
        mb_over_100 = _zhiwan_frame(bytes([
            0x82, 0xA1, ord("c"), 0x0E, 0xA1, ord("r"), 0x81, 0xA2, ord("m"), ord("b"), 101,
        ]))
        sb_255 = _zhiwan_frame(bytes([
            0x82, 0xA1, ord("c"), 0x0E, 0xA1, ord("r"), 0x81, 0xA2, ord("s"), ord("b"), 0xCC, 0xFF,
        ]))
        mb_bool = _zhiwan_frame(bytes([
            0x82, 0xA1, ord("c"), 0x0E, 0xA1, ord("r"), 0x81, 0xA2, ord("m"), ord("b"), 0xC3,
        ]))
        bad_cs_val = _zhiwan_frame(bytes([
            0x82, 0xA1, ord("c"), 0x0E, 0xA1, ord("r"), 0x82, 0xA2, ord("m"), ord("b"), 74, 0xA2, ord("c"), ord("s"), 2,
        ]))
        bad_marker = _zhiwan_frame(bytes([0xC1]))
        bad_utf8 = _zhiwan_frame(bytes([0x82, 0xA1, ord("c"), 0x0E, 0xA1, 0xFF, 0x00]))
        dup_key = _zhiwan_frame(bytes([
            0x82, 0xA1, ord("c"), 0x0E, 0xA1, ord("c"), 0x0E,
        ]))
        deep_nested = _zhiwan_frame(bytes([0x81, 0xA1, ord("c")] * 10 + [0x0E]))

        bad_frames = [
            EXPECTED_QUERY,
            EXPECTED_QUERY[1:],
            bytes(bad_chk),
            bytes(bad_hdr),
            bytes(bad_magic),
            bytes(bad_len_too_big),
            bytes(bad_len_too_small),
            bytes(trailing_garbage),
            _pad65(LIVE_CAPTURE_26B, report_id=0x01),   # wrong report ID at 65B
            LIVE_CAPTURE_26B[:4],                       # too short
            _pad65(LIVE_CAPTURE_26B) + b"\x00",         # 66B too long
            bytes(64),
            bytes(65),
            wrong_cmd,
            missing_cmd,
            proto_err,
            non_map_root,
            non_map_r,
            missing_batt,
            mb_over_100,
            sb_255,
            mb_bool,
            bad_cs_val,
            bad_marker,
            bad_utf8,
            dup_key,
            deep_nested,
            None,
            "A51ACC",
            [0xA5, 0x1A, 0xCC, 256] + [0] * 22,
            [True, 0x1A, 0xCC] + [0] * 23,
        ]
        for bad in bad_frames:
            with self.subTest(bad=repr(bad)[:48]):
                self.assertIsNone(LJ.parse_battery_reply(bad))

        # hid unavailable and enumeration error both fail closed with zero opens.
        prov_no_hid = LJ.LeadJoyZhiwanProvider()
        with patch.object(LJ, "hid", None):
            self.assertEqual(prov_no_hid.poll(), [])
        self.assertTrue(any("hidapi unavailable" in d for d in prov_no_hid.diagnostics()))

        prov_enum_err = LJ.LeadJoyZhiwanProvider()
        with patch.object(LJ.hidlist, "enumerate", side_effect=OSError("enum fail")), \
                patch.object(LJ.hid_guard, "open_device") as mock_open:
            self.assertEqual(prov_enum_err.poll(), [])
        mock_open.assert_not_called()
        self.assertTrue(any("enumeration failed" in d for d in prov_enum_err.diagnostics()))

        inv = _xeno_pro_inventory()
        for kwargs, expect_diag in (
            ({"short_write": True}, "query write failed"),
            ({"raise_write": True}, "HID I/O failed"),
            ({"raise_read": True}, "HID I/O failed"),
            ({"replies": [bytes(64), bytes(bad_chk)]}, "no valid battery reply"),
        ):
            with self.subTest(diag=expect_diag):
                fake = _FakeZhiwanDevice(**kwargs)
                prov = LJ.LeadJoyZhiwanProvider()
                with _with_leadjoy_guard_capability(), \
                        patch.object(LJ.hidlist, "enumerate", return_value=inv), \
                        patch.object(LJ.hid, "device", return_value=fake), \
                        patch.object(LJ, "time", SimpleNamespace(monotonic=lambda: fake.now)):
                    self.assertEqual(prov.poll(), [])
                self.assertEqual(fake.closed, 1)
                self.assertTrue(any(expect_diag in d for d in prov.diagnostics()))
                self.assertTrue(all(len(diagnostics_projection.reader_health_summary(d)) <= 48 for d in prov.diagnostics()))

    def test_proposed_hid_guard_allowlist_static_source_and_hygiene_contract(self):
        pol = replace(
            hid_guard.policy_for("leadjoy_zhiwan", allowed_paths=hid_guard.UNRESTRICTED_PATHS),
            read_only=False,
            allow_write=True,
            allow_feature=False,
            write_validator=_leadjoy_zhiwan_write_validator,
            feature_validator=hid_guard._forbid_feature_write("LeadJoy zhiwan"),
            tier=hid_guard.WriteTier.TIER_1_BATTERY_QUERY,
        )

        class _Sink:
            def __init__(self):
                self.writes = []

            def write(self, data):
                self.writes.append(bytes(data))
                return len(data)

            def send_feature_report(self, _data):
                raise AssertionError("Feature forbidden")

        sink = _Sink()
        guarded = hid_guard.GuardedHidDevice(sink, pol)
        self.assertEqual(guarded.write(EXPECTED_QUERY), 65)
        self.assertEqual(sink.writes, [EXPECTED_QUERY])

        for bad_write in (
            bytes((0x00, 0xA5, 0x08, 0xCC, 0x81, 0xA1, 0x63, 0x0F, 0x0D)) + bytes(56),  # non-battery cmd
            bytes((0x00, 0xA5, 0x08, 0xCC, 0x81, 0xA1, 0x63, 0x0E, 0x0C, 0x01)) + bytes(55),  # non-zero tail
            bytes((0x01, 0xA5, 0x08, 0xCC, 0x81, 0xA1, 0x63, 0x0E, 0x0C)) + bytes(56),  # wrong report ID
            EXPECTED_QUERY[1:],  # wrong length (64B)
        ):
            with self.subTest(bad_write=bad_write[:10].hex()):
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    guarded.write(bad_write)
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            guarded.send_feature_report(EXPECTED_QUERY)

        src = known_ids.StaticSource(ENGINE / "providers" / "leadjoy_zhiwan.py")
        self.assertEqual(src.get("VID"), 0x4131)
        rows = [(src.literal(k), src.name(v)) for k, v in src.table("PIDS")]
        self.assertEqual(rows, [(0x830A, "LeadJoy 天剑 Pro / Xeno Pro")])

        xinput_key = server.public_id("xinput:0")
        devices = {
            "lj": {"id": "lj", "provider": "leadjoy_zhiwan", "kind": "gamepad", "online": True, "percent": 74},
            xinput_key: {"id": xinput_key, "provider": "xinput", "kind": "gamepad", "online": True, "percent": None},
        }
        with patch.object(server, "DEDICATED_GAMEPAD_PROVIDERS", server.DEDICATED_GAMEPAD_PROVIDERS | {"leadjoy_zhiwan"}):
            visible = server.suppress_dedicated_gamepad_xinput(devices)
        self.assertNotIn(xinput_key, visible)
        self.assertIn("lj", visible)

        hygiene_path = ENGINE.parent / "tools" / "check_code_hygiene.py"
        spec = importlib.util.spec_from_file_location("check_code_hygiene", hygiene_path)
        hygiene = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(hygiene)
        errors: list[str] = []
        provider_path = ENGINE / "providers" / "leadjoy_zhiwan.py"
        raw_count = hygiene.check_provider_ast_guards(
            provider_path.read_text(encoding="utf-8"),
            provider_path.relative_to(ENGINE.parent),
            "leadjoy_zhiwan",
            errors,
            write_capable=hygiene.WRITE_CAPABLE_PROVIDERS | {"leadjoy_zhiwan"},
        )
        self.assertEqual(errors, [])
        self.assertEqual(raw_count, 0)


if __name__ == "__main__":
    unittest.main()

"""Offline regression tests for Akko / DeviceYZW 2.4G receiver (25A7:2420)."""
from __future__ import annotations

from contextlib import contextmanager
from dataclasses import replace
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import _hidstub  # noqa: E402, F401
import hid_guard  # noqa: E402
import known_ids  # noqa: E402
from providers import akko_yzw as AY  # noqa: E402
from providers import vgn_f1_compx as VF  # noqa: E402
import server  # noqa: E402


EXPECTED_ROYALAXE_REQ = bytes.fromhex("00 83 00 00 00 00 00 00 7C") + bytes(56)
EXPECTED_MODE_REQ = bytes.fromhex("00 FD") + bytes(63)
EXPECTED_BATTERY_REQ = bytes.fromhex("00 FB") + bytes(63)


def _pad65(prefix: str, *, report_id: int = 0x00) -> bytes:
    body = bytes.fromhex(prefix)
    assert len(body) <= 64
    return bytes((report_id,)) + body + bytes(64 - len(body))


def _pad64(prefix: str) -> bytes:
    body = bytes.fromhex(prefix)
    assert len(body) <= 64
    return body + bytes(64 - len(body))


def _akko_yzw_feature_validator(frame: bytes):
    if frame not in (EXPECTED_ROYALAXE_REQ, EXPECTED_MODE_REQ, EXPECTED_BATTERY_REQ):
        return "Akko YZW 2.4G non-readonly feature command forbidden (allowlist: 65B 00 83..7C|FD|FB 00...)"
    return None


def _proposed_capability() -> hid_guard.ProviderWriteCapability:
    return replace(
        hid_guard.QUERY_FEATURE,
        write_validator=hid_guard._forbid_output_write("Akko YZW 2.4G"),
        feature_validator=_akko_yzw_feature_validator,
    )


@contextmanager
def _with_akko_guard_capability():
    if "akko_yzw" in hid_guard.PROVIDER_WRITE_CAPABILITIES:
        yield
        return
    extended = dict(hid_guard.PROVIDER_WRITE_CAPABILITIES)
    extended["akko_yzw"] = _proposed_capability()
    with patch.object(hid_guard, "PROVIDER_WRITE_CAPABILITIES", extended):
        yield


def _receiver_inventory(
    *,
    vid: int = 0x25A7,
    pid: int = 0x2420,
    product: str = "2.4G Wireless Device",
    physical: str | None = None,
    mi00_iface: int = 0,
    mi00_page: int = 0x0001,
    mi00_usage: int = 0x0006,
    feat_len: int = 65,
    feat_sizes: dict | None = None,
    path: object = None,
    include_mi00: bool = True,
    duplicate_mi00: bool = False,
) -> list[dict]:
    """Build real #2764 / #2091 / #1902 composite HID inventory for 25A7:2420."""
    phys = physical if physical is not None else rf"pnp:usb\vid_{vid:04x}&pid_{pid:04x}\6&1a2b3c4d&0&3"
    common = {
        "vendor_id": vid,
        "product_id": pid,
        "product_string": product,
        "manufacturer_string": "",
        "physical_id": phys,
    }
    mi00_path = (
        rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_{mi00_iface:02x}#7&y98&0&0000#{{4d1e55b2-f16f-11cf-88cb-001111000030}}".encode()
        if path is None
        else path
    )
    rows = [
        dict(
            common,
            interface_number=1,
            usage_page=0x000C,
            usage=0x0001,
            path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_01&col01#7&y98&0&0001".encode(),
            input_report_length=3,
            output_report_length=0,
            feature_report_length=0,
        ),
        dict(
            common,
            interface_number=1,
            usage_page=0x0001,
            usage=0x0080,
            path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_01&col02#7&y98&0&0002".encode(),
            input_report_length=2,
            output_report_length=0,
            feature_report_length=0,
        ),
        # MI_01 Col03 also declares 0001:0006 (16B Input, 0B Feature) and must be ignored.
        dict(
            common,
            interface_number=1,
            usage_page=0x0001,
            usage=0x0006,
            path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_01&col03#7&y98&0&0003".encode(),
            input_report_length=16,
            output_report_length=0,
            feature_report_length=0,
        ),
        dict(
            common,
            interface_number=1,
            usage_page=0x0001,
            usage=0x0002,
            path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_01&col04#7&y98&0&0004".encode(),
            input_report_length=5,
            output_report_length=0,
            feature_report_length=0,
        ),
        dict(
            common,
            interface_number=1,
            usage_page=0xFFFF,
            usage=0x0001,
            path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_01&col05#7&y98&0&0005".encode(),
            input_report_length=4,
            output_report_length=0,
            feature_report_length=0,
        ),
    ]
    if include_mi00:
        mi00 = dict(
            common,
            interface_number=mi00_iface,
            usage_page=mi00_page,
            usage=mi00_usage,
            path=mi00_path,
            input_report_length=9,
            output_report_length=2,
            feature_report_length=feat_len,
            feature_report_sizes={"0": 65} if feat_sizes is None and feat_len == 65 else feat_sizes,
        )
        rows.insert(0, mi00)
        if duplicate_mi00:
            rows.append(dict(mi00, path=mi00_path + b"_dup"))
    return rows


class _FakeFeatureDevice:
    def __init__(self, feature_replies=(), *, short_write: bool = False, io_error_on_send: bool = False):
        self._replies = list(feature_replies)
        self.short_write = short_write
        self.io_error_on_send = io_error_on_send
        self.opened: list[object] = []
        self.feature_writes: list[bytes] = []
        self.feature_gets: list[tuple[int, int]] = []
        self.closed = 0

    def open_path(self, path):
        self.opened.append(path)

    def write(self, _data):
        raise AssertionError("akko_yzw must never call write()")

    def read(self, _length, _timeout_ms=0):
        raise AssertionError("akko_yzw must never call read()")

    def send_feature_report(self, data):
        frame = bytes(data)
        self.feature_writes.append(frame)
        if self.io_error_on_send:
            raise OSError("feature send error")
        return 8 if self.short_write else len(frame)

    def get_feature_report(self, report_id, length):
        self.feature_gets.append((report_id, length))
        if not self._replies:
            return b""
        item = self._replies.pop(0)
        if isinstance(item, Exception):
            raise item
        return item

    def close(self):
        self.closed += 1


class SweepNew25A7Tests(unittest.TestCase):
    def test_collection_identity_selection_and_zero_writes_on_mismatch(self):
        inv = _receiver_inventory()
        matched = [row for row in inv if AY.matches_collection(row)]
        self.assertEqual(len(matched), 1)
        self.assertEqual(matched[0]["interface_number"], 0)
        self.assertEqual((matched[0]["usage_page"], matched[0]["usage"]), (0x0001, 0x0006))
        self.assertTrue(AY.reports_proven(matched[0]))

        # Cross-isolation: vgn_f1_compx (25A7:FA7C) must never treat 25A7:2420 as a candidate,
        # and akko_yzw (25A7:2420) must never open 25A7:FA7C.
        self.assertFalse(VF.is_candidate_info(matched[0]))
        f1_prov = VF.VgnF1CompxProvider()
        with patch.object(VF.hidlist, "enumerate", return_value=inv), \
                patch.object(VF.hid_guard, "open_device") as mock_vf_open:
            self.assertEqual(f1_prov.poll(), [])
        mock_vf_open.assert_not_called()

        f1_inv = _receiver_inventory(pid=0xFA7C, product="VGN F1")
        f1_inv[0]["manufacturer_string"] = "Compx"

        bad_cases = [
            ("wrong_vid", _receiver_inventory(vid=0x391D)),
            ("other_25a7_pid_fa7c", f1_inv),
            ("other_25a7_pid_2410", _receiver_inventory(pid=0x2410)),
            ("only_mi01_col03_0001_0006", _receiver_inventory(include_mi00=False)),
            ("ver_6701_no_mi_no_feature", _receiver_inventory(mi00_iface=-1, feat_len=0, feat_sizes=None)),
            ("wrong_interface_mi01", _receiver_inventory(mi00_iface=1)),
            ("wrong_usage_page_0001_0002", _receiver_inventory(mi00_page=0x0001, mi00_usage=0x0002)),
            ("wrong_usage_page_ff00_0001", _receiver_inventory(mi00_page=0xFF00, mi00_usage=0x0001)),
            ("missing_feature_sizes", _receiver_inventory(feat_sizes={})),
            ("none_feature_sizes", [dict(r, feature_report_sizes=None) for r in _receiver_inventory()]),
            ("wrong_feature_len_64", _receiver_inventory(feat_len=64, feat_sizes={"0": 64})),
            ("wrong_feature_len_66", _receiver_inventory(feat_len=66, feat_sizes={"0": 66})),
            ("wrong_feature_id_1", _receiver_inventory(feat_sizes={"1": 65})),
            ("multi_feature_ids", _receiver_inventory(feat_sizes={"0": 65, "1": 65})),
            ("duplicate_mi00", _receiver_inventory(duplicate_mi00=True)),
            ("unresolved_collection_parent", _receiver_inventory(physical="collection:unresolved")),
            ("mismatched_parent_pid", _receiver_inventory(physical=r"pnp:usb\vid_25a7&pid_fa7c\5&1234")),
            ("empty_path", _receiver_inventory(path=b"")),
            ("nul_path", _receiver_inventory(path=b"\\\\?\\hid#vid_25a7&pid_2420&mi_00#bad\x00path")),
            ("mi01_path_mismatch", _receiver_inventory(path=br"\\?\hid#vid_25a7&pid_2420&mi_01#7&y98&0&0000")),
            ("other_pid_path_mismatch", _receiver_inventory(path=br"\\?\hid#vid_25a7&pid_fa7c&mi_00#7&y98&0&0000")),
        ]
        for label, bad_inv in bad_cases:
            with self.subTest(label=label):
                prov = AY.AkkoYzwProvider()
                with patch.object(AY.hidlist, "enumerate", return_value=bad_inv), \
                        patch.object(AY.hid_guard, "open_device") as mock_open:
                    self.assertEqual(prov.poll(), [])
                mock_open.assert_not_called()

    def test_royalaxe_request_reply_parsing_and_end_to_end_poll(self):
        self.assertEqual(AY.make_royalaxe_battery_request(), EXPECTED_ROYALAXE_REQ)
        self.assertEqual(len(AY.ROYALAXE_BATTERY_REQUEST), 65)

        # Real capture frames (Octans #142): discharging, charging, full, and asleep.
        self.assertEqual(AY.parse_royalaxe_battery_reply(_pad65("01 5A 00 01 00 01")), ("reading", 90, False))
        self.assertEqual(AY.parse_royalaxe_battery_reply(_pad64("01 5A 00 01 00 01")), ("reading", 90, False))
        self.assertEqual(AY.parse_royalaxe_battery_reply(_pad65("01 5F 01 01 00 01")), ("reading", 95, True))
        self.assertEqual(AY.parse_royalaxe_battery_reply(_pad65("01 64 02 01 00 01")), ("reading", 100, True))
        self.assertEqual(AY.parse_royalaxe_battery_reply(_pad65("00 55 00 00 00 00")), ("offline", None, False))

        bad_royalaxe_frames = [
            _pad65("00 00 00 00 00 00"),             # all zeros
            EXPECTED_ROYALAXE_REQ,                   # echoed request
            _pad65("01 00 00 01 00 01"),             # 0% out of range
            _pad65("01 65 00 01 00 01"),             # 101% out of range
            _pad65("01 5A 00 01 00 00"),             # missing d[5]==1 online anchor
            _pad65("01 5A 00 00 00 01"),             # missing d[3]==1 online anchor
            _pad65("01 5A 00 01 01 01"),             # d[4] != 0
            _pad65("01 55 00 00 00 00"),             # d[0] != 0 for offline anchor
            _pad65("01 5A 00 01 00 01", report_id=0x01),
            _pad64("00 01 5A 00 01 00 01"),          # 64B must not double-strip leading 0x00
            bytes(63),
            bytes(66),
            None,
            [True, 90, 0, 1, 0, 1] + [0] * 58,
            [1, 90, 0, 1, 0, 256] + [0] * 58,
        ]
        for bad in bad_royalaxe_frames:
            with self.subTest(bad_royalaxe=repr(bad)[:40]):
                self.assertIsNone(AY.parse_royalaxe_battery_reply(bad))

        inv = _receiver_inventory()
        mi00_path = inv[0]["path"]

        for reply_hex, want_level, want_charging in (
            ("01 5A 00 01 00 01", 90, False),
            ("01 5F 01 01 00 01", 95, True),
        ):
            with self.subTest(reply=reply_hex):
                fake = _FakeFeatureDevice([_pad65(reply_hex)])
                prov = AY.AkkoYzwProvider()
                with _with_akko_guard_capability(), \
                        patch.object(AY.hidlist, "enumerate", return_value=inv), \
                        patch.object(AY.hid, "device", return_value=fake), \
                        patch.object(AY.time, "sleep"):
                    statuses = prov.poll()

                self.assertEqual(len(statuses), 1)
                st = statuses[0]
                self.assertEqual(fake.opened, [mi00_path])
                self.assertEqual(fake.feature_writes, [EXPECTED_ROYALAXE_REQ])
                self.assertEqual(fake.feature_gets, [(0x00, 65)])
                self.assertEqual(fake.closed, 1)
                self.assertEqual(st.source, "akko_yzw")
                self.assertEqual(st.kind, "keyboard")
                self.assertEqual(st.level, want_level)
                self.assertEqual(st.charging, want_charging)
                self.assertTrue(st.charging_known)
                self.assertTrue(st.online)
                self.assertTrue(st.connection_known)
                self.assertEqual(st.verification_level, "C")
                self.assertTrue(st.unconfirmed)

                norm = server.normalise(st, None, server.utcnow())
                self.assertEqual(norm["percent"], want_level)
                self.assertEqual(norm["charging"], want_charging)
                self.assertTrue(norm["chargingKnown"])

        # Offline 0x83 reply must stop immediately without falling back to 0xFD/0xFB.
        fake_sleep = _FakeFeatureDevice([_pad65("00 55 00 00 00 00")])
        prov_sleep = AY.AkkoYzwProvider()
        with _with_akko_guard_capability(), \
                patch.object(AY.hidlist, "enumerate", return_value=inv), \
                patch.object(AY.hid, "device", return_value=fake_sleep), \
                patch.object(AY.time, "sleep"):
            self.assertEqual(prov_sleep.poll(), [])
        self.assertEqual(fake_sleep.feature_writes, [EXPECTED_ROYALAXE_REQ])
        self.assertEqual(len(fake_sleep.feature_gets), 1)
        self.assertEqual(fake_sleep.closed, 1)
        self.assertTrue(any("offline/asleep" in d for d in prov_sleep.diagnostics()))

    def test_request_bytes_reply_parsing_and_end_to_end_poll(self):
        self.assertEqual(AY.make_mode_request(), EXPECTED_MODE_REQ)
        self.assertEqual(AY.make_battery_request(), EXPECTED_BATTERY_REQ)
        self.assertEqual(len(AY.MODE_REQUEST), 65)
        self.assertEqual(len(AY.BATTERY_REQUEST), 65)

        # Mode handshake reply (65B with leading 0x00 ID, or stripped 64B payload).
        self.assertTrue(AY.parse_mode_reply(_pad65("AA 55")))
        self.assertTrue(AY.parse_mode_reply(_pad64("AA 55")))

        # Battery reply: 65B with leading 0x00 and stripped 64B payload, boundary levels 1 & 100,
        # DK67 read_ready=0/write_finished=1 form, and offline.
        self.assertEqual(AY.parse_battery_reply(_pad65("01 39 00 01")), ("reading", 57))
        self.assertEqual(AY.parse_battery_reply(_pad65("00 39 00 01")), ("reading", 57))
        self.assertEqual(AY.parse_battery_reply(_pad65("00 3D 00 01")), ("reading", 61))
        self.assertEqual(AY.parse_battery_reply(_pad64("01 64 00 00")), ("reading", 100))
        self.assertEqual(AY.parse_battery_reply(_pad65("01 01 00 00")), ("reading", 1))
        self.assertEqual(AY.parse_battery_reply(_pad65("01 39 01 00")), ("offline", None))
        self.assertEqual(AY.parse_battery_reply(_pad64("01 39 FF 00")), ("offline", None))
        self.assertEqual(AY.parse_battery_reply(_pad65("00 3D 01 01")), ("offline", None))

        # End-to-end fallback after 4x all-zero or 4x echo replies to 0x83.
        inv = _receiver_inventory()
        mi00_path = inv[0]["path"]
        for label, probe_replies, fb_reply, want_level in (
            ("all_zero_akko", [_pad65("00 00")] * AY.READ_ATTEMPTS, _pad65("01 39 00 01"), 57),
            ("echo_dk67", [EXPECTED_ROYALAXE_REQ] * AY.READ_ATTEMPTS, _pad65("00 3D 00 01"), 61),
        ):
            with self.subTest(fallback=label):
                fake = _FakeFeatureDevice(probe_replies + [
                    _pad65("00 00"),  # mode check still pending
                    _pad65("AA 55"),  # mode check confirmed (keyboard on 2.4G)
                    fb_reply,
                ])
                prov = AY.AkkoYzwProvider()
                with _with_akko_guard_capability(), \
                        patch.object(AY.hidlist, "enumerate", return_value=inv), \
                        patch.object(AY.hid, "device", return_value=fake), \
                        patch.object(AY.time, "sleep"):
                    statuses = prov.poll()

                self.assertEqual(len(statuses), 1)
                st = statuses[0]
                self.assertEqual(fake.opened, [mi00_path])
                self.assertEqual(
                    fake.feature_writes,
                    [EXPECTED_ROYALAXE_REQ, EXPECTED_MODE_REQ, EXPECTED_BATTERY_REQ],
                )
                self.assertEqual(len(fake.feature_gets), AY.READ_ATTEMPTS + 3)
                self.assertEqual(fake.closed, 1)
                self.assertEqual(st.source, "akko_yzw")
                self.assertEqual(st.kind, "keyboard")
                self.assertEqual(st.level, want_level)
                self.assertFalse(st.charging)
                self.assertFalse(st.charging_known)
                self.assertTrue(st.online)
                self.assertTrue(st.connection_known)
                self.assertEqual(st.verification_level, "C")
                self.assertTrue(st.unconfirmed)

                norm = server.normalise(st, None, server.utcnow())
                self.assertEqual(norm["percent"], want_level)
                self.assertEqual(norm["kind"], "keyboard")
                self.assertIsNone(norm["charging"])
                self.assertFalse(norm["chargingKnown"])
                self.assertTrue(norm["unconfirmed"])

    def test_rejects_bad_frames_stops_after_failed_mode_check_and_handles_offline(self):
        bad_mode_frames = [
            EXPECTED_MODE_REQ,                      # echoed request
            _pad65("00 00"),                        # all zeros
            _pad65("AA 54"),                        # wrong second magic byte
            _pad65("AA 55", report_id=0x01),        # wrong report ID on 65B frame
            _pad64("00 AA 55"),                     # 64B must not double-strip leading 0x00
            bytes(63),                              # too short
            bytes(66),                              # too long
            [0xAA, 0x55],                           # truncated
            None,
            "AA55",
            [True, 0x55] + [0] * 62,
            [0xAA, 256] + [0] * 62,
        ]
        for bad in bad_mode_frames:
            with self.subTest(bad_mode=repr(bad)[:40]):
                self.assertFalse(AY.parse_mode_reply(bad))

        bad_battery_frames = [
            EXPECTED_BATTERY_REQ,                   # echoed request
            _pad65("00 39 00 00"),                  # neither read_ready nor write_finished set
            _pad65("01 39 00 02"),                  # invalid write_finished byte
            _pad65("00 39 02 01"),                  # unexpected offline byte when read_ready=0
            _pad65("02 39 00 01"),                  # unexpected status byte
            _pad65("01 00 00 01"),                  # 0% out of range
            _pad65("01 65 00 01"),                  # 101% out of range
            _pad65("01 FF 00 01"),                  # 255% out of range
            _pad65("01 39 00 01", report_id=0x02),  # wrong report ID
            _pad64("00 01 39 00"),                  # 64B must not double-strip leading 0x00
            bytes(63),
            bytes(66),
            [0x01, 57, 0x00, 0x01],                 # truncated
            None,
            [0x01, 57, 0x00, True] + [0] * 60,
            [0x01, 57, 0x00, 256] + [0] * 60,
        ]
        for bad in bad_battery_frames:
            with self.subTest(bad_battery=repr(bad)[:40]):
                self.assertIsNone(AY.parse_battery_reply(bad))

        inv = _receiver_inventory()

        # Unexpected non-zero 0x83 reply must NOT fall back to 0xFD/0xFB.
        fake_unexpected = _FakeFeatureDevice([_pad65("99 55 00 00 00 00")] + [_pad65("00 00")] * 3)
        prov_unexp = AY.AkkoYzwProvider()
        with _with_akko_guard_capability(), \
                patch.object(AY.hidlist, "enumerate", return_value=inv), \
                patch.object(AY.hid, "device", return_value=fake_unexpected), \
                patch.object(AY.time, "sleep"):
            self.assertEqual(prov_unexp.poll(), [])
        self.assertEqual(fake_unexpected.feature_writes, [EXPECTED_ROYALAXE_REQ])
        self.assertEqual(fake_unexpected.closed, 1)
        self.assertTrue(any("fallback skipped" in d for d in prov_unexp.diagnostics()))

        # Mode handshake unanswered after 4x zero 0x83 replies -> step 2 (0xFB) must NEVER be sent.
        fake_no_mode = _FakeFeatureDevice([_pad65("00 00")] * AY.READ_ATTEMPTS + [_pad65("00 00")] * AY.READ_ATTEMPTS)
        prov = AY.AkkoYzwProvider()
        with _with_akko_guard_capability(), \
                patch.object(AY.hidlist, "enumerate", return_value=inv), \
                patch.object(AY.hid, "device", return_value=fake_no_mode), \
                patch.object(AY.time, "sleep"):
            self.assertEqual(prov.poll(), [])
        self.assertEqual(fake_no_mode.feature_writes, [EXPECTED_ROYALAXE_REQ, EXPECTED_MODE_REQ])
        self.assertEqual(len(fake_no_mode.feature_gets), AY.READ_ATTEMPTS * 2)
        self.assertEqual(fake_no_mode.closed, 1)
        self.assertTrue(any("mode handshake unanswered" in d for d in prov.diagnostics()))

        # Offline reply after fallback 0xFB -> stop immediately without reporting stale percentage.
        for off_hex in ("01 39 01 00", "00 3D 01 01"):
            with self.subTest(offline_fb=off_hex):
                fake_offline = _FakeFeatureDevice(
                    [_pad65("00 00")] * AY.READ_ATTEMPTS + [_pad64("AA 55"), _pad65(off_hex)]
                )
                prov_off = AY.AkkoYzwProvider()
                with _with_akko_guard_capability(), \
                        patch.object(AY.hidlist, "enumerate", return_value=inv), \
                        patch.object(AY.hid, "device", return_value=fake_offline), \
                        patch.object(AY.time, "sleep"):
                    self.assertEqual(prov_off.poll(), [])
                self.assertEqual(
                    fake_offline.feature_writes,
                    [EXPECTED_ROYALAXE_REQ, EXPECTED_MODE_REQ, EXPECTED_BATTERY_REQ],
                )
                self.assertEqual(len(fake_offline.feature_gets), AY.READ_ATTEMPTS + 2)
                self.assertEqual(fake_offline.closed, 1)
                self.assertTrue(any("offline/asleep" in d for d in prov_off.diagnostics()))

        # Short write, OSError on send, and OSError on get all fail closed without fallback and close handle.
        for kwargs in (
            {"short_write": True},
            {"io_error_on_send": True},
            {"feature_replies": [OSError("get failed")] * AY.READ_ATTEMPTS},
            {"feature_replies": [OSError("get failed")] + [_pad65("00 00")] * (AY.READ_ATTEMPTS - 1)},
        ):
            with self.subTest(io_case=kwargs):
                fake_err = _FakeFeatureDevice(**kwargs)
                prov_err = AY.AkkoYzwProvider()
                with _with_akko_guard_capability(), \
                        patch.object(AY.hidlist, "enumerate", return_value=inv), \
                        patch.object(AY.hid, "device", return_value=fake_err), \
                        patch.object(AY.time, "sleep"):
                    self.assertEqual(prov_err.poll(), [])
                self.assertEqual(len(fake_err.feature_writes), 1)
                self.assertEqual(fake_err.feature_writes[0], EXPECTED_ROYALAXE_REQ)
                self.assertEqual(fake_err.closed, 1)

    def test_proposed_hid_guard_allowlist_and_static_source_contract(self):
        self.assertNotIn("akko_yzw", server.NO_CHARGING_EVIDENCE)
        pol = hid_guard.policy_for("akko_yzw", allowed_paths=hid_guard.UNRESTRICTED_PATHS)

        class _Sink:
            def __init__(self):
                self.features = []

            def send_feature_report(self, data):
                self.features.append(bytes(data))
                return len(data)

            def write(self, _data):
                raise AssertionError("Output write forbidden")

        sink = _Sink()
        guarded = hid_guard.GuardedHidDevice(sink, pol)
        self.assertEqual(guarded.send_feature_report(EXPECTED_ROYALAXE_REQ), 65)
        self.assertEqual(guarded.send_feature_report(EXPECTED_MODE_REQ), 65)
        self.assertEqual(guarded.send_feature_report(EXPECTED_BATTERY_REQ), 65)
        self.assertEqual(sink.features, [EXPECTED_ROYALAXE_REQ, EXPECTED_MODE_REQ, EXPECTED_BATTERY_REQ])

        for bad_feature in (
            bytes((0x00, 0x83, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x7B)) + bytes(56),  # bad checksum
            bytes((0x00, 0x83)) + bytes(63),                                             # missing checksum
            bytes((0x00, 0xFC)) + bytes(63),                                             # non-query opcode
            bytes((0x00, 0xFD, 0x01)) + bytes(62),                                       # non-zero tail
            bytes((0x01, 0xFD)) + bytes(63),                                             # wrong report ID
            bytes((0x00, 0xFD)) + bytes(62),                                             # wrong length (64B)
            bytes((0x00, 0xFA)) + bytes(63),                                             # write/config opcode
        ):
            with self.subTest(bad_feature=bad_feature[:9].hex()):
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    guarded.send_feature_report(bad_feature)

        with self.assertRaises(hid_guard.HidWriteBlockedError):
            guarded.write(EXPECTED_MODE_REQ)

        src = known_ids.StaticSource(ENGINE / "providers" / "akko_yzw.py")
        self.assertEqual(src.get("VID"), 0x25A7)
        rows = [(src.literal(k), src.name(v)) for k, v in src.table("PIDS")]
        self.assertEqual(rows, [(0x2420, "Akko / 御斧 R87 / R100 / Y98 / 达摩鲨 K7 Pro 2.4G 键盘")])

    def test_malformed_inventory_strict_int_and_close_value_error(self):
        base = _receiver_inventory()[0]
        # Unhashable product_id, bool usage_page (True == 1), float VID/PID, non-dict entries must not crash or match
        self.assertFalse(AY.matches_collection(None))
        self.assertFalse(AY.matches_collection("bad"))
        self.assertFalse(AY.matches_collection(dict(base, product_id=["unhashable"])))
        self.assertFalse(AY.matches_collection(dict(base, usage_page=True)))
        self.assertFalse(AY.matches_collection(dict(base, vendor_id=float(0x25A7))))
        self.assertFalse(AY.matches_collection(dict(base, product_id=float(0x2420))))
        self.assertFalse(AY.reports_proven(dict(base, feature_report_sizes={"0": 65.0})))

        # None enumerate return safely returns [] without opening HID
        prov_none = AY.AkkoYzwProvider()
        with patch.object(AY.hidlist, "enumerate", return_value=None), \
                patch.object(AY.hid_guard, "open_device") as mock_open:
            self.assertEqual(prov_none.poll(), [])
        mock_open.assert_not_called()

        # ValueError during dev.close() must not discard a valid battery reading
        inv = [None, "junk", dict(base, product_id=["bad"])] + _receiver_inventory()
        fake = _FakeFeatureDevice([_pad65("01 5A 00 01 00 01")])

        def _bad_close():
            fake.closed += 1
            raise ValueError("already closed")

        fake.close = _bad_close
        prov = AY.AkkoYzwProvider()
        with _with_akko_guard_capability(), \
                patch.object(AY.hidlist, "enumerate", return_value=inv), \
                patch.object(AY.hid, "device", return_value=fake), \
                patch.object(AY.time, "sleep"):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 90)
        self.assertFalse(statuses[0].charging)
        self.assertTrue(statuses[0].charging_known)
        self.assertEqual(fake.closed, 1)
        self.assertTrue(any("close failed" in d for d in prov.diagnostics()))


if __name__ == "__main__":
    unittest.main()

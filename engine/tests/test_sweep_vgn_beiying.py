"""Offline regression tests for vgn_beiying sweep: 391D:2003 (wired) and 258A:0150 (2.4G)."""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import _hidstub  # noqa: E402, F401
import families  # noqa: E402
from families import runner as family_runner  # noqa: E402
from families.spec import Report  # noqa: E402
import hid_guard  # noqa: E402
import known_ids  # noqa: E402
from providers import families as families_provider  # noqa: E402
from providers import vgn_beiying as V  # noqa: E402
from test_vgn_beiying import entry as by_entry, fixture as by_fixture  # noqa: E402


def _pad520(hex_prefix: str) -> bytes:
    raw = bytes.fromhex(hex_prefix)
    return raw + bytes(520 - len(raw))


WIRED_REQ = _pad520("09 87 00 00 01 00 02")
WIRED_REPLY_FULL_CHG = _pad520("09 87 00 00 01 00 02 00 64 11")
WIRED_REPLY_75_CHG = _pad520("09 87 00 00 01 00 02 00 4B 10")
WIRED_REPLY_75_DISCHG = _pad520("09 87 00 00 01 00 02 00 4B 00")
WIRED_REPLY_100_FULL = _pad520("09 87 00 00 01 00 02 00 64 01")
WIRED_REPLY_ASLEEP = _pad520("09 87 00 00 01 00 02 00 00 00")


def _n75_wired_inventory():
    """Real #2176 multi-collection USB descriptor inventory for 391D:2003 (+ 2A01 sibling)."""
    parent = r"pnp:usb\vid_391d&pid_2003\n75v2-wired-a"
    common = dict(
        vendor_id=0x391D,
        product_id=0x2003,
        product_string="VGN N75 V2",
        physical_id=parent,
    )
    return [
        dict(common, interface_number=0, usage_page=0x0001, usage=0x0006,
             path=b"n75-mi00", input_report_length=9, output_report_length=2),
        dict(common, interface_number=1, usage_page=0xFF02, usage=0x0001,
             path=b"n75-mi01-col03", input_report_length=4),
        dict(common, interface_number=1, usage_page=0xFF00, usage=0x0001,
             path=b"n75-mi01-col05", feature_report_length=6),
        dict(common, interface_number=1, usage_page=0xFF00, usage=0x0001,
             path=b"n75-mi01-col06", feature_report_length=1032),
        dict(common, interface_number=1, usage_page=0xFF02, usage=0x0002,
             path=b"n75-mi01-col07", input_report_length=8, feature_report_length=520,
             feature_report_sizes={"9": 520}, feature_report_proof="caps"),
        dict(common, interface_number=1, usage_page=0x0001, usage=0x0002,
             path=b"n75-mi01-col08", input_report_length=8),
        # Unrelated sibling 2.4G dongle present in #2176 diagnostics (must not interfere).
        dict(vendor_id=0x391D, product_id=0x2A01, product_string="VGN N75 V2 2.4G Dongle",
             physical_id=r"pnp:usb\vid_391d&pid_2a01\n75v2-dongle-a",
             interface_number=1, usage_page=0xFF02, usage=0x0002,
             path=b"n75-dongle-ff02", input_report_length=20, output_report_length=20,
             input_report_sizes={"19": 20}, output_report_sizes={"19": 20}),
    ]


def _0150_inventory(product="Gaming KB"):
    """Real #2308 / #2562 multi-collection inventory for 258A:0150."""
    parent = r"pnp:usb\vid_258a&pid_0150\by916-a"
    common = dict(
        vendor_id=0x258A,
        product_id=0x0150,
        product_string=product,
        physical_id=parent,
    )
    return [
        dict(common, interface_number=0, usage_page=0x0001, usage=0x0006,
             path=b"by0150-mi00", input_report_length=9, output_report_length=2),
        dict(common, interface_number=1, usage_page=0xFF02, usage=0x0002,
             path=b"by0150-mi01-col01", input_report_length=20, output_report_length=20,
             input_report_sizes={"19": 20}, output_report_sizes={"19": 20}),
        dict(common, interface_number=1, usage_page=0xFF02, usage=0x0001,
             path=b"by0150-mi01-col04", input_report_length=4),
        dict(common, interface_number=1, usage_page=0xFF00, usage=0x0001,
             path=b"by0150-mi01-col06", feature_report_length=6),
        dict(common, interface_number=1, usage_page=0xFF00, usage=0x0001,
             path=b"by0150-mi01-col07", feature_report_length=1032),
        dict(common, interface_number=1, usage_page=0xFF01, usage=0x0001,
             path=b"by0150-mi01-col08", feature_report_length=8),
    ]


def _reply_0150(level=75, flags=0x10, *, checksum=True, data_len=2):
    frame = [0x13, 0x4A, 0x01, 0x00, data_len, level, flags] + [0] * 12
    tail = (sum(frame) & 255) if checksum else 0
    return frame + [tail]


class _FakeFeatureDevice:
    def __init__(self, feature_replies=(), open_error=None):
        self._replies = list(feature_replies)
        self.open_error = open_error
        self.opened = []
        self.feature_writes = []
        self.feature_gets = []
        self.writes = []
        self.closed = 0

    def open_path(self, path):
        if self.open_error is not None:
            raise self.open_error
        self.opened.append(path)

    def write(self, _data):
        raise AssertionError("vgn_beiying_wired must not issue Output writes")

    def read(self, _length, _timeout_ms=0):
        raise AssertionError("vgn_beiying_wired must not read Input reports")

    def send_feature_report(self, data):
        frame = bytes(data)
        self.feature_writes.append(frame)
        return len(frame)

    def get_feature_report(self, report_id, length):
        self.feature_gets.append((report_id, length))
        return self._replies.pop(0) if self._replies else b""

    def close(self):
        self.closed += 1


class VgnBeiyingWired391D2003Tests(unittest.TestCase):
    def test_family_spec_topology_hooks_and_isolation(self):
        loaded = families.builtin_families()
        fam = loaded["vgn_beiying_wired"]
        self.assertEqual(fam.level, "C")
        self.assertEqual(fam.kind, "keyboard")
        self.assertEqual(fam.interface, 1)
        self.assertEqual(fam.collections, ((0xFF02, 0x0002),))
        self.assertIsNone(fam.input_report)
        self.assertIsNone(fam.output_report)
        self.assertEqual(fam.feature_report, Report(0x09, 520))
        self.assertTrue(families.wants_caps(0x391D, 0x2003, 0xFF02, 0x0002))
        self.assertEqual(families.listed_fallback_directions(0x391D, 0x2003, 0xFF02, 0x0002), ("feature",))

        inv = _n75_wired_inventory()
        chosen, notes = families.select(inv)
        self.assertEqual(len(chosen), 1, notes)
        selected_fam, selected_dev, selected_info = chosen[0]
        self.assertEqual(selected_fam.id, "vgn_beiying_wired")
        self.assertEqual((selected_dev.vendor_id, selected_dev.product_id, selected_dev.name),
                         (0x391D, 0x2003, "VGN N75 V2"))
        self.assertEqual(selected_info["path"], b"n75-mi01-col07")

        # VgnBeiyingProvider (20B Report 0x13) must never open wired 391D:2003.
        with by_fixture([], [r for r in inv if r["product_id"] == 0x2003]) as bus:
            self.assertEqual(V.VgnBeiyingProvider().poll(), [])
            self.assertEqual((bus.opened, bus.writes), ([], []))

        idx = {(d["vendorId"], d["productId"]): d["provider"] for d in known_ids.build_index()["devices"]}
        self.assertEqual(idx[(0x391D, 0x2003)], "families")
        self.assertEqual(idx[(0x391D, 0x2A01)], "vgn_beiying")

    def test_mismatched_collection_proof_or_identity_sends_nothing(self):
        base = [r for r in _n75_wired_inventory() if r["product_id"] == 0x2003]
        col07 = next(r for r in base if r["path"] == b"n75-mi01-col07")
        defects = [
            dict(col07, vendor_id=0x258A),
            dict(col07, product_id=0x2004),
            dict(col07, interface_number=0),
            dict(col07, usage_page=0xFF00, usage=0x0001),
            dict(col07, usage_page=0xFF02, usage=0x0001),
            dict(col07, feature_report_length=519),
            dict(col07, feature_report_length=1032),
            dict(col07, feature_report_sizes=None),
            dict(col07, feature_report_sizes={"6": 520}),
            dict(col07, feature_report_sizes={"9": 519}),
            dict(col07, path=b""),
            dict(col07, physical_id="collection:unknown"),
        ]
        bad_inventories = [[bad] for bad in defects] + [[col07, dict(col07, path=b"dup-col07")]]
        for inv in bad_inventories:
            with self.subTest(inv=inv):
                dev = _FakeFeatureDevice([WIRED_REPLY_75_CHG])
                prov = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 100.0)
                with patch.object(families_provider.hid, "device", return_value=dev), \
                        patch.object(families_provider.hidlist, "enumerate",
                                     side_effect=lambda vid=0: [r for r in inv if r["vendor_id"] == vid]), \
                        patch.object(family_runner.time, "sleep"):
                    self.assertEqual(prov.poll(), [])
                self.assertEqual((dev.opened, dev.feature_writes, dev.feature_gets), ([], [], []))

    def test_exact_feature_write_echo_skip_and_battery_charging_decode(self):
        policy = hid_guard.policy_for("families", allowed_paths=(b"n75-mi01-col07",))
        self.assertTrue(policy.allow_feature)

        cases = [
            ([WIRED_REQ, WIRED_REPLY_FULL_CHG], 100, True),
            ([WIRED_REPLY_75_CHG], 75, True),
            ([WIRED_REPLY_75_DISCHG], 75, False),
            ([WIRED_REPLY_100_FULL], 100, False),
        ]
        for replies, expected_lvl, expected_chg in cases:
            with self.subTest(expected_lvl=expected_lvl, expected_chg=expected_chg):
                dev = _FakeFeatureDevice(replies)
                inv = _n75_wired_inventory()
                # Exclude 2A01 here so only FamiliesProvider runs on 391D:2003.
                inv_wired = [r for r in inv if r["product_id"] == 0x2003]
                prov = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 100.0)
                with patch.object(families_provider.hid, "device", return_value=dev), \
                        patch.object(families_provider.hidlist, "enumerate",
                                     side_effect=lambda vid=0: [r for r in inv_wired if r["vendor_id"] == vid]), \
                        patch.object(family_runner.time, "sleep"):
                    statuses = prov.poll()
                self.assertEqual(len(statuses), 1)
                st = statuses[0]
                self.assertEqual((st.name, st.level, st.charging, st.charging_known, st.kind, st.verification_level),
                                 ("VGN N75 V2", expected_lvl, expected_chg, True, "keyboard", "C"))
                self.assertEqual(dev.opened, [b"n75-mi01-col07"])
                self.assertEqual(dev.closed, 1)
                self.assertEqual(dev.feature_writes, [WIRED_REQ])
                self.assertEqual(len(dev.feature_gets), len(replies))
                self.assertTrue(all(item == (0x09, 520) for item in dev.feature_gets))

    def test_asleep_bad_headers_corrupt_flags_and_out_of_range_rejected(self):
        fam = families.builtin_families()["vgn_beiying_wired"]
        read = fam.reads[0]
        # Identical 0%-with-zero-flags frame matches sent request and is skipped as echo -> silent.
        self.assertEqual(family_runner.parse(read.reply, WIRED_REPLY_ASLEEP).kind, "asleep")
        echo_out = family_runner.run(_FakeFeatureDevice([WIRED_REPLY_ASLEEP]), fam, read, sleep=lambda _s: None)
        self.assertEqual(echo_out.kind, "silent")
        asleep_nonzero_flags = _pad520("09 87 00 00 01 00 02 00 00 01")
        asleep_out = family_runner.run(_FakeFeatureDevice([asleep_nonzero_flags]), fam, read, sleep=lambda _s: None)
        self.assertEqual(asleep_out.kind, "asleep")

        bad_frames = [
            _pad520("06 87 00 00 01 00 02 00 4B 10"),          # wrong report ID
            _pad520("09 86 00 00 01 00 02 00 4B 10"),          # wrong command
            _pad520("09 87 01 00 01 00 02 00 4B 10"),          # bad header byte 2
            _pad520("09 87 00 00 02 00 02 00 4B 10"),          # bad header byte 4
            _pad520("09 87 00 00 01 00 03 00 4B 10"),          # bad header byte 6
            _pad520("09 87 00 00 01 00 02 01 4B 10"),          # bad header byte 7
            _pad520("09 87 00 00 01 00 02 00 65 10"),          # level 101 > 100
            _pad520("09 87 00 00 01 00 02 00 FF 00"),          # level 255
            _pad520("09 87 00 00 01 00 02 00 4B 04"),          # reserved flag bit 0x04
            _pad520("09 87 00 00 01 00 02 00 4B 20"),          # reserved flag bit 0x20
            _pad520("09 87 00 00 01 00 02 00 4B FF"),          # reserved flags 0xFF
            WIRED_REPLY_75_CHG[:519],                          # short 519B frame
            WIRED_REPLY_75_CHG + b"\x00",                      # long 521B frame
        ]
        for raw in bad_frames:
            with self.subTest(prefix=raw[:10].hex(" "), length=len(raw)):
                out = family_runner.run(_FakeFeatureDevice([raw]), fam, read, sleep=lambda _s: None)
                self.assertEqual(out.kind, "rejected")


class VgnBeiying258A0150Tests(unittest.TestCase):
    def test_258a_0150_identity_neutral_name_and_collection_gate(self):
        self.assertEqual(V.PIDS[(0x258A, 0x0150)], "2.4G 无线键盘（258A:0150）")
        for product in ("Gaming KB", "2.4G Wireless Receiver", ""):
            inv = _0150_inventory(product=product)
            with self.subTest(product=product), by_fixture([_reply_0150(82, 0x10)], inv) as bus:
                status, = V.VgnBeiyingProvider().poll()
                self.assertEqual(
                    (status.name, status.level, status.charging_known, status.kind, status.verification_level),
                    ("2.4G 无线键盘（258A:0150）", 82, False, "keyboard", "C"),
                )
                self.assertEqual(bus.opened, [b"by0150-mi01-col01"])
                self.assertEqual(bus.writes, [(b"by0150-mi01-col01", V.make_request())])
                self.assertEqual(bus.opened, bus.closed)

        # Non-BY / KZZI #2141 without FF02:0002 or unproven caps must never open or send.
        kzzi_no_ff02 = [r for r in _0150_inventory("K87 RGB Keyboard") if r["usage_page"] != 0xFF02]
        bad_inventories = [
            kzzi_no_ff02,
            [by_entry(vendor_id=0x258A, product_id=0x0150, usage_page=0xFF04)],
            [by_entry(vendor_id=0x258A, product_id=0x0150, input_report_sizes=None)],
            [by_entry(vendor_id=0x258A, product_id=0x0150, output_report_sizes={"19": 19})],
            [by_entry(vendor_id=0x258A, product_id=0x0150, output_report_sizes={"6": 20})],
            [by_entry(vendor_id=0x258A, product_id=0x0150, physical_id="collection:unknown")],
            [by_entry(vendor_id=0x258A, product_id=0x0150, path=b"a"),
             by_entry(vendor_id=0x258A, product_id=0x0150, path=b"b")],
        ]
        for inv in bad_inventories:
            with self.subTest(inv=inv), by_fixture([_reply_0150()], inv) as bus:
                self.assertEqual(V.VgnBeiyingProvider().poll(), [])
                self.assertEqual((bus.opened, bus.writes), ([], []))

    def test_258a_0150_accepts_checksummed_and_unchecksummed_1khub_replies(self):
        expected_req = bytes.fromhex("13 4A 01 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 00 5E")
        self.assertEqual(bytes(V.make_request()), expected_req)
        inv = _0150_inventory()
        # 1) 1khub unchecksummed reply (trailer == 0x00)
        # 2) standard BY checksummed reply
        # 3) echo skipped before valid reply
        for frames, expected_lvl in (
            ([_reply_0150(75, 0x10, checksum=False)], 75),
            ([_reply_0150(1, 0x00, checksum=False)], 1),
            ([_reply_0150(100, 0x11, checksum=True)], 100),
            ([V.make_request(), _reply_0150(64, 0x00, checksum=False)], 64),
        ):
            with self.subTest(expected_lvl=expected_lvl), by_fixture(frames, inv) as bus:
                status, = V.VgnBeiyingProvider().poll()
                self.assertEqual((status.level, status.charging_known), (expected_lvl, False))
                self.assertEqual(bus.writes, [(b"by0150-mi01-col01", list(expected_req))])

    def test_258a_0150_rejects_zero_echo_bad_len_and_corrupt_nonzero_checksum(self):
        bad_crc = _reply_0150(75, 0x10, checksum=True)
        bad_crc[-1] ^= 1
        if bad_crc[-1] == 0:
            bad_crc[-1] = 1
        bad_frames = [
            [],
            _reply_0150()[:-1],
            _reply_0150() + [0],
            V.make_request(),
            _reply_0150(0, 0x00, checksum=False),    # level 0 asleep -> reject
            _reply_0150(0, 0x10, checksum=True),     # level 0 asleep -> reject
            _reply_0150(101, 0x00, checksum=False),  # level > 100 -> reject
            _reply_0150(255, 0x00, checksum=True),   # level 255 -> reject
            _reply_0150(75, 0x10, checksum=False, data_len=0),  # bad data length byte
            _reply_0150(75, 0x10, checksum=True, data_len=1),   # bad data length byte
            _reply_0150(75, 0x10, checksum=True, data_len=3),   # bad data length byte
            bad_crc,                                 # non-zero wrong checksum -> reject
        ]
        for frame in bad_frames:
            with self.subTest(frame=frame):
                self.assertIsNone(V.parse_1khub_reply(frame))
        with by_fixture([_reply_0150(0, 0, checksum=False), bad_crc], _0150_inventory()) as bus:
            self.assertEqual(V.VgnBeiyingProvider().poll(), [])
            self.assertEqual(len(bus.writes), 1)
        # Ensure sibling V.parse_reply keeps its strict checksum check untouched.
        self.assertIsNone(V.parse_reply(_reply_0150(75, 0x10, checksum=False)))


if __name__ == "__main__":
    unittest.main()

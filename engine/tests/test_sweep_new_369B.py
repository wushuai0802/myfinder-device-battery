"""Offline regression tests for Machenike ITON NearLink/USB mice (369B:0043/0044/0054)."""
from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import _hidstub  # noqa: E402, F401
import hid_guard  # noqa: E402
from providers import machenike_iton as MI  # noqa: E402


def _pad64(hex_prefix: str) -> bytes:
    raw = bytes.fromhex(hex_prefix)
    assert len(raw) <= 64
    return raw + bytes(64 - len(raw))


REQ_50 = _pad64("A0 50")
REQ_02 = _pad64("A0 02")

# Issue #2558 real L8 Driver v2.0 reply (369B:0054 L8 Air): XX=0x41 -> 65%
REPLY_2558_65 = _pad64("A1 50 01 03 0D 02 04 25 41 44 03 03 02 06 04 01 00 2B")
# BrimDeck Metapanda.cs capture: 0x1F -> 31%
REPLY_BRIMDECK_31 = _pad64("A1 50 01 03 0D 02 04 25 1F 44 03 03 02 06 04 00 01 1B")
# Wired status byte ws=0x02 with 80%
REPLY_WIRED_80 = _pad64("A1 50 02 03 0D 02 04 25 50 44 03 03 02 06 04 01 00 37")
# Charging sentinel 0xBC (188: charging, no exact percentage) & charged sentinel 0xBD (189: 100%)
REPLY_CHARGING_BC = _pad64("A1 50 02 03 0D 02 04 25 BC 44 03 03 02 06 04 00 01 1B")
REPLY_CHARGED_BD = _pad64("A1 50 02 03 0D 02 04 25 BD 44 03 03 02 06 04 00 01 1B")
# Offline / asleep zero payload
REPLY_OFFLINE = _pad64("A1 50 00")
# Fallback A0 02 replies (Thunderobot.cs ML903 layout & Cherry #1044 3-byte 0204 layout & short form)
REPLY_02_ML903_35 = _pad64("A1 02 04 01 11 02 11 E3 01 9B 36 02 13 31 32 33 34 35 36 02 25 23 02 26 01")
REPLY_02_CHERRY_99 = _pad64("A1 02 04 01 18 00 02 11 6A 04 D2 01 02 13 57 2B 05 A6 82 C5 02 25 63 02 26 01")
REPLY_02_SHORT_72 = _pad64("A1 02 25 48")


def _iton_inventory(pid: int = 0x0043, prod: str = "L8 Max", *, proof: str = "valid",
                    physical: str | None = None, duplicate_ffa0: bool = False):
    phys = physical if physical is not None else rf"pnp:usb\vid_369b&pid_{pid:04x}\5&l8_unit"
    base = {
        "vendor_id": 0x369B,
        "product_id": pid,
        "product_string": prod,
        "manufacturer_string": "ITON Corp.",
        "physical_id": phys,
    }
    rows = [
        dict(base, usage_page=0x0001, usage=0x0002, path=f"iton-{pid:04x}-col01".encode(),
             input_report_length=7, output_report_length=0),
        dict(base, usage_page=0x0001, usage=0x0006, path=f"iton-{pid:04x}-col02".encode(),
             input_report_length=9, output_report_length=2),
        dict(base, usage_page=0x000C, usage=0x0001, path=f"iton-{pid:04x}-col03".encode(),
             input_report_length=3, output_report_length=0),
        dict(base, usage_page=0xFFB1, usage=0x0001, path=f"iton-{pid:04x}-col04".encode(),
             input_report_length=0, output_report_length=13, output_report_sizes={"8": 13}),
    ]
    col05 = dict(
        base,
        usage_page=0xFFA0,
        usage=0x0002,
        path=f"iton-{pid:04x}-col05".encode(),
        input_report_length=64,
        output_report_length=64,
        input_report_sizes={"161": 64},
        output_report_sizes={"160": 64},
    )
    if proof == "missing_sizes":
        col05.pop("input_report_sizes")
        col05.pop("output_report_sizes")
    elif proof == "wrong_in_len":
        col05["input_report_length"] = 33
        col05["input_report_sizes"] = {"161": 33}
    elif proof == "wrong_out_id":
        col05["output_report_sizes"] = {"161": 64}
    elif proof == "missing_path":
        col05["path"] = b""

    rows.append(col05)
    if duplicate_ffa0:
        dup = dict(col05, path=f"iton-{pid:04x}-col05-dup".encode())
        rows.append(dup)
    return rows


class _FakeItonDevice:
    def __init__(self, reads_by_cmd=None, *, raw_reads=None, short_write=False, raise_io=False):
        self._reads_by_cmd = {k: list(v) for k, v in (reads_by_cmd or {}).items()}
        self._raw_reads = list(raw_reads) if raw_reads is not None else None
        self.short_write = short_write
        self.raise_io = raise_io
        self.opened = []
        self.writes = []
        self.closed = 0
        self._last_cmd = None

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        frame = bytes(data)
        self.writes.append(frame)
        if self.raise_io:
            raise OSError("write error")
        if self.short_write:
            return len(frame) - 1
        self._last_cmd = frame[1] if len(frame) >= 2 else None
        return len(frame)

    def read(self, length, timeout_ms=0):
        assert length == 64
        assert timeout_ms >= 1
        if self._raw_reads is not None:
            return self._raw_reads.pop(0) if self._raw_reads else b""
        queue = self._reads_by_cmd.get(self._last_cmd, [])
        return queue.pop(0) if queue else b""

    def send_feature_report(self, _data):
        raise AssertionError("Machenike ITON must never send Feature reports")

    def get_feature_report(self, _report_id, _length):
        raise AssertionError("Machenike ITON must never read Feature reports")

    def close(self):
        self.closed += 1


class SweepNew369BTests(unittest.TestCase):
    def test_collection_identity_selection_and_zero_writes_on_mismatch(self):
        # Matching cases: 0043, 0044, 0054 on FFA0:0002 with i:A1=64 / o:A0=64
        for pid, prod in ((0x0043, "L8 Max"), (0x0044, "L8 Max"), (0x0054, "L8 Air")):
            inv = _iton_inventory(pid, prod)
            matched = [r for r in inv if MI.matches_collection(r)]
            self.assertEqual(len(matched), 1)
            self.assertTrue(MI.reports_proven(matched[0]))

        # Non-matching / unproven cases: zero HID opens or writes
        bad_cases = [
            ("unlisted_pid", _iton_inventory(0x00B3, "Metapanda P1")),
            ("wrong_vid", [dict(_iton_inventory(0x0043)[4], vendor_id=0x391D)]),
            ("wrong_usage_page", [dict(_iton_inventory(0x0043)[4], usage_page=0xFFB1, usage=0x0001)]),
            ("unresolved_collection_parent", _iton_inventory(0x0043, physical="collection:369b-0043")),
            ("mismatched_parent_pid", _iton_inventory(0x0043, physical=r"pnp:usb\vid_369b&pid_0099\dev")),
            ("duplicate_ffa0_collection", _iton_inventory(0x0043, duplicate_ffa0=True)),
            ("missing_report_sizes", _iton_inventory(0x0043, proof="missing_sizes")),
            ("wrong_input_length", _iton_inventory(0x0054, "L8 Air", proof="wrong_in_len")),
            ("wrong_output_report_id", _iton_inventory(0x0054, "L8 Air", proof="wrong_out_id")),
            ("missing_path", _iton_inventory(0x0044, proof="missing_path")),
            ("nul_bytes_path", [dict(_iton_inventory(0x0044)[4], path=b"iton\x00bad")]),
            ("nul_str_path", [dict(_iton_inventory(0x0044)[4], path="iton\x00bad")]),
            ("case_variant_duplicate_physical_id", [
                _iton_inventory(0x0043, physical=r"pnp:usb\vid_369b&pid_0043\5&l8_unit")[4],
                dict(_iton_inventory(0x0043, physical=r"pnp:usb\VID_369B&PID_0043\5&L8_UNIT")[4], path=b"iton-0043-dup"),
            ]),
            ("unhashable_product_id", [dict(_iton_inventory(0x0043)[4], product_id=[0x0043])]),
            ("float_product_id", [dict(_iton_inventory(0x0043)[4], product_id=float(0x0043))]),
            ("none_inventory", None),
        ]
        for label, inv in bad_cases:
            with self.subTest(label=label):
                prov = MI.MachenikeItonProvider()
                with patch.object(MI.hidlist, "enumerate", return_value=inv), \
                     patch.object(MI.hid_guard, "open_device") as mock_open:
                    self.assertEqual(prov.poll(), [])
                mock_open.assert_not_called()

    def test_guarded_write_validator_contract(self):
        # Proposed hid_guard allowlist: only 64B A0 50|02 00... Output writes permitted; Feature blocked.
        def validator(frame: bytes):
            if len(frame) != 64 or frame[0] != 0xA0 or frame[1] not in (0x50, 0x02) or any(frame[2:]):
                return "Machenike ITON non-battery command forbidden"
            return None

        pol = hid_guard.WritePolicy(
            provider="machenike_iton",
            allowed_paths=hid_guard.UNRESTRICTED_PATHS,
            read_only=False,
            allow_write=True,
            allow_feature=False,
            write_validator=validator,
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
        self.assertEqual(guarded.write(REQ_50), 64)
        self.assertEqual(guarded.write(REQ_02), 64)
        self.assertEqual(sink.writes, [REQ_50, REQ_02])

        for bad_frame in (
            bytes((0xA0, 0x50, 0x01)) + bytes(61),
            bytes((0xA0, 0x51)) + bytes(62),
            bytes((0xA0, 0x50)) + bytes(61),
            bytes((0x01, 0x50)) + bytes(62),
        ):
            with self.assertRaises(hid_guard.HidWriteBlockedError):
                guarded.write(bad_frame)
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            guarded.send_feature_report(REQ_50)

    def test_parse_valid_status_charging_full_and_fallback_replies(self):
        # #2558 L8 Air observed values 0x41/0x42/0x50/0x51 -> 65/66/80/81%
        for hex_pct, expected_pct in ((0x41, 65), (0x42, 66), (0x50, 80), (0x51, 81)):
            frame = _pad64(f"A1 50 01 03 0D 02 04 25 {hex_pct:02X} 44 03 03 02 06 04 01 00 2B")
            res = MI.parse_reply(frame)
            self.assertEqual(
                res,
                MI.ItonReply(command=0x50, online=True, level=expected_pct,
                             charging=False, charging_known=False, via="2.4g"),
            )

        self.assertEqual(
            MI.parse_reply(REPLY_BRIMDECK_31),
            MI.ItonReply(command=0x50, online=True, level=31,
                         charging=False, charging_known=False, via="2.4g"),
        )
        self.assertEqual(
            MI.parse_reply(REPLY_WIRED_80),
            MI.ItonReply(command=0x50, online=True, level=80,
                         charging=False, charging_known=False, via="usb"),
        )
        # Reordered TLV where tag 03 precedes tag 02
        reordered = _pad64("A1 50 01 03 0C 03 02 06 04 02 04 25 48 44 03 00 00")
        self.assertEqual(
            MI.parse_reply(reordered),
            MI.ItonReply(command=0x50, online=True, level=72,
                         charging=False, charging_known=False, via="2.4g"),
        )
        # 0xBC (charging, no percent) & 0xBD (100% charged)
        self.assertEqual(
            MI.parse_reply(REPLY_CHARGING_BC),
            MI.ItonReply(command=0x50, online=True, level=None,
                         charging=True, charging_known=True, via="usb"),
        )
        self.assertEqual(
            MI.parse_reply(REPLY_CHARGED_BD),
            MI.ItonReply(command=0x50, online=True, level=100,
                         charging=False, charging_known=True, via="usb"),
        )
        # Offline / asleep
        self.assertEqual(
            MI.parse_reply(REPLY_OFFLINE),
            MI.ItonReply(command=0x50, online=False, level=None,
                         charging=False, charging_known=False, via="2.4g"),
        )
        # Fallback A1 02 formats
        self.assertEqual(
            MI.parse_reply(REPLY_02_ML903_35),
            MI.ItonReply(command=0x02, online=True, level=35,
                         charging=False, charging_known=False, via=""),
        )
        self.assertEqual(
            MI.parse_reply(REPLY_02_CHERRY_99),
            MI.ItonReply(command=0x02, online=True, level=99,
                         charging=False, charging_known=False, via=""),
        )
        self.assertEqual(
            MI.parse_reply(REPLY_02_SHORT_72),
            MI.ItonReply(command=0x02, online=True, level=72,
                         charging=False, charging_known=False, via=""),
        )

    def test_reject_bad_corrupt_echo_and_invalid_battery_frames(self):
        bad_frames = [
            None,
            [],
            [256] * 64,
            REPLY_2558_65[:63],          # short
            REPLY_2558_65 + b"\x00",     # too long
            REQ_50,                      # request echo A0 50
            REQ_02,                      # request echo A0 02
            _pad64("01 50 01 03 0D 02 04 25 41"),   # wrong report id
            _pad64("A1 51 01 03 0D 02 04 25 41"),   # wrong command id
            _pad64("A1 50 01 04 0D 02 04 25 41"),   # wrong header tag != 0x03
            _pad64("A1 50 01 03 02 02 04"),         # vlen < 4
            _pad64("A1 50 01 03 3C 02 04 25 41"),   # 5 + vlen = 65 > 64
            _pad64("A1 50 01 03 06 02 08 25 41"),   # TLV element overruns end
            _pad64("A1 50 01 03 06 03 04 01 02 03 04"),  # missing 02 25 tag
            _pad64("A1 50 01 03 08 02 02 25 41 02 02 25 42"),  # duplicate 02 25
            _pad64("A1 50 01 03 0D 02 04 25 00"),   # 0% invalid
            _pad64("A1 50 01 03 0D 02 04 25 65"),   # 101% invalid
            _pad64("A1 50 01 03 0D 02 04 25 BB"),   # 187 invalid
            _pad64("A1 50 01 03 0D 02 04 25 BE"),   # 190 invalid
            _pad64("A1 50 01 03 0D 02 04 25 FF"),   # 0xFF invalid
            _pad64("A1 02 04 01 11 02 99 01"),      # unknown 02 99 tag in A1 02
            _pad64("A1 02 25 48 01"),               # non-zero tail in short A1 02
            _pad64("A1 02 04 01 11 02 25 23 02 25 24"),  # duplicate 02 25 in A1 02
        ]
        for frame in bad_frames:
            with self.subTest(frame=frame):
                self.assertIsNone(MI.parse_reply(frame))

    def test_poll_end_to_end_l8_air_l8_max_charging_offline_and_fallback(self):
        # 1) L8 Air 369B:0054 skipping echoed frame & unrelated report before real 65% reply
        inv_air = _iton_inventory(0x0054, "L8 Air")
        fake_air = _FakeItonDevice(raw_reads=[REQ_50, _pad64("A1 99 01"), REPLY_2558_65])
        prov = MI.MachenikeItonProvider()
        with patch.object(MI.hidlist, "enumerate", return_value=inv_air), \
             patch.object(MI.hid_guard, "open_device", return_value=fake_air):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual(
            (st.name, st.level, st.charging, st.charging_known, st.level_unavailable,
             st.kind, st.verification_level, st.via),
            ("机械师 MACHENIKE L8 Air", 65, False, False, False, "mouse", "C", "2.4g"),
        )
        self.assertEqual(fake_air.opened, [b"iton-0054-col05"])
        self.assertEqual(fake_air.writes, [REQ_50])
        self.assertEqual(fake_air.closed, 1)

        # 2) Paired L8 Max (0043 wired charging 0xBC + 0044 wireless offline): only 0043 emits, 0044 stops on offline
        inv_pair = _iton_inventory(0x0043, "L8 Max") + _iton_inventory(0x0044, "L8 Max")
        dev_0043 = _FakeItonDevice(reads_by_cmd={0x50: [REPLY_CHARGING_BC]})
        dev_0044 = _FakeItonDevice(reads_by_cmd={0x50: [REPLY_OFFLINE]})
        devs = [dev_0043, dev_0044]
        prov_pair = MI.MachenikeItonProvider()
        with patch.object(MI.hidlist, "enumerate", return_value=inv_pair), \
             patch.object(MI.hid_guard, "open_device", side_effect=lambda *_a, **_kw: devs.pop(0)):
            pair_statuses = prov_pair.poll()
        self.assertEqual(len(pair_statuses), 1)
        st43 = pair_statuses[0]
        self.assertEqual(
            (st43.name, st43.level, st43.charging, st43.charging_known, st43.level_unavailable, st43.via),
            ("机械师 MACHENIKE L8 Max", None, True, True, True, "usb"),
        )
        self.assertEqual(dev_0043.writes, [REQ_50])
        self.assertEqual(dev_0044.writes, [REQ_50])  # did NOT send A0 02 after A1 50 offline

        # 3) Legacy firmware silent on A0 50 -> falls back once to A0 02 and remembers preference
        inv_44 = _iton_inventory(0x0044, "L8 Max")
        dev_fb1 = _FakeItonDevice(reads_by_cmd={0x50: [], 0x02: [REPLY_02_ML903_35]})
        prov_fb = MI.MachenikeItonProvider()
        with patch.object(MI.hidlist, "enumerate", return_value=inv_44), \
             patch.object(MI.hid_guard, "open_device", return_value=dev_fb1):
            fb_statuses = prov_fb.poll()
        self.assertEqual(len(fb_statuses), 1)
        self.assertEqual((fb_statuses[0].level, fb_statuses[0].charging_known), (35, False))
        self.assertEqual(dev_fb1.writes, [REQ_50, REQ_02])

        dev_fb2 = _FakeItonDevice(reads_by_cmd={0x02: [REPLY_02_ML903_35]})
        with patch.object(MI.hidlist, "enumerate", return_value=inv_44), \
             patch.object(MI.hid_guard, "open_device", return_value=dev_fb2):
            fb_statuses2 = prov_fb.poll()
        self.assertEqual(len(fb_statuses2), 1)
        self.assertEqual(dev_fb2.writes, [REQ_02])

        # 4) Short write never retries and never falls back to A0 02
        dev_short = _FakeItonDevice(short_write=True)
        prov_short = MI.MachenikeItonProvider()
        with patch.object(MI.hidlist, "enumerate", return_value=inv_44), \
             patch.object(MI.hid_guard, "open_device", return_value=dev_short):
            self.assertEqual(prov_short.poll(), [])
        self.assertEqual(dev_short.writes, [REQ_50])
        self.assertEqual(dev_short.closed, 1)

        # 5) Offline CMD_STATUS reply clears stale _prefer_info (even with case-differing physical_id)
        inv_44_upper = _iton_inventory(0x0044, "L8 Max", physical=r"pnp:usb\VID_369B&PID_0044\5&L8_UNIT")
        dev_off_recover = _FakeItonDevice(reads_by_cmd={0x02: [], 0x50: [REPLY_OFFLINE]})
        with patch.object(MI.hidlist, "enumerate", return_value=inv_44_upper), \
             patch.object(MI.hid_guard, "open_device", return_value=dev_off_recover):
            self.assertEqual(prov_fb.poll(), [])
        self.assertEqual(dev_off_recover.writes, [REQ_02, REQ_50])
        # Next poll starts with CMD_STATUS (0x50) again instead of staying stuck in _prefer_info
        dev_back_50 = _FakeItonDevice(reads_by_cmd={0x50: [REPLY_BRIMDECK_31]})
        with patch.object(MI.hidlist, "enumerate", return_value=inv_44), \
             patch.object(MI.hid_guard, "open_device", return_value=dev_back_50):
            [st_back] = prov_fb.poll()
        self.assertEqual(st_back.level, 31)
        self.assertEqual(dev_back_50.writes, [REQ_50])

        # 6) Non-finite monotonic clock fails closed cleanly without OverflowError
        dev_inf = _FakeItonDevice(reads_by_cmd={0x50: [REPLY_BRIMDECK_31]})
        prov_inf = MI.MachenikeItonProvider()
        with patch.object(MI.hidlist, "enumerate", return_value=inv_44), \
             patch.object(MI.hid_guard, "open_device", return_value=dev_inf), \
             patch.object(MI.time, "monotonic", return_value=float("inf")):
            self.assertEqual(prov_inf.poll(), [])
        self.assertEqual(dev_inf.closed, 1)

    def test_blackshark_0304_reads_battery(self):
        inv_0304 = _iton_inventory(0x0304, "BlackShark Mouse 2.4G", physical=r"pnp:usb\vid_369b&pid_0304\5&bs_unit")
        dev_0304 = _FakeItonDevice(reads_by_cmd={0x50: [REPLY_BRIMDECK_31]})
        prov = MI.MachenikeItonProvider()
        with patch.object(MI.hidlist, "enumerate", return_value=inv_0304), \
             patch.object(MI.hid_guard, "open_device", return_value=dev_0304):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].verification_level), ("黑鲨星闪鼠标", 31, "C"))
        self.assertEqual(dev_0304.writes, [REQ_50])

    def test_iqunix_q101_0184_reads_battery(self):
        inv_0184 = _iton_inventory(0x0184, "IQUNIX Q101 MS", physical=r"pnp:usb\vid_369b&pid_0184\5&iqunix_unit")
        inv_0184.append({
            "vendor_id": 0x369B,
            "product_id": 0x0184,
            "product_string": "IQUNIX Q101 MS",
            "usage_page": 0xFFB1,
            "usage": 0x0001,
            "path": b"iqunix-ffb1",
            "physical_id": r"pnp:usb\vid_369b&pid_0184\5&iqunix_unit",
            "input_report_length": 0,
            "output_report_length": 13,
            "input_report_sizes": {},
            "output_report_sizes": {"8": 13},
        })
        dev_0184 = _FakeItonDevice(reads_by_cmd={0x50: [REPLY_BRIMDECK_31]})
        prov = MI.MachenikeItonProvider()
        with patch.object(MI.hidlist, "enumerate", return_value=inv_0184), \
             patch.object(MI.hid_guard, "open_device", return_value=dev_0184):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].verification_level), ("IQUNIX Q101", 31, "C"))
        target_path = next(i["path"] for i in inv_0184 if (i.get("usage_page"), i.get("usage")) == (0xFFA0, 0x0002))
        self.assertEqual(dev_0184.opened, [target_path])
        self.assertEqual(dev_0184.writes, [REQ_50])

        # FFB1:0001 alone must never be opened or written.
        dev_ffb1 = _FakeItonDevice(reads_by_cmd={0x50: [REPLY_BRIMDECK_31]})
        prov_ffb1 = MI.MachenikeItonProvider()
        with patch.object(MI.hidlist, "enumerate", return_value=[inv_0184[-1]]), \
             patch.object(MI.hid_guard, "open_device", return_value=dev_ffb1):
            self.assertEqual(prov_ffb1.poll(), [])
        self.assertEqual(dev_ffb1.opened, [])
        self.assertEqual(dev_ffb1.writes, [])


if __name__ == "__main__":
    unittest.main()

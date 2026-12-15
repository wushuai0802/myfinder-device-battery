"""Offline tests for BIGBIG WON (413D:2104) & MOJHON Storm 2 / GALE2 (E2B7:122C)."""
from __future__ import annotations

import pathlib
import sys
import unittest
from unittest.mock import patch

ENGINE = pathlib.Path(__file__).resolve().parents[1]
TESTS = pathlib.Path(__file__).resolve().parent
for p in (str(TESTS), str(ENGINE)):
    if p not in sys.path:
        sys.path.insert(0, p)

import _hidstub  # noqa: F401
import hid  # noqa: E402
import hid_guard  # noqa: E402
from providers import bigbigwon  # noqa: E402


def _pad64(frame: bytes) -> bytes:
    return frame + bytes(64 - len(frame))


def _frame(cmd: int, payload: bytes) -> bytes:
    body = bytes((0xA5, len(payload) + 4, cmd)) + payload
    return body + bytes((sum(body) & 0xFF,))


def _e2b7_info(
    *,
    pid: int = 0x122C,
    usage_page: int = 0xFFAB,
    usage: int = 0x0001,
    in_len: int = 65,
    out_len: int = 65,
    in_sizes=None,
    out_sizes=None,
    physical_id: str = r"pnp:usb\vid_e2b7&pid_122c\gale2_1",
    path: bytes = rb"\\?\hid#vid_e2b7&pid_122c&mi_02#gale2_1",
    interface_number: int = 2,
    product_string: str = "XBOX 360 For Windows",
):
    return {
        "vendor_id": 0xE2B7,
        "product_id": pid,
        "interface_number": interface_number,
        "usage_page": usage_page,
        "usage": usage,
        "product_string": product_string,
        "manufacturer_string": "2.4G",
        "input_report_length": in_len,
        "output_report_length": out_len,
        "input_report_sizes": {"0": in_len} if in_sizes is None else in_sizes,
        "output_report_sizes": {"0": out_len} if out_sizes is None else out_sizes,
        "physical_id": physical_id,
        "path": path,
    }


def _issue_2461_inventory(
    *,
    ffab_in_sizes=None,
    ffab_out_sizes=None,
    ffab_in_len: int = 65,
    ffab_out_len: int = 65,
):
    """Full 6-collection topology reported in #2461 for E2B7:122C."""
    phys = r"pnp:usb\vid_e2b7&pid_122c\gale2_1"
    return [
        # MI_01 Col03: write-only FFB1:0001 (o:08=13B) - must be skipped
        {
            "vendor_id": 0xE2B7,
            "product_id": 0x122C,
            "interface_number": 1,
            "usage_page": 0xFFB1,
            "usage": 0x0001,
            "product_string": "XBOX 360 For Windows",
            "input_report_length": 0,
            "output_report_length": 13,
            "input_report_sizes": {},
            "output_report_sizes": {"8": 13},
            "physical_id": phys,
            "path": rb"\\?\hid#vid_e2b7&pid_122c&mi_01&col03#gale2_1",
        },
        # MI_02: vendor collection FFAB:0001 (65/65B unnumbered) - only target
        _e2b7_info(
            in_len=ffab_in_len,
            out_len=ffab_out_len,
            in_sizes={"0": ffab_in_len} if ffab_in_sizes is None else ffab_in_sizes,
            out_sizes={"0": ffab_out_len} if ffab_out_sizes is None else ffab_out_sizes,
            physical_id=phys,
        ),
        # IG_01: XInput 0001:0005 - must be skipped
        {
            "vendor_id": 0xE2B7,
            "product_id": 0x122C,
            "interface_number": -1,
            "usage_page": 0x0001,
            "usage": 0x0005,
            "product_string": "Controller (XBOX 360 For Windows)",
            "input_report_length": 15,
            "output_report_length": 0,
            "input_report_sizes": {"0": 15},
            "output_report_sizes": {},
            "physical_id": phys,
            "path": rb"\\?\hid#vid_e2b7&pid_122c&ig_01#gale2_1",
        },
        # MI_01 Col01: keyboard
        {
            "vendor_id": 0xE2B7,
            "product_id": 0x122C,
            "interface_number": 1,
            "usage_page": 0x0001,
            "usage": 0x0006,
            "product_string": "XBOX 360 For Windows",
            "input_report_length": 9,
            "output_report_length": 2,
            "physical_id": phys,
            "path": rb"\\?\hid#vid_e2b7&pid_122c&mi_01&col01#gale2_1",
        },
        # MI_01 Col02: consumer
        {
            "vendor_id": 0xE2B7,
            "product_id": 0x122C,
            "interface_number": 1,
            "usage_page": 0x000C,
            "usage": 0x0001,
            "product_string": "XBOX 360 For Windows",
            "input_report_length": 3,
            "output_report_length": 0,
            "physical_id": phys,
            "path": rb"\\?\hid#vid_e2b7&pid_122c&mi_01&col02#gale2_1",
        },
        # MI_01 Col04: mouse
        {
            "vendor_id": 0xE2B7,
            "product_id": 0x122C,
            "interface_number": 1,
            "usage_page": 0x0001,
            "usage": 0x0002,
            "product_string": "XBOX 360 For Windows",
            "input_report_length": 5,
            "output_report_length": 0,
            "physical_id": phys,
            "path": rb"\\?\hid#vid_e2b7&pid_122c&mi_01&col04#gale2_1",
        },
    ]


class _ScriptedHidDevice:
    """Fake raw hidapi device responding to verified A5 read commands."""

    def __init__(self, *, responder=None, preloaded=()):
        self.opened_paths = []
        self.writes = []
        self.features = []
        self.closed = 0
        self.responder = responder
        self._queue = list(preloaded)

    def open_path(self, path):
        self.opened_paths.append(path)

    def write(self, data):
        raw = bytes(data)
        self.writes.append(raw)
        if self.responder is not None:
            for reply in self.responder(raw):
                self._queue.append(reply)
        return len(raw)

    def send_feature_report(self, data):
        self.features.append(bytes(data))
        return len(data)

    def read(self, length, timeout_ms=0):
        if timeout_ms <= 1:
            return []  # drain always finds nothing unless explicitly testing drain
        if self._queue:
            return list(self._queue.pop(0))[:length]
        return []

    def close(self):
        self.closed += 1


class TestBigBigWonMojhonSweep(unittest.TestCase):
    def test_exact_readonly_request_frames_and_guards(self):
        pwr65 = bigbigwon.make_frame(bigbigwon.CMD_POWER, 65)
        self.assertEqual(len(pwr65), 65)
        self.assertEqual(pwr65, bytes.fromhex("00A50404AD") + bytes(60))

        pwr64 = bigbigwon.make_frame(bigbigwon.CMD_POWER, 64)
        self.assertEqual(len(pwr64), 64)
        self.assertEqual(pwr64, bytes.fromhex("A50404AD") + bytes(60))

        mdl65 = bigbigwon.make_frame(bigbigwon.CMD_MODEL, 65)
        self.assertEqual(len(mdl65), 65)
        self.assertEqual(mdl65, bytes.fromhex("00A504E28B") + bytes(60))

        mdl64 = bigbigwon.make_frame(bigbigwon.CMD_MODEL, 64)
        self.assertEqual(len(mdl64), 64)
        self.assertEqual(mdl64, bytes.fromhex("A504E28B") + bytes(60))

        for bad_cmd in (0x0E, 0x1A, 0x1B, 0x70, 0xD7, 0xD8):
            with self.assertRaises(ValueError):
                bigbigwon.make_frame(bad_cmd, 65)
        for bad_len in (13, 32, 63, 66, True, None):
            with self.assertRaises(ValueError):
                bigbigwon.make_frame(bigbigwon.CMD_POWER, bad_len)

    def test_decode_verified_mojhon_captures_and_five_byte_fallback(self):
        # Exact USBPcap frames from evren-oct/vigil-watt captures/mojhon-vendor-frames.jsonl & mojhon.md:
        # Discharging 18% (`A5 06 04 12 00 C1`)
        cap_18_dis = _pad64(bytes.fromhex("A506041200C1"))
        self.assertEqual(bigbigwon.parse_power_reply(cap_18_dis), (18, False, ""))
        self.assertEqual(bigbigwon.parse_power_reply(b"\x00" + cap_18_dis), (18, False, ""))
        self.assertEqual(bigbigwon.parse_power_reply_detail(cap_18_dis), (18, False, "", True))

        # Charging 36% (`A5 06 04 24 01 D4`) vs unplugged 36% (`A5 06 04 24 00 D3`)
        cap_36_chg = _pad64(bytes.fromhex("A506042401D4"))
        cap_36_dis = _pad64(bytes.fromhex("A506042400D3"))
        self.assertEqual(bigbigwon.parse_power_reply(cap_36_chg), (36, True, ""))
        self.assertEqual(bigbigwon.parse_power_reply(cap_36_dis), (36, False, ""))

        # Boundary percentages: 0% and 100% charging
        self.assertEqual(bigbigwon.parse_power_reply(_frame(0x04, bytes((0, 0)))), (0, False, ""))
        self.assertEqual(bigbigwon.parse_power_reply(_frame(0x04, bytes((100, 1)))), (100, True, ""))

        # 5-byte length-5 reply (`A5 05 04 50 FE`): percent parsed, charging_known=False
        short_reply = bytes.fromhex("A5050450FE")
        self.assertEqual(bigbigwon.parse_power_reply(short_reply), (80, False, ""))
        self.assertEqual(bigbigwon.parse_power_reply(b"\x00" + short_reply), (80, False, ""))
        self.assertEqual(bigbigwon.parse_power_reply_detail(short_reply), (80, False, "", False))
        # Wrong checksum on 5-byte frame (`FD` instead of `FE`) must be rejected
        self.assertIsNone(bigbigwon.parse_power_reply(bytes.fromhex("A5050450FD")))

        # Exact 0xE2 model capture (`A5 10 E2 58 52 00 "C4_SERVER" EE`)
        cap_model = _pad64(bytes.fromhex("A510E258520043345F534552564552EE"))
        self.assertEqual(bigbigwon.parse_model_reply(cap_model), "C4_SERVER")
        self.assertEqual(bigbigwon.parse_model_reply(b"\x00" + cap_model), "C4_SERVER")
        cap_dongle = _pad64(_frame(0xE2, b"XR\x00C4_DONGLE"))
        self.assertEqual(bigbigwon.parse_model_reply(cap_dongle), "C4_DONGLE")
        self.assertEqual(bigbigwon.parse_model_reply(_frame(0xE2, b"BLITZ2\x00\x00")), "BLITZ2")

    def test_reject_bad_checksum_corrupt_and_unrelated_frames(self):
        valid_chg = bytearray(_pad64(bytes.fromhex("A506042401D4")))
        bad_cks = bytearray(valid_chg)
        bad_cks[5] ^= 0x01
        self.assertIsNone(bigbigwon.parse_power_reply(bytes(bad_cks)))

        # Echoed request (length=4 < 5) and unrelated 0x0B/0xFA/0xA4 frames from capture
        self.assertIsNone(bigbigwon.parse_power_reply(bytes.fromhex("A50404AD")))
        self.assertIsNone(bigbigwon.parse_power_reply(bytes.fromhex("00A50404AD")))
        self.assertIsNone(bigbigwon.parse_power_reply(_pad64(bytes.fromhex("A5050B6116"))))
        self.assertIsNone(bigbigwon.parse_power_reply(_pad64(bytes.fromhex("A505FA00A4"))))
        self.assertIsNone(bigbigwon.parse_power_reply(bytes.fromhex("A440D60100") + bytes(59)))

        # Length exceeds buffer, level > 100, unknown state > 2, non-byte elements
        self.assertIsNone(bigbigwon.parse_power_reply(bytes.fromhex("A506041200")))
        self.assertIsNone(bigbigwon.parse_power_reply(_frame(0x04, bytes((101, 0)))))
        self.assertIsNone(bigbigwon.parse_power_reply(_frame(0x04, bytes((50, 3)))))
        self.assertIsNone(bigbigwon.parse_power_reply(_frame(0x04, bytes((50, 0xFF)))))
        self.assertIsNone(bigbigwon.parse_power_reply([0xA5, 0x06, 0x04, True, 0x00, 0xB0]))
        self.assertIsNone(bigbigwon.parse_power_reply([0xA5, 0x06, 0x04, -1, 0x00, 0xB0]))
        self.assertIsNone(bigbigwon.parse_power_reply(b"\xA5\x06\x04\x12"))

        # Model frame bad checksum / non-printable / wrong cmd
        bad_model = bytearray(_pad64(bytes.fromhex("A510E258520043345F534552564552EE")))
        bad_model[15] ^= 0x10
        self.assertIsNone(bigbigwon.parse_model_reply(bytes(bad_model)))
        self.assertIsNone(bigbigwon.parse_model_reply(_frame(0xE2, b"VQ\x01ZJ-C1pro")))
        self.assertIsNone(bigbigwon.parse_model_reply(_frame(0x04, b"XR\x00C4_SERVER")))

    def test_collection_and_identity_mismatch_never_opens_or_writes(self):
        cases = [
            ("only_ffb1_and_xinput", [d for d in _issue_2461_inventory() if d["usage_page"] != 0xFFAB]),
            ("unproven_report_sizes_none", _issue_2461_inventory(ffab_in_sizes={}, ffab_out_sizes={})),
            ("missing_report_sizes", [dict(d, input_report_sizes=None, output_report_sizes=None)
                                      if d["usage_page"] == 0xFFAB else d for d in _issue_2461_inventory()]),
            ("wrong_length_32b", _issue_2461_inventory(ffab_in_len=32, ffab_out_len=32)),
            ("wrong_length_66b", _issue_2461_inventory(ffab_in_len=66, ffab_out_len=66)),
            ("numbered_report_id", _issue_2461_inventory(ffab_in_sizes={"1": 65}, ffab_out_sizes={"1": 65})),
            ("mixed_report_ids", _issue_2461_inventory(ffab_in_sizes={"0": 65, "1": 65}, ffab_out_sizes={"0": 65})),
            ("duplicate_ffab_collections", _issue_2461_inventory() + [_e2b7_info(path=rb"\\?\hid#vid_e2b7&pid_122c&mi_03#dup")]),
            ("unresolved_collection_physical_id", [_e2b7_info(physical_id="collection:fake")]),
            ("unresolved_collection_upper_physical_id", [_e2b7_info(physical_id="COLLECTION:fake")]),
            ("case_variant_duplicate_physical_id", [
                _e2b7_info(physical_id=r"pnp:usb\vid_e2b7&pid_122c\gale2_1"),
                _e2b7_info(physical_id=r"pnp:usb\VID_E2B7&PID_122C\GALE2_1", path=rb"\\?\hid#vid_e2b7&pid_122c&mi_03#dup"),
            ]),
            ("empty_physical_id", [_e2b7_info(physical_id="")]),
            ("missing_path", [_e2b7_info(path=b"")]),
            ("nul_path", [_e2b7_info(path=b"bad\x00path")]),
            ("bool_usage_true", [_e2b7_info(usage=True)]),
            ("unhashable_product_id", [_e2b7_info(pid=[0x122C])]),
            ("wrong_collection_ff7a_on_e2b7", [_e2b7_info(usage_page=0xFF7A, usage=0x0001)]),
            ("wrong_collection_ffab_on_413d", [dict(_e2b7_info(), vendor_id=0x413D, product_id=0x2104,
                                                    physical_id=r"pnp:usb\vid_413d&pid_2104\1")]),
            ("idle_unlinked_413d_2106", [{
                "vendor_id": 0x413D, "product_id": 0x2106, "usage_page": 0xFF7A, "usage": 0x0001,
                "input_report_length": 65, "output_report_length": 65,
                "input_report_sizes": {"0": 65}, "output_report_sizes": {"0": 65},
                "physical_id": r"pnp:usb\vid_413d&pid_2106\idle",
                "path": rb"\\?\hid#vid_413d&pid_2106#idle",
            }]),
            ("unverified_e2b7_122d", [_e2b7_info(pid=0x122D, physical_id=r"pnp:usb\vid_e2b7&pid_122d\1")]),
            ("shared_oem_413d_2131", [{
                "vendor_id": 0x413D, "product_id": 0x2131, "usage_page": 0xFF10, "usage": 0x0001,
                "input_report_length": 64, "output_report_length": 64,
                "input_report_sizes": {"129": 64}, "output_report_sizes": {"128": 64},
                "physical_id": r"pnp:usb\vid_413d&pid_2131\axe",
                "path": rb"\\?\hid#vid_413d&pid_2131#axe",
            }]),
        ]
        for label, inv in cases:
            with self.subTest(label=label):
                opened = []

                def _fail_open(*_args, **_kwargs):
                    opened.append(True)
                    raise AssertionError(f"{label} must never open HID")

                prov = bigbigwon.BigBigWonProvider()
                with patch.object(bigbigwon.hidlist, "enumerate",
                                  side_effect=lambda vid=0: [d for d in inv if d.get("vendor_id") == vid]), \
                     patch.object(hid, "device", side_effect=_fail_open):
                    self.assertEqual(prov.poll(), [])
                self.assertEqual(opened, [])

    def test_end_to_end_mojhon_gale2_65b_and_64b_and_413d_via_hid_guard(self):
        # 1. E2B7:122C full #2461 inventory (65B Windows HidP); noisy 0x0B + bad checksum precede real reply
        replies_by_round = [0]

        def responder_65(req: bytes):
            if req[:5] == bytes.fromhex("00A504E28B"):
                return [_pad64(bytes.fromhex("A510E258520043345F534552564552EE"))]
            if req[:5] == bytes.fromhex("00A50404AD"):
                replies_by_round[0] += 1
                if replies_by_round[0] == 1:
                    bad = bytearray(_pad64(bytes.fromhex("A506041200C1")))
                    bad[5] ^= 0x01
                    return [
                        _pad64(bytes.fromhex("A5050B6116")),  # unrelated 0x0B register
                        bytes(bad),                            # bad checksum rejected
                        _pad64(bytes.fromhex("A506041200C1")),  # real 18% discharging
                    ]
                return [_pad64(bytes.fromhex("A506042401D4"))]  # second poll: 36% charging
            raise AssertionError(f"unexpected frame written: {req[:8].hex()}")

        fake_65 = _ScriptedHidDevice(responder=responder_65)
        inv = _issue_2461_inventory()
        prov = bigbigwon.BigBigWonProvider()

        with patch.object(bigbigwon.hidlist, "enumerate",
                          side_effect=lambda vid=0: [d for d in inv if d.get("vendor_id") == vid]), \
             patch.object(hid, "device", return_value=fake_65), \
             hid_guard.guard_hid_context("bigbigwon", allowed_paths=[rb"\\?\hid#vid_e2b7&pid_122c&mi_02#gale2_1"]):
            s1 = prov.poll()
            s2 = prov.poll()

        self.assertEqual(len(s1), 1)
        self.assertEqual(
            (s1[0].name, s1[0].level, s1[0].charging, s1[0].charging_known, s1[0].online, s1[0].kind,
             s1[0].source, s1[0].verification_level),
            ("MOJHON GALE2", 18, False, True, True, "gamepad", "bigbigwon", "C"),
        )
        self.assertEqual(len(s2), 1)
        self.assertEqual((s2[0].name, s2[0].level, s2[0].charging, s2[0].charging_known), ("MOJHON GALE2", 36, True, True))
        # Only MI_02 FFAB:0001 opened; poll 1 sends E2 + 04, poll 2 caches model and sends only 04
        self.assertEqual(fake_65.opened_paths, [rb"\\?\hid#vid_e2b7&pid_122c&mi_02#gale2_1"] * 2)
        self.assertEqual(len(fake_65.writes), 3)
        self.assertEqual(fake_65.writes[0], bytes.fromhex("00A504E28B") + bytes(60))
        self.assertEqual(fake_65.writes[1], bytes.fromhex("00A50404AD") + bytes(60))
        self.assertEqual(fake_65.writes[2], bytes.fromhex("00A50404AD") + bytes(60))
        self.assertEqual(fake_65.features, [])
        self.assertEqual(fake_65.closed, 2)

        # 2. Unpadded 64B report lengths send 64B frame without leading 0x00
        def responder_64(req: bytes):
            self.assertEqual(len(req), 64)
            if req[:4] == bytes.fromhex("A504E28B"):
                return [_pad64(_frame(0xE2, b"XR\x00C4_DONGLE"))]
            if req[:4] == bytes.fromhex("A50404AD"):
                return [_pad64(bytes.fromhex("A506044F00FE"))]
            raise AssertionError(f"unexpected 64B frame: {req[:8].hex()}")

        fake_64 = _ScriptedHidDevice(responder=responder_64)
        inv_64 = [_e2b7_info(in_len=64, out_len=64, in_sizes={"0": 64}, out_sizes={"0": 64})]
        prov64 = bigbigwon.BigBigWonProvider()
        with patch.object(bigbigwon.hidlist, "enumerate",
                          side_effect=lambda vid=0: inv_64 if vid == 0xE2B7 else []), \
             patch.object(hid, "device", return_value=fake_64):
            res64 = prov64.poll()
        self.assertEqual(len(res64), 1)
        self.assertEqual((res64[0].name, res64[0].level, res64[0].charging), ("MOJHON GALE2", 79, False))
        self.assertEqual(fake_64.writes[0][:4], bytes.fromhex("A504E28B"))
        self.assertEqual(fake_64.writes[1][:4], bytes.fromhex("A50404AD"))

        # 3. Sleeping gamepad (0xE2 answers C4_DONGLE, 0x04 silent) returns [] without fake reading
        fake_sleep = _ScriptedHidDevice(
            responder=lambda req: [_pad64(_frame(0xE2, b"XR\x00C4_DONGLE"))] if req[:5] == bytes.fromhex("00A504E28B") else []
        )
        prov_sleep = bigbigwon.BigBigWonProvider()
        with patch.object(bigbigwon.hidlist, "enumerate",
                          side_effect=lambda vid=0: inv if vid == 0xE2B7 else []), \
             patch.object(hid, "device", return_value=fake_sleep):
            self.assertEqual(prov_sleep.poll(), [])
        self.assertIn("no valid BIGBIG WON power reply", prov_sleep.diagnostics())

        # 4. Existing 413D:2104 FF7A:0001 regression check
        def responder_413d(req: bytes):
            if req[:5] == bytes.fromhex("00A504E28B"):
                return [_pad64(_frame(0xE2, b"BLITZ2"))]
            if req[:5] == bytes.fromhex("00A50404AD"):
                return [_pad64(bytes.fromhex("A506044F00FE"))]
            raise AssertionError("unexpected 413D frame")

        inv_413d = [{
            "vendor_id": 0x413D,
            "product_id": 0x2104,
            "usage_page": 0xFF7A,
            "usage": 0x0001,
            "input_report_length": 65,
            "output_report_length": 65,
            "input_report_sizes": {"0": 65},
            "output_report_sizes": {"0": 65},
            "physical_id": r"pnp:usb\vid_413d&pid_2104\bbw_1",
            "path": rb"\\?\hid#vid_413d&pid_2104&mi_02#bbw_1",
        }]
        fake_413d = _ScriptedHidDevice(responder=responder_413d)
        prov_413d = bigbigwon.BigBigWonProvider()
        with patch.object(bigbigwon.hidlist, "enumerate",
                          side_effect=lambda vid=0: inv_413d if vid == 0x413D else []), \
             patch.object(hid, "device", return_value=fake_413d):
            res_413d = prov_413d.poll()
        self.assertEqual(len(res_413d), 1)
        self.assertEqual((res_413d[0].name, res_413d[0].level, res_413d[0].charging), ("BIGBIG WON BLITZ2", 79, False))

        # 5. A failed optional CMD_MODEL write must still allow the CMD_POWER reading.
        for bad_ret in (-1, 0, False, None, 10):
            with self.subTest(bad_ret=bad_ret):
                class _ShortModelDev(_ScriptedHidDevice):
                    def write(self, data):
                        if bytes(data) == bigbigwon.make_frame(bigbigwon.CMD_MODEL, 65):
                            self.writes.append(bytes(data))
                            return bad_ret
                        return super().write(data)

                fake_short = _ShortModelDev(responder=responder_413d)
                prov_short = bigbigwon.BigBigWonProvider()
                with patch.object(bigbigwon.hidlist, "enumerate", side_effect=lambda vid=0: inv if vid == 0xE2B7 else None), \
                     patch.object(hid, "device", return_value=fake_short):
                    [st] = prov_short.poll()
                self.assertEqual((st.level, st.charging), (79, False))
                self.assertEqual(fake_short.writes, [
                    bigbigwon.make_frame(bigbigwon.CMD_MODEL, 65),
                    bigbigwon.make_frame(bigbigwon.CMD_POWER, 65),
                ])
                self.assertEqual(fake_short.closed, 1)

        # 6. HidWriteBlockedError and non-finite monotonic clock fail closed cleanly
        prov_err = bigbigwon.BigBigWonProvider()
        with patch.object(bigbigwon.hidlist, "enumerate", side_effect=lambda vid=0: inv if vid == 0xE2B7 else []), \
             patch.object(bigbigwon, "open_hid_device", side_effect=hid_guard.HidWriteBlockedError("blocked")):
            self.assertEqual(prov_err.poll(), [])

        fake_inf = _ScriptedHidDevice()
        with patch.object(bigbigwon.hidlist, "enumerate", side_effect=lambda vid=0: inv if vid == 0xE2B7 else []), \
             patch.object(hid, "device", return_value=fake_inf), \
             patch.object(bigbigwon.time, "monotonic", return_value=float("inf")):
            self.assertEqual(prov_err.poll(), [])
        self.assertEqual(fake_inf.writes, [
            bigbigwon.make_frame(bigbigwon.CMD_MODEL, 65),
            bigbigwon.make_frame(bigbigwon.CMD_POWER, 65),
        ])
        self.assertEqual(fake_inf.closed, 1)


if __name__ == "__main__":
    unittest.main()

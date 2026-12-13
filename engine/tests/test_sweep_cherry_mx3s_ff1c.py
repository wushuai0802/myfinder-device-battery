"""Offline regression tests for CHERRY MX 2.0S Wireless (046A:01AC) via cherry_mx2s_ff1c."""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import _hidstub  # noqa: E402, F401
import battery_hid  # noqa: E402
import families  # noqa: E402
from families import runner as family_runner  # noqa: E402
from families.spec import Report  # noqa: E402
import hid_guard  # noqa: E402
import known_ids  # noqa: E402
from providers import cherry as cherry_provider  # noqa: E402
from providers import families as families_provider  # noqa: E402


EXPECTED_REQUEST = bytes.fromhex("04 20 00 1A 06").ljust(64, b"\x00")


def _pad64(hex_prefix: str) -> bytes:
    raw = bytes.fromhex(hex_prefix)
    return raw.ljust(64, b"\x00")


def _reply(level: int = 77, charging: int = 0, *, status: int = 0x00,
           report_id: int = 0x04, msg_type: int = 0x20, reserved: int = 0x00,
           cmd: int = 0x1A, sub: int = 0x06) -> bytes:
    frame = bytearray(64)
    frame[0] = report_id
    frame[1] = msg_type
    frame[2] = reserved
    frame[3] = cmd
    frame[4] = sub
    frame[7] = status
    frame[8] = level
    frame[9] = charging
    return bytes(frame)


def _mx2s_inventory(*, with_siblings: bool = True, with_second_unproven_ff1c: bool = False):
    parent = r"pnp:usb\vid_046a&pid_01ac\mx2s-dongle-a"
    common = dict(
        vendor_id=0x046A,
        product_id=0x01AC,
        product_string="CHERRY MX 2.0S Dongle",
        physical_id=parent,
    )
    rows = [
        dict(
            common,
            interface_number=1,
            usage_page=0xFF1C,
            usage=0x0092,
            path=b"mx2s-mi01-col04",
            input_report_length=64,
            output_report_length=64,
            input_report_sizes={"4": 64},
            output_report_sizes={"4": 64},
        ),
    ]
    if with_second_unproven_ff1c:
        rows.append(dict(
            common,
            interface_number=1,
            usage_page=0xFF1C,
            usage=0x0092,
            path=b"mx2s-mi01-col05",
            input_report_length=33,
            output_report_length=33,
            input_report_sizes={"5": 33},
            output_report_sizes={"5": 33},
        ))
    if with_siblings:
        rows.extend([
            dict(common, interface_number=0, usage_page=0x0001, usage=0x0006,
                 path=b"mx2s-mi00", input_report_length=9, output_report_length=2),
            dict(common, interface_number=1, usage_page=0x0001, usage=0x0006,
                 path=b"mx2s-mi01-col01", input_report_length=16),
            dict(common, interface_number=1, usage_page=0x000C, usage=0x0001,
                 path=b"mx2s-mi01-col03", input_report_length=3),
        ])
    return rows


class _FakeOutputDevice:
    def __init__(self, replies=()):
        self._replies = [bytes(r) for r in replies]
        self.opened = []
        self.writes = []
        self.reads = []
        self.closed = 0

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        frame = bytes(data)
        self.writes.append(frame)
        return len(frame)

    def read(self, length, timeout_ms=0):
        self.reads.append((length, timeout_ms))
        return self._replies.pop(0) if self._replies else b""

    def send_feature_report(self, _data):
        raise AssertionError("cherry_mx2s_ff1c must not write feature reports")

    def get_feature_report(self, _report_id, _length):
        raise AssertionError("cherry_mx2s_ff1c must not query feature reports")

    def close(self):
        self.closed += 1


class CherryMx2sFf1cTests(unittest.TestCase):
    def test_family_spec_topology_hooks_and_provider_isolation(self):
        loaded = families.builtin_families()
        fam = loaded["cherry_mx2s_ff1c"]
        self.assertEqual(fam.level, "C")
        self.assertEqual(fam.kind, "keyboard")
        self.assertFalse(fam.probe)
        self.assertEqual(fam.collections, ((0xFF1C, 0x0092),))
        self.assertEqual(fam.input_report, Report(0x04, 64))
        self.assertEqual(fam.output_report, Report(0x04, 64))
        self.assertIsNone(fam.feature_report)
        self.assertEqual(len(fam.reads), 1)
        self.assertEqual(fam.reads[0].request, bytes.fromhex("04 20 00 1A 06"))

        self.assertTrue(families.wants_caps(0x046A, 0x01AC, 0xFF1C, 0x0092))
        self.assertFalse(families.wants_caps(0x046A, 0x01AC, 0x0001, 0x0006))
        self.assertFalse(families.wants_caps(0x046A, 0x01AC, 0x000C, 0x0001))
        self.assertEqual(
            families.listed_fallback_directions(0x046A, 0x01AC, 0xFF1C, 0x0092),
            ("input", "output"),
        )

        # No overlap with cherry_mx3s_ff1c or legacy cherry.py.
        self.assertIsNone(loaded["cherry_mx3s_ff1c"].device_for(0x046A, 0x01AC, None))
        for other_pid in (0x00EA, 0x00E3, 0x01C3, 0x01CF, 0x01DA, 0x01DB, 0x01E0, 0x01DE):
            self.assertIsNone(fam.device_for(0x046A, other_pid, None))
        self.assertNotIn(0x01AC, cherry_provider.PIDS)

        idx = {(d["provider"], d["vendorId"], d["productId"]): d for d in known_ids.build_index()["devices"]}
        self.assertEqual(idx[("families", 0x046A, 0x01AC)]["name"], "CHERRY MX 2.0S Wireless")
        self.assertEqual(idx[("families", 0x046A, 0x01AC)]["kind"], "keyboard")

        # Unique proven FF1C:0092 collection is selected even when another unproven FF1C:0092 exists.
        inv = _mx2s_inventory(with_siblings=True, with_second_unproven_ff1c=True)
        chosen, notes = families.select(inv)
        self.assertEqual(len(chosen), 1, notes)
        self.assertEqual(chosen[0][0].id, "cherry_mx2s_ff1c")
        self.assertEqual(chosen[0][2]["path"], b"mx2s-mi01-col04")

        # Legacy cherry.py must never touch 046A:01AC.
        dev_cherry = _FakeOutputDevice([_reply(77, 0)])
        with patch.object(battery_hid.hidlist, "enumerate", return_value=inv), \
             patch.object(battery_hid.hid, "device", return_value=dev_cherry):
            self.assertEqual(cherry_provider.CherryProvider().poll(), [])
        self.assertEqual((dev_cherry.opened, dev_cherry.writes), ([], []))

    def test_mismatched_identity_collection_or_report_proof_sends_nothing(self):
        base = _mx2s_inventory(with_siblings=False)[0]
        defects = [
            dict(base, vendor_id=0x046B),
            dict(base, product_id=0x01AB),
            dict(base, usage_page=0xFF1C, usage=0x0091),
            dict(base, usage_page=0xFF00, usage=0x0001),
            dict(base, usage_page=0x0001, usage=0x0006),
            dict(base, input_report_length=63),
            dict(base, output_report_length=65),
            dict(base, input_report_sizes=None),
            dict(base, output_report_sizes=None),
            dict(base, input_report_sizes={"5": 64}),
            dict(base, output_report_sizes={"4": 63}),
            dict(base, physical_id=""),
            dict(base, physical_id="collection:unknown"),
            dict(base, path=b""),
        ]
        bad_inventories = [[d] for d in defects] + [[base, dict(base, path=b"dup-col04")]]
        for inv in bad_inventories:
            with self.subTest(inv=inv):
                dev = _FakeOutputDevice([_reply(77, 0)])
                prov = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 100.0)
                with patch.object(families_provider.hid, "device", return_value=dev), \
                     patch.object(families_provider.hidlist, "enumerate",
                                  side_effect=lambda vid=0, rows=inv: [r for r in rows if r["vendor_id"] == vid]):
                    self.assertEqual(prov.poll(), [])
                self.assertEqual((dev.opened, dev.writes, dev.reads), ([], [], []))

    def test_exact_query_echo_heartbeat_skip_and_battery_charging_decode(self):
        policy = hid_guard.policy_for("families", allowed_paths=(b"mx2s-mi01-col04",))
        self.assertTrue(policy.allow_write)

        heartbeat = _pad64("04 AA 00 AA 00 00 00 00 FF 00")
        echo = EXPECTED_REQUEST
        sample_77 = bytes.fromhex("04 20 00 1A 06 00 00 00 4D 00").ljust(64, b"\x00")
        cases = [
            ([sample_77], 77, False),
            ([_reply(1, 0)], 1, False),
            ([_reply(58, 1)], 58, True),
            ([_reply(100, 1)], 100, True),
            ([echo, heartbeat, _reply(84, 0)], 84, False),
        ]
        inv = _mx2s_inventory(with_siblings=True, with_second_unproven_ff1c=True)
        for replies, expected_level, expected_charging in cases:
            with self.subTest(expected_level=expected_level, expected_charging=expected_charging):
                dev = _FakeOutputDevice(replies)
                prov = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 100.0)
                with patch.object(families_provider.hid, "device", return_value=dev), \
                     patch.object(families_provider.hidlist, "enumerate",
                                  side_effect=lambda vid=0: inv if vid == 0x046A else []):
                    statuses = prov.poll()
                self.assertEqual(len(statuses), 1)
                st = statuses[0]
                self.assertEqual(
                    (st.name, st.level, st.charging, st.charging_known, st.kind, st.verification_level, st.model_source),
                    ("CHERRY MX 2.0S Wireless", expected_level, expected_charging, True, "keyboard", "C", "family:cherry_mx2s_ff1c"),
                )
                self.assertEqual(dev.opened, [b"mx2s-mi01-col04"])
                self.assertEqual(dev.closed, 1)
                self.assertEqual(dev.writes, [EXPECTED_REQUEST])
                self.assertEqual(len(dev.reads), len(replies))
                self.assertTrue(all(length == 64 for length, _ in dev.reads))

    def test_asleep_error_status_bad_headers_and_bad_lengths_rejected(self):
        fam = families.builtin_families()["cherry_mx2s_ff1c"]
        read = fam.reads[0]

        asleep_frame = _reply(0, 1)
        self.assertEqual(family_runner.parse(read.reply, asleep_frame).kind, "asleep")
        self.assertEqual(family_runner.parse(read.reply, _reply(0, 0)).kind, "asleep")

        inv = _mx2s_inventory(with_siblings=False)
        dev_asleep = _FakeOutputDevice([asleep_frame])
        prov_asleep = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 100.0)
        with patch.object(families_provider.hid, "device", return_value=dev_asleep), \
             patch.object(families_provider.hidlist, "enumerate",
                          side_effect=lambda vid=0: inv if vid == 0x046A else []):
            self.assertEqual(prov_asleep.poll(), [])
        self.assertEqual(dev_asleep.writes, [EXPECTED_REQUEST])

        bad_frames = [
            b"",
            _reply(77, 0)[:63],                   # short 63B frame
            _reply(77, 0) + b"\x00",              # oversized 65B frame
            _pad64("04 AA 00 AA 00 00 00 00 FF 00"),  # heartbeat
            _reply(77, 0, status=0xFF),           # error status 0xFF
            _reply(0, 0, status=0xFF),            # error status 0xFF with 0% (must reject, not asleep)
            _reply(77, 0, status=0xFE),           # unsupported status 0xFE
            _reply(77, 0, status=0x01),           # non-zero status
            _reply(77, 0, report_id=0x05),        # wrong report ID
            _reply(77, 0, msg_type=0x72),         # wrong message type (not 0x20)
            _reply(77, 0, cmd=0x9A),              # wrong command echo
            _reply(101, 0),                       # level > 100
            _reply(255, 0),                       # level 255
            _reply(77, 2),                        # unknown charging enum
            _reply(77, 255),                      # invalid charging enum
        ]
        for frame in bad_frames:
            with self.subTest(prefix=frame[:10].hex(" "), length=len(frame)):
                self.assertEqual(family_runner.parse(read.reply, frame).kind, "rejected")

        dev_bad = _FakeOutputDevice(bad_frames)
        prov_bad = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 100.0)
        with patch.object(families_provider.hid, "device", return_value=dev_bad), \
             patch.object(families_provider.hidlist, "enumerate",
                          side_effect=lambda vid=0: inv if vid == 0x046A else []):
            self.assertEqual(prov_bad.poll(), [])
        self.assertEqual(dev_bad.writes, [EXPECTED_REQUEST])


if __name__ == "__main__":
    unittest.main()

"""Offline sweep verification tests for HUAWEI Mouse CD28S NearLink receiver (12D1:10DB)."""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import _hidstub  # noqa: E402, F401
from battery_hid import report_descriptor_proof  # noqa: E402
import families  # noqa: E402
from families import runner as family_runner  # noqa: E402
from families.spec import Report  # noqa: E402
import hid_guard  # noqa: E402
import known_ids  # noqa: E402
from providers import families as families_provider  # noqa: E402
import server  # noqa: E402

PHYS_CD28S = r"pnp:usb\vid_12d1&pid_10db\5&cd28s-rx"
EXPECTED_REQUEST = bytes.fromhex("05 20 00 1A 06").ljust(64, b"\x00")


def _pad64(hex_prefix: str) -> bytes:
    raw = bytes.fromhex(hex_prefix)
    assert len(raw) <= 64
    return raw.ljust(64, b"\x00")


def _reply(
    level: int,
    state: int = 0x00,
    *,
    rid: int = 0x05,
    sum_lo: int = 0x20,
    sum_hi: int = 0x00,
    cmd: int = 0x1A,
    sub: int = 0x06,
    err: int = 0x00,
) -> bytes:
    frame = bytearray(64)
    frame[0] = rid
    frame[1] = sum_lo
    frame[2] = sum_hi
    frame[3] = cmd
    frame[4] = sub
    frame[7] = err
    frame[8] = level
    frame[9] = state
    return bytes(frame)


def _target_row(**overrides) -> dict:
    row = {
        "vendor_id": 0x12D1,
        "product_id": 0x10DB,
        "product_string": "HUAWEI Mouse CD28S",
        "manufacturer_string": "HUAWEI",
        "release_number": 0x0152,
        "interface_number": 1,
        "usage_page": 0xFFB3,
        "usage": 0x0001,
        "path": rb"\\?\hid#vid_12d1&pid_10db&mi_01&col05#cd28s",
        "physical_id": PHYS_CD28S,
        "input_report_length": 64,
        "output_report_length": 64,
        "input_report_sizes": {"5": 64},
        "output_report_sizes": {"5": 64},
    }
    row.update(overrides)
    return row


def _cd28s_full_inventory(**target_overrides) -> list[dict]:
    """9-collection USB layout observed in MyFinder #1980 for 12D1:10DB."""
    common = {
        "vendor_id": 0x12D1,
        "product_id": 0x10DB,
        "product_string": "HUAWEI Mouse CD28S",
        "manufacturer_string": "HUAWEI",
        "release_number": 0x0152,
        "physical_id": PHYS_CD28S,
    }
    return [
        dict(common, interface_number=0, usage_page=0x0001, usage=0x0002,
             path=rb"\\?\hid#vid_12d1&pid_10db&mi_00#cd28s", input_report_length=8),
        dict(common, interface_number=1, usage_page=0x0001, usage=0x0006,
             path=rb"\\?\hid#vid_12d1&pid_10db&mi_01&col01#cd28s",
             input_report_length=9, output_report_length=2),
        dict(common, interface_number=1, usage_page=0xFFB1, usage=0x0001,
             path=rb"\\?\hid#vid_12d1&pid_10db&mi_01&col02#cd28s",
             input_report_length=0, output_report_length=13),
        dict(common, interface_number=1, usage_page=0xFFB2, usage=0x0001,
             path=rb"\\?\hid#vid_12d1&pid_10db&mi_01&col03#cd28s",
             input_report_length=64, output_report_length=64),
        dict(common, interface_number=1, usage_page=0xFFB0, usage=0x0001,
             path=rb"\\?\hid#vid_12d1&pid_10db&mi_01&col04#cd28s",
             input_report_length=64, output_report_length=64),
        _target_row(**target_overrides),
        dict(common, interface_number=1, usage_page=0xFFB4, usage=0x0001,
             path=rb"\\?\hid#vid_12d1&pid_10db&mi_01&col06#cd28s",
             input_report_length=64, output_report_length=64),
        dict(common, interface_number=1, usage_page=0x000C, usage=0x0001,
             path=rb"\\?\hid#vid_12d1&pid_10db&mi_01&col07#cd28s",
             input_report_length=3),
        dict(common, interface_number=1, usage_page=0x0001, usage=0x0080,
             path=rb"\\?\hid#vid_12d1&pid_10db&mi_01&col08#cd28s",
             input_report_length=2),
    ]


class _FakeOutputDevice:
    def __init__(self, replies=(), *, fail_write: bool = False):
        self._replies = [bytes(r) for r in replies]
        self.fail_write = fail_write
        self.opened: list[bytes] = []
        self.writes: list[bytes] = []
        self.reads: list[tuple[int, int]] = []
        self.closed = 0

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        if self.fail_write:
            raise OSError("device disconnected")
        frame = bytes(data)
        self.writes.append(frame)
        return len(frame)

    def read(self, length, timeout_ms=0):
        self.reads.append((length, timeout_ms))
        return self._replies.pop(0) if self._replies else b""

    def send_feature_report(self, _data):
        raise AssertionError("huawei_cd28s must not write feature reports")

    def get_feature_report(self, _report_id, _length):
        raise AssertionError("huawei_cd28s must not query feature reports")

    def close(self):
        self.closed += 1


def _poll(rows: list[dict], dev: _FakeOutputDevice):
    prov = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 100.0)
    with patch.object(families_provider.hid, "device", return_value=dev), \
         patch.object(
             families_provider.hidlist,
             "enumerate",
             side_effect=lambda vid=0: [r for r in rows if r["vendor_id"] == vid],
         ):
        return prov.poll(), prov


class SweepNew12D1Tests(unittest.TestCase):
    def test_collection_selection_descriptor_proof_and_registry(self):
        loaded = families.builtin_families()
        fam = loaded["huawei_cd28s"]
        self.assertEqual(fam.level, "C")
        self.assertEqual(fam.kind, "mouse")
        self.assertFalse(fam.probe)
        self.assertEqual(fam.interface, 1)
        self.assertEqual(fam.collections, ((0xFFB3, 0x0001),))
        self.assertEqual(fam.input_report, Report(0x05, 64))
        self.assertEqual(fam.output_report, Report(0x05, 64))
        self.assertIsNone(fam.feature_report)
        self.assertEqual(len(fam.reads), 1)
        self.assertEqual(fam.reads[0].transport, "output")

        padded_req = fam.reads[0].request.ljust(64, b"\x00")
        self.assertEqual(padded_req, EXPECTED_REQUEST)
        self.assertEqual(int.from_bytes(padded_req[1:3], "little"), sum(padded_req[3:64]))

        # Topology & server hooks.
        self.assertIn(0x12D1, server.PROVIDER_VIDS["families"])
        self.assertTrue(families.wants_caps(0x12D1, 0x10DB, 0xFFB3, 0x0001))
        for page, usage in (
            (0xFFB0, 0x0001),
            (0xFFB1, 0x0001),
            (0xFFB2, 0x0001),
            (0xFFB4, 0x0001),
            (0x0001, 0x0002),
            (0x0001, 0x0006),
            (0x000C, 0x0001),
            (0x0001, 0x0080),
        ):
            self.assertFalse(families.wants_caps(0x12D1, 0x10DB, page, usage))
        self.assertEqual(
            families.listed_fallback_directions(0x12D1, 0x10DB, 0xFFB3, 0x0001),
            ("input", "output"),
        )

        # Simulated MI_01 raw USB Report Descriptor matching #1980's FFB3:0001 single_id_caps_maximum
        # layout (Input 0x05 63B array + Output 0x05 1B data + 62B constant padding).
        raw_desc = bytes.fromhex(
            "06 B3 FF 09 01 A1 01 85 05 "
            "09 01 15 00 26 FF 00 75 08 95 3F 81 00 "
            "09 01 15 00 26 FF 00 75 08 95 01 91 02 "
            "75 08 95 3E 91 03 C0"
        )
        parsed, reason = report_descriptor_proof(raw_desc, target=(0xFFB3, 0x0001))
        self.assertIsNone(reason)
        self.assertEqual(
            parsed,
            {(0xFFB3, 0x0001): {"input": {"5": 64}, "output": {"5": 64}, "feature": {}}},
        )

        # known_ids indexes 12D1:10DB under families as mouse.
        idx = {(d["provider"], d["vendorId"], d["productId"]): d for d in known_ids.build_index()["devices"]}
        self.assertIn(("families", 0x12D1, 0x10DB), idx)
        self.assertEqual(idx[("families", 0x12D1, 0x10DB)]["kind"], "mouse")

        # Selects solely MI_01 Col05 FFB3:0001 from the 9-collection inventory.
        chosen, notes = families.select(_cd28s_full_inventory())
        self.assertEqual(len(chosen), 1, notes)
        self.assertEqual(chosen[0][0].id, "huawei_cd28s")
        self.assertEqual(chosen[0][1].product_id, 0x10DB)
        self.assertEqual(chosen[0][2]["path"], rb"\\?\hid#vid_12d1&pid_10db&mi_01&col05#cd28s")

    def test_mismatched_identity_collection_or_proof_sends_nothing(self):
        inv_full = _cd28s_full_inventory()
        col05 = next(r for r in inv_full if r["usage_page"] == 0xFFB3)
        no_ffb3 = [r for r in inv_full if r["usage_page"] != 0xFFB3]
        defects = [
            no_ffb3,
            [dict(col05, vendor_id=0x12D2)],
            [dict(col05, product_id=0x10DA)],
            [dict(col05, interface_number=0)],
            [dict(col05, interface_number=2)],
            [dict(col05, interface_number=-1)],
            [dict(col05, usage_page=0xFFB0, usage=0x0001)],
            [dict(col05, usage_page=0xFFB2, usage=0x0001)],
            [dict(col05, usage_page=0xFFB3, usage=0x0002)],
            [dict(col05, input_report_length=63, input_report_sizes={"5": 63})],
            [dict(col05, output_report_length=65, output_report_sizes={"5": 65})],
            [dict(col05, input_report_sizes=None)],
            [dict(col05, output_report_sizes=None)],
            [dict(col05, input_report_sizes={"4": 64})],
            [dict(col05, output_report_sizes={"4": 64})],
            [dict(col05, input_report_sizes={"0": 64})],
            [dict(col05, output_report_sizes={"0": 64})],
            [dict(col05, path=b"")],
            [dict(col05, physical_id="")],
            [dict(col05, physical_id="collection:unknown")],
            [col05, _target_row(path=rb"\\?\hid#vid_12d1&pid_10db&mi_01&col05b#cd28s")],
        ]
        for bad_inv in defects:
            with self.subTest(bad_inv=bad_inv):
                dev = _FakeOutputDevice([_reply(40, 0x00)])
                statuses, _ = _poll(bad_inv, dev)
                self.assertEqual(statuses, [])
                self.assertEqual((dev.opened, dev.writes, dev.reads), ([], [], []))

    def test_valid_reply_battery_charging_and_transient_skip(self):
        policy = hid_guard.policy_for("families", allowed_paths=(rb"\\?\hid#vid_12d1&pid_10db&mi_01&col05#cd28s",))
        self.assertTrue(policy.allow_write)

        # Upstream battery-hub#319 owner noisy frames + echo must be skipped before reading valid 40% reply.
        no_data_aa = _pad64("05 00 00 AA 00 00 00 00 FF 00")
        unrelated_07 = _pad64("05 20 00 07 0F 00 00 00 10 01")
        unrelated_03 = _pad64("05 20 00 03 1B 00 00 00 AA 55")
        reply_40_disch = _pad64("05 20 00 1A 06 00 00 00 28 00")
        reply_100_full = _pad64("05 22 00 1A 06 00 00 00 64 02")

        dev_skip = _FakeOutputDevice([
            EXPECTED_REQUEST,
            no_data_aa,
            unrelated_07,
            unrelated_03,
            reply_40_disch,
        ])
        statuses, _ = _poll(_cd28s_full_inventory(), dev_skip)
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual(
            (st.name, st.kind, st.level, st.charging, st.charging_known, st.verification_level, st.source, st.model_source),
            ("华为星跃鼠标 GT 竞技版（CD28S）", "mouse", 40, False, True, "C", "families", "family:huawei_cd28s"),
        )
        self.assertEqual(dev_skip.opened, [rb"\\?\hid#vid_12d1&pid_10db&mi_01&col05#cd28s"])
        self.assertEqual(dev_skip.writes, [EXPECTED_REQUEST])
        self.assertEqual(dev_skip.closed, 1)

        # Boundary levels and charging states (0=discharging, 1=charging/on power, 2=full on power).
        cases = [
            (_reply(1, 0x00), 1, False),
            (_reply(40, 0x00), 40, False),
            (_reply(75, 0x01), 75, True),
            (reply_100_full, 100, True),
        ]
        for frame, exp_level, exp_charging in cases:
            with self.subTest(exp_level=exp_level, exp_charging=exp_charging):
                dev = _FakeOutputDevice([frame])
                out, _ = _poll(_cd28s_full_inventory(), dev)
                self.assertEqual(len(out), 1)
                self.assertEqual((out[0].level, out[0].charging, out[0].charging_known), (exp_level, exp_charging, True))
                self.assertEqual(dev.writes, [EXPECTED_REQUEST])

        # Offline/asleep reply (byte[8] == 0, non-echo) yields no card and records asleep diagnostic.
        dev_asleep = _FakeOutputDevice([_reply(0, 0x00, sub=0x00)])
        out_asleep, prov_asleep = _poll(_cd28s_full_inventory(), dev_asleep)
        self.assertEqual(out_asleep, [])
        self.assertEqual(dev_asleep.writes, [EXPECTED_REQUEST])
        self.assertTrue(any("asleep" in d for d in prov_asleep.diagnostics()))

    def test_bad_frames_error_bytes_and_io_anomaly_rejected(self):
        fam = families.builtin_families()["huawei_cd28s"]
        read_spec = fam.reads[0]

        bad_frames = [
            _reply(40, 0x00, rid=0x04),                         # wrong report ID
            _reply(40, 0x00, cmd=0xAA),                         # no-data code at byte 3
            _reply(40, 0x00, cmd=0x07),                         # unrelated cmd
            _reply(40, 0x00, err=0xFF),                         # error code 0xFF at byte 7
            _reply(40, 0x00, err=0xFE),                         # error code 0xFE at byte 7
            _reply(101, 0x00),                                  # percent > 100
            _reply(0xFF, 0x00),                                 # invalid percent 0xFF
            _reply(40, 0x03),                                   # unknown state byte 0x03
            _reply(40, 0xFF),                                   # unknown state byte 0xFF
            _reply(40, 0x00)[:10],                              # truncated frame (< 64B)
            _reply(40, 0x00)[:63],                              # 63B frame
            _reply(40, 0x00) + b"\x00",                         # 65B frame
            None,
        ]
        for bad in bad_frames:
            with self.subTest(bad=bad[:10].hex() if isinstance(bad, (bytes, bytearray)) else bad):
                outcome = family_runner.parse(read_spec.reply, bad)
                self.assertEqual(outcome.kind, "rejected")

        # Poll rejects error frame 0xFF / 0xFE and returns no status.
        for err_code in (0xFF, 0xFE):
            dev_err = _FakeOutputDevice([_reply(40, 0x00, err=err_code)])
            statuses_err, _ = _poll(_cd28s_full_inventory(), dev_err)
            self.assertEqual(statuses_err, [])
            self.assertEqual(dev_err.writes, [EXPECTED_REQUEST])

        # Write failure yields anomaly without returning a status.
        dev_fail = _FakeOutputDevice([], fail_write=True)
        statuses_fail, prov_fail = _poll(_cd28s_full_inventory(), dev_fail)
        self.assertEqual(statuses_fail, [])
        self.assertTrue(any("anomaly" in d for d in prov_fail.diagnostics()))


if __name__ == "__main__":
    unittest.main()

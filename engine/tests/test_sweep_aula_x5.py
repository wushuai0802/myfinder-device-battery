"""Offline sweep verification tests for AULA Kunlun L5 / L5 Ultra (38A6:2F1A) in aula_x5."""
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

EXPECTED_GATE_REQUEST = bytes.fromhex("0B D0").ljust(64, b"\x00")
EXPECTED_BATT_REQUEST = bytes.fromhex("0B 81").ljust(64, b"\x00")
PHYS_L5 = r"pnp:usb\vid_38a6&pid_2f1a\kunlun-l5-rx1"


def _pad64(hex_prefix: str) -> bytes:
    return bytes.fromhex(hex_prefix).ljust(64, b"\x00")


def _gate_reply(link: int, *, status: int = 0x00, rid: int = 0x0A, cmd: int = 0xD0) -> bytes:
    frame = bytearray(64)
    frame[0] = rid
    frame[1] = cmd
    frame[2] = 0x02
    frame[3] = status
    frame[4] = link
    return bytes(frame)


def _batt_reply(
    percent: int,
    *,
    charging: int = 0x00,
    status: int = 0x00,
    rid: int = 0x0A,
    cmd: int = 0x81,
    full: int = 0x00,
) -> bytes:
    # Matches documented 0A 81 <len> 00 ... [17]=charging [18]=percent [19]=full layout.
    frame = bytearray(64)
    frame[0] = rid
    frame[1] = cmd
    frame[2] = 0x2F
    frame[3] = status
    frame[17] = charging
    frame[18] = percent
    frame[19] = full
    return bytes(frame)


def _l5_target_row(**overrides) -> dict:
    row = {
        "vendor_id": 0x38A6,
        "product_id": 0x2F1A,
        "product_string": "AULA Receiver",
        "manufacturer_string": "INF",
        "interface_number": 2,
        "usage_page": 0xFFA8,
        "usage": 0x0002,
        "path": rb"\\?\hid#vid_38a6&pid_2f1a&mi_02&col03#l5",
        "physical_id": PHYS_L5,
        "input_report_length": 64,
        "output_report_length": 64,
        "input_report_sizes": {"10": 64},
        "output_report_sizes": {"11": 64},
    }
    row.update(overrides)
    return row


def _l5_full_inventory(**target_overrides) -> list[dict]:
    """9-collection layout observed in #2287 and #2957 for 38A6:2F1A."""
    common = {
        "vendor_id": 0x38A6,
        "product_id": 0x2F1A,
        "product_string": "AULA Receiver",
        "manufacturer_string": "INF",
        "physical_id": PHYS_L5,
    }
    return [
        dict(common, interface_number=0, usage_page=0x0001, usage=0x0002,
             path=rb"\\?\hid#vid_38a6&pid_2f1a&mi_00#l5",
             input_report_length=8, output_report_length=0),
        dict(common, interface_number=1, usage_page=0x0001, usage=0x0006,
             path=rb"\\?\hid#vid_38a6&pid_2f1a&mi_01&col01#l5",
             input_report_length=9, output_report_length=2),
        dict(common, interface_number=1, usage_page=0x0001, usage=0x0006,
             path=rb"\\?\hid#vid_38a6&pid_2f1a&mi_01&col02#l5",
             input_report_length=16, output_report_length=0),
        dict(common, interface_number=1, usage_page=0x000C, usage=0x0001,
             path=rb"\\?\hid#vid_38a6&pid_2f1a&mi_01&col03#l5",
             input_report_length=3, output_report_length=0),
        dict(common, interface_number=1, usage_page=0x0001, usage=0x0080,
             path=rb"\\?\hid#vid_38a6&pid_2f1a&mi_01&col04#l5",
             input_report_length=2, output_report_length=0),
        dict(common, interface_number=2, usage_page=0xFF80, usage=0x0001,
             path=rb"\\?\hid#vid_38a6&pid_2f1a&mi_02&col01#l5",
             input_report_length=64, output_report_length=64),
        dict(common, interface_number=2, usage_page=0xFF02, usage=0x0001,
             path=rb"\\?\hid#vid_38a6&pid_2f1a&mi_02&col02#l5",
             input_report_length=64, output_report_length=64),
        _l5_target_row(**target_overrides),
        dict(common, interface_number=3, usage_page=0xFF70, usage=0x0071,
             path=rb"\\?\hid#vid_38a6&pid_2f1a&mi_03#l5",
             input_report_length=33, output_report_length=33),
    ]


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
        raise AssertionError("aula_x5 must not write feature reports")

    def get_feature_report(self, _report_id, _length):
        raise AssertionError("aula_x5 must not query feature reports")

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


class SweepAulaX5Tests(unittest.TestCase):
    def test_spec_topology_hooks_and_identity_gating(self):
        loaded = families.builtin_families()
        fam = loaded["aula_x5"]
        self.assertEqual(fam.level, "C")
        self.assertEqual(fam.kind, "mouse")
        self.assertTrue(fam.probe)
        self.assertEqual(fam.collections, ((0xFFA8, 0x0002),))
        self.assertEqual(fam.input_report, Report(0x0A, 64))
        self.assertEqual(fam.output_report, Report(0x0B, 64))
        self.assertIsNone(fam.feature_report)
        self.assertEqual(len(fam.reads), 1)
        self.assertEqual(fam.reads[0].gate.request, b"\x0B\xD0")
        self.assertEqual(fam.reads[0].request, b"\x0B\x81")

        # Product string gating for 38A6:2F1A (exact trimmed case-insensitive match).
        matched = fam.device_for(0x38A6, 0x2F1A, "AULA Receiver")
        self.assertIsNotNone(matched)
        self.assertEqual(matched.name, "狼蛛昆仑 L5 / L5 Ultra")
        self.assertIsNotNone(fam.device_for(0x38A6, 0x2F1A, "  aula receiver  "))
        self.assertIsNone(fam.device_for(0x38A6, 0x2F1A, "Other Receiver"))
        self.assertIsNone(fam.device_for(0x38A6, 0x2F1A, ""))
        self.assertIsNone(fam.device_for(0x38A6, 0x2F1A, None))
        # Bootloader PID 38A6:2F1B must never match (even when probing is enabled).
        self.assertIsNone(fam.device_for(0x38A6, 0x2F1B, "AULA Receiver"))
        self.assertIsNone(fam.device_for(0x38A6, 0x2F1B, "AULA Receiver", probe=True))

        # Topology capability hooks ask only for FFA8:0002 input/output proof.
        self.assertTrue(families.wants_caps(0x38A6, 0x2F1A, 0xFFA8, 0x0002))
        for page, usage in (
            (0xFF80, 0x0001),
            (0xFF02, 0x0001),
            (0xFF70, 0x0071),
            (0x0001, 0x0002),
            (0x0001, 0x0006),
            (0x000C, 0x0001),
            (0x0001, 0x0080),
        ):
            self.assertFalse(families.wants_caps(0x38A6, 0x2F1A, page, usage))
        self.assertEqual(
            families.listed_fallback_directions(0x38A6, 0x2F1A, 0xFFA8, 0x0002),
            ("input", "output"),
        )

        # Static index includes 38A6:2F1A as mouse under families.
        idx = known_ids.build_index()
        self.assertNotIn("families", idx["unparsed"])
        rows = {(d["provider"], d["vendorId"], d["productId"]): d for d in idx["devices"]}
        self.assertIn(("families", 0x38A6, 0x2F1A), rows)
        self.assertEqual(rows[("families", 0x38A6, 0x2F1A)]["kind"], "mouse")
        self.assertEqual(rows[("families", 0x38A6, 0x2F1A)]["name"], "狼蛛昆仑 L5 / L5 Ultra")

        # Selects solely MI_02 col03 FFA8:0002 from the 9-collection Windows layout.
        inv = _l5_full_inventory()
        chosen, notes = families.select(inv)
        self.assertEqual(len(chosen), 1, notes)
        self.assertEqual(chosen[0][0].id, "aula_x5")
        self.assertEqual(chosen[0][1].product_id, 0x2F1A)
        self.assertEqual(chosen[0][2]["path"], rb"\\?\hid#vid_38a6&pid_2f1a&mi_02&col03#l5")

    def test_mismatched_identity_collection_or_proof_sends_nothing(self):
        base = _l5_target_row()
        defects = [
            dict(base, vendor_id=0x38A7),
            dict(base, product_id=0x2F1B),
            dict(base, product_string="Other Receiver"),
            dict(base, product_string=""),
            dict(base, product_string=None),
            dict(base, usage_page=0xFF80, usage=0x0001),
            dict(base, usage_page=0xFF02, usage=0x0001),
            dict(base, usage_page=0xFF70, usage=0x0071),
            dict(base, usage_page=0xFFA8, usage=0x0001),
            dict(base, input_report_length=63),
            dict(base, output_report_length=65),
            dict(base, input_report_sizes=None),
            dict(base, output_report_sizes=None),
            dict(base, input_report_sizes={"11": 64}),
            dict(base, output_report_sizes={"10": 64}),
            dict(base, input_report_sizes={"10": 63}),
            dict(base, output_report_sizes={"11": 63}),
            dict(base, physical_id=""),
            dict(base, physical_id="collection:unknown"),
            dict(base, path=b""),
        ]
        bad_inventories = [[d] for d in defects] + [
            [base, _l5_target_row(path=rb"\\?\hid#vid_38a6&pid_2f1a&mi_02&col04#l5")],
            [row for row in _l5_full_inventory() if row["usage_page"] != 0xFFA8],
        ]
        for inv in bad_inventories:
            with self.subTest(inv=inv):
                dev = _FakeOutputDevice([_gate_reply(0x01), _batt_reply(71)])
                statuses, _ = _poll(inv, dev)
                self.assertEqual(statuses, [])
                self.assertEqual((dev.opened, dev.writes, dev.reads), ([], [], []))

    def test_exact_frames_decode_battery_charging_and_offline_gate(self):
        policy = hid_guard.policy_for("families", allowed_paths=(rb"\\?\hid#vid_38a6&pid_2f1a&mi_02&col03#l5",))
        self.assertTrue(policy.allow_write)

        # Upstream captured payload layout (71%, discharging -> charging=False, charging_known=False).
        captured_71 = _pad64("0A 81 2F 00 05 FD 91 A2 AD F8 50 43 01 00 02 00 00 00 47 00 01")
        dev_disch = _FakeOutputDevice([
            EXPECTED_GATE_REQUEST,   # echoed gate write must be skipped
            _gate_reply(0x01),
            EXPECTED_BATT_REQUEST,   # echoed battery write must be skipped
            captured_71,
        ])
        statuses, _ = _poll(_l5_full_inventory(), dev_disch)
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual(
            (st.name, st.kind, st.level, st.charging, st.charging_known, st.verification_level, st.source, st.model_source),
            ("狼蛛昆仑 L5 / L5 Ultra", "mouse", 71, False, False, "C", "families", "family:aula_x5"),
        )
        self.assertEqual(dev_disch.opened, [rb"\\?\hid#vid_38a6&pid_2f1a&mi_02&col03#l5"])
        self.assertEqual(dev_disch.writes, [EXPECTED_GATE_REQUEST, EXPECTED_BATT_REQUEST])
        self.assertEqual(dev_disch.closed, 1)

        # Charging bit = 1 -> charging=True, charging_known=True; test boundary percentages 1% and 100%.
        for level, chg_byte, exp_chg, exp_known in (
            (1, 0x00, False, False),
            (100, 0x01, True, True),
            (92, 0x01, True, True),
        ):
            with self.subTest(level=level, chg_byte=chg_byte):
                dev_chg = _FakeOutputDevice([_gate_reply(0x01), _batt_reply(level, charging=chg_byte)])
                out, _ = _poll(_l5_full_inventory(), dev_chg)
                self.assertEqual(len(out), 1)
                self.assertEqual((out[0].level, out[0].charging, out[0].charging_known), (level, exp_chg, exp_known))
                self.assertEqual(dev_chg.writes, [EXPECTED_GATE_REQUEST, EXPECTED_BATT_REQUEST])

        # Offline gate (0A D0 .. 00 00) stops immediately without sending 0B 81.
        dev_off = _FakeOutputDevice([_gate_reply(0x00)])
        statuses_off, prov_off = _poll(_l5_full_inventory(), dev_off)
        self.assertEqual(statuses_off, [])
        self.assertEqual(dev_off.writes, [EXPECTED_GATE_REQUEST])
        self.assertTrue(any("asleep" in d for d in prov_off.diagnostics()))

        # Unanswered gate stops cleanly without sending 0B 81.
        dev_silent = _FakeOutputDevice([])
        statuses_silent, prov_silent = _poll(_l5_full_inventory(), dev_silent)
        self.assertEqual(statuses_silent, [])
        self.assertEqual(dev_silent.writes, [EXPECTED_GATE_REQUEST])
        self.assertTrue(any("gate unanswered" in d for d in prov_silent.diagnostics()))

    def test_rejects_malformed_or_corrupt_gate_and_battery_frames(self):
        fam = families.builtin_families()["aula_x5"]
        read_spec = fam.reads[0]

        # Malformed/unexpected gate replies must not be accepted and must never proceed to 0B 81.
        bad_gates = [
            _gate_reply(0x01, rid=0x09),        # wrong report ID
            _gate_reply(0x01, cmd=0x81),        # wrong command
            _gate_reply(0x01, status=0x01),     # non-zero status at byte[3]
            _gate_reply(0x02),                  # invalid link state at byte[4]
            bytes([0x0A, 0xD0, 0x00, 0x00]),    # short gate frame (<5 bytes)
        ]
        for bad_gate in bad_gates:
            with self.subTest(bad_gate=bad_gate[:8].hex()):
                self.assertIsNone(family_runner.parse_gate(read_spec.gate, bad_gate))
                dev = _FakeOutputDevice([bad_gate, _batt_reply(80)])
                statuses, _ = _poll(_l5_full_inventory(), dev)
                self.assertEqual(statuses, [])
                self.assertEqual(dev.writes, [EXPECTED_GATE_REQUEST])

        # Malformed/out-of-range battery replies must all be rejected.
        bad_replies = [
            _batt_reply(70, rid=0x0B),                      # wrong report ID
            _batt_reply(70, cmd=0x82),                      # wrong command
            _batt_reply(70, status=0x01),                   # non-zero error status at byte[3]
            _batt_reply(70, charging=0x02),                 # unknown charging flag
            _batt_reply(70, charging=0xFF),                 # unknown charging flag
            _batt_reply(0, charging=0x00),                  # 0% rejected
            _batt_reply(101, charging=0x00),                # >100% rejected
            _batt_reply(255, charging=0x01),                # 0xFF rejected
            _batt_reply(70)[:18],                           # too short (missing byte[18])
            None,
        ]
        for bad in bad_replies:
            with self.subTest(bad=bad[:8].hex() if isinstance(bad, (bytes, bytearray)) else bad):
                outcome = family_runner.parse(read_spec.reply, bad)
                self.assertEqual(outcome.kind, "rejected")

        # Full runner reject path during poll when reply is corrupt.
        dev_bad = _FakeOutputDevice([_gate_reply(0x01), _batt_reply(70, status=0x01)])
        statuses_bad, _ = _poll(_l5_full_inventory(), dev_bad)
        self.assertEqual(statuses_bad, [])
        self.assertEqual(dev_bad.writes, [EXPECTED_GATE_REQUEST, EXPECTED_BATT_REQUEST])


if __name__ == "__main__":
    unittest.main()

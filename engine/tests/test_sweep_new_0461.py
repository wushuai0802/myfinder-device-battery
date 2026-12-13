"""Offline sweep verification tests for Alienware AW610M (0461:4EC0 / 0461:4E9D)."""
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

EXPECTED_REQUEST = bytes.fromhex("00 C0 0A 00").ljust(65, b"\x00")
PHYS_RX = r"pnp:usb\vid_0461&pid_4ec0\aw610m-rx1"
PHYS_USB = r"pnp:usb\vid_0461&pid_4e9d\aw610m-usb1"


def _pad64(hex_prefix: str) -> bytes:
    return bytes.fromhex(hex_prefix).ljust(64, b"\x00")


def _aw610m_reply(
    level: int,
    *,
    charging: int = 0x00,
    hdr: tuple[int, int, int] = (0xC0, 0x0A, 0x04),
    jitter: int = 0xF1,
    length: int = 64,
) -> bytes:
    # Unnumbered 65B input report after hidapi strips leading 0x00:
    # C0 0A 04 00 01 46 <charging> 00 <jitter> 02 <percent>
    frame = bytearray(max(length, 11))
    frame[0], frame[1], frame[2] = hdr
    frame[3] = 0x00
    frame[4] = 0x01
    frame[5] = 0x46
    frame[6] = charging
    frame[7] = 0x00
    frame[8] = jitter
    frame[9] = 0x02
    frame[10] = level
    return bytes(frame[:length])


def _mi02_target_row(pid: int = 0x4EC0, *, feature_len: int = 0, **overrides) -> dict:
    phys = PHYS_RX if pid == 0x4EC0 else PHYS_USB
    row = {
        "vendor_id": 0x0461,
        "product_id": pid,
        "product_string": "Alienware 610M",
        "manufacturer_string": "DELL",
        "interface_number": 2,
        "usage_page": 0xFF00,
        "usage": 0x0001,
        "path": rf"\\?\hid#vid_0461&pid_{pid:04x}&mi_02#aw610m".encode(),
        "physical_id": phys,
        "input_report_length": 65,
        "output_report_length": 65,
        "feature_report_length": feature_len,
        "input_report_sizes": {"0": 65},
        "output_report_sizes": {"0": 65},
    }
    if feature_len:
        row["feature_report_sizes"] = {"0": feature_len}
    row.update(overrides)
    return row


def _rx_full_inventory(*, feature_len: int = 0, **target_overrides) -> list[dict]:
    """Composite layout from #2737 (feature=0) and #2271 (feature=65) for 0461:4EC0."""
    common = {
        "vendor_id": 0x0461,
        "product_id": 0x4EC0,
        "product_string": "Alienware 610M",
        "manufacturer_string": "DELL",
        "physical_id": PHYS_RX,
    }
    return [
        dict(common, interface_number=0, usage_page=0x0001, usage=0x0002,
             path=rb"\\?\hid#vid_0461&pid_4ec0&mi_00#aw610m",
             input_report_length=12, output_report_length=0, feature_report_length=0),
        dict(common, interface_number=1, usage_page=0x0001, usage=0x0006,
             path=rb"\\?\hid#vid_0461&pid_4ec0&mi_01&col01#aw610m",
             input_report_length=9, output_report_length=0, feature_report_length=0),
        dict(common, interface_number=1, usage_page=0x000C, usage=0x0001,
             path=rb"\\?\hid#vid_0461&pid_4ec0&mi_01&col02#aw610m",
             input_report_length=3, output_report_length=0, feature_report_length=0),
        _mi02_target_row(0x4EC0, feature_len=feature_len, **target_overrides),
    ]


def _wired_full_inventory(**target_overrides) -> list[dict]:
    """Composite layout from #2271 supplement for wired 0461:4E9D."""
    common = {
        "vendor_id": 0x0461,
        "product_id": 0x4E9D,
        "product_string": "Alienware 610M",
        "manufacturer_string": "DELL",
        "physical_id": PHYS_USB,
    }
    return [
        dict(common, interface_number=0, usage_page=0x0001, usage=0x0002,
             path=rb"\\?\hid#vid_0461&pid_4e9d&mi_00#aw610m",
             input_report_length=12, output_report_length=0, feature_report_length=0),
        dict(common, interface_number=1, usage_page=0x0001, usage=0x0006,
             path=rb"\\?\hid#vid_0461&pid_4e9d&mi_01#aw610m",
             input_report_length=9, output_report_length=0, feature_report_length=0),
        dict(common, interface_number=3, usage_page=0x000C, usage=0x0001,
             path=rb"\\?\hid#vid_0461&pid_4e9d&mi_03#aw610m",
             input_report_length=3, output_report_length=0, feature_report_length=0),
        _mi02_target_row(0x4E9D, feature_len=0, **target_overrides),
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
        raise AssertionError("alienware_aw610m must not write feature reports")

    def get_feature_report(self, _report_id, _length):
        raise AssertionError("alienware_aw610m must not query feature reports")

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


class SweepNew0461Tests(unittest.TestCase):
    def test_spec_topology_hooks_and_collection_selection(self):
        loaded = families.builtin_families()
        self.assertIn("alienware_aw610m", loaded)
        fam = loaded["alienware_aw610m"]
        self.assertEqual(fam.level, "C")
        self.assertEqual(fam.kind, "mouse")
        self.assertFalse(fam.probe)
        self.assertEqual(fam.vendor_ids, (0x0461,))
        self.assertEqual(fam.interface, 2)
        self.assertEqual(fam.collections, ((0xFF00, 0x0001),))
        self.assertEqual(fam.input_report, Report(0x00, 65))
        self.assertEqual(fam.output_report, Report(0x00, 65))
        self.assertIsNone(fam.feature_report)
        self.assertEqual(len(fam.reads), 1)
        self.assertEqual(fam.reads[0].transport, "output")
        self.assertEqual(fam.reads[0].request, b"\x00\xC0\x0A\x00")
        self.assertEqual(fam.reads[0].timeout_ms, 800)

        for pid in (0x4EC0, 0x4E9D):
            self.assertTrue(families.wants_caps(0x0461, pid, 0xFF00, 0x0001))
            self.assertEqual(
                families.listed_fallback_directions(0x0461, pid, 0xFF00, 0x0001),
                ("input", "output"),
            )
            for page, usage in ((0x0001, 0x0002), (0x0001, 0x0006), (0x000C, 0x0001), (0xFF01, 0x0001)):
                self.assertFalse(families.wants_caps(0x0461, pid, page, usage))
        self.assertFalse(families.wants_caps(0x0461, 0x4EC1, 0xFF00, 0x0001))

        idx = known_ids.build_index()
        self.assertNotIn("families", idx["unparsed"])
        rows = {(d["provider"], d["vendorId"], d["productId"]): d for d in idx["devices"]}
        self.assertEqual(rows[("families", 0x0461, 0x4EC0)]["kind"], "mouse")
        self.assertEqual(rows[("families", 0x0461, 0x4E9D)]["kind"], "mouse")

        # Both 2.4G firmware feature variants (len=[65,65,0] in #2737 and [65,65,65] in #2271)
        # as well as wired 0461:4E9D select solely MI_02 FF00:0001.
        for inv, exp_pid, exp_path in (
            (_rx_full_inventory(feature_len=0), 0x4EC0, rb"\\?\hid#vid_0461&pid_4ec0&mi_02#aw610m"),
            (_rx_full_inventory(feature_len=65), 0x4EC0, rb"\\?\hid#vid_0461&pid_4ec0&mi_02#aw610m"),
            (_wired_full_inventory(), 0x4E9D, rb"\\?\hid#vid_0461&pid_4e9d&mi_02#aw610m"),
        ):
            with self.subTest(exp_pid=hex(exp_pid), path=exp_path):
                chosen, notes = families.select(inv)
                self.assertEqual(len(chosen), 1, notes)
                self.assertEqual(chosen[0][0].id, "alienware_aw610m")
                self.assertEqual(chosen[0][1].product_id, exp_pid)
                self.assertEqual(chosen[0][2]["path"], exp_path)

    def test_mismatched_identity_collection_or_proof_sends_nothing(self):
        base = _mi02_target_row(0x4EC0)
        defects = [
            dict(base, vendor_id=0x0462),
            dict(base, product_id=0x4EC1),
            dict(base, interface_number=0),
            dict(base, interface_number=1),
            dict(base, interface_number=-1),
            dict(base, usage_page=0xFF01, usage=0x0001),
            dict(base, usage_page=0xFF00, usage=0x0002),
            dict(base, usage_page=0x0001, usage=0x0002),
            dict(base, input_report_length=64),
            dict(base, output_report_length=64),
            dict(base, input_report_sizes=None),
            dict(base, output_report_sizes=None),
            dict(base, input_report_sizes={"1": 65}),
            dict(base, output_report_sizes={"1": 65}),
            dict(base, input_report_sizes={"0": 65, "1": 65}),
            dict(base, output_report_sizes={"0": 65, "1": 65}),
            dict(base, input_report_sizes={"0": 64}),
            dict(base, output_report_sizes={"0": 64}),
            dict(base, physical_id=""),
            dict(base, physical_id="collection:unknown"),
            dict(base, path=b""),
        ]
        bad_inventories = [[d] for d in defects] + [
            [base, _mi02_target_row(0x4EC0, path=rb"\\?\hid#vid_0461&pid_4ec0&mi_02#dup")],
            [r for r in _rx_full_inventory() if r["usage_page"] != 0xFF00],
            [r for r in _wired_full_inventory() if r["usage_page"] != 0xFF00],
        ]
        for inv in bad_inventories:
            with self.subTest(inv=inv):
                dev = _FakeOutputDevice([_aw610m_reply(66, charging=0)])
                statuses, _ = _poll(inv, dev)
                self.assertEqual(statuses, [])
                self.assertEqual((dev.opened, dev.writes, dev.reads), ([], [], []))

    def test_decodes_captured_replies_and_ignores_echo_and_nak(self):
        policy = hid_guard.policy_for("families", allowed_paths=(rb"\\?\hid#vid_0461&pid_4ec0&mi_02#aw610m",))
        self.assertTrue(policy.allow_write)

        # Captured replies from #1069 (with 0x00 report ID stripped by hidapi):
        # 66% discharging (0x42=66, byte[6]=0) after echoed query and C0 0A 03 NAK.
        captured_66_discharging = _pad64("C0 0A 04 00 01 46 00 00 F1 02 42")
        short_nak = _pad64("C0 0A 03 00 01 FA 03")
        dev_rx = _FakeOutputDevice([
            EXPECTED_REQUEST[1:],
            short_nak,
            captured_66_discharging,
        ])
        statuses, _ = _poll(_rx_full_inventory(), dev_rx)
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual(
            (st.name, st.kind, st.level, st.charging, st.charging_known, st.verification_level, st.source, st.model_source),
            ("Alienware AW610M (2.4G)", "mouse", 66, False, True, "C", "families", "family:alienware_aw610m"),
        )
        self.assertEqual(dev_rx.opened, [rb"\\?\hid#vid_0461&pid_4ec0&mi_02#aw610m"])
        self.assertEqual(dev_rx.writes, [EXPECTED_REQUEST])
        self.assertEqual(len(dev_rx.writes[0]), 65)
        self.assertEqual(dev_rx.reads, [(64, 800), (64, 800), (64, 800)])
        self.assertEqual(dev_rx.closed, 1)

        # 67% charging (0x43=67, byte[6]=1) on wired 0461:4E9D, plus 1% / 100% boundaries.
        captured_67_charging = _pad64("C0 0A 04 00 01 46 01 00 E2 02 43")
        for inv, exp_name, frame, exp_level, exp_chg in (
            (_wired_full_inventory(), "Alienware AW610M (USB)", captured_67_charging, 67, True),
            (_rx_full_inventory(), "Alienware AW610M (2.4G)", _aw610m_reply(1, charging=0), 1, False),
            (_rx_full_inventory(), "Alienware AW610M (2.4G)", _aw610m_reply(100, charging=1), 100, True),
        ):
            with self.subTest(exp_name=exp_name, exp_level=exp_level, exp_chg=exp_chg):
                dev = _FakeOutputDevice([frame])
                out, _ = _poll(inv, dev)
                self.assertEqual(len(out), 1)
                self.assertEqual(
                    (out[0].name, out[0].level, out[0].charging, out[0].charging_known, out[0].verification_level),
                    (exp_name, exp_level, exp_chg, True, "C"),
                )
                self.assertEqual(dev.writes, [EXPECTED_REQUEST])
                self.assertEqual(dev.closed, 1)

    def test_rejects_bad_frames_nak_only_and_invalid_values(self):
        fam = families.builtin_families()["alienware_aw610m"]
        reply_spec = fam.reads[0].reply

        bad_frames = [
            _pad64("C0 0A 03 00 01 FA 03"),                         # C0 0A 03 NAK
            _pad64("40 03 03 00 EC AC"),                            # legacy API_V7 status
            _aw610m_reply(66, hdr=(0xC1, 0x0A, 0x04)),              # wrong byte[0]
            _aw610m_reply(66, hdr=(0xC0, 0x0B, 0x04)),              # wrong byte[1]
            _aw610m_reply(66, hdr=(0xC0, 0x0A, 0x05)),              # wrong byte[2]
            _aw610m_reply(66, charging=0x02),                       # invalid charging flag (>1)
            _aw610m_reply(66, charging=0xFF),                       # invalid charging flag
            _aw610m_reply(0, charging=0x00),                        # 0% out of range
            _aw610m_reply(101, charging=0x00),                      # >100% out of range
            _aw610m_reply(255, charging=0x01),                      # 0xFF out of range
            _aw610m_reply(66, length=63),                           # wrong payload length (<64)
            bytes([0x00]) + _aw610m_reply(66),                      # unstripped 65B frame
            bytes.fromhex("C0 0A 04 00 01 46 00 00 F1 02 42"),      # truncated frame
            None,
        ]
        for bad in bad_frames:
            with self.subTest(bad=bad[:8].hex() if isinstance(bad, (bytes, bytearray)) else bad):
                outcome = family_runner.parse(reply_spec, bad)
                self.assertEqual(outcome.kind, "rejected")

        # Poll receiving only NAK / bad frames must yield no status and close handle cleanly.
        for frame in (_pad64("C0 0A 03 00 01 FA 03"), _aw610m_reply(66, charging=0x02), _aw610m_reply(101)):
            with self.subTest(poll_bad=frame[:8].hex()):
                dev = _FakeOutputDevice([frame])
                statuses, _ = _poll(_rx_full_inventory(), dev)
                self.assertEqual(statuses, [])
                self.assertEqual(dev.writes, [EXPECTED_REQUEST])
                self.assertEqual(dev.closed, 1)


if __name__ == "__main__":
    unittest.main()

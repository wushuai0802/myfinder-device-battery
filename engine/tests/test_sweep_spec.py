"""Offline sweep verification tests for Holtek/MOSART 1A81:1202 (iKBC W200/W210) reader."""
from __future__ import annotations

from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
ENGINE = ROOT / "engine"
TOOLS = ROOT / "tools"
for path in (ENGINE, TOOLS):
    if str(path) not in sys.path:
        sys.path.insert(0, str(path))

import _hidstub  # noqa: E402, F401
from battery_hid import report_descriptor_proof  # noqa: E402
import check_code_hygiene  # noqa: E402
import hid_guard  # noqa: E402
import known_ids  # noqa: E402
from providers import ikbc_1a81 as IK  # noqa: E402
import server  # noqa: E402

PHYS = r"pnp:usb\vid_1a81&pid_1202\6&2a4b6c8d&0&4"


def _col06_target(**overrides) -> dict:
    row = {
        "vendor_id": 0x1A81,
        "product_id": 0x1202,
        "product_string": "wireless dongle",
        "manufacturer_string": "MOSART Semi.",
        "interface_number": 1,
        "usage_page": 0xFF02,
        "usage": 0x0002,
        "path": rb"\\?\hid#vid_1a81&pid_1202&mi_01&col06#7&12345&0&0005#{4d1e55b2-f16f-11cf-88cb-001111000030}",
        "physical_id": PHYS,
        "input_report_length": 0,
        "output_report_length": 0,
        "feature_report_length": 8,
        "feature_report_sizes": {"6": 8},
    }
    row.update(overrides)
    return row


def _dongle_inventory(**target_overrides) -> list[dict]:
    """Build real 7-collection #2253/#2554/#2657 HID layout for 1A81:1202."""
    common = {
        "vendor_id": 0x1A81,
        "product_id": 0x1202,
        "product_string": "wireless dongle",
        "manufacturer_string": "MOSART Semi.",
        "physical_id": PHYS,
    }
    return [
        dict(common, interface_number=0, usage_page=0x0001, usage=0x0006,
             path=rb"\\?\hid#vid_1a81&pid_1202&mi_00#7&12345&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}",
             input_report_length=9, output_report_length=2, feature_report_length=0),
        dict(common, interface_number=1, usage_page=0x0001, usage=0x0002,
             path=rb"\\?\hid#vid_1a81&pid_1202&mi_01&col01#7&12345&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}",
             input_report_length=7, output_report_length=0, feature_report_length=0),
        dict(common, interface_number=1, usage_page=0x000C, usage=0x0001,
             path=rb"\\?\hid#vid_1a81&pid_1202&mi_01&col02#7&12345&0&0001#{4d1e55b2-f16f-11cf-88cb-001111000030}",
             input_report_length=3, output_report_length=0, feature_report_length=0),
        dict(common, interface_number=1, usage_page=0x0001, usage=0x0080,
             path=rb"\\?\hid#vid_1a81&pid_1202&mi_01&col03#7&12345&0&0002#{4d1e55b2-f16f-11cf-88cb-001111000030}",
             input_report_length=2, output_report_length=0, feature_report_length=0),
        dict(common, interface_number=1, usage_page=0xFF01, usage=0x0000,
             path=rb"\\?\hid#vid_1a81&pid_1202&mi_01&col04#7&12345&0&0003#{4d1e55b2-f16f-11cf-88cb-001111000030}",
             input_report_length=8, output_report_length=0, feature_report_length=0),
        dict(common, interface_number=1, usage_page=0xF1F2, usage=0xF1F2,
             path=rb"\\?\hid#vid_1a81&pid_1202&mi_01&col05#7&12345&0&0004#{4d1e55b2-f16f-11cf-88cb-001111000030}",
             input_report_length=6, output_report_length=7, feature_report_length=0),
        _col06_target(**target_overrides),
    ]


class _FakeBus:
    def __init__(self, replies=(), *, fail_at: str = "", error_type=OSError):
        self.replies = list(replies)
        self.fail_at = fail_at
        self.error_type = error_type
        self.calls: list[str] = []
        self.opened: list[object] = []
        self.closed: list[object] = []
        self.feature_reads: list[tuple[object, int, int]] = []
        self.forbidden: list[str] = []

    def _maybe_fail(self, stage: str) -> None:
        if self.fail_at == stage:
            raise self.error_type("synthetic-private-hid-detail")

    def make_device(self):
        bus = self

        class _Dev:
            def __init__(self):
                self.path = None

            def open_path(self, path):
                bus.calls.append("open_path")
                bus._maybe_fail("open")
                self.path = path
                bus.opened.append(path)

            def get_feature_report(self, report_id, length):
                bus.calls.append("get_feature_report")
                bus.feature_reads.append((self.path, report_id, length))
                bus._maybe_fail("get")
                return bus.replies.pop(0) if bus.replies else []

            def write(self, _data):
                bus.forbidden.append("write")
                raise AssertionError("ikbc_1a81 must never call write()")

            def send_feature_report(self, _data):
                bus.forbidden.append("send_feature_report")
                raise AssertionError("ikbc_1a81 must never call send_feature_report()")

            def read(self, *_args, **_kwargs):
                bus.forbidden.append("read")
                raise AssertionError("ikbc_1a81 must never call read()")

            def close(self):
                bus.calls.append("close")
                bus.closed.append(self.path)
                bus._maybe_fail("close")

        return _Dev()


def _poll(rows: list[dict], bus: _FakeBus):
    prov = IK.Ikbc1a81Provider()
    fake_hid = SimpleNamespace(device=bus.make_device)
    with patch.object(IK.hidlist, "enumerate", return_value=rows), \
         patch.object(IK, "hid", fake_hid), \
         patch.object(hid_guard, "_resolve_hid_module", return_value=fake_hid):
        return prov.poll(), prov


class SweepSpec1A81Tests(unittest.TestCase):
    def test_collection_identity_gates_and_zero_reads_on_mismatch(self):
        # Raw descriptor for FF02:0002 with Report ID 0x06, 8 bytes (7-byte feature data + ID).
        raw_desc = bytes([
            0x06, 0x02, 0xFF,  # Usage Page (FF02)
            0x09, 0x02,        # Usage (0002)
            0xA1, 0x01,        # Collection (Application)
            0x85, 0x06,        # Report ID (6)
            0x09, 0x01,        # Usage (01)
            0x15, 0x00,        # Logical Minimum (0)
            0x26, 0xFF, 0x00,  # Logical Maximum (255)
            0x75, 0x08,        # Report Size (8)
            0x95, 0x07,        # Report Count (7)
            0xB1, 0x02,        # Feature (Data, Var, Abs)
            0xC0,              # End Collection
        ])
        parsed, reason = report_descriptor_proof(raw_desc, target=(0xFF02, 0x0002))
        self.assertIsNone(reason)
        self.assertEqual(parsed, {(0xFF02, 0x0002): {"input": {}, "output": {}, "feature": {"6": 8}}})

        # Valid 7-collection #2253/#2554/#2657 inventory picks only MI_01 col06.
        inv = _dongle_inventory()
        matched = [row for row in inv if IK.matches_collection(row) and IK.reports_proven(row)]
        self.assertEqual(len(matched), 1)
        self.assertEqual(matched[0]["path"], _col06_target()["path"])

        # Empty input/output size dicts are also accepted when lengths are 0.
        self.assertTrue(IK.reports_proven(_col06_target(input_report_sizes={}, output_report_sizes={})))

        # Unrelated/ambiguous/unproven inventories must send/open NOTHING.
        unrelated_hecate = [
            {
                "vendor_id": 0x35BB,
                "product_id": 0xA009,
                "product_string": "HECATE G2 Wireless 7.1",
                "interface_number": 3,
                "usage_page": 0xFF02,
                "usage": 0x0002,
                "path": rb"\\?\hid#vid_35bb&pid_a009&mi_03&col02#7&hecate",
                "physical_id": r"pnp:usb\vid_35bb&pid_a009\hecate1",
                "input_report_length": 64,
                "output_report_length": 64,
                "feature_report_length": 0,
            }
        ]
        bad_inventories = [
            ("wrong_vid_pid_hecate", unrelated_hecate),
            ("wrong_pid", _dongle_inventory(product_id=0x1203)),
            ("missing_col06", _dongle_inventory()[:-1]),
            ("duplicate_ff02", _dongle_inventory() + [_col06_target(interface_number=2, path=rb"\\?\hid#vid_1a81&pid_1202&mi_02&col06#7&dup")]),
            ("wrong_interface_mi00", _dongle_inventory(interface_number=0, path=rb"\\?\hid#vid_1a81&pid_1202&mi_00&col06#7&12345")),
            ("wrong_interface_mi02", _dongle_inventory(interface_number=2, path=rb"\\?\hid#vid_1a81&pid_1202&mi_02&col06#7&12345")),
            ("nonzero_input_len", _dongle_inventory(input_report_length=8)),
            ("nonzero_output_len", _dongle_inventory(output_report_length=8)),
            ("nonempty_input_sizes", _dongle_inventory(input_report_sizes={"6": 8})),
            ("nonempty_output_sizes", _dongle_inventory(output_report_sizes={"6": 8})),
            ("missing_feature_sizes", [row if row.get("usage_page") != 0xFF02 else {k: v for k, v in row.items() if k != "feature_report_sizes"} for row in _dongle_inventory()]),
            ("wrong_feature_len_7", _dongle_inventory(feature_report_length=7, feature_report_sizes={"6": 7})),
            ("wrong_feature_len_9", _dongle_inventory(feature_report_length=9, feature_report_sizes={"6": 9})),
            ("wrong_feature_id_0", _dongle_inventory(feature_report_sizes={"0": 8})),
            ("wrong_feature_id_5", _dongle_inventory(feature_report_sizes={"5": 8})),
            ("multi_feature_reports", _dongle_inventory(feature_report_sizes={"6": 8, "7": 8})),
            ("collection_physical_id", _dongle_inventory(physical_id="collection:ff02")),
            ("missing_physical_id", _dongle_inventory(physical_id="")),
            ("spoofed_parent_vid", _dongle_inventory(physical_id=r"pnp:usb\vid_35bb&pid_a009\1")),
            ("empty_path", _dongle_inventory(path=b"")),
            ("nul_path", _dongle_inventory(path=rb"\\?\hid#vid_1a81&pid_1202&mi_01\bad" + b"\x00")),
            ("path_mi02_mismatch", _dongle_inventory(path=rb"\\?\hid#vid_1a81&pid_1202&mi_02&col06#7&12345")),
            ("unhashable_product_id", [_col06_target(product_id=[0x1202])]),
            ("float_vendor_id", [_col06_target(vendor_id=float(0x1A81))]),
            ("none_inventory", None),
        ]
        for label, bad_inv in bad_inventories:
            with self.subTest(case=label):
                bus = _FakeBus([[0, 0, 0, 0, 0, 0, 0, 70]])
                statuses, _prov = _poll(bad_inv, bus)
                self.assertEqual(statuses, [])
                self.assertEqual(bus.calls, [])
                self.assertEqual(bus.feature_reads, [])
                self.assertEqual(bus.forbidden, [])

    def test_valid_replies_clamp_101_to_127_and_emit_readonly_status(self):
        # Upstream W210 cases + 101..127 clamping + Report ID 0x06 prefix tolerance.
        cases = [
            (bytes([0, 0, 0, 0, 0, 0, 0, 1]), 1),
            (bytes([0, 0, 0, 0, 0, 0, 0, 70]), 70),
            (bytes([0, 0, 0, 0, 0, 0, 0, 100]), 100),
            (bytes([0, 0, 0, 0, 0, 0, 0, 101]), 100),
            (bytes([0, 0, 0, 0, 0, 0, 0, 102]), 100),
            (bytes([0, 0, 0, 0, 0, 0, 0, 127]), 100),
            (bytes([6, 0, 0, 0, 0, 0, 0, 70]), 70),
            (bytes([6, 0, 0, 0, 0, 0, 0, 105]), 100),
        ]
        for raw, expected in cases:
            for container in (bytes, bytearray, list, tuple):
                with self.subTest(raw=raw.hex(), container=container.__name__):
                    self.assertEqual(IK.parse_reply(container(raw)), expected)

        inv = _dongle_inventory()
        bus = _FakeBus([bytes([0, 0, 0, 0, 0, 0, 0, 102])])
        statuses, prov = _poll(inv, bus)
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual(st.name, "iKBC W200 / W210 无线键盘")
        self.assertEqual(st.level, 100)
        self.assertEqual(st.kind, "keyboard")
        self.assertEqual(st.source, "ikbc_1a81")
        self.assertFalse(st.charging)
        self.assertFalse(st.charging_known)
        self.assertFalse(st.connection_known)
        self.assertTrue(st.online)
        self.assertEqual(st.verification_level, "C")
        self.assertTrue(st.unconfirmed)
        self.assertEqual(prov.diagnostics(), [])
        self.assertEqual(bus.calls, ["open_path", "get_feature_report", "close"])
        self.assertEqual(bus.feature_reads, [(_col06_target()["path"], 0x06, 8)])
        self.assertEqual(bus.opened, bus.closed)
        self.assertEqual(bus.forbidden, [])

        norm = server.normalise(st, None, server.utcnow())
        self.assertEqual(norm["percent"], 100)
        self.assertEqual(norm["kind"], "keyboard")
        self.assertIsNone(norm["charging"])
        self.assertFalse(norm["chargingKnown"])
        self.assertEqual(norm["connectionState"], "unconfirmed")
        self.assertIsNone(norm["connectionCheckedAtUtc"])
        self.assertTrue(norm["unconfirmed"])

    def test_rejects_bad_frames_and_handles_io_errors_safely(self):
        bad_frames = [
            None,
            [],
            b"",
            "00 00 00 00 00 00 00 46",
            bytes([0, 0, 0, 0, 0, 0, 0, 0]),       # 0 = no level
            bytes([0, 0, 0, 0, 0, 0, 0, 128]),     # >127 = garbage
            bytes([0, 0, 0, 0, 0, 0, 0, 255]),     # 0xFF = garbage
            bytes([6, 0, 0, 0, 0, 0, 0, 0]),       # ID 0x06 with 0 level
            bytes([6, 0, 0, 0, 0, 0, 0, 128]),     # ID 0x06 with >127
            bytes([5, 0, 0, 0, 0, 0, 0, 70]),      # wrong report ID byte[0]
            bytes([0, 1, 0, 0, 0, 0, 0, 70]),      # non-zero byte[1]
            bytes([6, 0, 0, 0, 0, 0, 1, 70]),      # non-zero byte[6]
            bytes([0, 0, 0, 0, 0, 0, 70]),         # 7 bytes (too short)
            bytes([0, 0, 0, 0, 0, 0, 0, 70, 0]),   # 9 bytes (too long)
            [0, 0, 0, 0, 0, 0, 0, True],           # bool element
            [0, 0, 0, 0, 0, 0, 0, 256],            # out-of-byte element
        ]
        for bad in bad_frames:
            with self.subTest(bad=repr(bad)):
                self.assertIsNone(IK.parse_reply(bad))

        inv = _dongle_inventory()
        # Bad frame in poll returns [] and closes handle cleanly.
        bus_bad = _FakeBus([[0, 0, 0, 0, 0, 0, 0, 128]])
        statuses, prov = _poll(inv, bus_bad)
        self.assertEqual(statuses, [])
        self.assertEqual(bus_bad.calls, ["open_path", "get_feature_report", "close"])
        self.assertEqual(prov.diagnostics(), ["no valid battery reply; no new reading"])

        # Open failure & get failure never leak raw error detail and always clean up.
        for fail_at, expected_diag in (
            ("open", "HID open failed; nothing sent"),
            ("get", "battery I/O failed"),
        ):
            with self.subTest(fail_at=fail_at):
                bus_err = _FakeBus([[0, 0, 0, 0, 0, 0, 0, 70]], fail_at=fail_at)
                statuses, prov = _poll(inv, bus_err)
                self.assertEqual(statuses, [])
                self.assertEqual(prov.diagnostics(), [expected_diag])
                self.assertNotIn("synthetic-private-hid-detail", " ".join(prov.diagnostics()))
                self.assertEqual(bus_err.opened, bus_err.closed)

        # Close failure after valid reply must not discard the valid reading.
        bus_close_err = _FakeBus([[0, 0, 0, 0, 0, 0, 0, 70]], fail_at="close")
        statuses, prov = _poll(inv, bus_close_err)
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 70)
        self.assertEqual(prov.diagnostics(), ["HID handle close failed"])

        # Enumeration failure returns [] cleanly.
        prov_enum = IK.Ikbc1a81Provider()
        with patch.object(IK.hidlist, "enumerate", side_effect=OSError("enum-secret-path")):
            self.assertEqual(prov_enum.poll(), [])
        self.assertEqual(prov_enum.diagnostics(), ["enumeration failed; nothing sent"])

        # open_device() failure is isolated per receiver and never leaks raw error detail.
        inv_two = _dongle_inventory() + [
            _col06_target(
                physical_id=r"pnp:usb\vid_1a81&pid_1202\6&second_unit&0&5",
                path=rb"\\?\hid#vid_1a81&pid_1202&mi_01&col06#7&second&0&0005#{4d1e55b2-f16f-11cf-88cb-001111000030}",
            )
        ]
        bus_second = _FakeBus([[0, 0, 0, 0, 0, 0, 0, 77]])
        open_calls = []

        def _open_first_fails(name, allowed_paths=None):
            open_calls.append(allowed_paths)
            if len(open_calls) == 1:
                raise hid_guard.HidWriteBlockedError("secret-open-device-failure")
            policy = hid_guard.policy_for(name, allowed_paths=allowed_paths)
            return hid_guard.GuardedHidDevice(bus_second.make_device(), policy)

        prov_iso = IK.Ikbc1a81Provider()
        with patch.object(IK.hidlist, "enumerate", return_value=inv_two), \
             patch.object(IK.hid_guard, "open_device", side_effect=_open_first_fails):
            statuses_iso = prov_iso.poll()
        self.assertEqual(len(statuses_iso), 1)
        self.assertEqual(statuses_iso[0].level, 77)
        self.assertEqual(prov_iso.diagnostics(), ["HID open failed; nothing sent"])
        self.assertNotIn("secret-open-device-failure", " ".join(prov_iso.diagnostics()))

    def test_readonly_hid_guard_static_source_and_ast_hygiene(self):
        # Proposed PASSIVE_READ_ONLY_PROVIDERS policy allows open_path + get_feature_report
        # and hard-blocks any write() or send_feature_report().
        target_path = _col06_target()["path"]
        bus = _FakeBus([[0, 0, 0, 0, 0, 0, 0, 88]])
        raw_dev = bus.make_device()
        policy = hid_guard.policy_for("ikbc_1a81", allowed_paths=(target_path,))
        self.assertTrue(policy.read_only)
        guarded = hid_guard.GuardedHidDevice(raw_dev, policy)
        guarded.open_path(target_path)
        self.assertEqual(guarded.get_feature_report(0x06, 8), [0, 0, 0, 0, 0, 0, 0, 88])
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            guarded.write(b"\x06\x00\x00\x00\x00\x00\x00\x00")
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            guarded.send_feature_report(b"\x06\x00\x00\x00\x00\x00\x00\x00")
        guarded.close()

        # StaticSource compatibility for known_ids.py.
        src = known_ids.StaticSource(ENGINE / "providers" / "ikbc_1a81.py")
        self.assertEqual(src.get("VID"), 0x1A81)
        rows = [(src.literal(k), src.name(v)) for k, v in src.table("PIDS")]
        self.assertEqual(rows, [(0x1202, "iKBC W200 / W210 无线键盘")])

        # AST zero-write hygiene check (treating ikbc_1a81 as passive read-only).
        provider_path = ENGINE / "providers" / "ikbc_1a81.py"
        errors: list[str] = []
        raw_calls = check_code_hygiene.check_provider_ast_guards(
            provider_path.read_text(encoding="utf-8"),
            Path("engine/providers/ikbc_1a81.py"),
            "ikbc_1a81",
            errors,
        )
        self.assertEqual(errors, [])
        self.assertEqual(raw_calls, 0)


if __name__ == "__main__":
    unittest.main()

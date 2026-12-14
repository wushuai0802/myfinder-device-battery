"""Offline regression tests for Sony INZONE Mouse-A (054C:0FAE wired / 054C:0FAF 2.4G dongle)."""
from __future__ import annotations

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
import hid_guard  # noqa: E402
import known_ids  # noqa: E402
from providers import sony_gamepad, sony_inzone, sony_inzone_mouse as SIM  # noqa: E402
import server  # noqa: E402


def _pad64(hex_prefix: str) -> bytes:
    raw = bytes.fromhex(hex_prefix)
    assert len(raw) <= 64
    return raw + bytes(64 - len(raw))


def _pad65(hex_prefix: str) -> bytes:
    raw = bytes.fromhex(hex_prefix)
    assert len(raw) <= 65
    return raw + bytes(65 - len(raw))


REQ_RF_65 = _pad65("00 A0 03 00 00")
REQ_BAT_65 = _pad65("00 A0 04 00 00")
REQ_CHG_65 = _pad65("00 A0 09 00 00")


def _reply_64(index: int, value: int, *, cmd: int = 0xA0, pkt: int = 0x00, dlen: int = 0x01) -> bytes:
    return _pad64(f"{cmd:02X} {index:02X} {pkt:02X} {dlen:02X} {value:02X}")


def _reply_65(index: int, value: int, *, rid: int = 0x00, cmd: int = 0xA0, pkt: int = 0x00, dlen: int = 0x01) -> bytes:
    return _pad65(f"{rid:02X} {cmd:02X} {index:02X} {pkt:02X} {dlen:02X} {value:02X}")


def _mouse_a_inventory(
    pid: int = 0x0FAE,
    *,
    vid: int = 0x054C,
    physical: str | None = None,
    proof: str = "valid",
    vendor_iface: int = 2,
    vendor_collection: tuple[int, int] | None = None,
    duplicate_vendor: bool = False,
    include_vendor: bool = True,
) -> list[dict]:
    """Synthetic Issue #2240 multi-collection HID inventory for 054C:0FAE / 054C:0FAF."""
    phys = physical if physical is not None else rf"pnp:usb\vid_{vid:04x}&pid_{pid:04x}\6&inzone_mouse&0&1"
    expected_col = (0xFF00, 0x0001) if pid == 0x0FAE else (0xFF90, 0xFF00)
    upage, usage = vendor_collection if vendor_collection is not None else expected_col
    base = {
        "vendor_id": vid,
        "product_id": pid,
        "product_string": "INZONE Mouse-A",
        "manufacturer_string": "Sony Corporation",
        "physical_id": phys,
    }
    rows = [
        dict(
            base,
            interface_number=0,
            usage_page=0x0001,
            usage=0x0002,
            path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_00#7&0000".encode(),
            input_report_length=8,
            output_report_length=0,
        ),
        dict(
            base,
            interface_number=1,
            usage_page=0x0001,
            usage=0x0006,
            path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_01&col01#7&0001".encode(),
            input_report_length=9,
            output_report_length=2,
        ),
        dict(
            base,
            interface_number=1,
            usage_page=0x000C,
            usage=0x0001,
            path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_01&col02#7&0002".encode(),
            input_report_length=3,
            output_report_length=0,
        ),
    ]
    if not include_vendor:
        return rows
    vendor = dict(
        base,
        interface_number=vendor_iface,
        usage_page=upage,
        usage=usage,
        path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_{vendor_iface:02x}#7&0003".encode(),
        input_report_length=65,
        output_report_length=65,
        input_report_sizes={"0": 65},
        output_report_sizes={"0": 65},
    )
    if proof == "missing_sizes":
        vendor.pop("input_report_sizes")
        vendor.pop("output_report_sizes")
    elif proof == "wrong_in_len":
        vendor["input_report_length"] = 64
        vendor["input_report_sizes"] = {"0": 64}
    elif proof == "wrong_out_len":
        vendor["output_report_length"] = 64
        vendor["output_report_sizes"] = {"0": 64}
    elif proof == "wrong_in_id":
        vendor["input_report_sizes"] = {"1": 65}
    elif proof == "mixed_out_ids":
        vendor["output_report_sizes"] = {"0": 65, "1": 65}
    elif proof == "missing_path":
        vendor["path"] = b""
    elif proof == "nul_path":
        vendor["path"] = b"bad\x00path"
    rows.append(vendor)
    if duplicate_vendor:
        rows.append(dict(vendor, path=vendor["path"] + b"_dup"))
    return rows


class _FakeMouseHid:
    def __init__(
        self,
        replies_by_index=None,
        *,
        stale_frames=(),
        short_write_index: int | None = None,
        raise_io: bool = False,
    ):
        self._replies_by_index = {k: list(v) for k, v in (replies_by_index or {}).items()}
        self._stale = list(stale_frames)
        self.short_write_index = short_write_index
        self.raise_io = raise_io
        self.opened: list[bytes] = []
        self.writes: list[bytes] = []
        self.closed = 0
        self.now = 0.0
        self._written = False
        self._last_index: int | None = None

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        frame = bytes(data)
        self.writes.append(frame)
        if self.raise_io:
            raise OSError("HID write failed")
        idx = frame[2] if len(frame) >= 3 else None
        if self.short_write_index is not None and idx == self.short_write_index:
            return len(frame) - 1
        self._written = True
        self._last_index = idx
        return len(frame)

    def read(self, length, timeout_ms=0):
        assert length == 65
        assert timeout_ms >= 1
        if not self._written:
            return self._stale.pop(0)[:length] if self._stale else b""
        queue = self._replies_by_index.get(self._last_index, [])
        if queue:
            item = queue.pop(0)
            if isinstance(item, Exception):
                raise item
            self.now += 0.01
            return item[:length]
        self.now += timeout_ms / 1000.0
        return b""

    def send_feature_report(self, _data):
        raise AssertionError("Sony INZONE Mouse-A must never send Feature reports")

    def get_feature_report(self, _rid, _length):
        raise AssertionError("Sony INZONE Mouse-A must never read Feature reports")

    def close(self):
        self.closed += 1


def _guard_open_factory(devices_by_path):
    open_calls = []

    def _open(name, allowed_paths=None):
        open_calls.append((name, allowed_paths))
        target = allowed_paths[0]
        dev = devices_by_path[target]
        return hid_guard.GuardedHidDevice(
            dev,
            hid_guard.WritePolicy(
                provider=name,
                read_only=False,
                allow_write=True,
                allow_feature=False,
                allowed_paths=hid_guard._resolve_allowed_paths(allowed_paths)[0],
            ),
        )

    return open_calls, _open


class SweepNew054CTests(unittest.TestCase):
    def test_collection_identity_selection_and_zero_writes_on_mismatch(self):
        # Raw USB HID descriptor proof for unnumbered 65B Report 0x00 (64B payload + ID 0).
        for upage, usage in ((0xFF00, 0x0001), (0xFF90, 0xFF00)):
            desc = bytes([
                0x06, upage & 0xFF, (upage >> 8) & 0xFF,
                0x09 if usage <= 0xFF else 0x0A,
                usage & 0xFF,
            ] + ([] if usage <= 0xFF else [(usage >> 8) & 0xFF]) + [
                0xA1, 0x01,
                0x15, 0x00, 0x26, 0xFF, 0x00, 0x75, 0x08, 0x95, 0x40,
                0x09, 0x01, 0x81, 0x02,
                0x09, 0x01, 0x91, 0x02,
                0xC0,
            ])
            parsed, reason = report_descriptor_proof(desc, target=(upage, usage))
            self.assertIsNone(reason)
            self.assertEqual(parsed, {(upage, usage): {"input": {"0": 65}, "output": {"0": 65}, "feature": {}}})

        for pid, expected_col in ((0x0FAE, (0xFF00, 0x0001)), (0x0FAF, (0xFF90, 0xFF00))):
            inv = _mouse_a_inventory(pid)
            matched = [r for r in inv if SIM.matches_collection(r)]
            self.assertEqual(len(matched), 1)
            self.assertEqual((matched[0]["usage_page"], matched[0]["usage"]), expected_col)
            self.assertEqual(matched[0]["interface_number"], 2)
            self.assertTrue(SIM.reports_proven(matched[0]))

            # Cross-isolation with existing Sony providers.
            for row in inv:
                self.assertFalse(sony_inzone.matches_collection(row))
                self.assertFalse(sony_gamepad.matches_collection(row))

        bad_cases = [
            ("wrong_vid", _mouse_a_inventory(0x0FAE, vid=0x391D)),
            ("bootloader_mouse_0fb1", _mouse_a_inventory(0x0FB1, vendor_collection=(0xFF00, 0x0001))),
            ("bootloader_dongle_0fb2", _mouse_a_inventory(0x0FB2, vendor_collection=(0xFF90, 0xFF00))),
            ("keyboard_0fb0", _mouse_a_inventory(0x0FB0, vendor_collection=(0xFF00, 0x0001))),
            ("headset_0ebf", _mouse_a_inventory(0x0EBF, vendor_collection=(0xFF04, 0x0001))),
            ("swapped_col_0fae_ff90", _mouse_a_inventory(0x0FAE, vendor_collection=(0xFF90, 0xFF00))),
            ("swapped_col_0faf_ff00", _mouse_a_inventory(0x0FAF, vendor_collection=(0xFF00, 0x0001))),
            ("wrong_usage_0fae", _mouse_a_inventory(0x0FAE, vendor_collection=(0xFF00, 0x0002))),
            ("wrong_usage_0faf", _mouse_a_inventory(0x0FAF, vendor_collection=(0xFF90, 0x0001))),
            ("wrong_interface_mi00", _mouse_a_inventory(0x0FAE, vendor_iface=0)),
            ("wrong_interface_minus1", _mouse_a_inventory(0x0FAF, vendor_iface=-1)),
            ("only_std_hid", _mouse_a_inventory(0x0FAE, include_vendor=False)),
            ("duplicate_vendor_col", _mouse_a_inventory(0x0FAF, duplicate_vendor=True)),
            ("unresolved_collection_parent", _mouse_a_inventory(0x0FAE, physical="collection:054c-0fae")),
            ("mismatched_parent_pid", _mouse_a_inventory(0x0FAF, physical=r"pnp:usb\vid_054c&pid_0fae\unit1")),
            ("missing_report_sizes", _mouse_a_inventory(0x0FAE, proof="missing_sizes")),
            ("wrong_input_length", _mouse_a_inventory(0x0FAE, proof="wrong_in_len")),
            ("wrong_output_length", _mouse_a_inventory(0x0FAF, proof="wrong_out_len")),
            ("wrong_input_report_id", _mouse_a_inventory(0x0FAE, proof="wrong_in_id")),
            ("mixed_output_report_ids", _mouse_a_inventory(0x0FAF, proof="mixed_out_ids")),
            ("missing_path", _mouse_a_inventory(0x0FAE, proof="missing_path")),
            ("nul_path", _mouse_a_inventory(0x0FAF, proof="nul_path")),
            ("bool_usage_true", _mouse_a_inventory(0x0FAE, vendor_collection=(0xFF00, True))),
            ("unhashable_product_id", [dict(_mouse_a_inventory(0x0FAE)[-1], product_id=[0x0FAE])]),
            ("float_vendor_id", [dict(_mouse_a_inventory(0x0FAE)[-1], vendor_id=float(0x054C))]),
            ("none_inventory", None),
        ]
        for label, bad_inv in bad_cases:
            with self.subTest(label=label):
                prov = SIM.SonyInzoneMouseProvider()
                with patch.object(SIM.hidlist, "enumerate", return_value=bad_inv), \
                     patch.object(SIM.hid_guard, "open_device") as mock_open:
                    self.assertEqual(prov.poll(), [])
                mock_open.assert_not_called()

    def test_request_bytes_reply_decoding_and_wired_dongle_end_to_end(self):
        self.assertEqual(SIM.make_request(0x03), REQ_RF_65)
        self.assertEqual(SIM.make_request(0x04), REQ_BAT_65)
        self.assertEqual(SIM.make_request(0x09), REQ_CHG_65)
        self.assertEqual(len(REQ_RF_65), 65)
        for bad_idx in (0x00, 0x01, 0x02, 0x05, 0x20, 0x62):
            with self.assertRaises(ValueError):
                SIM.make_request(bad_idx)

        # Coarse 4-step battery mapping: 0=10%, 1=40%, 2=70%, 3=100% (both 64B and 65B forms).
        for raw_lvl, expected_pct in ((0, 10), (1, 40), (2, 70), (3, 100)):
            with self.subTest(raw_lvl=raw_lvl):
                self.assertEqual(SIM.parse_battery_level(_reply_64(0x04, raw_lvl)), expected_pct)
                self.assertEqual(SIM.parse_battery_level(_reply_65(0x04, raw_lvl)), expected_pct)

        # Charge status & wireless status in both 64B and 65B forms.
        self.assertIs(SIM.parse_charge_status(_reply_64(0x09, 0)), False)
        self.assertIs(SIM.parse_charge_status(_reply_65(0x09, 1)), True)
        self.assertIs(SIM.parse_wireless_status(_reply_64(0x03, 0xCC)), True)
        self.assertIs(SIM.parse_wireless_status(_reply_65(0x03, 0xDD)), False)

        # 1. Wired USB 054C:0FAE: drains stale frame, ignores unrelated NOTIFY, queries 0x04A0 & 0x09A0 only.
        wired_inv = _mouse_a_inventory(0x0FAE)
        wired_path = wired_inv[-1]["path"]
        fake_wired = _FakeMouseHid(
            stale_frames=[_reply_64(0x04, 0)],
            replies_by_index={
                0x04: [
                    _reply_64(0x03, 0x01, cmd=0x99),  # unsolicited notify skipped
                    _reply_64(0x04, 2),               # 70%
                ],
                0x09: [_reply_64(0x09, 1)],           # charging=True
            },
        )
        open_calls, fake_open = _guard_open_factory({wired_path: fake_wired})
        prov = SIM.SonyInzoneMouseProvider()
        with patch.object(SIM.hidlist, "enumerate", return_value=wired_inv), \
             patch.object(SIM, "time", SimpleNamespace(monotonic=lambda: fake_wired.now)), \
             patch.object(SIM.hid_guard, "open_device", side_effect=fake_open):
            statuses = prov.poll()

        self.assertEqual(open_calls, [("sony_inzone_mouse", (wired_path,))])
        self.assertEqual(fake_wired.opened, [wired_path])
        self.assertEqual(fake_wired.writes, [REQ_BAT_65, REQ_CHG_65])
        self.assertEqual(fake_wired.closed, 1)
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging, st.charging_known, st.online), ("Sony INZONE Mouse-A", 70, True, True, True))
        self.assertEqual((st.kind, st.source, st.verification_level, st.unconfirmed), ("mouse", "sony_inzone_mouse", "C", True))
        self.assertFalse(st.wake_on_input)
        self.assertTrue(bool(st.approx))

        norm = server.normalise(st, None, server.utcnow())
        self.assertEqual(norm["percent"], 70)
        self.assertIs(norm["charging"], True)
        self.assertIs(norm["chargingKnown"], True)
        self.assertTrue(norm["approximate"])
        self.assertTrue(norm["unconfirmed"])
        expected_catalog_level = catalog.verification_for("sony_inzone_mouse")[0]
        self.assertEqual(norm["verificationLevel"], expected_catalog_level)
        self.assertEqual(norm["transport"], "USB / 2.4G")

        # 2. 2.4G dongle 054C:0FAF online (0xCC): queries 0x03A0 -> 0x04A0 -> 0x09A0.
        dongle_inv = _mouse_a_inventory(0x0FAF)
        dongle_path = dongle_inv[-1]["path"]
        fake_dongle_on = _FakeMouseHid(
            replies_by_index={
                0x03: [_reply_64(0x03, 0xCC)],
                0x04: [_reply_64(0x04, 1)],  # 40%
                0x09: [_reply_64(0x09, 0)],  # not charging
            },
        )
        _, fake_open_on = _guard_open_factory({dongle_path: fake_dongle_on})
        with patch.object(SIM.hidlist, "enumerate", return_value=dongle_inv), \
             patch.object(SIM, "time", SimpleNamespace(monotonic=lambda: fake_dongle_on.now)), \
             patch.object(SIM.hid_guard, "open_device", side_effect=fake_open_on):
            [st_on] = SIM.SonyInzoneMouseProvider().poll()
        self.assertEqual(fake_dongle_on.writes, [REQ_RF_65, REQ_BAT_65, REQ_CHG_65])
        self.assertEqual((st_on.level, st_on.charging, st_on.charging_known, st_on.online, st_on.wake_on_input),
                         (40, False, True, True, True))

        # 3. 2.4G dongle 054C:0FAF offline (0xDD): sends ONLY 0x03A0, emits disconnected status.
        fake_dongle_off = _FakeMouseHid(replies_by_index={0x03: [_reply_64(0x03, 0xDD)]})
        _, fake_open_off = _guard_open_factory({dongle_path: fake_dongle_off})
        with patch.object(SIM.hidlist, "enumerate", return_value=dongle_inv), \
             patch.object(SIM, "time", SimpleNamespace(monotonic=lambda: fake_dongle_off.now)), \
             patch.object(SIM.hid_guard, "open_device", side_effect=fake_open_off):
            [st_off] = SIM.SonyInzoneMouseProvider().poll()
        self.assertEqual(fake_dongle_off.writes, [REQ_RF_65])
        self.assertFalse(st_off.online)
        self.assertIsNone(st_off.level)
        self.assertTrue(st_off.level_unavailable)
        self.assertTrue(st_off.connection_known)
        self.assertFalse(st_off.charging_known)
        self.assertTrue(st_off.wake_on_input)
        norm_off = server.normalise(st_off, norm, server.utcnow())
        self.assertFalse(norm_off["online"])
        self.assertEqual(norm_off["connectionState"], "disconnected")
        self.assertIsNone(norm_off["percent"])

        # 4. Graceful degradation if 0x09A0 charge query times out (battery still kept with charging_known=False).
        fake_no_chg = _FakeMouseHid(replies_by_index={0x04: [_reply_64(0x04, 3)]})
        _, fake_open_nc = _guard_open_factory({wired_path: fake_no_chg})
        with patch.object(SIM.hidlist, "enumerate", return_value=wired_inv), \
             patch.object(SIM, "time", SimpleNamespace(monotonic=lambda: fake_no_chg.now)), \
             patch.object(SIM.hid_guard, "open_device", side_effect=fake_open_nc):
            [st_nc] = SIM.SonyInzoneMouseProvider().poll()
        self.assertEqual((st_nc.level, st_nc.charging, st_nc.charging_known), (100, False, False))

        # 5. Dual-device #2240 scenario: wired 054C:0FAE online + dongle 054C:0FAF offline in same inventory.
        dual_inv = wired_inv + dongle_inv
        fake_wired2 = _FakeMouseHid(replies_by_index={0x04: [_reply_64(0x04, 2)], 0x09: [_reply_64(0x09, 1)]})
        fake_dongle2 = _FakeMouseHid(replies_by_index={0x03: [_reply_64(0x03, 0xDD)]})
        _, fake_open_dual = _guard_open_factory({wired_path: fake_wired2, dongle_path: fake_dongle2})
        with patch.object(SIM.hidlist, "enumerate", return_value=dual_inv), \
             patch.object(SIM, "time", SimpleNamespace(monotonic=lambda: 0.0)), \
             patch.object(SIM.hid_guard, "open_device", side_effect=fake_open_dual):
            dual_statuses = SIM.SonyInzoneMouseProvider().poll()
        self.assertEqual(len(dual_statuses), 2)
        self.assertEqual([(s.online, s.level, s.charging) for s in dual_statuses], [(True, 70, True), (False, None, False)])

        # 6. Full 65-byte Report 0x00 prefixed replies must not be truncated by dev.read().
        fake_dongle_65 = _FakeMouseHid(
            stale_frames=[_reply_65(0x04, 0)],
            replies_by_index={
                0x03: [_reply_65(0x03, 0xCC)],
                0x04: [_reply_65(0x04, 3)],  # 100%
                0x09: [_reply_65(0x09, 1)],  # charging=True
            },
        )
        _, fake_open_65 = _guard_open_factory({dongle_path: fake_dongle_65})
        with patch.object(SIM.hidlist, "enumerate", return_value=dongle_inv), \
             patch.object(SIM, "time", SimpleNamespace(monotonic=lambda: fake_dongle_65.now)), \
             patch.object(SIM.hid_guard, "open_device", side_effect=fake_open_65):
            [st_65] = SIM.SonyInzoneMouseProvider().poll()
        self.assertEqual((st_65.online, st_65.level, st_65.charging, st_65.charging_known), (True, 100, True, True))

    def test_rejects_bad_frames_echoes_and_io_errors(self):
        bad_battery_frames = [
            REQ_BAT_65,                                   # 65B echoed request (length=0)
            REQ_BAT_65[1:],                               # 64B echoed request (length=0)
            _reply_65(0x04, 2, rid=0x01),                 # wrong report ID on 65B
            _reply_64(0x04, 2, cmd=0x20),                 # SET echo instead of GET
            _reply_64(0x04, 2, cmd=0x99),                 # NOTIFY packet
            _reply_64(0x03, 2),                           # wrong command index
            _reply_64(0x09, 1),                           # charge reply instead of battery
            _reply_64(0x04, 2, dlen=0),                   # zero declared length
            _reply_64(0x04, 2, dlen=61),                  # declared length > 60B payload
            _reply_64(0x04, 4),                           # out-of-range battery level enum (0..3 only)
            _reply_64(0x04, 100),
            _reply_64(0x04, 0xFF),
            _reply_64(0x04, 2)[:-1],                      # 63B too short
            _reply_65(0x04, 2) + b"\x00",                 # 66B too long
            bytes(64),                                    # all zeros
            None,
            "A004000102",
            [0xA0, 0x04, 0x00, 0x01, 256] + [0] * 59,     # byte > 255
            [0xA0, 0x04, 0x00, 0x01, True] + [0] * 59,    # bool element
        ]
        for bad in bad_battery_frames:
            with self.subTest(bad=repr(bad)[:40]):
                self.assertIsNone(SIM.parse_battery_level(bad))

        for bad_rf in (REQ_RF_65, _reply_64(0x03, 0x00), _reply_64(0x03, 0x01), _reply_64(0x03, 0xFF), _reply_64(0x04, 0xCC)):
            self.assertIsNone(SIM.parse_wireless_status(bad_rf))

        for bad_chg in (REQ_CHG_65, _reply_64(0x09, 2), _reply_64(0x09, 0xFF), _reply_64(0x04, 1)):
            self.assertIsNone(SIM.parse_charge_status(bad_chg))

        # Short write, timeout/silence on 0x04A0 or 0x03A0, and I/O error must close handle and return [].
        wired_inv = _mouse_a_inventory(0x0FAE)
        wired_path = wired_inv[-1]["path"]
        dongle_inv = _mouse_a_inventory(0x0FAF)
        dongle_path = dongle_inv[-1]["path"]
        for inv, path, kwargs, expect_diag in (
            (wired_inv, wired_path, {"short_write_index": 0x04}, "short/failed"),
            (wired_inv, wired_path, {"replies_by_index": {0x04: [_reply_64(0x04, 4), bytes(64)]}}, "no valid battery reply"),
            (dongle_inv, dongle_path, {"replies_by_index": {0x03: [_reply_64(0x03, 0x01)]}}, "no valid wireless status reply"),
            (wired_inv, wired_path, {"raise_io": True}, "battery I/O failed"),
        ):
            with self.subTest(expect=expect_diag):
                fake = _FakeMouseHid(**kwargs)
                _, fake_open = _guard_open_factory({path: fake})
                prov = SIM.SonyInzoneMouseProvider()
                with patch.object(SIM.hidlist, "enumerate", return_value=inv), \
                     patch.object(SIM, "time", SimpleNamespace(monotonic=lambda: fake.now)), \
                     patch.object(SIM.hid_guard, "open_device", side_effect=fake_open):
                    self.assertEqual(prov.poll(), [])
                self.assertEqual(fake.closed, 1)
                self.assertTrue(any(expect_diag in d for d in prov.diagnostics()))

    def test_proposed_hid_guard_write_validator_contract(self):
        # Proposed hid_guard allowlist: only exact 65B 0x03A0 / 0x04A0 / 0x09A0 GET frames permitted; Feature forbidden.
        def validator(frame: bytes):
            if frame not in SIM.ALLOWED_REQUESTS:
                return "Sony INZONE Mouse-A non-readonly command forbidden (allowlist: 65B 0x03A0/0x04A0/0x09A0 GET)"
            return None

        pol = hid_guard.WritePolicy(
            provider="sony_inzone_mouse",
            allowed_paths=hid_guard.UNRESTRICTED_PATHS,
            read_only=False,
            allow_write=True,
            allow_feature=False,
            write_validator=validator,
            feature_validator=hid_guard._forbid_feature_write("Sony INZONE Mouse-A"),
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
        for req in (REQ_RF_65, REQ_BAT_65, REQ_CHG_65):
            self.assertEqual(guarded.write(req), 65)
        self.assertEqual(sink.writes, [REQ_RF_65, REQ_BAT_65, REQ_CHG_65])

        for bad_write in (
            _pad65("00 20 62 00 08 36 31 18 38 27 98 10 94"),  # RESET_TO_DEFAULT (0x6220)
            _pad65("00 20 07 00 02 1F 00"),                    # SET_DPI_LEVEL_VALUE (0x0720)
            _pad65("00 20 00 00 01 01"),                       # SET_PROFILE_NUMBER (0x0020)
            _pad65("00 A0 00 00 00"),                          # non-battery GET
            _pad65("00 A0 04 00 01"),                          # non-zero tail
            REQ_BAT_65[1:],                                    # 64B instead of 65B
        ):
            with self.assertRaises(hid_guard.HidWriteBlockedError):
                guarded.write(bad_write)
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            guarded.send_feature_report(REQ_BAT_65)

    def test_known_ids_static_source_extracts_vid_and_pids(self):
        src = known_ids.StaticSource(ENGINE / "providers" / "sony_inzone_mouse.py")
        self.assertEqual(src.get("VID"), 0x054C)
        rows = [(src.literal(k), src.name(v)) for k, v in src.table("PIDS")]
        self.assertEqual(
            rows,
            [(0x0FAE, "Sony INZONE Mouse-A"), (0x0FAF, "Sony INZONE Mouse-A")],
        )


if __name__ == "__main__":
    unittest.main()

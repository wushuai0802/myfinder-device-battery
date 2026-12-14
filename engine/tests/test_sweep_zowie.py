"""Offline unit tests for BenQ ZOWIE EC-CW (04A5:8006 / 04A5:8005) & DW/U2."""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import _hidstub  # noqa: F401, E402
import hid_guard  # noqa: F402
import known_ids  # noqa: F402
from providers import zowie  # noqa: E402
import server  # noqa: F402


EXPECTED_CW_REQUEST = bytes((0x00, 0xA5, 0x03)) + bytes(62)
EXPECTED_DW_REQUEST = bytes((0x08, 0xB4, 0x15)) + bytes(13)


class _FakeHidDevice:
    def __init__(self, replies=(), *, drain=(), write_result=None, fail_io: bool = False):
        self.drain = list(drain)
        self.replies = list(replies)
        self.write_result = write_result
        self.fail_io = fail_io
        self._written = False
        self.opened: list[object] = []
        self.writes: list[bytes] = []
        self.features: list[bytes] = []
        self.closed = 0

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        if self.fail_io:
            raise OSError(r"device gone at \\?\hid#vid_04a5&pid_8006#secret_serial")
        raw = bytes(data)
        self.writes.append(raw)
        self._written = True
        return len(raw) if self.write_result is None else self.write_result

    def send_feature_report(self, data):
        self.features.append(bytes(data))
        return len(data)

    def read(self, length, timeout_ms):
        if timeout_ms == 0:
            raise AssertionError("blocking zero timeout_ms is forbidden")
        queue = self.replies if self._written else self.drain
        return queue.pop(0) if queue else []

    def close(self):
        self.closed += 1


def _cw_row(
    *,
    vid: int = 0x04A5,
    pid: int = 0x8006,
    interface_number: int = 1,
    usage_page: int = 0x00FF,
    usage: int = 0x0001,
    product_string: str = "BenQ ZOWIE Gaming Mouse",
    physical_id: str | None = None,
    path: bytes | str | None = None,
    in_len: int = 65,
    out_len: int = 65,
    in_sizes: dict | None = None,
    out_sizes: dict | None = None,
) -> dict:
    if physical_id is None:
        physical_id = rf"pnp:usb\vid_{vid:04x}&pid_{pid:04x}\6&1a2b3c&0&0000"
    if path is None:
        path = rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_{interface_number:02x}#7&unit1".encode()
    return {
        "vendor_id": vid,
        "product_id": pid,
        "interface_number": interface_number,
        "usage_page": usage_page,
        "usage": usage,
        "product_string": product_string,
        "manufacturer_string": "BenQ ZOWIE",
        "physical_id": physical_id,
        "path": path,
        "input_report_length": in_len,
        "output_report_length": out_len,
        "input_report_sizes": {"0": 65} if in_sizes is None else in_sizes,
        "output_report_sizes": {"0": 65} if out_sizes is None else out_sizes,
    }


def _ec_cw_inventory(pid: int = 0x8006, *, include_vendor: bool = True) -> list[dict]:
    """Realistic Windows HID inventory matching #2854 / #752 / ferloom#568."""
    phys = rf"pnp:usb\vid_04a5&pid_{pid:04x}\6&1a2b3c&0&0000"
    rows = [
        {
            "vendor_id": 0x04A5,
            "product_id": pid,
            "interface_number": 0,
            "usage_page": 0x0001,
            "usage": 0x0002,
            "product_string": "BenQ ZOWIE Gaming Mouse",
            "manufacturer_string": "BenQ ZOWIE",
            "physical_id": phys,
            "path": rf"\\?\hid#vid_04a5&pid_{pid:04x}&mi_00#7&unit1".encode(),
            "input_report_length": 8,
            "output_report_length": 0,
            "input_report_sizes": {"0": 8},
            "output_report_sizes": {},
        }
    ]
    if include_vendor:
        rows.append(_cw_row(pid=pid, physical_id=phys))
    return rows


def _cw_frame(mv: int, pct: int, *, tail_byte: int = 0xEC, leading_zero: bool = False) -> bytes:
    payload = mv.to_bytes(2, "little") + bytes((pct, tail_byte)) + bytes(60)
    return (b"\x00" + payload) if leading_zero else payload


def _poll_with_inventory(inventory: list[dict], dev: _FakeHidDevice, *, physical_id: str | None = None):
    provider = zowie.ZowieProvider()
    with patch.object(
        zowie.hidlist,
        "enumerate",
        side_effect=lambda vid=0: [d for d in inventory if not vid or d.get("vendor_id") == vid],
    ), patch.object(zowie.hid, "device", return_value=dev):
        if physical_id is not None:
            statuses = server.scoped_poll(provider, inventory, physical_id)
        else:
            statuses = provider.poll()
    return statuses, provider


class ZowieEcCwTests(unittest.TestCase):
    def test_request_bytes_exact_match_and_pids_registered(self):
        req = zowie.make_cw_request()
        self.assertEqual(len(req), 65)
        self.assertEqual(req, EXPECTED_CW_REQUEST)
        self.assertNotEqual(req[1:3], b"\xa5\x09")
        self.assertEqual(zowie.make_request(), EXPECTED_DW_REQUEST)

        self.assertIn(0x8006, zowie.PIDS)
        self.assertIn(0x8005, zowie.PIDS)
        idx = known_ids.build_index()
        zowie_pids = {
            (r["vendorId"], r["productId"])
            for r in idx["devices"]
            if r["provider"] == "zowie"
        }
        self.assertEqual(zowie_pids, {(0x04A5, 0x8005), (0x04A5, 0x8006), (0x04A5, 0x8008), (0x04A5, 0x800A)})
        self.assertEqual(server.recognized_candidate_count("zowie", _ec_cw_inventory(0x8006)), 1)
        self.assertEqual(server.recognized_candidate_count("zowie", _ec_cw_inventory(0x8005)), 1)

    def test_collection_and_identity_selection_zero_writes_on_mismatch(self):
        # Matching full inventory opens only if1 00FF:0001 and sends only 00 A5 03...
        dev = _FakeHidDevice(replies=[_cw_frame(4048, 85)])
        statuses, _ = _poll_with_inventory(
            _ec_cw_inventory(0x8006),
            dev,
            physical_id=r"pnp:usb\vid_04a5&pid_8006\6&1a2b3c&0&0000",
        )
        self.assertEqual(len(statuses), 1)
        self.assertEqual(dev.opened, [rb"\\?\hid#vid_04a5&pid_8006&mi_01#7&unit1"])
        self.assertEqual(dev.writes, [EXPECTED_CW_REQUEST])
        self.assertEqual(dev.features, [])
        self.assertEqual(dev.closed, 1)

        # Mismatched / unproven collections must never open or write a single byte.
        unproven_in = _cw_row()
        unproven_in["input_report_sizes"] = None
        unproven_out = _cw_row()
        unproven_out["output_report_sizes"] = None

        mismatch_cases = [
            ("missing_if1_vendor", _ec_cw_inventory(0x8006, include_vendor=False)),
            ("wrong_vid", [_cw_row(vid=0x04A6, pid=0x8006)]),
            ("unknown_pid_8007", [_cw_row(pid=0x8007)]),
            ("wrong_interface_0", [_cw_row(interface_number=0)]),
            ("wrong_interface_2", [_cw_row(interface_number=2)]),
            ("wrong_interface_minus1", [_cw_row(interface_number=-1)]),
            ("wrong_usage_page_ff00", [_cw_row(usage_page=0xFF00, usage=0x0001)]),
            ("wrong_usage_0002", [_cw_row(usage_page=0x00FF, usage=0x0002)]),
            ("wrong_in_length_64", [_cw_row(in_len=64, in_sizes={"0": 64})]),
            ("wrong_out_length_64", [_cw_row(out_len=64, out_sizes={"0": 64})]),
            ("missing_in_report_sizes", [unproven_in]),
            ("missing_out_report_sizes", [unproven_out]),
            ("extra_report_id_in_collection", [_cw_row(in_sizes={"0": 65, "1": 65})]),
            ("wrong_report_id_1", [_cw_row(out_sizes={"1": 65})]),
            ("unresolved_collection_parent", [_cw_row(physical_id="collection:04a5-8006")]),
            ("empty_physical_parent", [_cw_row(physical_id="")]),
            ("missing_path", [_cw_row(path="")]),
            ("nul_in_path", [_cw_row(path=b"\\\\?\\hid#vid_04a5\x00bad")]),
            (
                "duplicate_00ff_collections",
                [
                    _cw_row(path=b"\\\\?\\hid#vid_04a5&pid_8006&mi_01#dup1"),
                    _cw_row(path=b"\\\\?\\hid#vid_04a5&pid_8006&mi_01#dup2"),
                ],
            ),
            (
                "mixed_pids_on_same_parent",
                [
                    _cw_row(pid=0x8006, physical_id=r"pnp:usb\vid_04a5&pid_8006\shared"),
                    _cw_row(pid=0x8005, physical_id=r"pnp:usb\vid_04a5&pid_8006\shared"),
                ],
            ),
        ]
        for label, inv in mismatch_cases:
            with self.subTest(case=label):
                fake = _FakeHidDevice(replies=[_cw_frame(4048, 85)])
                res, _ = _poll_with_inventory(inv, fake)
                self.assertEqual(res, [])
                self.assertEqual(fake.opened, [])
                self.assertEqual(fake.writes, [])

    def test_valid_replies_and_wired_vs_receiver_semantics(self):
        # Direct percentage from yleshchuk/zowie-battery capture (4048 mV, 85%)
        self.assertEqual(zowie.parse_cw_reply(bytes.fromhex("d00f55ec") + bytes(60)), (4048, 85, False))
        # With leading 0x00 Windows Report ID slot (65 bytes)
        self.assertEqual(zowie.parse_cw_reply(b"\x00" + bytes.fromhex("d00f55ec") + bytes(60)), (4048, 85, False))
        # Low voltage byte 0x00 (3840 mV = 0x0F00) in 64B payload must NOT be stripped as Report ID
        self.assertEqual(zowie.parse_cw_reply(bytes((0x00, 0x0F, 60, 0xEC)) + bytes(60)), (3840, 60, False))
        # Unlinked mouse (000000ec) in both 64B and 65B forms
        self.assertEqual(zowie.parse_cw_reply(bytes.fromhex("000000ec") + bytes(60)), (0, None, False))
        self.assertEqual(zowie.parse_cw_reply(b"\x00" + bytes.fromhex("000000ec") + bytes(60)), (0, None, False))
        # Missing device percent (r[2] == 0) falls back to voltage curve
        self.assertEqual(zowie.parse_cw_reply(_cw_frame(4000, 0)), (4000, 75, True))

        # 04A5:8006 receiver online with direct percent -> charging_known=False, approx=""
        dev_rx = _FakeHidDevice(replies=[_cw_frame(4048, 85)])
        [st_rx], _ = _poll_with_inventory(_ec_cw_inventory(0x8006), dev_rx)
        self.assertEqual(st_rx.name, "BenQ ZOWIE EC-CW")
        self.assertEqual(st_rx.level, 85)
        self.assertFalse(st_rx.charging)
        self.assertFalse(st_rx.charging_known)
        self.assertTrue(st_rx.online)
        self.assertTrue(st_rx.connection_known)
        self.assertTrue(st_rx.wake_on_input)
        self.assertEqual(st_rx.approx, "")
        self.assertEqual(st_rx.kind, "mouse")
        self.assertEqual(st_rx.verification_level, "C")

        # 04A5:8006 receiver online with r[2] == 0 -> estimated from voltage
        dev_est = _FakeHidDevice(replies=[_cw_frame(4000, 0, leading_zero=True)])
        [st_est], _ = _poll_with_inventory(_ec_cw_inventory(0x8006), dev_est)
        self.assertEqual(st_est.level, 75)
        self.assertEqual(st_est.approx, "estimated from voltage")
        self.assertFalse(st_est.charging_known)

        # 04A5:8006 receiver offline (mv == 0)
        dev_off = _FakeHidDevice(replies=[_cw_frame(0, 0)])
        [st_off], _ = _poll_with_inventory(_ec_cw_inventory(0x8006), dev_off)
        self.assertIsNone(st_off.level)
        self.assertFalse(st_off.online)
        self.assertTrue(st_off.connection_known)
        self.assertTrue(st_off.level_unavailable)
        self.assertFalse(st_off.charging_known)
        self.assertTrue(st_off.wake_on_input)

        # A USB connection proves the transport, but gives no charging status.
        dev_wired = _FakeHidDevice(replies=[_cw_frame(4048, 85)])
        [st_wired], _ = _poll_with_inventory(_ec_cw_inventory(0x8005), dev_wired)
        self.assertEqual(st_wired.name, "BenQ ZOWIE EC-CW (有线)")
        self.assertEqual(st_wired.level, 85)
        self.assertTrue(st_wired.online)
        self.assertFalse(st_wired.charging)
        self.assertFalse(st_wired.charging_known)
        self.assertTrue(st_wired.connection_known)
        self.assertFalse(st_wired.wake_on_input)
        self.assertEqual(st_wired.verification_level, "C")

        # 04A5:8005 wired USB unlinked (mv == 0) -> ignored (returns nothing)
        dev_wired_zero = _FakeHidDevice(replies=[_cw_frame(0, 0)])
        res_wired_zero, prov_wz = _poll_with_inventory(_ec_cw_inventory(0x8005), dev_wired_zero)
        self.assertEqual(res_wired_zero, [])
        self.assertTrue(any("0 mV" in msg for msg in prov_wz.diagnostics()))

    def test_malformed_frames_and_io_failures_rejected(self):
        bad_frames = [
            b"",
            bytes(3),  # short frame
            bytes(63),  # short frame
            bytes(66),  # oversized frame
            b"\x01" + _cw_frame(4000, 75),  # 65B with non-zero report ID
            b"\xff" * 64,  # out-of-range voltage & percent
            _cw_frame(2999, 5),  # voltage below 3000 mV
            _cw_frame(4501, 100),  # voltage above 4500 mV
            _cw_frame(100, 10),  # absurd voltage
            _cw_frame(0, 50),  # 0 mV cannot carry non-zero percent
            _cw_frame(4000, 101),  # percent > 100
            _cw_frame(4000, 0xFF),  # percent == 0xFF
            [True] * 64,  # bool elements rejected
            [256] * 64,  # out-of-byte-range elements rejected
            "not bytes",
        ]
        for bad in bad_frames:
            with self.subTest(bad=repr(bad)[:40]):
                self.assertIsNone(zowie.parse_cw_reply(bad))

        # Stale pre-write frames drained and noise frames skipped until valid frame arrives
        dev_noisy = _FakeHidDevice(
            drain=[_cw_frame(3500, 10)],
            replies=[_cw_frame(0xFFFF, 0xFF), _cw_frame(3890, 50)],
        )
        [st_ok], _ = _poll_with_inventory(_ec_cw_inventory(0x8006), dev_noisy)
        self.assertEqual(st_ok.level, 50)
        self.assertEqual(dev_noisy.drain, [])

        # Only malformed frames or silent device returns no device status
        dev_bad_only = _FakeHidDevice(replies=[_cw_frame(2500, 20), _cw_frame(4000, 150)])
        res_bad, prov_bad = _poll_with_inventory(_ec_cw_inventory(0x8006), dev_bad_only)
        self.assertEqual(res_bad, [])
        self.assertTrue(any("no valid EC-CW reply" in d for d in prov_bad.diagnostics()))

        # Short write aborts cleanly without reading
        dev_short = _FakeHidDevice(replies=[_cw_frame(4000, 75)], write_result=3)
        res_short, prov_short = _poll_with_inventory(_ec_cw_inventory(0x8006), dev_short)
        self.assertEqual(res_short, [])
        self.assertTrue(any("short write" in d for d in prov_short.diagnostics()))

        # OSError does not leak raw HID path into diagnostics
        dev_err = _FakeHidDevice(fail_io=True)
        res_err, prov_err = _poll_with_inventory(_ec_cw_inventory(0x8006), dev_err)
        self.assertEqual(res_err, [])
        joined = " ".join(prov_err.diagnostics())
        self.assertNotIn("secret_serial", joined)
        self.assertNotIn(r"\\?\hid", joined)

    def test_existing_dw_u2_branch_still_works(self):
        phys = r"pnp:usb\vid_04a5&pid_800a\dw1"
        dw_rows = [
            {
                "vendor_id": 0x04A5,
                "product_id": 0x800A,
                "usage_page": 0xFF03,
                "usage": 0x0000,
                "physical_id": phys,
                "path": rb"\\?\hid#vid_04a5&pid_800a&mi_01&col01#dw1",
                "output_report_length": 16,
                "output_report_sizes": {"8": 16},
            },
            {
                "vendor_id": 0x04A5,
                "product_id": 0x800A,
                "usage_page": 0xFF04,
                "usage": 0x0000,
                "physical_id": phys,
                "path": rb"\\?\hid#vid_04a5&pid_800a&mi_01&col02#dw1",
                "input_report_length": 16,
                "input_report_sizes": {"9": 16},
            },
        ]
        dev_dw = _FakeHidDevice(replies=[bytes((0x09, 0x01, 0x85, 0x00, 0xC8)) + bytes(11)])
        [st_dw], _ = _poll_with_inventory(dw_rows, dev_dw)
        self.assertEqual(st_dw.name, "BenQ ZOWIE DW")
        self.assertEqual(st_dw.level, 50)
        self.assertEqual(dev_dw.writes, [EXPECTED_DW_REQUEST])
        self.assertIn("zowie", hid_guard.PROVIDER_WRITE_CAPABILITIES)

    def test_short_write_bool_descriptors_inventory_clock_and_open_close_hardening(self):
        # None or bool write() result must abort immediately without polling reads
        class _BadWriteDev(_FakeHidDevice):
            def __init__(self, result):
                super().__init__(replies=[_cw_frame(4000, 75)])
                self._result = result
                self.read_after_write = 0

            def write(self, data):
                self.writes.append(bytes(data))
                self._written = True
                return self._result

            def read(self, length, timeout_ms):
                if self._written:
                    self.read_after_write += 1
                return super().read(length, timeout_ms)

        for bad_res in (None, False, True):
            dev = _BadWriteDev(bad_res)
            res, prov = _poll_with_inventory(_ec_cw_inventory(0x8006), dev)
            self.assertEqual(res, [])
            self.assertEqual(dev.read_after_write, 0)
            self.assertTrue(any("short write" in d for d in prov.diagnostics()))

        # Bool descriptor fields (interface_number=True == 1, usage=True == 1) must be rejected
        bool_row = _cw_row(pid=0x8006, interface_number=True, usage=True)
        dev_bool = _FakeHidDevice(replies=[_cw_frame(4000, 75)])
        res_bool, _ = _poll_with_inventory([bool_row], dev_bool)
        self.assertEqual(res_bool, [])
        self.assertEqual(dev_bool.writes, [])

        # None / non-dict / unhashable / NUL-path inventory must not crash or write
        with patch.object(zowie.hidlist, "enumerate", return_value=None):
            self.assertEqual(zowie.ZowieProvider().poll(), [])
        malformed_rows = [
            None,
            "bad",
            {"vendor_id": 0x04A5, "product_id": [0x8006]},
            _cw_row(pid=0x8006, path=b"\\\\?\\hid#bad\x00path"),
            _cw_row(pid=0x8006, path="   "),
        ]
        dev_mal = _FakeHidDevice(replies=[_cw_frame(4000, 75)])
        with patch.object(zowie.hidlist, "enumerate", return_value=malformed_rows), \
             patch.object(zowie, "open_hid_device", return_value=dev_mal):
            res_mal = zowie.ZowieProvider().poll()
        self.assertEqual(res_mal, [])
        self.assertEqual(dev_mal.writes, [])

        # Non-finite monotonic clock aborts cleanly without looping
        dev_nan = _FakeHidDevice(replies=[_cw_frame(4000, 75)])
        with patch.object(zowie.hidlist, "enumerate", return_value=_ec_cw_inventory(0x8006)), \
             patch.object(zowie, "open_hid_device", return_value=dev_nan), \
             patch.object(zowie.time, "monotonic", return_value=float("nan")):
            prov_nan = zowie.ZowieProvider()
            self.assertEqual(prov_nan.poll(), [])
            self.assertTrue(any("non-finite monotonic clock" in d for d in prov_nan.diagnostics()))

        # open_hid_device failure on first device must not abort second device
        row1 = _cw_row(pid=0x8006, physical_id=r"pnp:usb\vid_04a5&pid_8006\unit1", path=rb"\\?\hid#vid_04a5&pid_8006#u1")
        row2 = _cw_row(pid=0x8006, physical_id=r"pnp:usb\vid_04a5&pid_8006\unit2", path=rb"\\?\hid#vid_04a5&pid_8006#u2")
        dev_ok = _FakeHidDevice(replies=[_cw_frame(4048, 85)])

        def _flaky_open(name, allowed_paths=()):
            if allowed_paths == (row1["path"],):
                raise hid_guard.HidWriteBlockedError("blocked test")
            return dev_ok

        with patch.object(zowie.hidlist, "enumerate", return_value=[row1, row2]), \
             patch.object(zowie, "open_hid_device", side_effect=_flaky_open):
            prov_iso = zowie.ZowieProvider()
            res_iso = prov_iso.poll()
        self.assertEqual(len(res_iso), 1)
        self.assertEqual(res_iso[0].level, 85)

        # close() raising ValueError must still return valid reading and record diagnostic
        class _BadCloseDev(_FakeHidDevice):
            def close(self):
                raise ValueError("closed handle")

        dev_bad_close = _BadCloseDev(replies=[_cw_frame(4048, 85)])
        res_bc, prov_bc = _poll_with_inventory(_ec_cw_inventory(0x8006), dev_bad_close)
        self.assertEqual(len(res_bc), 1)
        self.assertEqual(res_bc[0].level, 85)
        self.assertTrue(any("close failed" in d for d in prov_bc.diagnostics()))


if __name__ == "__main__":
    unittest.main()

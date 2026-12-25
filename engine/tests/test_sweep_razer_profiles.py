"""Offline regression tests for Razer Basilisk V4 Pro (1532:00E2 wired, 1532:00E3 2.4G)."""
from __future__ import annotations

from pathlib import Path
import sys
import types
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parent.parent
TESTS = Path(__file__).resolve().parent
for p in (str(TESTS), str(ENGINE)):
    if p not in sys.path:
        sys.path.insert(0, p)

import _hidstub  # noqa: F401,E402
import known_ids  # noqa: E402
import server  # noqa: E402
from providers import profiles as profiles_reg  # noqa: E402
from providers import razer as R  # noqa: E402
from providers import razer_profiles as RP  # noqa: E402


def _crc(body: bytes | bytearray) -> int:
    c = 0
    for b in body[2:88]:
        c ^= b
    return c


def _make_reply(
    status: int,
    tid: int,
    cmd_class: int,
    cmd_id: int,
    arg1: int = 0,
    *,
    size: int = 0x02,
    report_id: int = 0x00,
    with_report_id: bool = True,
    bad_crc: bool = False,
) -> list[int]:
    body = bytearray(90)
    body[0] = status
    body[1] = tid
    body[5] = size
    body[6] = cmd_class
    body[7] = cmd_id
    body[9] = arg1
    body[88] = _crc(body) ^ (0xFF if bad_crc else 0x00)
    return ([report_id] if with_report_id else []) + list(body)


def _expected_query_frame(cmd_class: int, cmd_id: int, tid: int = 0x1F) -> bytes:
    body = bytearray(90)
    body[1] = tid
    body[5] = 0x02
    body[6] = cmd_class
    body[7] = cmd_id
    body[88] = _crc(body)
    return b"\x00" + bytes(body)


def _basilisk_v4_iface(
    pid: int = 0x00E3,
    *,
    iface: int = 3,
    usage_page: int = 0x0001,
    usage: int = 0x0000,
    feature_len: int | None = 91,
    serial: str = "BV4PRO001",
    product: str = "Razer Basilisk V4 Pro",
    suffix: str = "col01",
) -> dict:
    phys = rf"pnp:usb\vid_1532&pid_{pid:04x}\5&bv4pro&0&1"
    path = rf"\\?\hid#vid_1532&pid_{pid:04x}&mi_{iface:02x}&{suffix}#7&abcd&0&0000".encode()
    info = {
        "vendor_id": 0x1532,
        "product_id": pid,
        "interface_number": iface,
        "usage_page": usage_page,
        "usage": usage,
        "product_string": product,
        "serial_number": serial,
        "physical_id": phys,
        "path": path,
    }
    if feature_len is not None:
        info["feature_report_length"] = feature_len
    return info


def _issue_1553_inventory(pid: int = 0x00E3) -> list[dict]:
    """Mirrors MyFinder #1553 collections (0001:0000 / 0001:0002 / 0001:0006)."""
    return [
        _basilisk_v4_iface(pid, iface=0, usage_page=0x0001, usage=0x0002, feature_len=0, suffix="mi00_mouse"),
        _basilisk_v4_iface(pid, iface=1, usage_page=0x0001, usage=0x0006, feature_len=0, suffix="mi01_kbd"),
        _basilisk_v4_iface(pid, iface=1, usage_page=0x0001, usage=0x0000, feature_len=8, suffix="mi01_aux"),
        _basilisk_v4_iface(pid, iface=2, usage_page=0x0001, usage=0x0002, feature_len=0, suffix="mi02_mouse"),
        _basilisk_v4_iface(pid, iface=2, usage_page=0x0001, usage=0x0006, feature_len=0, suffix="mi02_kbd"),
        _basilisk_v4_iface(pid, iface=2, usage_page=0x0001, usage=0x0000, feature_len=62, suffix="mi02_aux"),
        _basilisk_v4_iface(pid, iface=3, usage_page=0x0001, usage=0x0000, feature_len=0, suffix="mi03_aux"),
        _basilisk_v4_iface(pid, iface=3, usage_page=0x0001, usage=0x0000, feature_len=91, suffix="mi03_feat"),
    ]


class _FakeClock:
    def __init__(self):
        self.now = 1000.0

    def time(self) -> float:
        return self.now

    def sleep(self, seconds: float) -> None:
        self.now += seconds


class _ScriptedBus:
    def __init__(self, handlers):
        self.handlers = dict(handlers)  # path -> callable(req_bytes) -> reply or list of replies
        self.opened: list[bytes] = []
        self.sent_by_path: dict[bytes, list[bytes]] = {}
        self.closed: list[bytes] = []

    def device_class(self):
        bus = self

        class FakeDevice:
            def __init__(self):
                self._path = None
                self._pending = []

            def open_path(self, path):
                if path not in bus.handlers:
                    raise OSError(f"unexpected open: {path!r}")
                self._path = path
                bus.opened.append(path)

            def send_feature_report(self, data):
                raw = bytes(data)
                bus.sent_by_path.setdefault(self._path, []).append(raw)
                res = bus.handlers[self._path](raw)
                if isinstance(res, list) and res and isinstance(res[0], (list, bytes, bytearray)):
                    self._pending = [list(item) for item in res]
                elif res is not None:
                    self._pending = [list(res)]
                return len(raw)

            def get_feature_report(self, report_id, size):
                if self._pending:
                    return self._pending.pop(0)
                return _make_reply(R.STATUS_TIMEOUT, 0x1F, 0x00, 0x00)

            def close(self):
                if self._path is not None:
                    bus.closed.append(self._path)

        return FakeDevice


class BasiliskV4ProTests(unittest.TestCase):
    def setUp(self):
        self._clock = _FakeClock()
        self._saved = (R.hid.device, R.hidlist, R.time)
        R.time = types.SimpleNamespace(time=self._clock.time, sleep=self._clock.sleep)

    def tearDown(self):
        R.hid.device, R.hidlist, R.time = self._saved

    def test_identity_registered_and_excluded_from_classic_dpi(self):
        for pid in (0x00E2, 0x00E3):
            with self.subTest(pid=hex(pid)):
                self.assertEqual(RP.KNOWN[pid], ("Razer Basilisk V4 Pro", 0x1F))
                self.assertTrue(R.maybe_wireless(pid, "Razer Basilisk V4 Pro"))
                self.assertIn(pid, R.BASILISK_V4_PRO_PIDS)
                self.assertIn(pid, R.DPI_EXCLUDED)
                self.assertNotIn(pid, R.DPI_MICE)

        built = {(d.provider, d.vendor_id, d.product_id): d for d in profiles_reg.builtins()}
        for pid in (0x00E2, 0x00E3):
            row = built[("razer", 0x1532, pid)]
            self.assertEqual((row.name, row.kind, row.profile), ("Razer Basilisk V4 Pro", "mouse", "hyperspeed-mouse-1f"))

        indexed = {(r["provider"], r["vendorId"], r["productId"]): r for r in known_ids.build_index()["devices"]}
        for pid in (0x00E2, 0x00E3):
            self.assertEqual(indexed[("razer", 0x1532, pid)]["name"], "Razer Basilisk V4 Pro")
            self.assertEqual(indexed[("razer", 0x1532, pid)]["kind"], "mouse")

        # set_device_dpi must refuse 0x00E2/0x00E3 with zero HID opens/writes.
        inv_00e3 = _issue_1553_inventory(0x00E3)
        feat = inv_00e3[-1]
        target = {
            "vendor_id": 0x1532,
            "product_id": 0x00E3,
            "physical_id": feat["physical_id"],
            "path": feat["path"],
            "serial_number": feat["serial_number"],
            "provider": "razer",
            "branch": "classic",
            "tid": 0x1F,
            "storage": R.DPI_STORAGE,
            "stages": [800, 1600],
            "stageSource": "quick",
        }
        tok = R.dpi_token(target)
        with patch.object(R.hid_guard, "open_device", side_effect=AssertionError("must not open HID for DPI")):
            res = R.set_device_dpi(inv_00e3, target, 800, 1600, tok, mode="stage")
        self.assertFalse(res["success"])
        self.assertEqual(res["error"], "dpi_invalid_target")

    def test_collection_selection_prefers_mi03_feature_91_and_zero_send_on_mismatch(self):
        inv = _issue_1553_inventory(0x00E3)
        mi03_feat = inv[-1]["path"]

        def handler(req: bytes):
            cid = req[8]
            if cid == 0x80:
                return _make_reply(R.STATUS_OK, 0x1F, 0x07, 0x80, 0xCC)
            if cid == 0x84:
                return _make_reply(R.STATUS_OK, 0x1F, 0x07, 0x84, 0x00)
            if req[7] == 0x00 and cid == 0xC0:
                return _make_reply(R.STATUS_NOT_SUPPORTED, 0x1F, 0x00, 0xC0, 0x00)
            raise AssertionError(f"unexpected command: {req[7]:02x}:{cid:02x}")

        bus = _ScriptedBus({mi03_feat: handler})
        R.hid.device = bus.device_class()
        prov = R.RazerProvider()
        statuses = server.scoped_poll(prov, inv, inv[-1]["physical_id"])
        self.assertEqual(len(statuses), 1)
        self.assertEqual(bus.opened, [mi03_feat])
        self.assertEqual(bus.closed, [mi03_feat])

        # When both MI_01 (91B) and MI_03 (91B) exist, MI_03 is probed first and MI_01 stays untouched.
        mi01_feat = _basilisk_v4_iface(0x00E3, iface=1, usage_page=0x000C, usage=0x0001, feature_len=91, suffix="mi01_feat")
        both_bus = _ScriptedBus({mi03_feat: handler, mi01_feat["path"]: handler})
        R.hid.device = both_bus.device_class()
        prov_both = R.RazerProvider()
        statuses_both = server.scoped_poll(prov_both, [mi01_feat, inv[-1]], inv[-1]["physical_id"])
        self.assertEqual(len(statuses_both), 1)
        self.assertEqual(both_bus.opened, [mi03_feat])

        # Unproven or non-90/91B collections and unknown PIDs must do zero HID opens/writes.
        bad_inventories = [
            [_basilisk_v4_iface(0x00E3, feature_len=None)],
            [_basilisk_v4_iface(0x00E3, feature_len=0)],
            [_basilisk_v4_iface(0x00E3, feature_len=8)],
            [_basilisk_v4_iface(0x00E3, feature_len=62)],
            [_basilisk_v4_iface(0x00E3, feature_len=89)],
            [_basilisk_v4_iface(0x00E3, feature_len=92)],
            [_basilisk_v4_iface(0x00E3, feature_len=True)],  # type: ignore[arg-type]
            inv[:-1],  # all #1553 collections except the 91B MI_03 Feature interface
            [_basilisk_v4_iface(0xFFFE, feature_len=91, product="Razer Basilisk V4 Pro")],
        ]
        for bad_inv in bad_inventories:
            with self.subTest(bad=len(bad_inv), flen=bad_inv[0].get("feature_report_length"), pid=hex(bad_inv[0]["product_id"])):
                fail_bus = _ScriptedBus({})
                R.hid.device = fail_bus.device_class()
                R.hidlist = types.SimpleNamespace(enumerate=lambda vid=0, rows=bad_inv: list(rows))
                p_bad = R.RazerProvider()
                self.assertEqual(p_bad.poll(), [])
                self.assertEqual(fail_bus.opened, [])
                self.assertEqual(fail_bus.sent_by_path, {})

    def test_exact_outbound_frames_and_battery_charging_parsing_wired_and_wireless(self):
        exp_batt = _expected_query_frame(0x07, 0x80, 0x1F)
        exp_chg = _expected_query_frame(0x07, 0x84, 0x1F)
        self.assertEqual(len(exp_batt), 91)
        self.assertEqual(exp_batt[0], 0x00)
        self.assertEqual(exp_batt[2], 0x1F)
        self.assertEqual(exp_batt[6:9], bytes((0x02, 0x07, 0x80)))
        self.assertEqual(exp_batt[89], 0x85)
        self.assertEqual(exp_chg[6:9], bytes((0x02, 0x07, 0x84)))
        self.assertEqual(exp_chg[89], 0x81)

        cases = [
            # (pid, feature_len, with_rid, raw_level, chg_byte, expected_pct, expected_chg)
            (0x00E3, 91, True, 0xCC, 0, 80, False),   # 204/255 -> 80%
            (0x00E3, 90, False, 0xB5, 1, 71, True),   # 181/255 -> 71%, 90B unprefixed reply
            (0x00E2, 91, True, 0xFF, 1, 100, True),   # wired full charging
        ]
        for pid, flen, with_rid, raw_lvl, chg_val, want_pct, want_chg in cases:
            with self.subTest(pid=hex(pid), flen=flen):
                inv = [_basilisk_v4_iface(pid, iface=3, feature_len=flen)]
                path = inv[0]["path"]

                def handler(req: bytes, rl=raw_lvl, cv=chg_val, wr=with_rid):
                    cid = req[8]
                    if cid == 0x80:
                        # Include one transient busy and one foreign lighting frame before real reply.
                        return [
                            _make_reply(R.STATUS_BUSY, 0x1F, 0x07, 0x80, 0x00, with_report_id=wr),
                            _make_reply(R.STATUS_OK, 0x1F, 0x0F, 0x03, 0x00, with_report_id=wr),
                            _make_reply(R.STATUS_OK, 0x1F, 0x07, 0x80, rl, with_report_id=wr),
                        ]
                    if cid == 0x84:
                        return _make_reply(R.STATUS_OK, 0x1F, 0x07, 0x84, cv, with_report_id=wr)
                    if req[7] == 0x00 and cid == 0xC0:
                        return _make_reply(R.STATUS_NOT_SUPPORTED, 0x1F, 0x00, 0xC0, 0x00, with_report_id=wr)
                    raise AssertionError(f"unexpected cmd {req[7]:02x}:{cid:02x}")

                bus = _ScriptedBus({path: handler})
                R.hid.device = bus.device_class()
                prov = R.RazerProvider()
                statuses = server.scoped_poll(prov, inv, inv[0]["physical_id"])
                self.assertEqual(len(statuses), 1)
                st = statuses[0]
                self.assertEqual(st.name, "Razer Basilisk V4 Pro")
                self.assertEqual(st.level, want_pct)
                self.assertEqual(st.charging, want_chg)
                self.assertTrue(st.charging_known)
                self.assertEqual(st.verification_level, "C")
                self.assertIsNone(st.dpi)
                self.assertIsNone(st.dpi_target)
                self.assertEqual(bus.sent_by_path[path][:2], [exp_batt, exp_chg])
                self.assertTrue(len(bus.sent_by_path[path]) == 3 and bus.sent_by_path[path][2][7:9] == bytes((0x00, 0xC0)))

    def test_wired_hides_asleep_receiver_and_standalone_receiver_keeps_greyed(self):
        rx_inv = _basilisk_v4_iface(0x00E3, iface=3, feature_len=91, serial="RX001")
        usb_inv = _basilisk_v4_iface(0x00E2, iface=3, feature_len=91, serial="USB001")

        def rx_online(req: bytes):
            return _make_reply(R.STATUS_OK, 0x1F, 0x07, req[8], 0x80 if req[8] == 0x80 else 0)

        def rx_asleep(req: bytes):
            return _make_reply(R.STATUS_TIMEOUT, 0x1F, 0x07, req[8], 0)

        def usb_charging(req: bytes):
            return _make_reply(R.STATUS_OK, 0x1F, 0x07, req[8], 0x88 if req[8] == 0x80 else 1)

        prov = R.RazerProvider()
        # Poll 1: receiver online at 50%
        bus1 = _ScriptedBus({rx_inv["path"]: rx_online})
        R.hid.device = bus1.device_class()
        R.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: [rx_inv])
        out1 = prov.poll()
        self.assertEqual([(s.level, s.online, s.verification_level) for s in out1], [(50, True, "C")])

        # Poll 2: receiver alone goes to sleep -> keeps greyed reading with Grade C
        bus2 = _ScriptedBus({rx_inv["path"]: rx_asleep})
        R.hid.device = bus2.device_class()
        out2 = prov.poll()
        self.assertEqual([(s.level, s.online, s.verification_level) for s in out2], [(50, False, "C")])

        # Poll 3: wired cable online -> sleeping receiver icon is suppressed
        bus3 = _ScriptedBus({rx_inv["path"]: rx_asleep, usb_inv["path"]: usb_charging})
        R.hid.device = bus3.device_class()
        R.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: [rx_inv, usb_inv])
        out3 = prov.poll()
        self.assertEqual(len(out3), 1)
        self.assertEqual((out3[0].key, out3[0].online, out3[0].charging), ("razer:00e2:USB001", True, True))

    def test_rejects_malformed_bad_crc_wrong_tid_foreign_and_error_status(self):
        inv = [_basilisk_v4_iface(0x00E3, iface=3, feature_len=91)]
        path = inv[0]["path"]

        bad_battery_frames = [
            ("empty", []),
            ("short_89", [0x00] * 89),
            ("oversized_92", [0x00] * 92),
            ("nonzero_rid_on_91", _make_reply(R.STATUS_OK, 0x1F, 0x07, 0x80, 0xCC, report_id=0x01)),
            ("bad_crc", _make_reply(R.STATUS_OK, 0x1F, 0x07, 0x80, 0xCC, bad_crc=True)),
            ("wrong_tid", _make_reply(R.STATUS_OK, 0x3F, 0x07, 0x80, 0xCC)),
            ("short_data_size", _make_reply(R.STATUS_OK, 0x1F, 0x07, 0x80, 0xCC, size=0x01)),
            ("foreign_cmd", _make_reply(R.STATUS_OK, 0x1F, 0x0F, 0x03, 0xCC)),
            ("status_busy_timeout", _make_reply(R.STATUS_BUSY, 0x1F, 0x07, 0x80, 0xCC)),
            ("status_failure_03", _make_reply(0x03, 0x1F, 0x07, 0x80, 0xCC)),
            ("status_timeout_04", _make_reply(R.STATUS_TIMEOUT, 0x1F, 0x07, 0x80, 0xCC)),
            ("status_unsupported_05", _make_reply(R.STATUS_NOT_SUPPORTED, 0x1F, 0x07, 0x80, 0xCC)),
        ]
        for label, frame in bad_battery_frames:
            with self.subTest(case=label):
                bus = _ScriptedBus({path: lambda _req, f=frame: f})
                R.hid.device = bus.device_class()
                R.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: list(inv))
                prov = R.RazerProvider()
                self.assertEqual(prov.poll(), [])
                # Must never probe unverified TIDs (0x3F/0xFF/0x9F/0x08) on 0x00E2/0x00E3.
                sent_tids = {pkt[2] for pkt in bus.sent_by_path.get(path, [])}
                self.assertEqual(sent_tids, {0x1F})

        # Bad CRC or out-of-range byte on 0x07:0x84 charging query must never falsely report charging=True.
        for label, bad_chg in (
            ("chg_bad_crc", _make_reply(R.STATUS_OK, 0x1F, 0x07, 0x84, 0x01, bad_crc=True)),
            ("chg_invalid_value", _make_reply(R.STATUS_OK, 0x1F, 0x07, 0x84, 0xAA)),
        ):
            with self.subTest(case=label):
                def chg_handler(req: bytes, bad=bad_chg):
                    if req[8] == 0x80:
                        return _make_reply(R.STATUS_OK, 0x1F, 0x07, 0x80, 0xCC)
                    return bad

                bus = _ScriptedBus({path: chg_handler})
                R.hid.device = bus.device_class()
                R.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: list(inv))
                prov = R.RazerProvider()
                [st] = prov.poll()
                self.assertEqual(st.level, 80)
                self.assertFalse(st.charging)
                self.assertFalse(st.charging_known)


if __name__ == "__main__":
    unittest.main()

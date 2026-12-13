"""Offline sweep verification tests for Logitech candidate devices:
- 046D:B015: Logitech M720 Triathlon (Bluetooth HID++ 2.0 on FF43:0202)
- 046D:B01C: Logitech G603 LIGHTSPEED (Bluetooth HID++ 2.0 on FF43:0202, #1380)
- 046D:B397: Logitech K251 (Bluetooth HID++ 2.0 keyboard on FF43:0202, #1470)
- 046D:C086: Logitech G903 Wired/Wireless Gaming Mouse (USB wired FF00:0001/0002, #2153)
"""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: E402, F401
from providers import logitech as L  # noqa: E402
import server  # noqa: E402


class _FakeLogitechBus:
    """Minimal byte-level HID++ bus that validates 20B/7B frames per path."""

    def __init__(self, handlers):
        self.handlers = dict(handlers)  # path -> callable(data) -> list[list[int]]
        self.queues = {}
        self.opened = []
        self.writes = []

    def device_factory(self):
        bus = self

        class _FakeHidDevice:
            def __init__(self):
                self.path = None

            def open_path(self, path):
                self.path = path
                bus.opened.append(path)
                bus.queues.setdefault(path, [])

            def set_nonblocking(self, flag):
                pass

            def write(self, data):
                raw = bytes(data)
                bus.writes.append((self.path, raw))
                handler = bus.handlers.get(self.path)
                if handler is not None:
                    replies = handler(raw) or []
                    bus.queues[self.path].extend(list(r) for r in replies)
                return len(raw)

            def read(self, n, timeout_ms=0):
                q = bus.queues.get(self.path, [])
                return q.pop(0) if q else []

            def close(self):
                pass

        return _FakeHidDevice


def _hidpp20_responder(
    *,
    slot: int = 0xFF,
    features: dict[int, tuple[int, dict[int, list[int] | str]]] | None = None,
    name: str = "",
    device_type: int = 3,
    unit_id: bytes = b"\x11\x22\x33\x44",
    ping_err: int | None = None,
    pre_noise: dict[tuple[int, int], list[list[int]]] | None = None,
):
    features = dict(features or {})
    if name:
        features.setdefault(L.F_NAME, (2, {}))
    if unit_id:
        features.setdefault(L.F_INFO, (3, {}))
    noise_map = dict(pre_noise or {})

    def _reply(idx: int, feat: int, fn: int, params: list[int]) -> list[int]:
        frame = [0x11, idx, feat, fn] + list(params)
        return frame + [0] * (20 - len(frame))

    def _err(idx: int, feat: int, fn: int, code: int) -> list[int]:
        frame = [0x11, idx, 0xFF, feat, fn, code]
        return frame + [0] * (20 - len(frame))

    def _handle(raw: bytes) -> list[list[int]]:
        if len(raw) != 20 or raw[0] != 0x11 or raw[1] != slot:
            return []
        feat, fn = raw[2], raw[3]
        func, swid = fn >> 4, fn & 0x0F
        if not 0x0A <= swid <= 0x0F:
            return []
        out = []
        if (feat, func) in noise_map:
            out.extend(noise_map[(feat, func)])
        if ping_err is not None and feat == 0x00 and func == 0x01:
            out.append(_err(slot, feat, fn, ping_err))
            return out
        if feat == 0x00:
            if func == 0x01:
                out.append(_reply(slot, feat, fn, [4, 5, raw[6]]))
                return out
            if func == 0x00:
                fid = (raw[4] << 8) | raw[5]
                idx = features.get(fid, (0, {}))[0]
                out.append(_reply(slot, feat, fn, [idx]))
                return out
        for fid, (f_idx, fns) in features.items():
            if f_idx != feat:
                continue
            if fid == L.F_NAME:
                raw_name = name.encode("utf-8")
                if func == 0:
                    out.append(_reply(slot, feat, fn, [len(raw_name)]))
                    return out
                if func == 1:
                    off = raw[4]
                    out.append(_reply(slot, feat, fn, list(raw_name[off : off + 16])))
                    return out
                if func == 2:
                    out.append(_reply(slot, feat, fn, [device_type]))
                    return out
            if fid == L.F_INFO and func == 0:
                out.append(_reply(slot, feat, fn, [1] + list(unit_id[:4])))
                return out
            if func in fns:
                val = fns[func]
                if isinstance(val, int):
                    out.append(_err(slot, feat, fn, val))
                else:
                    out.append(_reply(slot, feat, fn, list(val)))
                return out
        out.append(_err(slot, feat, fn, 0x02))
        return out

    return _handle


def _bt_inventory(
    pid: int,
    product: str = "",
    *,
    include_ff43: bool = True,
    proven: bool = True,
    in_sizes: dict | None = None,
    out_sizes: dict | None = None,
    vid: int = 0x046D,
    instance_tag: str = "9&abcd1234&0",
) -> list[dict]:
    def _row(page: int, usage: int, col: str, *, in_len: int = 8, out_len: int = 0,
             ri: dict | None = None, ro: dict | None = None) -> dict:
        path = (
            rf"\\?\hid#{{00001812-0000-1000-8000-00805f9b34fb}}_dev_vid&02{vid:04x}_pid&{pid:04x}"
            rf"#{instance_tag}&{col}#{{4d1e55b2-f16f-11cf-88cb-001111000030}}"
        ).encode()
        row = {
            "vendor_id": vid,
            "product_id": pid,
            "product_string": product,
            "usage_page": page,
            "usage": usage,
            "path": path,
            "physical_id": rf"pnp:bthenum\vid_{vid:04x}&pid_{pid:04x}\node1",
            "input_report_length": in_len,
            "output_report_length": out_len,
        }
        if ri is not None:
            row["input_report_sizes"] = ri
        if ro is not None:
            row["output_report_sizes"] = ro
        return row

    rows = [
        _row(0x0001, 0x0002, "0000"),
        _row(0x0001, 0x0006, "0001"),
        _row(0xFF0C, 0x0001, "0003"),
    ]
    if include_ff43:
        rows.append(
            _row(
                0xFF43,
                0x0202,
                "0002",
                in_len=20,
                out_len=20,
                ri=({"17": 20} if proven else {}) if in_sizes is None else in_sizes,
                ro=({"17": 20} if proven else {}) if out_sizes is None else out_sizes,
            )
        )
    return rows


def _g903_wired_inventory(
    *,
    include_short: bool = True,
    include_long: bool = True,
    vid: int = 0x046D,
    pid: int = 0xC086,
    product: str = "Logitech G903 Wired/Wireless Gaming Mouse",
) -> list[dict]:
    def _row(mi: str, col: str, page: int, usage: int, in_len: int, out_len: int,
             ri: dict | None = None, ro: dict | None = None) -> dict:
        row = {
            "vendor_id": vid,
            "product_id": pid,
            "product_string": product,
            "manufacturer_string": "Logitech",
            "interface_number": int(mi),
            "usage_page": page,
            "usage": usage,
            "path": (
                rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_{mi}&col{col}"
                rf"#7&2153a&0&00{col}#{{4d1e55b2-f16f-11cf-88cb-001111000030}}"
            ).encode(),
            "physical_id": rf"pnp:usb\vid_{vid:04x}&pid_{pid:04x}\g903",
            "input_report_length": in_len,
            "output_report_length": out_len,
        }
        if ri is not None:
            row["input_report_sizes"] = ri
        if ro is not None:
            row["output_report_sizes"] = ro
        return row

    rows = [
        _row("00", "01", 0x0001, 0x0002, 9, 0, {"0": 9}),
        _row("01", "01", 0x0001, 0x0006, 9, 0, {"1": 9}),
        _row("01", "02", 0x000C, 0x0001, 5, 0, {"3": 5}),
        _row("01", "03", 0x0001, 0x0080, 2, 0, {"4": 2}),
    ]
    if include_short:
        rows.append(_row("01", "04", 0xFF00, 0x0001, 7, 7, {"16": 7}, {"16": 7}))
    if include_long:
        rows.append(_row("01", "05", 0xFF00, 0x0002, 20, 20, {"17": 20}, {"17": 20}))
    return rows


class LogitechSweepTests(unittest.TestCase):
    def setUp(self):
        self._timeout_patch = patch.object(L, "TIMEOUT", 0.03)
        self._ping_patch = patch.object(L, "PING_TIMEOUT", 0.05)
        self._timeout_patch.start()
        self._ping_patch.start()

    def tearDown(self):
        self._ping_patch.stop()
        self._timeout_patch.stop()

    def _poll(self, rows, handlers):
        bus = _FakeLogitechBus(handlers)
        with patch.object(L.hidlist, "enumerate", return_value=list(rows)), \
             patch.object(L.hid, "device", side_effect=bus.device_factory()):
            statuses = L.LogitechProvider().poll()
        return statuses, bus

    # ------------------------------------------------------------------ 046D:B015
    def test_m720_b015_selection_gates_and_zero_writes_on_mismatch(self):
        self.assertTrue(L._is_bt_hidpp_pid(0xB015))
        rows = _bt_inventory(0xB015)
        long_path = rows[-1]["path"]
        dup = list(rows) + [_bt_inventory(0xB015, instance_tag="9&abcd1234&0")[-1]]
        dup[-1]["path"] = long_path.replace(b"&0002#", b"&0009#")

        bad_cases = (
            ("missing ff43:0202", _bt_inventory(0xB015, include_ff43=False)),
            ("unproven output report", _bt_inventory(0xB015, out_sizes={})),
            ("wrong report id", _bt_inventory(0xB015, in_sizes={"16": 20})),
            ("wrong report length", _bt_inventory(0xB015, out_sizes={"17": 19})),
            ("duplicate ff43:0202", dup),
            ("wrong vendor", _bt_inventory(0xB015, vid=0x046E)),
            ("non-bt pid on ff43:0202", _bt_inventory(0xA015)),
            ("missing path instance", [dict(rows[-1], path=b"plain-bt-path")]),
        )
        for label, bad_rows in bad_cases:
            with self.subTest(label):
                statuses, bus = self._poll(bad_rows, {})
                self.assertEqual(statuses, [])
                self.assertEqual(bus.opened, [])
                self.assertEqual(bus.writes, [])

    def test_m720_b015_reads_battery_sets_bluetooth_and_suppresses_bas_dup(self):
        rows = _bt_inventory(0xB015)
        long_path = rows[-1]["path"]
        responder = _hidpp20_responder(
            slot=0xFF,
            name="M720 Triathlon",
            device_type=3,
            unit_id=b"\xAA\xBB\xCC\x01",
            features={L.F_STATUS: (6, {0: [75, 70, 1]})},  # 0x1000: 75%, charging=True
        )
        statuses, bus = self._poll(rows, {long_path: responder})
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual(
            (st.key, st.name, st.level, st.charging, st.kind, st.via),
            ("logitech:AABBCC01", "M720 Triathlon", 75, True, "mouse", "bluetooth"),
        )
        self.assertEqual(bus.opened, [long_path])
        # All writes are 20B Report 0x11 on direct slot 0xFF, never HID++ 1.0 registers.
        self.assertTrue(all(p == long_path and len(w) == 20 and w[0] == 0x11 and w[1] == 0xFF for p, w in bus.writes))
        self.assertFalse(any(w[2] in (0x81, 0x83) for _, w in bus.writes))
        # Exact Root.ping, Root.getFeature(0x1000), and 0x1000 fn=0 packets sent.
        self.assertEqual(bus.writes[0][1][2], 0x00)
        self.assertEqual(bus.writes[0][1][3] >> 4, 0x01)
        self.assertTrue(any(w[2] == 0x00 and (w[3] >> 4) == 0x00 and w[4:6] == b"\x10\x00" for _, w in bus.writes))
        self.assertTrue(any(w[2] == 6 and (w[3] >> 4) == 0x00 for _, w in bus.writes))

        bt_hidpp = server.normalise(st, {}, "2026-12-13T12:00:00Z")
        self.assertEqual(bt_hidpp["transport"], "Bluetooth")
        bas_dup = {
            "id": "bluetooth:11:22:33:44:55:66",
            "name": "M720 Triathlon",
            "provider": "bluetooth",
            "kind": "mouse",
            "transport": "Bluetooth",
            "percent": 75,
            "online": True,
            "cached": False,
        }
        kept, suppressed = server.suppress_bluetooth_hidpp_duplicates([bt_hidpp, bas_dup])
        self.assertEqual([d["id"] for d in kept], [bt_hidpp["id"]])
        self.assertEqual(len(suppressed), 1)
        self.assertEqual(suppressed[0]["reason"], "bluetooth_hidpp_duplicate")

        bas_divergent = dict(bas_dup, id="bluetooth:div", percent=100)
        kept_div, sup_div = server.suppress_bluetooth_hidpp_duplicates([bt_hidpp, bas_divergent])
        self.assertEqual([d["id"] for d in kept_div], [bt_hidpp["id"], bas_divergent["id"]])
        self.assertEqual(sup_div, [])

    # ------------------------------------------------------------------ 046D:B01C
    def test_g603_b01c_voltage_and_bad_frames_rejected(self):
        self.assertTrue(L._is_bt_hidpp_pid(0xB01C))
        rows = _bt_inventory(0xB01C)
        long_path = rows[-1]["path"]

        # Valid 0x1001 voltage (3963 mV -> 76%, discharging, via='bluetooth')
        responder = _hidpp20_responder(
            slot=0xFF,
            name="G603",
            device_type=3,
            unit_id=b"\xDE\xAD\xBE\xEF",
            features={L.F_VOLTAGE: (7, {0: [0x0F, 0x7B, 0x00]})},
        )
        statuses, bus = self._poll(rows, {long_path: responder})
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual(
            (st.name, st.level, st.charging, st.approx, st.kind, st.via),
            ("G603", 76, False, "estimated from voltage", "mouse", "bluetooth"),
        )

        # Reject invalid sub-2500 mV, wrong slot/swid, and HID++ 1.0 ERR_OLD_PROTOCOL without register writes
        bad_voltage = _hidpp20_responder(
            slot=0xFF,
            name="G603",
            device_type=3,
            features={L.F_VOLTAGE: (7, {0: [0x07, 0xD0, 0x00]})},  # 2000 mV < 2500 mV
        )
        statuses_bad_v, _ = self._poll(rows, {long_path: bad_voltage})
        self.assertEqual(statuses_bad_v, [])

        old_proto = _hidpp20_responder(slot=0xFF, ping_err=L.ERR_OLD_PROTOCOL)
        statuses_old, bus_old = self._poll(rows, {long_path: old_proto})
        self.assertEqual(statuses_old, [])
        self.assertFalse(any(w[0] == 0x10 or w[2] in (0x81, 0x83) for _, w in bus_old.writes))

    # ------------------------------------------------------------------ 046D:B397
    def test_k251_b397_keyboard_approx_and_bad_payload_rejected(self):
        self.assertTrue(L._is_bt_hidpp_pid(0xB397))
        rows = _bt_inventory(0xB397)
        long_path = rows[-1]["path"]

        # 0x1004 approx level=8 (full -> 90%, discharging), kind='keyboard', via='bluetooth'
        # Inject noise frames (wrong slot, short frame, wrong swid) ahead of real reply.
        noise = {
            (0x05, 0x01): [
                [0x11, 0x01, 0x05, 0x1A, 10, 0, 0] + [0] * 13,  # wrong slot (0x01)
                [0x11, 0xFF, 0x05],                              # malformed <4B
                [0x11, 0xFF, 0x05, 0x10, 10, 0, 0] + [0] * 13,  # swid=0x00 (unmatched)
            ]
        }
        responder = _hidpp20_responder(
            slot=0xFF,
            name="K251",
            device_type=0,
            unit_id=b"\x01\x02\x03\x04",
            features={L.F_UNIFIED: (5, {1: [0, 8, 0, 0]})},
            pre_noise=noise,
        )
        statuses, bus = self._poll(rows, {long_path: responder})
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual(
            (st.name, st.level, st.approx, st.charging, st.kind, st.via),
            ("K251", 90, "about 90% (full)", False, "keyboard", "bluetooth"),
        )
        # Verify 0x1004 fn=1 ((1 << 4) | swid)
        self.assertTrue(any(w[2] == 5 and (w[3] >> 4) == 0x01 for _, w in bus.writes))

        # Reject invalid 0x1004 reply (percent=0, approx=0) and out-of-range percent=105
        for bad_params in ([0, 0, 0, 0], [105, 0, 0, 0]):
            with self.subTest(bad_params=bad_params):
                bad_resp = _hidpp20_responder(
                    slot=0xFF,
                    name="K251",
                    device_type=0,
                    features={L.F_UNIFIED: (5, {1: bad_params})},
                )
                bad_statuses, _ = self._poll(rows, {long_path: bad_resp})
                self.assertEqual(bad_statuses, [])

    # ------------------------------------------------------------------ 046D:C086
    def test_g903_c086_wired_collection_gate_and_0x1001_parsing(self):
        # Missing FF00:0002 (only standard HID/short) -> opens nothing, writes nothing.
        no_long_rows = _g903_wired_inventory(include_long=False)
        statuses_no_long, bus_no_long = self._poll(no_long_rows, {})
        self.assertEqual(statuses_no_long, [])
        self.assertEqual(bus_no_long.opened, [])
        self.assertEqual(bus_no_long.writes, [])

        rows = _g903_wired_inventory()
        short_path = rows[-2]["path"]
        long_path = rows[-1]["path"]

        # Exact #2153 scenario: 3825 mV discharging -> about 53%
        cases = (
            ([0x0E, 0xF1, 0x00], 53, False),   # 3825 mV discharging -> 53%
            ([0x10, 0x6C, 0x80], 99, True),    # 4204 mV ext power CHARGING -> capped at 99%
            ([0x10, 0x6C, 0x81], 100, True),   # 4204 mV ext power FULL -> 100%
            ([0x0F, 0x7B, 0x82], 76, False),   # 3963 mV ext power NOT_CHARGING -> 76%
        )
        for params, expected_pct, expected_chg in cases:
            with self.subTest(params=params):
                responder = _hidpp20_responder(
                    slot=0xFF,
                    name="G903 Wired/Wireless Gaming Mouse",
                    device_type=3,
                    unit_id=b"\x90\x30\xC0\x86",
                    features={L.F_VOLTAGE: (6, {0: params})},
                )
                statuses, bus = self._poll(rows, {long_path: responder})
                self.assertEqual(len(statuses), 1)
                st = statuses[0]
                self.assertEqual(
                    (st.key, st.level, st.charging, st.approx, st.kind, st.via),
                    ("logitech:9030C086", expected_pct, expected_chg, "estimated from voltage", "mouse", ""),
                )
                # Direct wired mouse queries slot 0xFF ONLY (never receiver slots 1..6).
                self.assertEqual({w[1] for _, w in bus.writes}, {0xFF})
                # All long requests are exact 20B Report 0x11 on FF00:0002; zero register writes on short_path.
                self.assertFalse(any(p == short_path for p, _ in bus.writes))
                self.assertTrue(any(w[2] == 0x00 and (w[3] >> 4) == 0x00 and w[4:6] == b"\x10\x01" for _, w in bus.writes))
                self.assertTrue(any(w[2] == 6 and (w[3] >> 4) == 0x00 for _, w in bus.writes))

        # Bad frames / error reply / sub-2500 mV on 046D:C086 rejected cleanly
        for bad_val in ([0x09, 0xC3, 0x00], [0x00, 0x00, 0x81], 0x05):
            with self.subTest(bad_val=bad_val):
                bad_resp = _hidpp20_responder(
                    slot=0xFF,
                    name="G903 Wired/Wireless Gaming Mouse",
                    device_type=3,
                    features={L.F_VOLTAGE: (6, {0: bad_val})},
                )
                bad_statuses, _ = self._poll(rows, {long_path: bad_resp})
                self.assertEqual(bad_statuses, [])


if __name__ == "__main__":
    unittest.main()

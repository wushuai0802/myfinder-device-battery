"""Offline unit tests for 093A:522C/622C Incott & AULA SC900/SC900PRO battery support."""
from __future__ import annotations

import pathlib
import sys
import threading
import types
import unittest
from unittest import mock

ENGINE = pathlib.Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import hid_guard
import known_ids
import server
from providers import incott


def _make_info(
    pid: int = 0x522C,
    product: str = "incott 8K wireless mouse",
    manufacturer: str = "Pixart Imaging, Inc.",
    interface_number: int = 3,
    usage_page: int = 0xFF05,
    usage: int = 0x0001,
    *,
    in_len: int = 33,
    out_len: int = 33,
    feat_len: int = 9,
    in_sizes: dict | None = None,
    out_sizes: dict | None = None,
    feat_sizes: dict | None = None,
    path: bytes | None = None,
    physical: str = r"pnp:usb\vid_093a&pid_522c\test1",
) -> dict:
    return {
        "vendor_id": 0x093A,
        "product_id": pid,
        "manufacturer_string": manufacturer,
        "product_string": product,
        "interface_number": interface_number,
        "usage_page": usage_page,
        "usage": usage,
        "path": path if path is not None else f"\\\\?\\hid#vid_093a&pid_{pid:04x}&mi_{interface_number:02d}#1".encode("ascii"),
        "physical_id": physical,
        "input_report_length": in_len,
        "output_report_length": out_len,
        "feature_report_length": feat_len,
        "input_report_sizes": {"9": 33} if in_sizes is None else in_sizes,
        "output_report_sizes": {"9": 33} if out_sizes is None else out_sizes,
        "feature_report_sizes": {"9": 9} if feat_sizes is None else feat_sizes,
    }


def _pad33(hex_prefix: str) -> bytes:
    raw = bytes.fromhex(hex_prefix)
    return raw + bytes(max(0, 33 - len(raw)))


class _FakeHidDevice:
    def __init__(self, reads=None, pace_event=None):
        self.opened = []
        self.writes = []
        self.features = []
        self.closed = False
        self._reads = list(reads or [])
        self._pace_event = pace_event

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        payload = bytes(data)
        self.writes.append(payload)
        return len(payload)

    def send_feature_report(self, data):
        payload = bytes(data)
        self.features.append(payload)
        return len(payload)

    def get_feature_report(self, report_id, length):
        self.features.append(("get", report_id, length))
        return b""

    def read(self, length, timeout_ms=0):
        if self._reads:
            item = self._reads.pop(0)
            if item is None and self._pace_event is not None:
                self._pace_event.wait(timeout=1.0)
                return b""
            return item
        return b""

    def close(self):
        self.closed = True


class SweepIncottTests(unittest.TestCase):
    def test_identity_and_collection_gates_zero_writes_on_mismatch(self):
        for allowed in (
            "incott 8K wireless mouse",
            "  INCOTT G23 Pro  ",
            "SC900",
            "SC900PRO",
            "SC900 Pro",
            "AULA SC900",
            "AULA SC900PRO",
            "AULA SC900 Pro",
        ):
            with self.subTest(allowed=allowed):
                self.assertTrue(incott.product_allowed(allowed))
                self.assertEqual(server.recognized_candidate_count("incott", [_make_info(product=allowed)]), 1)

        for blocked in (
            "LB-M9PRO",
            "IYX AM35.68",
            "SC900 V2",
            "SC900MAX",
            "Wireless Mouse",
            "Wireless Gaming Mouse",
            "Generic 8K Wireless Mouse",
            "",
            None,
        ):
            with self.subTest(blocked=blocked):
                self.assertFalse(incott.product_allowed(blocked))
                self.assertEqual(server.recognized_candidate_count("incott", [_make_info(product=blocked)]), 0)

        # Unverified shared 093A:522C receivers, unproven descriptors, missing parent, and duplicates must not open.
        sc900_col01 = _make_info(
            product="SC900", interface_number=2, path=b"col01", in_sizes={"8": 33}, out_sizes={"8": 33}, feat_len=0, feat_sizes={}
        )
        sc900_col02 = _make_info(product="SC900", interface_number=2, path=b"col02")
        rejected_inventories = (
            [_make_info(product="LB-M9PRO")],
            [_make_info(product="IYX AM35.68")],
            [_make_info(product="SC900", in_sizes={"9": 8}, in_len=8)],
            [_make_info(product="SC900", in_sizes={"8": 33})],
            [_make_info(product="SC900", in_sizes={})],
            [_make_info(product="SC900", physical="collection:unproven")],
            [_make_info(product="SC900", usage_page=0xFF00)],
            [sc900_col02, _make_info(product="SC900", interface_number=2, path=b"col02-dup")],
        )
        for inv in rejected_inventories:
            with self.subTest(inv=inv):
                fake = _FakeHidDevice()
                backend = types.SimpleNamespace(device=lambda: fake)
                provider = incott.IncottProvider()
                try:
                    with mock.patch.dict(sys.modules, {"hid": backend}), \
                            mock.patch.object(incott, "hid", backend), \
                            mock.patch.object(hid_guard, "_hid_mod", backend), \
                            mock.patch.object(incott.hidlist, "enumerate", return_value=inv):
                        self.assertEqual(provider.poll(), [])
                    self.assertEqual(fake.opened, [])
                    self.assertEqual(fake.writes, [])
                    self.assertEqual(fake.features, [])
                finally:
                    provider.close()

        # #1358 SC900 dual FF05:0001 (col01 0x08 + col02 0x09) picks only col02.
        provider = incott.IncottProvider()
        self.addCleanup(provider.close)
        self.assertIs(provider._pick([sc900_col01, sc900_col02]), sc900_col02)
        self.assertIs(provider._pick([sc900_col02, sc900_col01]), sc900_col02)

    def test_parse_packed_battery_valid_captures_and_boundaries(self):
        # Exact OpenMouse 8-byte captures and 33-byte Windows-padded forms
        self.assertEqual(incott.parse_packed_battery(bytes.fromhex("09 5F 10 04 00 0F 0F 10")), (95, False))
        self.assertEqual(incott.parse_packed_battery(bytes.fromhex("09 E1 10 04 00 0F 0F 10")), (97, True))
        self.assertEqual(incott.parse_packed_battery(_pad33("09 5F 10 04 00 0F 0F 10")), (95, False))
        self.assertEqual(incott.parse_packed_battery(_pad33("09 E1 10 04 00 0F 0F 10")), (97, True))
        # Boundary values: 1%, 100% discharging & charging across valid DPI stages (0..5) and polling indices (0..6)
        self.assertEqual(incott.parse_packed_battery(bytes([0x09, 1, 0x00]) + bytes(5)), (1, False))
        self.assertEqual(incott.parse_packed_battery(bytes([0x09, 100, 0x56]) + bytes(5)), (100, False))
        self.assertEqual(incott.parse_packed_battery(bytes([0x09, 129, 0x24]) + bytes(30)), (1, True))
        self.assertEqual(incott.parse_packed_battery(bytes([0x09, 228, 0x41]) + bytes(62)), (100, True))

    def test_parse_packed_battery_rejects_bad_frames(self):
        bad_frames = (
            bytes.fromhex("08 5F 10 04 00 0F 0F 10"),          # wrong report id
            bytes.fromhex("0A 5F 10 04 00 0F 0F 10"),          # wrong report id
            bytes.fromhex("09 00 10 04 00 0F 0F 10"),          # 0% asleep/ignored
            bytes.fromhex("09 80 10 04 00 0F 0F 10"),          # 0% charging invalid
            bytes.fromhex("09 65 10 04 00 0F 0F 10"),          # 101% discharging invalid
            bytes.fromhex("09 7F 10 04 00 0F 0F 10"),          # 127 invalid
            bytes.fromhex("09 E5 10 04 00 0F 0F 10"),          # 101% charging (229) invalid
            bytes.fromhex("09 FF 10 04 00 0F 0F 10"),          # 255 invalid
            bytes.fromhex("09 5F 60 04 00 0F 0F 10"),          # dpi stage >= 6 invalid
            bytes.fromhex("09 5F 07 04 00 0F 0F 10"),          # polling index > 6 invalid
            bytes.fromhex("09 5F 3C 04 00 0F 0F 10"),          # legacy 60% byte (low nibble 12 > 6) rejected
            bytes.fromhex("09 5F 10 04 00 0F 0F"),             # 7B < 8B
            bytes([0x09, 0x5F, 0x10]) + bytes(63),             # 66B > 65B
            [0x09, True, 0x10, 0, 0, 0, 0, 0],                 # bool element
            [0x09, 95, 0x10, 0, 0, 0, 0, 256],                 # out-of-range element
            None,
        )
        for frame in bad_frames:
            with self.subTest(frame=frame):
                self.assertIsNone(incott.parse_packed_battery(frame))

    def test_poll_incott_2508_and_aula_sc900_zero_write_passive(self):
        cases = (
            ("incott 8K wireless mouse", "incott 8K wireless mouse", _pad33("09 5F 10 04 00 0F 0F 10"), 95, False),
            ("incott 8K wireless mouse", "incott 8K wireless mouse", _pad33("09 E1 10 04 00 0F 0F 10"), 97, True),
            ("SC900", "AULA SC900", _pad33("09 5F 10 04 00 0F 0F 10"), 95, False),
            ("SC900PRO", "AULA SC900PRO", _pad33("09 E1 10 04 00 0F 0F 10"), 97, True),
            ("SC900PRO", "AULA SC900PRO", _pad33("09 01 24 04 00 0F 0F 10"), 1, False),
        )
        for prod, expected_name, pkt, expected_lvl, expected_chg in cases:
            with self.subTest(prod=prod, expected_lvl=expected_lvl, expected_chg=expected_chg):
                info = _make_info(product=prod)
                fake = _FakeHidDevice(reads=[pkt])
                backend = types.SimpleNamespace(device=lambda: fake)
                provider = incott.IncottProvider()
                try:
                    with mock.patch.dict(sys.modules, {"hid": backend}), \
                            mock.patch.object(incott, "hid", backend), \
                            mock.patch.object(hid_guard, "_hid_mod", backend), \
                            mock.patch.object(incott.hidlist, "enumerate", return_value=[info]):
                        with hid_guard.guard_hid_context("incott", allowed_paths=(info["path"],)):
                            statuses = provider.poll()
                    self.assertEqual(len(statuses), 1)
                    st = statuses[0]
                    self.assertEqual(st.name, expected_name)
                    self.assertEqual(st.level, expected_lvl)
                    self.assertEqual(st.charging, expected_chg)
                    self.assertTrue(st.charging_known)
                    self.assertEqual(st.verification_level, "C")
                    self.assertTrue(st.unconfirmed)
                    self.assertEqual(fake.opened, [info["path"]])
                    self.assertEqual(fake.writes, [])
                    self.assertEqual(fake.features, [])
                finally:
                    provider.close()
                self.assertTrue(fake.closed)

    def test_sc900_rejects_legacy_zero_charge_frame_and_bad_packets(self):
        info = _make_info(product="SC900")
        bad_pkts = [_pad33("09 00 50 00 00 00 00 00"), _pad33("09 80 10 00 00 00 00 00"), _pad33("08 5F 10 00 00 00 00 00")]
        fake = _FakeHidDevice(reads=bad_pkts)
        backend = types.SimpleNamespace(device=lambda: fake)
        provider = incott.IncottProvider()
        try:
            with mock.patch.dict(sys.modules, {"hid": backend}), \
                    mock.patch.object(incott, "hid", backend), \
                    mock.patch.object(hid_guard, "_hid_mod", backend), \
                    mock.patch.object(incott.hidlist, "enumerate", return_value=[info]):
                self.assertEqual(provider.poll(), [])
            self.assertEqual(fake.opened, [info["path"]])
            self.assertEqual(fake.writes, [])
            self.assertEqual(fake.features, [])
        finally:
            provider.close()

    def test_ambiguous_first_packet_waits_for_an_unambiguous_layout(self):
        provider = incott.IncottProvider()
        stop = threading.Event()
        ambiguous = _pad33("09 01 24 04 00 0F 0F 10")
        for unit, sample, expected in (("packed", "09 02 24 04 00 0F 0F 10", (1, False)),
                                       ("legacy", "09 00 50 00 00 00 00 00", (36, True))):
            provider._gen[unit] = 1
            decode = lambda packet: provider._decode_packet(unit, 1, stop, "auto", packet)
            self.assertIsNone(decode(ambiguous))
            self.assertNotIn(unit, provider._layout)
            self.assertIsNotNone(decode(_pad33(sample)))
            self.assertEqual(decode(ambiguous), expected)

    def test_auto_layout_lock_disambiguates_one_percent_packed_vs_legacy_charging(self):
        info = _make_info(product="incott 8K wireless mouse")

        # Packed unit sees 2% discharging -> locks packed -> 1% (09 01 24) stays 1% discharging (not 36% charging)
        pace = threading.Event()
        fake_packed = _FakeHidDevice(reads=[_pad33("09 02 24 04 00 0F 0F 10"), None, _pad33("09 01 24 04 00 0F 0F 10")], pace_event=pace)
        backend_packed = types.SimpleNamespace(device=lambda: fake_packed)
        provider = incott.IncottProvider()
        try:
            with mock.patch.dict(sys.modules, {"hid": backend_packed}), \
                    mock.patch.object(incott, "hid", backend_packed), \
                    mock.patch.object(hid_guard, "_hid_mod", backend_packed), \
                    mock.patch.object(incott.hidlist, "enumerate", return_value=[info]):
                first = provider.poll()
                self.assertEqual([(s.level, s.charging) for s in first], [(2, False)])
                pace.set()
                # Wait briefly for reader thread to consume third packet.
                for _ in range(20):
                    second = provider.poll()
                    if second and second[0].level == 1:
                        break
                    threading.Event().wait(0.01)
                self.assertEqual([(s.level, s.charging) for s in second], [(1, False)])
        finally:
            pace.set()
            provider.close()

        # Legacy unit sees 71% discharging (09 00 47) -> locks legacy -> 09 01 32 stays 50% charging (not 1% discharging)
        pace2 = threading.Event()
        fake_legacy = _FakeHidDevice(reads=[_pad33("09 00 47 00 00 00 00 00"), None, _pad33("09 01 32 00 00 00 00 00")], pace_event=pace2)
        backend_legacy = types.SimpleNamespace(device=lambda: fake_legacy)
        provider2 = incott.IncottProvider()
        try:
            with mock.patch.dict(sys.modules, {"hid": backend_legacy}), \
                    mock.patch.object(incott, "hid", backend_legacy), \
                    mock.patch.object(hid_guard, "_hid_mod", backend_legacy), \
                    mock.patch.object(incott.hidlist, "enumerate", return_value=[info]):
                first = provider2.poll()
                self.assertEqual([(s.level, s.charging) for s in first], [(71, False)])
                pace2.set()
                for _ in range(20):
                    second = provider2.poll()
                    if second and second[0].level == 50:
                        break
                    threading.Event().wait(0.01)
                self.assertEqual([(s.level, s.charging) for s in second], [(50, True)])
        finally:
            pace2.set()
            provider2.close()

        # 09 01 00 ... (raw[2] == 0 invalid for legacy) immediately locks packed and decodes (1, False)
        fake_zero_dpi_poll = _FakeHidDevice(reads=[_pad33("09 01 00 04 00 0F 0F 10")])
        backend_zero = types.SimpleNamespace(device=lambda: fake_zero_dpi_poll)
        provider3 = incott.IncottProvider()
        try:
            with mock.patch.dict(sys.modules, {"hid": backend_zero}), \
                    mock.patch.object(incott, "hid", backend_zero), \
                    mock.patch.object(hid_guard, "_hid_mod", backend_zero), \
                    mock.patch.object(incott.hidlist, "enumerate", return_value=[info]):
                res = provider3.poll()
                self.assertEqual([(s.level, s.charging) for s in res], [(1, False)])
        finally:
            provider3.close()

    def test_2883_pixart_pair_supports_packed_report_too(self):
        target = _make_info(
            product="Wireless Gaming Mouse",
            manufacturer="PIXART",
            interface_number=2,
            path=b"col02",
        )
        sibling = _make_info(
            product="Wireless Gaming Mouse",
            manufacturer="PIXART",
            interface_number=2,
            path=b"col01",
            in_sizes={"8": 33},
            out_sizes={"8": 33},
            feat_len=0,
            feat_sizes={},
        )
        fake = _FakeHidDevice(reads=[_pad33("09 5F 10 04 00 0F 0F 10")])
        backend = types.SimpleNamespace(device=lambda: fake)
        provider = incott.IncottProvider()
        try:
            with mock.patch.dict(sys.modules, {"hid": backend}), \
                    mock.patch.object(incott, "hid", backend), \
                    mock.patch.object(hid_guard, "_hid_mod", backend), \
                    mock.patch.object(incott.hidlist, "enumerate", return_value=[sibling, target]):
                card, = provider.poll()
            self.assertEqual((card.name, card.level, card.charging), ("2.4G 无线鼠标（093A:522C）", 95, False))
            self.assertEqual((fake.opened, fake.writes, fake.features), ([b"col02"], [], []))
        finally:
            provider.close()

    def test_passive_contract_and_shared_522c_unindexed(self):
        self.assertIn("incott", hid_guard.PASSIVE_READ_ONLY_PROVIDERS)
        self.assertIn((0x093A, 0x522C), known_ids.SHARED_UNINDEXED)

    def test_casefold_grouping_bool_descriptors_inventory_and_reader_isolation(self):
        # None enumerate / non-dict / unhashable / bool usage / NUL-path / mixed-case dup never open
        provider = incott.IncottProvider()
        try:
            with mock.patch.object(incott.hidlist, "enumerate", return_value=None):
                self.assertEqual(provider.poll(), [])

            bad_inv = [
                None,
                "bad",
                {"vendor_id": 0x093A, "product_id": [0x522C]},
                _make_info(product="incott 8K wireless mouse", usage=True),
                _make_info(product="incott 8K wireless mouse", path=b"bad\x00path"),
                _make_info(product="incott 8K wireless mouse", path="   "),
                _make_info(product="incott 8K wireless mouse", path=bytearray(b"unhashable")),
                {**_make_info(product="incott 8K wireless mouse"), "physical_id": "COLLECTION:bad"},
                # Mixed-case duplicate parent must collapse into one ambiguous group
                {**_make_info(product="incott 8K wireless mouse", path=b"p1"), "physical_id": r"pnp:usb\vid_093a&pid_522c\u1"},
                {**_make_info(product="incott 8K wireless mouse", path=b"p2"), "physical_id": r"PNP:USB\VID_093A&PID_522C\U1"},
            ]
            fake = _FakeHidDevice(reads=[_pad33("09 5F 10 04 00 0F 0F 10")])
            backend = types.SimpleNamespace(device=lambda: fake)
            with mock.patch.dict(sys.modules, {"hid": backend}), \
                    mock.patch.object(incott, "hid", backend), \
                    mock.patch.object(hid_guard, "_hid_mod", backend), \
                    mock.patch.object(incott.hidlist, "enumerate", return_value=bad_inv):
                self.assertEqual(provider.poll(), [])
            self.assertEqual(fake.opened, [])

            # Reader thread ignores bool/malformed frames without crashing and accepts next valid frame
            fake_bad_then_good = _FakeHidDevice(reads=[[0x09, True, 0x10] + [0] * 30, _pad33("09 5F 10 04 00 0F 0F 10")])
            backend_bg = types.SimpleNamespace(device=lambda: fake_bad_then_good)
            good_info = _make_info(product="incott 8K wireless mouse")
            with mock.patch.dict(sys.modules, {"hid": backend_bg}), \
                    mock.patch.object(incott, "hid", backend_bg), \
                    mock.patch.object(hid_guard, "_hid_mod", backend_bg), \
                    mock.patch.object(incott.hidlist, "enumerate", return_value=[good_info]):
                res = provider.poll()
                if not res:
                    for _ in range(15):
                        threading.Event().wait(0.01)
                        res = provider.poll()
                        if res:
                            break
            self.assertEqual(len(res), 1)
            self.assertEqual((res[0].level, res[0].charging), (95, False))
        finally:
            provider.close()


if __name__ == "__main__":
    unittest.main()

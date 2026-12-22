"""Offline regression tests for v1.4.3-beta.1 Wave 3 devices:
- GANSS GS3104T-PRO & GS3108T-PRO (05AC:024F MI_03 FF60:0061, #1270 / #1776)
- Incott GHERO / G23 / G24 wireless mouse (093A:522C / 622C FF05:0001 passive, #1517)
"""
from __future__ import annotations

import pathlib
import sys
import types
import unittest
from unittest import mock

ENGINE = pathlib.Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import hid_guard
import known_ids
import server
from providers import aula_keyboard, incott


def _make_f108_reply(level: int) -> bytes:
    buf = [0x20, 0x01, 0x00, level] + [0] * 27
    buf.append(sum(buf) & 0xFF)
    return bytes(buf)


def _ganss_info(product: str = "GS3104T-PRO 2.4G", interface: int = 3, *, proven: bool = True) -> dict:
    info = {
        "vendor_id": 0x05AC,
        "product_id": 0x024F,
        "usage_page": 0xFF60,
        "usage": 0x0061,
        "interface_number": interface,
        "product_string": product,
        "path": f"\\\\?\\hid#vid_05ac&pid_024f&mi_0{interface}#1".encode("ascii"),
        "physical_id": "pnp:usb\\vid_05ac&pid_024f\\ganss1",
    }
    if proven:
        info.update(
            input_report_length=33,
            output_report_length=33,
            input_report_sizes={"0": 33},
            output_report_sizes={"0": 33},
        )
    return info


def _incott_info(
    pid: int = 0x522C,
    product: str = "incott 8K wireless mouse",
    usage_page: int = 0xFF05,
    usage: int = 0x0001,
    *,
    in_len: int = 33,
    sizes: dict | None = None,
    physical: str = "pnp:usb\\vid_093a&pid_522c\\incott1",
) -> dict:
    info = {
        "vendor_id": 0x093A,
        "product_id": pid,
        "usage_page": usage_page,
        "usage": usage,
        "interface_number": 1,
        "product_string": product,
        "path": f"\\\\?\\hid#vid_093a&pid_{pid:04x}&mi_01&col03#1".encode("ascii"),
        "physical_id": physical,
        "input_report_length": in_len,
        "input_report_sizes": {"9": 33} if sizes is None else sizes,
    }
    return info


class _FakeHidDevice:
    def __init__(self, reads=None):
        self.opened = []
        self.writes = []
        self.features = []
        self.closed = False
        self._reads = list(reads or [])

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

    def read(self, length, timeout_ms=0):
        if self._reads:
            return self._reads.pop(0)
        return b""

    def close(self):
        self.closed = True


class GanssKeyboardWave3Tests(unittest.TestCase):
    def test_ganss_gs3104t_and_gs3108t_mi03_reads_battery(self):
        for product, expected_name, pct in (
            ("GS3104T-PRO 2.4G", "GANSS GS3104T-PRO", 85),
            ("GS3108T-PRO 2.4G", "GANSS GS3108T-PRO", 62),
            ("GS3075T 2.4G", "GANSS GS3075T", 73),
        ):
            with self.subTest(product=product):
                fake = _FakeHidDevice(reads=[_make_f108_reply(pct)])
                infos = [
                    _ganss_info(product, interface=3),
                    _ganss_info(product, interface=4),  # sibling MI_04 must be ignored
                ]
                provider = aula_keyboard.AulaKeyboardProvider()
                with mock.patch.object(aula_keyboard.hidlist, "enumerate", return_value=infos), \
                     mock.patch("battery_hid.hidlist.enumerate", return_value=infos), \
                     mock.patch("battery_hid.hid", types.SimpleNamespace(device=lambda: fake)):
                    statuses = provider.poll()
                self.assertEqual(len(statuses), 1)
                self.assertEqual(statuses[0].name, expected_name)
                self.assertEqual(statuses[0].level, pct)
                self.assertTrue(statuses[0].online)
                self.assertEqual(statuses[0].verification_level, "C")
                self.assertEqual(fake.writes, [bytes(aula_keyboard.F108_REQUEST)])
                self.assertEqual(fake.opened, [infos[0]["path"]])

    def test_ganss_non_mi03_rejected_zero_io(self):
        fake = _FakeHidDevice()
        infos = [_ganss_info("GS3104T-PRO 2.4G", interface=4)]
        provider = aula_keyboard.AulaKeyboardProvider()
        with mock.patch.object(aula_keyboard.hidlist, "enumerate", return_value=infos), \
             mock.patch("battery_hid.hidlist.enumerate", return_value=infos), \
             mock.patch("battery_hid.hid", types.SimpleNamespace(device=lambda: fake)):
            statuses = provider.poll()
        self.assertEqual(statuses, [])
        self.assertEqual(fake.opened, [])
        self.assertEqual(fake.writes, [])

    def test_ganss_recognized_by_server_candidate_count(self):
        infos = [_ganss_info("GS3104T-PRO 2.4G", interface=3)]
        self.assertEqual(server.recognized_candidate_count("aula_keyboard", infos), 1)
        unrelated = [_ganss_info("Other Keyboard 2.4G", interface=3)]
        self.assertEqual(server.recognized_candidate_count("aula_keyboard", unrelated), 0)


class IncottWave3Tests(unittest.TestCase):
    def test_2883_exact_pixart_siblings(self):
        target = dict(_incott_info(), product_string="Wireless Gaming Mouse", manufacturer_string="PIXART",
                      interface_number=2, output_report_length=33, output_report_sizes={"9": 33},
                      feature_report_length=9, feature_report_sizes={"9": 9})
        sibling = dict(target, path=b"col01", input_report_sizes={"8": 33}, output_report_sizes={"8": 33},
                       feature_report_length=0, feature_report_sizes={})
        provider = incott.IncottProvider()
        self.addCleanup(provider.close)
        for rows in ([sibling, target], [target, sibling]):
            self.assertIs(provider._pick(rows), target)
        named = dict(target, product_string="Incott G23")
        self.assertIs(provider._pick([dict(sibling, product_string="Incott G23"), named]), named)
        for rows in ([target], [sibling, target, sibling], [sibling, dict(target, feature_report_sizes={})],
                     [target, dict(sibling, physical_id="elsewhere")]):
            self.assertIsNone(provider._pick(rows))
        fake = _FakeHidDevice(reads=[bytes([9, 0, 63]) + bytes(30)])
        backend = types.SimpleNamespace(device=lambda: fake)
        with mock.patch.dict(sys.modules, {"hid": backend}), mock.patch.object(incott, "hid", backend), \
                mock.patch.object(hid_guard, "_hid_mod", backend), \
                mock.patch.object(incott.hidlist, "enumerate", return_value=[sibling, target]):
            card, = provider.poll()
        self.assertEqual((card.name, card.level), ("2.4G 无线鼠标（093A:522C）", 63))
        self.assertEqual((fake.opened, fake.writes, fake.features), ([target["path"]], [], []))

    def test_parse_battery_charging_and_discharging(self):
        self.assertEqual(incott.parse_battery(bytes([0x09, 0x00, 80, 0x00, 0x00] + [0] * 28)), (80, False))
        self.assertEqual(incott.parse_battery(bytes([0x09, 0x01, 60, 0x00, 0x00] + [0] * 28)), (60, True))
        self.assertEqual(incott.parse_battery(bytes([0x09, 0x01, 100, 0x00, 0x00] + [0] * 60)), (100, True))
        self.assertIsNone(incott.parse_battery(bytes([0x09, 0x00, 0, 0x00, 0x00] + [0] * 28)))
        self.assertIsNone(incott.parse_battery(bytes([0x09, 0x00, 101, 0x00, 0x00] + [0] * 28)))
        self.assertIsNone(incott.parse_battery(bytes([0x09, 0x02, 50, 0x00, 0x00] + [0] * 28)))
        self.assertIsNone(incott.parse_battery(bytes([0x08, 0x00, 50, 0x00, 0x00] + [0] * 28)))
        self.assertIsNone(incott.parse_battery(bytes([0x09, 0x00, 50] + [0] * 29)))  # 32B < 33B
        self.assertIsNone(incott.parse_battery(bytes([0x09, 0x00, 50] + [0] * 63)))  # 66B > 65B

    def test_product_allowed_and_server_candidate_count(self):
        self.assertTrue(incott.product_allowed("incott 8K wireless mouse"))
        self.assertTrue(incott.product_allowed("  INCOTT G23 Pro  "))
        self.assertFalse(incott.product_allowed("Wireless Mouse"))
        self.assertFalse(incott.product_allowed(""))
        self.assertFalse(incott.product_allowed(None))

        incott_inv = [_incott_info(0x522C, "incott 8K wireless mouse")]
        other_inv = [_incott_info(0x522C, "Generic 8K Wireless Mouse")]
        self.assertEqual(server.recognized_candidate_count("incott", incott_inv), 1)
        self.assertEqual(server.recognized_candidate_count("incott", other_inv), 0)

    def test_reports_proven(self):
        self.assertTrue(incott.reports_proven(_incott_info(in_len=33, sizes={"9": 33})))
        self.assertTrue(incott.reports_proven(_incott_info(in_len=65, sizes={"9": 33, "1": 8})))
        self.assertFalse(incott.reports_proven(_incott_info(in_len=32, sizes={"9": 33})))
        self.assertFalse(incott.reports_proven(_incott_info(in_len=33, sizes={"9": 32})))
        self.assertFalse(incott.reports_proven(_incott_info(in_len=33, sizes={"0": 33})))
        self.assertFalse(incott.reports_proven(_incott_info(in_len=33, sizes={})))

    def test_non_incott_093a_522c_excluded_zero_io(self):
        fake = _FakeHidDevice()
        fake_hid_mod = types.SimpleNamespace(device=lambda: fake)
        provider = incott.IncottProvider()
        try:
            with mock.patch.dict(sys.modules, {"hid": fake_hid_mod}), \
                 mock.patch.object(incott.hidlist, "enumerate", return_value=[_incott_info(0x522C, "Other Brand Mouse")]), \
                 mock.patch.object(incott, "hid", fake_hid_mod), \
                 mock.patch.object(hid_guard, "_hid_mod", fake_hid_mod):
                self.assertEqual(provider.poll(), [])
            self.assertEqual(fake.opened, [])
            self.assertEqual(fake.writes, [])
        finally:
            provider.close()

    def test_passive_listener_receives_report_and_blocks_writes(self):
        info = _incott_info(0x522C, "incott 8K wireless mouse")
        packet = bytes([0x09, 0x01, 75, 0x00, 0x00] + [0] * 28)
        fake = _FakeHidDevice(reads=[packet])
        fake_hid_mod = types.SimpleNamespace(device=lambda: fake)
        provider = incott.IncottProvider()
        try:
            with mock.patch.dict(sys.modules, {"hid": fake_hid_mod}), \
                 mock.patch.object(incott.hidlist, "enumerate", return_value=[info]), \
                 mock.patch.object(incott, "hid", fake_hid_mod), \
                 mock.patch.object(hid_guard, "_hid_mod", fake_hid_mod):
                with hid_guard.guard_hid_context("incott", allowed_paths=(info["path"],)):
                    statuses = provider.poll()
            self.assertEqual(len(statuses), 1)
            st = statuses[0]
            self.assertEqual(st.name, "incott 8K wireless mouse")
            self.assertEqual(st.level, 75)
            self.assertTrue(st.charging)
            self.assertTrue(st.charging_known)
            self.assertTrue(st.online)
            self.assertEqual(st.verification_level, "C")
            self.assertEqual(fake.opened, [info["path"]])
            self.assertEqual(fake.writes, [])
            self.assertEqual(fake.features, [])

            # Verify hid_guard enforces strict zero-write policy for incott.
            self.assertIn("incott", hid_guard.PASSIVE_READ_ONLY_PROVIDERS)
            guarded = hid_guard.GuardedHidDevice(
                _FakeHidDevice(),
                hid_guard.policy_for("incott", allowed_paths=(info["path"],)),
            )
            with self.assertRaises(hid_guard.HidWriteBlockedError):
                guarded.write(b"\x09\x00\x00")
            with self.assertRaises(hid_guard.HidWriteBlockedError):
                guarded.send_feature_report(b"\x09\x00\x00")
        finally:
            provider.close()
        self.assertTrue(fake.closed)

    def test_known_ids_keeps_shared_522c_unindexed_and_gates_622c(self):
        index = known_ids.build_index()
        incott_entries = [d for d in index["devices"] if d.get("provider") == "incott"]
        pids = {(d["vendorId"], d["productId"]) for d in incott_entries}
        self.assertNotIn((0x093A, 0x522C), pids)
        self.assertIn((0x093A, 0x622C), pids)
        entry_622c = next(d for d in incott_entries if d["productId"] == 0x622C)
        self.assertTrue(entry_622c["requiresModelMatch"])


if __name__ == "__main__":
    unittest.main()

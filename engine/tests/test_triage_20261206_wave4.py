"""Offline regression tests for 2026-12-06 Triage Wave 4 fixes & device adaptations."""
from __future__ import annotations

from pathlib import Path
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(ENGINE))
sys.path.insert(0, str(ENGINE / "tests"))
import _hidstub  # noqa: F401,E402

import families  # noqa: E402
import server  # noqa: E402
from providers import airpods_ble, aula_keyboard, bluetooth, fa6x_passive  # noqa: E402


class _FakeDev:
    def __init__(self, reads=()):
        self.reads = list(reads)
        self.writes = []
        self.closed = False

    def open_path(self, path):
        self.opened = path

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def read(self, size, timeout_ms=0):
        return list(self.reads.pop(0)) if self.reads else []

    def close(self):
        self.closed = True


class Wave4AirPodsBleTests(unittest.TestCase):
    def test_apple_vid_pid_regex_matches_both_bt_sig_0001_and_usb_if_0002(self):
        m1 = airpods_ble._APPLE_VID_PID_RE.search(r"BTHENUM\{0000111E}_VID&0001004C_PID&2014\7&123")
        m2 = airpods_ble._APPLE_VID_PID_RE.search(r"BTHENUM\{0000111E}_VID&0002004C_PID&2024\7&456")
        self.assertIsNotNone(m1)
        self.assertIsNotNone(m2)
        self.assertEqual(m1.group(1), "2014")
        self.assertEqual(m2.group(1), "2024")
        self.assertIsNotNone(airpods_ble._APPLE_VID_MARKER_RE.search("BTHENUM\\_VID&0002004C\\123"))
        # Pin WinRT TypedEventHandler<BluetoothLEAdvertisementWatcher, ReceivedEventArgs> IID.
        self.assertEqual(airpods_ble._WINRT_IID_HANDLER, "{90EB4ECA-D465-5EA0-A61C-033C8C5ECEF2}")

    def test_scan_error_records_diagnostic_and_backs_off(self):
        paired = [airpods_ble.AppleAudioDevice(name="AirPods Pro", pid=0x2014, connected=True, apple=True)]
        calls = []

        def boom():
            calls.append(1)
            raise RuntimeError("BLE watcher Start failed: 0x8007048F")

        now_t = [100.0]
        prov = airpods_ble.AirPodsBleProvider(
            paired_probe=lambda: paired,
            advert_scanner=boom,
            clock=lambda: now_t[0],
        )
        self.assertEqual(prov.poll(), [])
        self.assertTrue(any("backing off" in d for d in prov.diagnostics()))
        self.assertEqual(len(calls), 1)
        # During backoff, scanner is not called again.
        now_t[0] = 110.0
        self.assertEqual(prov.poll(), [])
        self.assertEqual(len(calls), 1)


class Wave4PhoneLinkBluetoothDedupeTests(unittest.TestCase):
    def test_bluetooth_collapses_same_container_and_generic_iphone_100_twin(self):
        # Case A: Same ContainerId (Classic HFP 93% + BLE GATT 100%)
        data_same_cid = {
            "devs": [
                {"id": r"BTHENUM\DEV_AA1122334455\7&1", "name": "iPhone", "status": "OK", "container": "cid-iphone-1"},
                {"id": r"BTHLE\DEV_BB1122334455\7&2", "name": "iPhone", "status": "OK", "container": "cid-iphone-1"},
            ],
            "props": [
                {"id": r"BTHENUM\DEV_AA1122334455\7&1", "key": bluetooth.K_BAT, "data": 93},
                {"id": r"BTHENUM\DEV_AA1122334455\7&1", "key": bluetooth.K_CONN, "data": True},
                {"id": r"BTHLE\DEV_BB1122334455\7&2", "key": bluetooth.K_BAT, "data": 100},
                {"id": r"BTHLE\DEV_BB1122334455\7&2", "key": bluetooth.K_CONN, "data": True},
            ],
            "aep": [],
        }
        res_a = bluetooth.group_devices(data_same_cid, [])
        self.assertEqual(len(res_a), 1)
        self.assertEqual((res_a[0].name, res_a[0].level), ("iPhone", 93))

        # Case B: Separate ContainerIds (rotating BLE RPA) with generic "iPhone" 93% + stuck 100%
        data_rpa = {
            "devs": [
                {"id": r"BTHENUM\DEV_AA1122334455\7&1", "name": "iPhone", "status": "OK"},
                {"id": r"BTHLE\DEV_CC9988776655\7&2", "name": "iPhone", "status": "OK"},
                {"id": r"BTHENUM\DEV_DD1122334455\7&3", "name": "WH-1000XM5", "status": "OK"},
            ],
            "props": [
                {"id": r"BTHENUM\DEV_AA1122334455\7&1", "key": bluetooth.K_BAT, "data": 93},
                {"id": r"BTHENUM\DEV_AA1122334455\7&1", "key": bluetooth.K_CONN, "data": True},
                {"id": r"BTHLE\DEV_CC9988776655\7&2", "key": bluetooth.K_BAT, "data": 100},
                {"id": r"BTHLE\DEV_CC9988776655\7&2", "key": bluetooth.K_CONN, "data": True},
                {"id": r"BTHENUM\DEV_DD1122334455\7&3", "key": bluetooth.K_BAT, "data": 100},
                {"id": r"BTHENUM\DEV_DD1122334455\7&3", "key": bluetooth.K_CONN, "data": True},
            ],
            "aep": [],
        }
        res_b = bluetooth.group_devices(data_rpa, [])
        self.assertEqual({(s.name, s.level) for s in res_b}, {("iPhone", 93), ("WH-1000XM5", 100)})

        # Case C: Null/base system ContainerId must NEVER merge unrelated devices, and
        # distinct-named TWS components in the same real ContainerId must remain separate.
        data_guard = {
            "devs": [
                {"id": r"BTHENUM\DEV_111111111111\7&1", "name": "Mouse A", "status": "OK", "container": "0000000000000000ffffffffffffffff"},
                {"id": r"BTHENUM\DEV_222222222222\7&2", "name": "Mouse A", "status": "OK", "container": "0000000000000000ffffffffffffffff"},
                {"id": r"BTHENUM\DEV_333333333333\7&3", "name": "Buds Left", "status": "OK", "container": "cid-tws-1"},
                {"id": r"BTHENUM\DEV_444444444444\7&4", "name": "Buds Right", "status": "OK", "container": "cid-tws-1"},
            ],
            "props": [
                {"id": r"BTHENUM\DEV_111111111111\7&1", "key": bluetooth.K_BAT, "data": 80},
                {"id": r"BTHENUM\DEV_111111111111\7&1", "key": bluetooth.K_CONN, "data": True},
                {"id": r"BTHENUM\DEV_222222222222\7&2", "key": bluetooth.K_BAT, "data": 90},
                {"id": r"BTHENUM\DEV_222222222222\7&2", "key": bluetooth.K_CONN, "data": True},
                {"id": r"BTHENUM\DEV_333333333333\7&3", "key": bluetooth.K_BAT, "data": 70},
                {"id": r"BTHENUM\DEV_333333333333\7&3", "key": bluetooth.K_CONN, "data": True},
                {"id": r"BTHENUM\DEV_444444444444\7&4", "key": bluetooth.K_BAT, "data": 75},
                {"id": r"BTHENUM\DEV_444444444444\7&4", "key": bluetooth.K_CONN, "data": True},
            ],
            "aep": [],
        }
        res_c = bluetooth.group_devices(data_guard, [])
        self.assertEqual(len(res_c), 4)

    def test_server_suppresses_bluetooth_phone_duplicates_when_phone_link_active(self):
        # Exact #2039 snapshot: 2x Bluetooth "iPhone" (93% & 100%) + Phone Link "iPhone666" (93%) + unrelated headset
        devices = [
            {"id": "bt:1", "name": "iPhone", "provider": "bluetooth", "kind": "device", "percent": 93, "online": True},
            {"id": "bt:2", "name": "iPhone", "provider": "bluetooth", "kind": "device", "percent": 100, "online": True},
            {"id": "phone_link:iPhone666", "name": "iPhone666", "provider": "phone_link", "kind": "phone", "percent": 93, "online": True},
            {"id": "bt:3", "name": "AirPods Pro", "provider": "bluetooth", "kind": "headset", "percent": 93, "online": True},
        ]
        kept, suppressed = server.suppress_bluetooth_phone_link_duplicates(devices)
        self.assertEqual([d["id"] for d in kept], ["phone_link:iPhone666", "bt:3"])
        self.assertEqual({s["id"] for s in suppressed}, {"bt:1", "bt:2"})
        self.assertTrue(all(s["reason"] == "bluetooth_phone_link_duplicate" for s in suppressed))

        # P0-2 regression: short phone name ("Mike") must NEVER hide "Mike's Buds" at 100% or within 10%,
        # and empty/1-char names must never match.
        safe_devices = [
            {"id": "phone_link:Mike", "name": "Mike", "provider": "phone_link", "kind": "phone", "percent": 82, "online": True},
            {"id": "bt:buds", "name": "Mike's Buds", "provider": "bluetooth", "kind": "device", "percent": 100, "online": True},
            {"id": "bt:short", "name": "M", "provider": "bluetooth", "kind": "device", "percent": 82, "online": True},
        ]
        kept2, suppressed2 = server.suppress_bluetooth_phone_link_duplicates(safe_devices)
        self.assertEqual(len(kept2), 3)
        self.assertEqual(suppressed2, [])


class Wave4InphicIn10UnnumberedTests(unittest.TestCase):
    def test_inphic_in10_ver_0016_unnumbered_00_5_reads_zero_writes(self):
        physical = r"pnp:usb\vid_1d57&pid_fa65\in10_2039"
        state = {
            "vendor_id": 0x1D57,
            "product_id": 0xFA65,
            "product_string": "Inphic IN10",
            "manufacturer_string": "Inphic",
            "release_number": 0x0016,
            "usage_page": 0x000A,
            "usage": 0x0000,
            "path": br"\\?\hid#vid_1d57&pid_fa65&mi_02&col03#in10",
            "physical_id": physical,
            "input_report_length": 5,
            "input_report_sizes": {"0": 5},
            "input_report_proof": "descriptor",
        }
        companion = {
            "vendor_id": 0x1D57,
            "product_id": 0xFA65,
            "product_string": "Inphic IN10",
            "manufacturer_string": "Inphic",
            "release_number": 0x0016,
            "usage_page": 0xFF00,
            "usage": 0x0001,
            "path": br"\\?\hid#vid_1d57&pid_fa65&mi_02&col04#in10",
            "physical_id": physical,
        }
        fake = _FakeDev(reads=[
            bytes([0x03, 0x93, 0x40, 0x02, 0x64]),  # synthetic full rejected
            bytes([0x03, 0x93, 0x40, 0x01, 0x45]),  # 69% real
        ])
        prov = fa6x_passive.Fa6xPassiveProvider()
        with patch.object(fa6x_passive.hid, "device", return_value=fake), \
                patch.object(fa6x_passive.hidlist, "enumerate", return_value=[companion, state]):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging_known), (69, False))
        self.assertEqual(fake.writes, [])
        prov.close()


class Wave4AulaF108ProDualFf60Tests(unittest.TestCase):
    def test_f108pro_dongle_disambiguates_mi03_from_mi04_ff60(self):
        physical = r"pnp:usb\vid_05ac&pid_024f\f108pro_2076"
        mi03 = {
            "vendor_id": 0x05AC,
            "product_id": 0x024F,
            "product_string": "F108Pro Dongle",
            "usage_page": 0xFF60,
            "usage": 0x0061,
            "interface_number": 3,
            "input_report_length": 33,
            "output_report_length": 33,
            "input_report_sizes": {"0": 33},
            "output_report_sizes": {"0": 33},
            "physical_id": physical,
            "path": b"f108-mi03",
        }
        mi04 = dict(mi03, interface_number=4, input_report_length=65, output_report_length=65,
                    input_report_sizes={"0": 65}, output_report_sizes={"0": 65}, path=b"f108-mi04")
        prov = aula_keyboard.AulaF108ProProvider()
        picked = prov._pick([mi03, mi04])
        self.assertIsNotNone(picked)
        self.assertEqual(picked["path"], b"f108-mi03")
        # Duplicate MI_03 must still fail closed.
        mi03_dup = dict(mi03, path=b"f108-mi03-dup")
        self.assertIsNone(prov._pick([mi03, mi03_dup]))


class Wave4XiberiaFamilyTests(unittest.TestCase):
    def test_k02s_pro_36f9_c001_and_10d6_4801_select_ff90_constant_output(self):
        # 1) #2035 K02S PRO (36F9:C001)
        c001_phys = r"pnp:usb\vid_36f9&pid_c001\k02spro"
        c001_ff90 = {
            "vendor_id": 0x36F9,
            "product_id": 0xC001,
            "product_string": "K02S PRO",
            "usage_page": 0xFF90,
            "usage": 0x0001,
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"85": 64},
            "output_report_sizes": None,
            "output_constant_only": True,
            "physical_id": c001_phys,
            "path": b"k02s-ff90",
        }
        chosen, notes = families.select([c001_ff90])
        self.assertEqual(len(chosen), 1, notes)
        self.assertEqual((chosen[0][0].id, chosen[0][1].name), ("xiberia_k03s_c001", "XIBERIA K02S Pro"))

        # 2) #2230/#2363 XIBERIA 36F9:F039 S21GS & 36F9:C009 K03S select FF90 constant output
        # while companion FF82 is ignored; retired 10D6:4801 stays excluded (zero sends).
        for rx_pid, prod, want_name in (
            (0xF039, "S21GS", "XIBERIA S21GS"),
            (0xC009, "XIBERIA K03S", "XIBERIA K03S"),
        ):
            with self.subTest(rx_pid=hex(rx_pid), prod=prod):
                phys = rf"pnp:usb\vid_36f9&pid_{rx_pid:04x}\act1"
                ff90 = {
                    "vendor_id": 0x36F9,
                    "product_id": rx_pid,
                    "product_string": prod,
                    "usage_page": 0xFF90,
                    "usage": 0x0001,
                    "input_report_length": 64,
                    "output_report_length": 64,
                    "input_report_sizes": {"85": 64},
                    "output_report_sizes": None,
                    "output_constant_only": True,
                    "physical_id": phys,
                    "path": b"36f9-ff90",
                }
                ff82 = {
                    "vendor_id": 0x36F9,
                    "product_id": rx_pid,
                    "product_string": prod,
                    "usage_page": 0xFF82,
                    "usage": 0x0001,
                    "input_report_length": 64,
                    "output_report_length": 64,
                    "input_report_sizes": {"65": 64},
                    "output_report_sizes": {"65": 64},
                    "physical_id": phys,
                    "path": b"36f9-ff82",
                }
                chosen2, notes2 = families.select([ff82, ff90])
                self.assertEqual(len(chosen2), 1, notes2)
                self.assertEqual((chosen2[0][0].id, chosen2[0][1].name, chosen2[0][2]["path"]),
                                 ("xiberia_actions_4801", want_name, b"36f9-ff90"))

        # 2026-12-15: only "XIBERIA K03S" is re-enabled on 10D6:4801 (#2864).
        for prod in ("K02BS", "XIBERIA WG500S", "S21GS", "K01S", "K03S", "XIBERIA K03S PRO"):
            retired_ff90 = {
                "vendor_id": 0x10D6,
                "product_id": 0x4801,
                "product_string": prod,
                "usage_page": 0xFF90,
                "usage": 0x0001,
                "input_report_length": 64,
                "output_report_length": 64,
                "input_report_sizes": {"85": 64},
                "output_report_sizes": None,
                "output_constant_only": True,
                "physical_id": r"pnp:usb\vid_10d6&pid_4801\act1",
                "path": b"10d6-ff90",
            }
            chosen_retired, _ = families.select([retired_ff90])
            self.assertEqual(chosen_retired, [])
        k03s_ff90 = dict(retired_ff90, product_string="XIBERIA K03S")
        chosen_k03s, notes_k03s = families.select([k03s_ff90])
        self.assertEqual(len(chosen_k03s), 1, notes_k03s)
        self.assertEqual((chosen_k03s[0][0].id, chosen_k03s[0][1].name),
                         ("xiberia_actions_4801", "XIBERIA K03S"))


if __name__ == "__main__":
    unittest.main()

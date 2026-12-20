"""Offline unit tests for Black Shark JoyBuds Plus passive BLE reader (#3493)."""
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import hid_guard
import known_ids
from providers import airpods_ble, blackshark_joybuds_ble as jb


def _adv(l_raw, r_raw, c_raw, identity=b"\x01\x02\x03\x04\x05\x06", header=jb.HEADER_PREFIX, rtype=jb.RECORD_TYPE):
    return header + identity + bytes([rtype, l_raw, r_raw, c_raw]) + b"\x00" * 12


def _dongle(pid=0x4255, phys=r"pnp:usb\vid_3654&pid_4255\unit1"):
    return {
        "vendor_id": jb.VID,
        "product_id": pid,
        "product_string": "DaiLingG4",
        "path": b"fake-joybuds-path",
        "physical_id": phys,
    }


class BlackSharkJoyBudsBleTests(unittest.TestCase):
    def test_parse_legacy_and_bit7_charging_firmware(self):
        legacy = jb.parse_joybuds_advert(_adv(0x5C, 0x5E, 0x4D), rssi=-50, observed_at=10.0)
        self.assertIsNotNone(legacy)
        self.assertEqual((legacy.left, legacy.right, legacy.case), (92, 94, 77))
        self.assertEqual((legacy.left_charging, legacy.right_charging, legacy.case_charging), (False, False, False))

        new_fw = jb.parse_joybuds_advert(_adv(0xE4, 0xE4, 0x2C), rssi=-50, observed_at=11.0)
        self.assertIsNotNone(new_fw)
        self.assertEqual((new_fw.left, new_fw.right, new_fw.case), (100, 100, 44))
        self.assertEqual((new_fw.left_charging, new_fw.right_charging, new_fw.case_charging), (True, True, False))
        lvl, chg, buds = jb.summarize_joybuds_top_level(new_fw)
        self.assertEqual((lvl, chg), (100, True))
        self.assertEqual(buds["case"], 44)
        self.assertFalse(buds["caseCharging"])

    def test_zero_slot_becomes_none_and_invalid_frames_rejected(self):
        partial = jb.parse_joybuds_advert(_adv(0x00, 0x80, 0x32), rssi=-55, observed_at=1.0)
        self.assertIsNotNone(partial)
        self.assertEqual((partial.left, partial.right, partial.case), (None, None, 50))
        self.assertEqual((partial.left_charging, partial.right_charging, partial.case_charging), (False, False, False))
        lvl, chg, _ = jb.summarize_joybuds_top_level(partial)
        self.assertEqual((lvl, chg), (50, False))

        for bad in (
            b"\x00" * 15,
            _adv(50, 50, 50, header=b"\x00\x01\x00\x00\x19\x21"),
            _adv(50, 50, 50, rtype=0x03),
            _adv(101, 50, 50),
            _adv(0x80 | 101, 50, 50),
            _adv(0, 0, 0),
            _adv(0x80, 0, 0),
        ):
            with self.subTest(bad=bad):
                self.assertIsNone(jb.parse_joybuds_advert(bad))

    def test_no_dongle_skips_ble_scan_completely(self):
        calls = []
        provider = jb.BlackSharkJoyBudsBleProvider(
            hid_probe=lambda vid: [],
            advert_scanner=lambda: calls.append(1) or [],
        )
        self.assertEqual(provider.poll(), [])
        self.assertEqual(calls, [])

    def test_rssi_and_identity_filter_neighbor_and_throttling_and_cache_expiry(self):
        now = [100.0]
        scans = [0]
        packets_by_scan = [
            [
                (1, -85, _adv(10, 10, 10, identity=b"\xaa" * 6)),  # too weak (< -75)
                (2, -70, _adv(20, 20, 20, identity=b"\xbb" * 6)),  # weaker than strongest - 15
                (3, -45, _adv(91, 93, 77, identity=b"\xcc" * 6)),  # local earbuds
            ],
        ]

        def scanner():
            scans[0] += 1
            return packets_by_scan.pop(0) if packets_by_scan else []

        provider = jb.BlackSharkJoyBudsBleProvider(
            hid_probe=lambda vid: [_dongle()] if vid == jb.VID else [],
            advert_scanner=scanner,
            clock=lambda: now[0],
            wall_clock=lambda: 1766217600.0 + now[0],
        )

        # First poll scans and emits local earbuds only
        out = provider.poll()
        self.assertEqual(len(out), 1)
        self.assertEqual(scans[0], 1)
        st = out[0]
        self.assertEqual((st.level, st.kind, st.online, st.cached, st.verification_level),
                         (91, "earbuds", True, False, "C"))
        self.assertEqual(st.buds["left"], 91)
        self.assertEqual(st.buds["right"], 93)
        self.assertEqual(st.buds["case"], 77)

        # Within 15s: reuses cache without re-scanning
        now[0] = 110.0
        out2 = provider.poll()
        self.assertEqual(scans[0], 1)
        self.assertEqual(out2[0].online, True)
        self.assertEqual(out2[0].cached, False)

        # > 15s triggers scan again; > 90s marks cached offline
        now[0] = 200.0
        out3 = provider.poll()
        self.assertEqual(scans[0], 2)
        self.assertEqual(len(out3), 1)
        self.assertEqual((out3[0].online, out3[0].cached, out3[0].level), (False, True, 91))

        # > 300s drops card completely (never reports 0%)
        now[0] = 405.0
        self.assertEqual(provider.poll(), [])

    def test_scan_failure_backs_off(self):
        now = [10.0]
        calls = [0]

        def failing_scan():
            calls[0] += 1
            raise RuntimeError("BT off")

        provider = jb.BlackSharkJoyBudsBleProvider(
            hid_probe=lambda vid: [_dongle()],
            advert_scanner=failing_scan,
            clock=lambda: now[0],
        )
        self.assertEqual(provider.poll(), [])
        self.assertEqual(calls[0], 1)
        now[0] = 40.0
        self.assertEqual(provider.poll(), [])
        self.assertEqual(calls[0], 1)
        now[0] = 75.0
        self.assertEqual(provider.poll(), [])
        self.assertEqual(calls[0], 2)

    def test_contract_and_known_ids_shared_unindexed(self):
        self.assertIn("blackshark_joybuds_ble", hid_guard.PASSIVE_READ_ONLY_PROVIDERS)
        self.assertTrue(callable(airpods_ble.scan_manufacturer_ble_adverts_windows))
        self.assertTrue(callable(airpods_ble._winrt_scan_apple_inproc))
        idx = known_ids.build_index()
        self.assertNotIn("blackshark_joybuds_ble", idx["unparsed"])
        self.assertFalse(any(d["vendorId"] == jb.VID and d["productId"] == 0x4255 for d in idx["devices"]))


if __name__ == "__main__":
    unittest.main()

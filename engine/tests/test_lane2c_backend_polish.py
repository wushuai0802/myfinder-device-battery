"""Lane 2-C backend high-value polish regression tests.

Purely offline: no physical HID handles, network calls, or credentials.
Covers:
1. Xiberia index01 primary read (retires false-100% 55 65 00 00) & K05S 0x00/0x03 charging (#3396/#3266/#2259/#3857/#4269/#4124)
2. MCHOSE A8A5:2255 YJX Protocol C (F0 30 01) routing while preserving EWEADN freq-c & static-100% guards (#4246/#4018/#4060/#2863/#3523/#4030)
3. Two-stage probeVendorIds + complete excludeProductIds for rongyuan, dareu_jm_24g_ext, mchose_qhw_wired, xiberia_actions_4801
4. ELAN 04F3:319A & built-in HIDI2C touchpad unadapted filtering without harming 04F3:026F (#4225/#4226)
5. VGN ZHOU (372E:10BB) Grade A promotion (#4175)
6. HyperX Cloud Flight 2 passive waiting diagnostic projection (#4249)
"""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
TESTS = Path(__file__).resolve().parent
for _p in (str(ENGINE), str(TESTS)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

import _hidstub  # noqa: F401, E402
import catalog  # noqa: E402
import diagnostics_projection as dp  # noqa: E402
import families  # noqa: E402
from families import runner  # noqa: E402
import hid_guard  # noqa: E402
import known_ids  # noqa: E402
from providers import mchose, vgn_zhou  # noqa: E402
import server  # noqa: E402
from test_devices_beta10_night import _FakeHidDev  # noqa: E402
from test_families import FakeDevice, collection, frame, poll  # noqa: E402


class XiberiaIndex01AndK05sTests(unittest.TestCase):
    def test_xiberia_and_actions_retire_false_100_and_use_index01_primary(self):
        loaded = families.load()
        for fid in ("xiberia", "xiberia_actions_4801"):
            fam = loaded[fid]
            with self.subTest(family=fid):
                self.assertEqual([r.name for r in fam.reads], ["battery_556501", "t10_status"])
                primary = fam.reads[0]
                self.assertEqual(primary.request, bytes([0x55, 0x65, 0x01]))
                self.assertEqual(runner.parse(primary.reply, frame("55 65 00 64")).kind, "rejected")
                dis = runner.parse(primary.reply, frame("55 65 3F 02"))
                self.assertEqual((dis.kind, dis.level, dis.charging), ("reading", 63, False))
                chg03 = runner.parse(primary.reply, frame("55 65 48 03"))
                self.assertEqual((chg03.kind, chg03.level, chg03.charging, chg03.charging_known), ("reading", 72, True, True))
                chg00 = runner.parse(primary.reply, frame("55 65 50 00"))
                self.assertEqual((chg00.kind, chg00.level, chg00.charging, chg00.charging_known), ("reading", 80, True, True))
                full = runner.parse(primary.reply, frame("55 65 64 04"))
                self.assertEqual((full.kind, full.level, full.charging), ("reading", 100, True))
                self.assertEqual(runner.parse(primary.reply, frame("55 65 00 1A")).kind, "asleep")

    def test_xiberia_k03s_c001_k05s_charging_00_and_03_variants(self):
        fam = families.load()["xiberia_k03s_c001"]
        reply = fam.reads[0].reply
        for state_hex, pct in (("03", 58), ("00", 81), ("04", 100)):
            with self.subTest(state=state_hex, pct=pct):
                out = runner.parse(reply, frame(f"55 65 {pct:02x} {state_hex}"))
                self.assertEqual((out.kind, out.level, out.charging, out.charging_known), ("reading", pct, True, True))
        # pct=0 placeholder must still be rejected
        for bad in ("55 65 00 03", "55 65 00 00", "55 65 00 02", "55 65 00 64"):
            self.assertEqual(runner.parse(reply, frame(bad)).kind, "rejected")


class MchoseA8A5YjxProtocolCTests(unittest.TestCase):
    def _f0_row(self, product, *, path=b"\\\\?\\hid#vid_a8a5&pid_2255&mi_02#yjx"):
        return {
            "vendor_id": 0xA8A5,
            "product_id": 0x2255,
            "product_string": product,
            "usage_page": 0xFF01,
            "usage": 0x0010,
            "interface_number": 2,
            "path": path,
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"240": 64},
            "output_report_sizes": {"240": 64},
        }

    def test_parse_g7_allow_f0_yjx_protocol_c_rules(self):
        # target 01 discharging 74%
        self.assertEqual(
            mchose.parse_g7(bytes([0xF0, 0x30, 0x01, 0, 0, 0, 0, 0, 74, 0]).ljust(64, b"\0"), allow_f0=True),
            (74, False),
        )
        # target 00 charging 88%
        self.assertEqual(
            mchose.parse_g7(bytes([0xF0, 0x30, 0x00, 0, 0, 0, 0, 0, 88, 1]).ljust(64, b"\0"), allow_f0=True),
            (88, True),
        )
        # Reject keyboard target 02, unknown target A5, invalid charging flag 02, 0% asleep, >100, and request echo
        bad_frames = [
            mchose.YJX_PROTOCOL_C_REQUEST,
            bytes([0xF0, 0x30, 0x01, 0, 0, 0, 0, 0, 0, 0]),
            bytes([0xF0, 0x30, 0x02, 0, 0, 0, 0, 0, 80, 0]).ljust(64, b"\0"),
            bytes([0xF0, 0x30, 0xA5, 0, 0, 0, 0, 0, 80, 0]).ljust(64, b"\0"),
            bytes([0xF0, 0x30, 0x01, 0, 0, 0, 0, 0, 80, 2]).ljust(64, b"\0"),
            bytes([0xF0, 0x30, 0x01, 0, 0, 0, 0, 0, 0, 1]).ljust(64, b"\0"),
            bytes([0xF0, 0x30, 0x01, 0, 0, 0, 0, 0, 101, 0]).ljust(64, b"\0"),
        ]
        for raw in bad_frames:
            with self.subTest(raw=raw[:10].hex()):
                self.assertIsNone(mchose.parse_g7(raw, allow_f0=True))

    def test_hid_guard_allows_yjx_protocol_c_request_on_mchose(self):
        pol = hid_guard.policy_for("mchose", allowed_paths=hid_guard.UNRESTRICTED_PATHS)
        self.assertIsNone(pol.write_validator(mchose.YJX_PROTOCOL_C_REQUEST))

    def test_non_eweadn_a8a5_f0_mouse_routes_to_yjx_protocol_c_only(self):
        echo = mchose.YJX_PROTOCOL_C_REQUEST
        kbd = bytes([0xF0, 0x30, 0x02, 0, 0, 0, 0, 0, 90, 0]).ljust(64, b"\0")
        reply = bytes([0xF0, 0x30, 0x01, 0, 0, 0, 0, 0, 67, 1]).ljust(64, b"\0")
        f0_col = self._f0_row("AJAZZ AJ159 2.4G")
        sibling_col = {
            "vendor_id": 0xA8A5,
            "product_id": 0x2255,
            "product_string": "AJAZZ AJ159 2.4G",
            "usage_page": 0xFF01,
            "usage": 0x0001,
            "interface_number": 2,
            "path": b"\\\\?\\hid#vid_a8a5&pid_2255&mi_02#other",
        }
        fake = _FakeHidDev(reads=[echo, kbd, reply])
        prov = mchose.MchoseProvider(running=lambda *_: False)
        with patch.object(mchose.hidlist, "enumerate", return_value=[sibling_col, f0_col]), \
                patch.object(mchose.hid, "device", return_value=fake), \
                patch.object(mchose.time, "sleep", return_value=None):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging), (67, True))
        self.assertEqual(fake.opened, [f0_col["path"]])
        self.assertEqual(fake.writes, [mchose.YJX_PROTOCOL_C_REQUEST])

    def test_eweadn_freq_c_and_static_full_products_stay_blocked_even_with_f0(self):
        for prod in ("EWEADN X23 Pro", "EWEADN E9", "V3Pro 2.4G", "ML MX301_2.4G"):
            with self.subTest(product=prod):
                row = self._f0_row(prod)
                self.assertFalse(mchose._is_yjx_f0_proven(row))
                prov = mchose.MchoseProvider(running=lambda *_: False)
                with patch.object(mchose.hidlist, "enumerate", return_value=[row]), \
                        patch.object(mchose.hid, "device", side_effect=AssertionError("must never open")):
                    self.assertEqual(prov.poll(), [])


class MatureFamilyProbeArbitrationTests(unittest.TestCase):
    def setUp(self):
        families.set_probe_enabled(False)
        self.addCleanup(families.set_probe_enabled, False)

    def test_non_family_pids_are_completely_excluded_from_all_four_probe_families(self):
        loaded = families.load()
        idx = known_ids.build_index()
        non_family = {}
        for row in idx["devices"]:
            if row["provider"] != "families":
                non_family.setdefault(row["vendorId"], set()).add(row["productId"])
        non_family[0x3837] |= set(mchose.LEGACY_3837_PIDS)

        expectations = {
            "rongyuan": (0x3151, 0x391D),
            "dareu_jm_24g_ext": (0x260D,),
            "mchose_qhw_wired": (0x3837,),
            "xiberia_actions_4801": (0x36F9,),
        }
        for fid, vids in expectations.items():
            fam = loaded[fid]
            self.assertEqual(fam.probe_vendor_ids, vids)
            for vid in vids:
                for pid in non_family.get(vid, ()):
                    with self.subTest(family=fid, vid=f"{vid:04X}", pid=f"{pid:04X}"):
                        self.assertIn(pid, fam.exclude_product_ids)
                        self.assertIsNone(fam.device_for(vid, pid, "Any Product", probe=True))

    def test_probe_stage_matches_unlisted_compatible_devices_and_respects_stage1_priority(self):
        cases = (
            (
                "rongyuan",
                collection(
                    vendor_id=0x3151, product_id=0x5999, product_string="New Rongyuan 2.4G",
                    usage_page=0xFFFF, usage=0x0002, path=b"ry-new",
                    physical_id=r"pnp:usb\vid_3151&pid_5999\rx",
                    input_report_length=0, output_report_length=0, feature_report_length=65,
                    input_report_sizes={}, output_report_sizes={}, feature_report_sizes={"0": 65},
                ),
            ),
            (
                "dareu_jm_24g_ext",
                collection(
                    vendor_id=0x260D, product_id=0x1999, product_string="Dareu New Mouse",
                    usage_page=0xFF02, usage=0x0002, path=b"dareu-new",
                    physical_id=r"pnp:usb\vid_260d&pid_1999\rx",
                    input_report_length=17, output_report_length=17,
                    input_report_sizes={"8": 17}, output_report_sizes={"8": 17},
                ),
            ),
            (
                "mchose_qhw_wired",
                collection(
                    vendor_id=0x3837, product_id=0x2999, product_string="MCHOSE New QHW",
                    usage_page=0xFF80, usage=0x0001, path=b"qhw-new",
                    physical_id=r"pnp:usb\vid_3837&pid_2999\kbd",
                    input_report_length=64, output_report_length=64,
                    input_report_sizes={"77": 64}, output_report_sizes={"77": 64},
                ),
            ),
            (
                "xiberia_actions_4801",
                collection(
                    vendor_id=0x36F9, product_id=0xF999, product_string="XIBERIA New Headset",
                    usage_page=0xFF90, usage=0x0001, path=b"xib-new",
                    physical_id=r"pnp:usb\vid_36f9&pid_f999\rx",
                    input_report_length=64, output_report_length=64,
                    input_report_sizes={"85": 64}, output_report_sizes=None, output_constant_only=True,
                ),
            ),
        )
        # With probe disabled, none are selected.
        for fid, row in cases:
            self.assertEqual(families.select([row])[0], [], fid)

        families.set_probe_enabled(True)
        for fid, row in cases:
            with self.subTest(family=fid):
                chosen, _ = families.select([row])
                self.assertEqual(len(chosen), 1)
                self.assertEqual(chosen[0][0].id, fid)

        # Stage-1 exact family (dareu_jm_24g 260D:1175) is never stolen by dareu_jm_24g_ext probe
        exact_dareu = collection(
            vendor_id=0x260D, product_id=0x1175, product_string="DAREU Receiver",
            usage_page=0xFF02, usage=0x0002, path=b"dareu-1175",
            physical_id=r"pnp:usb\vid_260d&pid_1175\rx",
            input_report_length=17, output_report_length=17,
            input_report_sizes={"8": 17}, output_report_sizes={"8": 17},
        )
        chosen_exact, _ = families.select([exact_dareu])
        self.assertEqual([f.id for f, _, _ in chosen_exact], ["dareu_jm_24g"])

        # Excluded YICHIP 3151:3020 is never probed even if it somehow exposed FFFF:0002
        yichip = dict(cases[0][1], product_id=0x3020, physical_id=r"pnp:usb\vid_3151&pid_3020\rx")
        self.assertEqual(families.select([yichip])[0], [])

        # Output=0B 36F9 headset fails closed even with probe enabled
        no_out = dict(cases[3][1], output_report_length=0, output_constant_only=False)
        self.assertEqual(families.select([no_out])[0], [])


class ElanTouchpadVgnZhouAndFlight2Tests(unittest.TestCase):
    def test_unadapted_filters_elan_319a_and_hidi2c_touchpads_but_keeps_04f3_026f_mouse(self):
        inventory = [
            # #4225/#4226 ELAN 04F3:319A built-in I2C touchpad
            {
                "vendor_id": 0x04F3,
                "product_id": 0x319A,
                "usage_page": 0x0001,
                "usage": 0x0002,
                "product_string": "HIDI2C Device",
                "physical_id": r"pnp:acpi\elan0678\4&1234",
                "path": rb"\\?\hid#ven_04f3&dev_319a&col01#1",
            },
            # Generic built-in ACPI/HIDI2C precision touchpad (different VID/PID, empty product_string)
            {
                "vendor_id": 0x06CB,
                "product_id": 0xCE08,
                "usage_page": 0x000D,
                "usage": 0x0005,
                "product_string": "",
                "physical_id": r"pnp:acpi\syna2ba6\4&5678",
                "path": rb"\\?\hid#syna2ba6&col02#1",
            },
            {
                "vendor_id": 0x06CB,
                "product_id": 0xCE08,
                "usage_page": 0x0001,
                "usage": 0x0002,
                "product_string": "",
                "physical_id": r"pnp:acpi\syna2ba6\4&5678",
                "path": rb"\\?\hid#syna2ba6&col01#1",
            },
            # 04F3:026F USB wireless mouse MUST NEVER be suppressed
            {
                "vendor_id": 0x04F3,
                "product_id": 0x026F,
                "usage_page": 0x0001,
                "usage": 0x0002,
                "product_string": "2.4G Wireless Receiver",
                "physical_id": r"pnp:usb\vid_04f3&pid_026f\mouse1",
                "path": rb"\\?\hid#vid_04f3&pid_026f&mi_01&col01#1",
            },
        ]
        rows = server.unadapted_devices(inventory, {})
        found = {(r["vendorId"], r["productId"]) for r in rows}
        self.assertEqual(found, {(0x04F3, 0x026F)})

    def test_vgn_zhou_grade_a_in_catalog_and_provider(self):
        catalog.load_catalog.cache_clear()
        level, _desc = catalog.verification_for("vgn_zhou")
        self.assertEqual(level, "A")
        self.assertIn("grade A", (vgn_zhou.__doc__ or ""))

    def test_hyperx_flight2_passive_waiting_and_failure_diagnostics_projection(self):
        self.assertIn("hyperx_flight2", dp.PROJECTED_DIAGNOSTIC_PROVIDERS)
        for raw, expected in dp.HYPERX_FLIGHT2_DIAGNOSTICS.items():
            self.assertLessEqual(len(expected), dp.READER_HEALTH_LIMIT, expected)
            entry = {}
            dp.apply_reader_diagnostics(entry, "hyperx_flight2", False, [raw], [])
            self.assertEqual(entry.get("diagnosticSummary"), expected)
            self.assertEqual(entry.get("diagnostics"), [raw])

        # Passive waiting is clearly distinguished from I/O failure
        wait_entry = {}
        dp.apply_reader_diagnostics(
            wait_entry, "hyperx_flight2", False,
            ["opened; receiving dongle heartbeats; awaiting headset battery push"], [],
        )
        fail_entry = {}
        dp.apply_reader_diagnostics(
            fail_entry, "hyperx_flight2", False,
            ["HyperX Flight 2 HID read failed"], [],
        )
        self.assertIn("awaiting battery push", wait_entry["diagnosticSummary"])
        self.assertIn("read failed", fail_entry["diagnosticSummary"])

        # Raw paths, serials, or exception text are strictly dropped (never leaked)
        leak_lines = [
            r"\\?\hid#vid_03f0&pid_0ac1#secret_serial",
            "OSError: Access is denied on C:\\Users\\foo",
        ]
        leak_entry = {}
        dp.apply_reader_diagnostics(leak_entry, "hyperx_flight2", False, leak_lines, [])
        self.assertEqual(leak_entry.get("diagnostics"), [])
        self.assertNotIn("diagnosticSummary", leak_entry)


if __name__ == "__main__":
    unittest.main()

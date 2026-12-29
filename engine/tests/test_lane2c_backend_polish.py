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

    def test_non_family_pids_are_completely_excluded_from_all_twenty_probe_families(self):
        loaded = families.builtin_families()
        idx = known_ids.build_index(include_packs=False)
        non_family = {}
        for row in idx["devices"]:
            if row["provider"] != "families":
                non_family.setdefault(row["vendorId"], set()).add(row["productId"])
        non_family[0x3837] |= set(mchose.LEGACY_3837_PIDS)

        expectations = {
            "rongyuan": (0x3151, 0x374A, 0x38EE, 0x391D, 0x39AB),
            "dareu_jm_24g_ext": (0x260D,),
            "mchose_qhw_wired": (0x3837,),
            "xiberia_actions_4801": (0x36F9,),
            "ajazz_aj200": (0x363C,),
            "aula_x5": (0x38A6,),
            "aula_headset_38a6": (0x38A6,),
            "aula_g9": (0x38A6,),
            "yjx_mouse_f0": (0xA8A4, 0xA8A7, 0xA8A9),
            "skn_ultralink_8k": (0x3434, 0x362D),
            "razer_blackshark_v3": (0x1532,),
            "vgn_compx_24g": (0x391D,),
            "vgn_ldms": (0x391D,),
            "vgn_ldms_64": (0x391D,),
            "fifine_ht6": (0x3142,),
            "savage_sg": (0x38C4,),
            "royal_kludge_mg6": (0x2E3C,),
            "akko_ff1c": (0x38EE,),
            "crociris_x7": (0x36F9,),
            "bytech_mouse_uni": (0x372E,),
        }
        explicit_exclude_families = ("rongyuan", "dareu_jm_24g_ext", "mchose_qhw_wired", "xiberia_actions_4801")
        for fid, vids in expectations.items():
            fam = loaded[fid]
            self.assertEqual(fam.probe_vendor_ids, vids, fid)
            for vid in vids:
                for pid in non_family.get(vid, ()):
                    with self.subTest(family=fid, vid=f"{vid:04X}", pid=f"{pid:04X}"):
                        if fid in explicit_exclude_families and vid in (0x3151, 0x391D, 0x260D, 0x3837, 0x36F9):
                            self.assertIn(pid, fam.exclude_product_ids)
                        self.assertIsNone(fam.device_for(vid, pid, "Any Product", probe=True))
        # Keychron Nordic 8K PIDs stay explicitly excluded on skn_ultralink_8k
        skn = loaded["skn_ultralink_8k"]
        for nordic_pid in (0x2801, 0xD05B, 0xD077, 0xD078):
            self.assertIn(nordic_pid, skn.exclude_product_ids)
            self.assertIsNone(skn.device_for(0x3434, nordic_pid, "Keychron Mouse", probe=True))

    def test_plan_b_probe_families_and_safety_guards(self):
        cases = (
            (
                "ajazz_aj200",
                collection(
                    vendor_id=0x363C, product_id=0xEE99, product_string="AJAZZ New Mouse",
                    usage_page=0xFFA0, usage=0x0002, path=b"aj-new",
                    physical_id=r"pnp:usb\vid_363c&pid_ee99\rx",
                    input_report_length=64, output_report_length=64,
                    input_report_sizes={"11": 64}, output_report_sizes={"11": 64},
                ),
            ),
            (
                "aula_x5",
                collection(
                    vendor_id=0x38A6, product_id=0x2F99, product_string="AULA New Mouse",
                    usage_page=0xFFA8, usage=0x0002, path=b"ax5-new",
                    physical_id=r"pnp:usb\vid_38a6&pid_2f99\rx",
                    input_report_length=64, output_report_length=64,
                    input_report_sizes={"10": 64}, output_report_sizes={"11": 64},
                ),
            ),
            (
                "aula_headset_38a6",
                collection(
                    vendor_id=0x38A6, product_id=0x0099, product_string="AULA New Headset",
                    usage_page=0xFF90, usage=0x0001, path=b"ahs-new",
                    physical_id=r"pnp:usb\vid_38a6&pid_0099\rx",
                    input_report_length=64, output_report_length=64,
                    input_report_sizes={"85": 64}, output_report_sizes={"85": 64},
                ),
            ),
            (
                "aula_g9",
                collection(
                    vendor_id=0x38A6, product_id=0x0098, product_string="AULA Passive Headset",
                    usage_page=0xFFAB, usage=0x0000, path=b"ag9-new",
                    physical_id=r"pnp:usb\vid_38a6&pid_0098\rx",
                    input_report_length=64, output_report_length=0,
                    input_report_sizes={"171": 64}, output_report_sizes={},
                ),
            ),
            (
                "yjx_mouse_f0",
                collection(
                    vendor_id=0xA8A7, product_id=0x2999, product_string="AJAZZ YJX Mouse",
                    usage_page=0xFF01, usage=0x0010, path=b"yjx-new",
                    physical_id=r"pnp:usb\vid_a8a7&pid_2999\rx",
                    input_report_length=64, output_report_length=64,
                    input_report_sizes={"240": 64}, output_report_sizes={"240": 64},
                ),
            ),
            (
                "skn_ultralink_8k",
                collection(
                    vendor_id=0x3434, product_id=0xD999, product_string="Keychron New Mouse",
                    usage_page=0xFFC1, usage=0x0001, path=b"kc-new",
                    physical_id=r"pnp:usb\vid_3434&pid_d999\rx",
                    input_report_length=64, output_report_length=64,
                    input_report_sizes={"180": 64}, output_report_sizes={"179": 64},
                ),
            ),
            (
                "skn_ultralink_8k",
                collection(
                    vendor_id=0x362D, product_id=0xD999, product_string="SKN New Mouse",
                    usage_page=0xFFC1, usage=0x0001, path=b"skn-new",
                    physical_id=r"pnp:usb\vid_362d&pid_d999\rx",
                    input_report_length=64, output_report_length=64,
                    input_report_sizes={"180": 64}, output_report_sizes={"179": 64},
                ),
            ),
            (
                "rongyuan",
                collection(
                    vendor_id=0x374A, product_id=0xA999, product_string="Valkyrie RY Keyboard",
                    usage_page=0xFFFF, usage=0x0002, path=b"ry-374a",
                    physical_id=r"pnp:usb\vid_374a&pid_a999\rx",
                    input_report_length=0, output_report_length=0, feature_report_length=65,
                    input_report_sizes={}, output_report_sizes={}, feature_report_sizes={"0": 65},
                ),
            ),
            (
                "rongyuan",
                collection(
                    vendor_id=0x38EE, product_id=0x0099, product_string="Akko RY Keyboard",
                    usage_page=0xFFFF, usage=0x0002, path=b"ry-38ee",
                    physical_id=r"pnp:usb\vid_38ee&pid_0099\rx",
                    input_report_length=0, output_report_length=0, feature_report_length=65,
                    input_report_sizes={}, output_report_sizes={}, feature_report_sizes={"0": 65},
                ),
            ),
            (
                "rongyuan",
                collection(
                    vendor_id=0x39AB, product_id=0x7999, product_string="Rongyuan New Receiver",
                    usage_page=0xFFFF, usage=0x0002, path=b"ry-39ab",
                    physical_id=r"pnp:usb\vid_39ab&pid_7999\rx",
                    input_report_length=0, output_report_length=0, feature_report_length=65,
                    input_report_sizes={}, output_report_sizes={}, feature_report_sizes={"0": 65},
                ),
            ),
            (
                "razer_blackshark_v3",
                collection(
                    vendor_id=0x1532, product_id=0x0599, product_string="Razer BlackShark New",
                    usage_page=0xFF14, usage=0x0001, path=b"bs-new",
                    physical_id=r"pnp:usb\vid_1532&pid_0599\rx",
                    input_report_length=64, output_report_length=64,
                    input_report_sizes={"2": 64}, output_report_sizes={"2": 64},
                ),
            ),
            (
                "vgn_compx_24g",
                collection(
                    vendor_id=0x391D, product_id=0x1999, product_string="VGN New Mouse",
                    usage_page=0xFF02, usage=0x0002, path=b"vgn-new",
                    physical_id=r"pnp:usb\vid_391d&pid_1999\rx",
                    input_report_length=17, output_report_length=17,
                    input_report_sizes={"8": 17}, output_report_sizes={"8": 17},
                ),
            ),
        )
        for fid, row in cases:
            self.assertEqual(families.select([row])[0], [], fid)

        families.set_probe_enabled(True)
        for fid, row in cases:
            with self.subTest(family=fid, vid=f"{row['vendor_id']:04X}"):
                chosen, _ = families.select([row])
                self.assertEqual(len(chosen), 1)
                self.assertEqual(chosen[0][0].id, fid)

        # 4C4A:9999 must NOT be probed by aula_headset_38a6, while 4C4A:4155 "AULA-G7Pro" stays Stage-1
        c4_unknown = collection(
            vendor_id=0x4C4A, product_id=0x9999, product_string="Unknown 4C4A",
            usage_page=0xFF90, usage=0x0001, path=b"4c4a-9999",
            physical_id=r"pnp:usb\vid_4c4a&pid_9999\rx",
            input_report_length=64, output_report_length=64,
            input_report_sizes={"85": 64}, output_report_sizes={"85": 64},
        )
        c4_g7pro = dict(c4_unknown, product_id=0x4155, product_string="AULA-G7Pro",
                        path=b"4c4a-4155", physical_id=r"pnp:usb\vid_4c4a&pid_4155\rx")
        self.assertEqual(families.select([c4_unknown])[0], [])
        self.assertEqual([f.id for f, _, _ in families.select([c4_g7pro])[0]], ["aula_headset_38a6"])

        # A8A5:2255 must NOT be probed by yjx_mouse_f0
        a8a5 = dict(cases[4][1], vendor_id=0xA8A5, product_id=0x2255,
                    physical_id=r"pnp:usb\vid_a8a5&pid_2255\rx")
        self.assertEqual(families.select([a8a5])[0], [])

        # 3434:D028 (keychron.py) and 3434:D05B (Nordic) stay blocked; 362D:D028 stays Stage-1
        kc_d028 = dict(cases[5][1], product_id=0xD028, physical_id=r"pnp:usb\vid_3434&pid_d028\rx")
        kc_nordic = dict(cases[5][1], product_id=0xD05B, physical_id=r"pnp:usb\vid_3434&pid_d05b\rx")
        skn_d028 = dict(cases[6][1], product_id=0xD028, physical_id=r"pnp:usb\vid_362d&pid_d028\rx")
        self.assertEqual(families.select([kc_d028])[0], [])
        self.assertEqual(families.select([kc_nordic])[0], [])
        self.assertEqual([f.id for f, _, _ in families.select([skn_d028])[0]], ["skn_ultralink_8k"])

        # Non-family provider pairs stay blocked even if they expose matching collections
        for blocked in (
            dict(cases[7][1], product_id=0xA301, physical_id=r"pnp:usb\vid_374a&pid_a301\rx"),
            dict(cases[10][1], product_id=0x00C1, physical_id=r"pnp:usb\vid_1532&pid_00c1\rx"),
            dict(cases[11][1], product_id=0x1A05, physical_id=r"pnp:usb\vid_391d&pid_1a05\rx"),
        ):
            self.assertEqual(families.select([blocked])[0], [])

        # Ambiguous cross-family probe on same 38A6:9999 device (FFA8:0002 + FF90:0001) refused
        ambig_a = dict(cases[1][1], product_id=0x9999, physical_id=r"pnp:usb\vid_38a6&pid_9999\rx")
        ambig_b = dict(cases[2][1], product_id=0x9999, physical_id=r"pnp:usb\vid_38a6&pid_9999\rx")
        chosen_ambig, notes = families.select([ambig_a, ambig_b])
        self.assertEqual(chosen_ambig, [])
        self.assertTrue(any("ambiguous vendor probes" in n for n in notes))

        # vgn_compx_24g runner: online gate + valid battery + asleep on byte[6]==00
        vgn_fam = families.builtin_families()["vgn_compx_24g"]
        gate_online = bytearray(17)
        gate_online[0], gate_online[1], gate_online[6] = 0x08, 0x03, 0x01
        gate_online[16] = (0x55 - sum(gate_online[:16])) & 0xFF
        bat_82 = bytearray(17)
        bat_82[0], bat_82[1], bat_82[6], bat_82[7] = 0x08, 0x04, 82, 0x00
        bat_82[16] = (0x55 - sum(bat_82[:16])) & 0xFF
        out = runner.run(FakeDevice([bytes(gate_online), bytes(bat_82)]), vgn_fam, vgn_fam.reads[0], clock=lambda: 0.0)
        self.assertEqual((out.kind, out.level, out.charging), ("reading", 82, False))

        # Non-echo asleep reply (byte[6]==00 with non-zero byte[7] so it is distinct from request echo)
        bat_zero = bytearray(17)
        bat_zero[0], bat_zero[1], bat_zero[6], bat_zero[7] = 0x08, 0x04, 0, 0x01
        bat_zero[16] = (0x55 - sum(bat_zero[:16])) & 0xFF
        out_asleep = runner.run(FakeDevice([bytes(gate_online), bytes(bat_zero)]), vgn_fam, vgn_fam.reads[0], clock=lambda: 0.0)
        self.assertEqual(out_asleep.kind, "asleep")

    def test_tier2_probe_families_and_safety_guards(self):
        cases = (
            (
                "vgn_ldms",
                collection(
                    vendor_id=0x391D, product_id=0x1998, product_string="VGN LDMS 33B",
                    usage_page=0xFFA0, usage=0x0002, path=b"ldms33-new",
                    physical_id=r"pnp:usb\vid_391d&pid_1998\rx",
                    input_report_length=33, output_report_length=33,
                    input_report_sizes={"160": 33}, output_report_sizes={"160": 33},
                ),
            ),
            (
                "vgn_ldms_64",
                collection(
                    vendor_id=0x391D, product_id=0x1997, product_string="VGN LDMS 64B",
                    usage_page=0xFFA0, usage=0x0002, path=b"ldms64-new",
                    physical_id=r"pnp:usb\vid_391d&pid_1997\rx",
                    input_report_length=64, output_report_length=64,
                    input_report_sizes={"161": 64}, output_report_sizes={"160": 64},
                ),
            ),
            (
                "fifine_ht6",
                collection(
                    vendor_id=0x3142, product_id=0x0099, product_string="FIFINE New Headset",
                    usage_page=0xFF90, usage=0x0001, path=b"ff-new",
                    physical_id=r"pnp:usb\vid_3142&pid_0099\rx",
                    input_report_length=64, output_report_length=64,
                    input_report_sizes={"85": 64}, output_report_sizes={"85": 64},
                ),
            ),
            (
                "savage_sg",
                collection(
                    vendor_id=0x38C4, product_id=0xC799, product_string="SAVAGE New Mouse",
                    usage_page=0xFF02, usage=0x0001, path=b"svg-new",
                    physical_id=r"pnp:usb\vid_38c4&pid_c799\rx",
                    input_report_length=65, output_report_length=65,
                    input_report_sizes={"0": 65}, output_report_sizes={"0": 65},
                ),
            ),
            (
                "royal_kludge_mg6",
                collection(
                    vendor_id=0x2E3C, product_id=0x00F9, product_string="RK New Mouse",
                    usage_page=0xFF00, usage=0x0001, path=b"rk-new",
                    physical_id=r"pnp:usb\vid_2e3c&pid_00f9\rx",
                    input_report_length=65, output_report_length=65,
                    input_report_sizes={"0": 65}, output_report_sizes={"0": 65},
                ),
            ),
            (
                "akko_ff1c",
                collection(
                    vendor_id=0x38EE, product_id=0x0098, product_string="Akko New Mouse",
                    usage_page=0xFF1C, usage=0x0092, path=b"akko-new",
                    physical_id=r"pnp:usb\vid_38ee&pid_0098\rx",
                    input_report_length=64, output_report_length=64,
                    input_report_sizes={"4": 64}, output_report_sizes={"4": 64},
                ),
            ),
            (
                "crociris_x7",
                collection(
                    vendor_id=0x36F9, product_id=0xAA99, product_string="CROCIRIS New Mouse",
                    usage_page=0xFF0A, usage=0x0001, path=b"croc-new",
                    physical_id=r"pnp:usb\vid_36f9&pid_aa99\rx",
                    input_report_length=65, output_report_length=65,
                    input_report_sizes={"0": 65}, output_report_sizes={"0": 65},
                ),
            ),
            (
                "bytech_mouse_uni",
                collection(
                    vendor_id=0x372E, product_id=0x10FF, product_string="MouseUni New",
                    interface_number=3,
                    usage_page=0xFF04, usage=0x0001, path=b"uni-new",
                    physical_id=r"pnp:usb\vid_372e&pid_10ff\rx",
                    input_report_length=64, output_report_length=64,
                    input_report_sizes={"8": 64}, output_report_sizes={"8": 64},
                ),
            ),
        )
        for fid, row in cases:
            self.assertEqual(families.select([row])[0], [], fid)

        families.set_probe_enabled(True)
        for fid, row in cases:
            with self.subTest(family=fid):
                chosen, _ = families.select([row])
                self.assertEqual(len(chosen), 1)
                self.assertEqual(chosen[0][0].id, fid)

        # Shared OEM 320F must NOT be probed by akko_ff1c (only 38EE is enabled)
        oem_320f = dict(cases[5][1], vendor_id=0x320F, product_id=0x9999,
                        physical_id=r"pnp:usb\vid_320f&pid_9999\rx")
        self.assertEqual(families.select([oem_320f])[0], [])

        # Non-family 372E:10BB (vgn_zhou) and wrong interface (MI_02) stay blocked
        zhou_372e = dict(cases[7][1], product_id=0x10BB, physical_id=r"pnp:usb\vid_372e&pid_10bb\rx")
        wrong_mi = dict(cases[7][1], interface_number=2, physical_id=r"pnp:usb\vid_372e&pid_10ff\mi2")
        self.assertEqual(families.select([zhou_372e])[0], [])
        self.assertEqual(families.select([wrong_mi])[0], [])

        # Stage-1 exact 391D:1A2A routes cleanly to vgn_ldms_64 (64B) or vgn_ldms (33B)
        f3_64 = dict(cases[1][1], product_id=0x1A2A, product_string="Falcon 3 Extreme",
                     physical_id=r"pnp:usb\vid_391d&pid_1a2a\rx64")
        f3_33 = dict(cases[0][1], product_id=0x1A2A, product_string="Falcon 3 Extreme",
                     physical_id=r"pnp:usb\vid_391d&pid_1a2a\rx33")
        self.assertEqual([f.id for f, _, _ in families.select([f3_64])[0]], ["vgn_ldms_64"])
        self.assertEqual([f.id for f, _, _ in families.select([f3_33])[0]], ["vgn_ldms"])

        # Stage-1 exact 36F9:AA20 beats cross-family exclusion from xiberia_actions_4801
        croc_aa20 = dict(cases[6][1], product_id=0xAA20, physical_id=r"pnp:usb\vid_36f9&pid_aa20\rx")
        self.assertEqual([f.id for f, _, _ in families.select([croc_aa20])[0]], ["crociris_x7"])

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
            # #4529 ASUS 0B05:0101 built-in HIDI2C touchpad with collection: physical_id
            {
                "vendor_id": 0x0B05,
                "product_id": 0x0101,
                "usage_page": 0x0001,
                "usage": 0x0002,
                "product_string": "HIDI2C Device",
                "physical_id": r"collection:\\?\hid#asue120b&col01#5&1234",
                "path": rb"\\?\hid#asue120b&col01#5&1234",
            },
            {
                "vendor_id": 0x0B05,
                "product_id": 0x0101,
                "usage_page": 0xFF00,
                "usage": 0x00C5,
                "product_string": "HIDI2C Device",
                "physical_id": r"collection:\\?\hid#asue120b&col01#5&1234",
                "path": rb"\\?\hid#asue120b&col02#5&1234",
            },
            # #4182 ELAN 04F3:3240 built-in I2C touchpad with collection: physical_id
            {
                "vendor_id": 0x04F3,
                "product_id": 0x3240,
                "usage_page": 0x0001,
                "usage": 0x0002,
                "product_string": "HIDI2C Device",
                "physical_id": r"collection:\\?\hid#ven_04f3&dev_3240&col01#5&5678",
                "path": rb"\\?\hid#ven_04f3&dev_3240&col01#5&5678",
            },
            # BLE peripheral MUST NEVER be suppressed even if product_string mentions HIDI2C
            {
                "vendor_id": 0x1234,
                "product_id": 0x5678,
                "usage_page": 0x0001,
                "usage": 0x0002,
                "product_string": "HIDI2C Device",
                "physical_id": r"collection:\\?\hid#{00001812-0000-1000-8000-00805f9b34fb}_dev_vid&021234_pid&5678#1",
                "path": rb"\\?\hid#{00001812-0000-1000-8000-00805f9b34fb}_dev_vid&021234_pid&5678#1",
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
        self.assertEqual(found, {(0x04F3, 0x026F), (0x1234, 0x5678)})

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

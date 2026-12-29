"""Lane C offline regression tests for Neon issue adaptations (Grade C builtin families).

Purely offline: no real HID handles, vendor binaries, or network calls.
Covers schema validation, zero cross-provider overlap, boundary/DFU exclusions,
fail-closed report proof, and simulated protocol replies for all 6 new and
7 extended builtin family JSON specs.
"""
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

REPO = Path(__file__).resolve().parents[1]
ENGINE = REPO / "engine"
for _p in (str(ENGINE), str(ENGINE / "tests"), str(REPO)):
    if _p not in sys.path:
        sys.path.insert(0, _p)

import _hidstub  # noqa: F401 -- keep offline tests isolated from real hidapi
import families
from families import runner
import known_ids
from providers import families as provider_module
from test_families import FakeDevice, collection, frame, poll


NEW_FAMILIES = (
    "rongyuan_mouse_402d",
    "cherry_pixiu75_ff1c",
    "mchose_qhw_wired",
    "yjx_mouse_f0",
    "asus_rog_harpe2_mini",
    "dareu_jm_24g_ext",
)

EXTENDED_FAMILIES = (
    "ninjutso_sora_v3",
    "rongyuan",
    "skn_ultralink_8k",
    "xiberia_actions_4801",
    "crociris_x7",
    "eweadn_beiyin",
    "vgn_v98pro_v3_wired",
)

ALL_TOUCHED_FAMILIES = NEW_FAMILIES + EXTENDED_FAMILIES


class UntouchableDevice:
    """Fake HID device that fails immediately if any I/O is attempted."""

    def __init__(self):
        self.calls = []

    def open_path(self, path):
        self.calls.append(("open_path", path))
        raise AssertionError(f"Unexpected HID open_path({path!r}) on excluded/unproven device")

    def write(self, data):
        self.calls.append(("write", bytes(data)))
        raise AssertionError("Unexpected HID write on excluded/unproven device")

    def read(self, length, timeout):
        self.calls.append(("read", length, timeout))
        raise AssertionError("Unexpected HID read on excluded/unproven device")

    def send_feature_report(self, data):
        self.calls.append(("send_feature_report", bytes(data)))
        raise AssertionError("Unexpected HID send_feature_report on excluded/unproven device")

    def get_feature_report(self, report_id, length):
        self.calls.append(("get_feature_report", report_id, length))
        raise AssertionError("Unexpected HID get_feature_report on excluded/unproven device")

    def close(self):
        self.calls.append(("close",))


def poll_family(family, rows, device, running=lambda names: False):
    provider = provider_module.FamiliesProvider(running=running)
    with patch.object(families, "families", return_value={family.id: family}):
        return poll(rows, device, provider=provider)


def jm_frame17(head_hex):
    raw = list(bytes.fromhex(head_hex).ljust(17, b"\0"))
    raw[16] = (0x55 - sum(raw[:16])) & 0xFF
    return raw


PROBE_ENABLED_FAMILIES = frozenset({
    "rongyuan",
    "dareu_jm_24g_ext",
    "mchose_qhw_wired",
    "xiberia_actions_4801",
    "yjx_mouse_f0",
    "skn_ultralink_8k",
    "crociris_x7",
})


class GlobalContractTests(unittest.TestCase):
    def test_loaded_from_worktree_and_all_touched_families_valid(self):
        self.assertTrue(
            Path(families.__file__).resolve().is_relative_to(ENGINE.resolve()),
            f"families imported from wrong tree: {families.__file__}",
        )
        loaded = families.load()
        for fid in ALL_TOUCHED_FAMILIES:
            with self.subTest(family=fid):
                self.assertIn(fid, loaded)
                fam = loaded[fid]
                self.assertEqual(fam.level, "C")
                if fid in PROBE_ENABLED_FAMILIES:
                    self.assertTrue(fam.probe)
                else:
                    self.assertFalse(fam.probe)
                self.assertFalse(fam.pins_ports)
                self.assertTrue(fam.source.get("evidence"))
                self.assertTrue(fam.source.get("license"))

    def test_zero_overlap_with_non_family_providers(self):
        loaded = families.load()
        index = known_ids.build_index()
        other_ids = {}
        for row in index["devices"]:
            if row["provider"] != "families":
                other_ids.setdefault((row["vendorId"], row["productId"]), set()).add(row["provider"])
        for fid in ALL_TOUCHED_FAMILIES:
            fam = loaded[fid]
            for dev in fam.devices:
                key = (f"{dev.vendor_id:04X}", f"{dev.product_id:04X}")
                with self.subTest(family=fid, vid=key[0], pid=key[1]):
                    self.assertNotIn(
                        key,
                        other_ids,
                        f"{fid} overlaps non-family provider {other_ids.get(key)}",
                    )


class RongyuanMouse402dTests(unittest.TestCase):
    def setUp(self):
        self.family = families.load()["rongyuan_mouse_402d"]
        self.read = self.family.reads[0]

    def _row(self, **changes):
        base = collection(
            vendor_id=0x3151,
            product_id=0x402D,
            product_string="AJAZZ 2.4G 8K",
            interface_number=2,
            usage_page=0xFFFF,
            usage=0x0002,
            path=b"ry-402d-mi02",
            physical_id=r"pnp:usb\vid_3151&pid_402d\recv",
            input_report_length=0,
            output_report_length=0,
            feature_report_length=65,
            input_report_sizes={},
            output_report_sizes={},
            feature_report_sizes={"0": 65},
        )
        base.update(changes)
        return base

    def test_discharging_charging_asleep_and_rejections(self):
        discharging = frame("00 01 00 48 01 00", 65)
        dev = FakeDevice([discharging])
        out = runner.run(dev, self.family, self.read, sleep=lambda _: None)
        self.assertEqual((out.kind, out.level, out.charging, out.charging_known), ("reading", 72, False, True))
        self.assertEqual(dev.feature_sets, [bytes.fromhex("00 F7").ljust(65, b"\0")])
        self.assertEqual(dev.feature_gets, [(0, 65)])

        charging = frame("00 01 00 55 01 01", 65)
        out2 = runner.run(FakeDevice([charging]), self.family, self.read, sleep=lambda _: None)
        self.assertEqual((out2.kind, out2.level, out2.charging), ("reading", 85, True))

        asleep = frame("00 01 00 00 01 00", 65)
        out3 = runner.run(FakeDevice([asleep]), self.family, self.read, sleep=lambda _: None)
        self.assertEqual(out3.kind, "asleep")

        for bad in (
            frame("00 01 01 50 01 00", 65),  # status byte != 00
            frame("00 01 00 50 00 00", 65),  # valid byte != 01
            frame("00 01 00 65 01 00", 65),  # percent = 101
        ):
            with self.subTest(bad=bad[:6]):
                res = runner.run(FakeDevice([bad]), self.family, self.read, sleep=lambda _: None)
                self.assertNotEqual(res.kind, "reading")

    def test_interface_filter_product_name_and_4026_exclusion(self):
        statuses, _ = poll_family(self.family, [self._row()], FakeDevice([frame("00 00 00 3E 01 00", 65)]))
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].charging), ("AJAZZ 2.4G 8K", 62, False))

        # Wrong interface (MI_01) must be ignored without I/O
        untouchable = UntouchableDevice()
        statuses_wrong_if, _ = poll_family(self.family, [self._row(interface_number=1)], untouchable)
        self.assertEqual(statuses_wrong_if, [])
        self.assertEqual(untouchable.calls, [])

        # Excluded wired echo PID 3151:4026 must never be touched
        self.assertIn(0x4026, self.family.exclude_product_ids)
        untouchable2 = UntouchableDevice()
        statuses_excl, _ = poll_family(self.family, [self._row(product_id=0x4026)], untouchable2)
        self.assertEqual(statuses_excl, [])
        self.assertEqual(untouchable2.calls, [])


class CherryPixiu75Tests(unittest.TestCase):
    def setUp(self):
        self.family = families.load()["cherry_pixiu75_ff1c"]
        self.read = self.family.reads[0]

    def test_dongle_and_cable_reading_charging_asleep(self):
        pids = {(d.vendor_id, d.product_id) for d in self.family.devices}
        self.assertEqual(pids, {(0x046A, 0x01E4), (0x046A, 0x01E2)})

        # byte 0=04, byte 3=1A, byte 8=65 (0x41), byte 9=00 (discharging)
        dev = FakeDevice([frame("04 00 00 1A 04 00 00 00 41 00", 64)])
        out = runner.run(dev, self.family, self.read, clock=lambda: 0.0)
        self.assertEqual((out.kind, out.level, out.charging, out.charging_known), ("reading", 65, False, True))
        self.assertEqual(dev.writes, [bytes.fromhex("04 00 00 1A 04").ljust(64, b"\0")])

        # Charging bit0 set (0x01 and 0x81)
        for flags in ("01", "81"):
            out_chg = runner.run(FakeDevice([frame(f"04 00 00 1A 04 00 00 00 5A {flags}", 64)]), self.family, self.read, clock=lambda: 0.0)
            self.assertEqual((out_chg.kind, out_chg.level, out_chg.charging), ("reading", 90, True))

        # Asleep (percent == 0, non-echo reply byte 4 = 0x00)
        out_asleep = runner.run(FakeDevice([frame("04 00 00 1A 00 00 00 00 00 00", 64)]), self.family, self.read, clock=lambda: 0.0)
        self.assertEqual(out_asleep.kind, "asleep")

        # Invalid command echo / out of range
        for bad in ("04 00 00 1B 04 00 00 00 50 00", "04 00 00 1A 04 00 00 00 65 00"):
            res = runner.run(FakeDevice([frame(bad, 64)]), self.family, self.read, clock=lambda: 0.0)
            self.assertNotEqual(res.kind, "reading")


class MchoseQhwWiredTests(unittest.TestCase):
    def setUp(self):
        self.family = families.load()["mchose_qhw_wired"]
        self.read = self.family.reads[0]

    def _row(self, pid=0x2025, name="MCHOSE G98 V3 (8K)"):
        return collection(
            vendor_id=0x3837,
            product_id=pid,
            product_string=name,
            usage_page=0xFF80,
            usage=0x0001,
            path=f"mchose-{pid:04x}".encode(),
            physical_id=rf"pnp:usb\vid_3837&pid_{pid:04x}\kbd",
            input_report_length=64,
            output_report_length=64,
            input_report_sizes={"77": 64},
            output_report_sizes={"77": 64},
        )

    def test_qhw_battery_states_and_stand_aside(self):
        # 4D 01 03 02 04 09 00 01 <charge> <pct>
        cases = (
            ("00", "2A", 42, False),
            ("01", "4D", 77, True),
            ("02", "64", 100, False),
        )
        for chg_hex, pct_hex, exp_pct, exp_chg in cases:
            with self.subTest(chg=chg_hex, pct=exp_pct):
                dev = FakeDevice([frame(f"4D 01 03 02 04 09 00 01 {chg_hex} {pct_hex}", 64)])
                out = runner.run(dev, self.family, self.read, clock=lambda: 0.0)
                self.assertEqual((out.kind, out.level, out.charging), ("reading", exp_pct, exp_chg))
                self.assertEqual(dev.writes, [bytes.fromhex("4D 01 03 00 04 09 00 01 0F").ljust(64, b"\0")])

        # Bad sequence byte (at 7 != 01) rejected
        bad = runner.run(FakeDevice([frame("4D 01 03 02 04 09 00 02 00 50", 64)]), self.family, self.read, clock=lambda: 0.0)
        self.assertNotEqual(bad.kind, "reading")

        # Vendor app coexist (#3416): default read-only battery poll runs with contended diagnostic;
        # per-device user opt-out (allowReadWithVendorApp=False) stands aside with zero I/O.
        import vendor_coexist
        row = self._row()
        device_key = f"families:{self.family.id}:{row['physical_id']}"
        vendor_coexist.reset()
        vendor_coexist.set_overrides({vendor_coexist.public_id(device_key): False})
        try:
            untouchable = UntouchableDevice()
            statuses, provider = poll_family(self.family, [row], untouchable, running=lambda names: "m hub.exe" in names)
            self.assertEqual(statuses, [])
            self.assertTrue(any("user chose to stand aside" in d for d in provider.diagnostics()), provider.diagnostics())
            self.assertEqual(untouchable.calls, [])
        finally:
            vendor_coexist.set_overrides({})
            vendor_coexist.reset()
        # Default coexist path reads next to vendor software with a contended diagnostic.
        try:
            dev = FakeDevice([frame("4D 01 03 02 04 09 00 01 00 55", 64)])
            statuses, provider = poll_family(self.family, [row], dev, running=lambda names: "m hub.exe" in names)
            self.assertTrue(any("reading with conflict backoff" in d for d in provider.diagnostics()), provider.diagnostics())
            self.assertEqual(len(statuses), 1)
            self.assertEqual(statuses[0].level, 85)
        finally:
            vendor_coexist.set_overrides({})
            vendor_coexist.reset()

    def test_all_18_bootloader_and_non_battery_pids_excluded_without_io(self):
        expected_excluded = {
            0x1012, 0x1017, 0x200F, 0x2010, 0x2019, 0x201F, 0x2022, 0x2024, 0x2026,
            0x3009, 0x300B, 0x3014, 0x301F, 0x3027, 0x3029, 0x3034, 0x303D, 0x6008,
        }
        self.assertEqual(self.family.probe_vendor_ids, (0x3837,))
        self.assertTrue(expected_excluded.issubset(set(self.family.exclude_product_ids)))
        for pid in sorted(expected_excluded):
            with self.subTest(pid=f"{pid:04X}"):
                untouchable = UntouchableDevice()
                statuses, _ = poll_family(self.family, [self._row(pid=pid, name="MCHOSE Update")], untouchable)
                self.assertEqual(statuses, [])
                self.assertEqual(untouchable.calls, [])


class YjxMouseF0Tests(unittest.TestCase):
    def setUp(self):
        self.family = families.load()["yjx_mouse_f0"]
        self.read = self.family.reads[0]

    def test_targets_charging_asleep_and_a8a5_not_claimed(self):
        listed = {(d.vendor_id, d.product_id) for d in self.family.devices}
        self.assertIn((0xA8A4, 0x2255), listed)
        self.assertIn((0xA8A7, 0x2213), listed)
        self.assertIn((0xA8A9, 0x2224), listed)
        self.assertNotIn((0xA8A5, 0x2255), listed)  # Owned by mchose provider

        # target 01 discharging (75%), target 00 charging (88%)
        dev1 = FakeDevice([frame("F0 30 01 00 00 00 00 00 4B 00", 64)])
        out1 = runner.run(dev1, self.family, self.read, clock=lambda: 0.0)
        self.assertEqual((out1.kind, out1.level, out1.charging), ("reading", 75, False))
        self.assertEqual(dev1.writes, [bytes.fromhex("F0 30 01").ljust(64, b"\0")])

        out2 = runner.run(FakeDevice([frame("F0 30 00 00 00 00 00 00 58 01", 64)]), self.family, self.read, clock=lambda: 0.0)
        self.assertEqual((out2.kind, out2.level, out2.charging), ("reading", 88, True))

        # Asleep (pct == 0, non-echo target 00 / status byte 7 = 01)
        out3 = runner.run(FakeDevice([frame("F0 30 01 00 00 00 00 01 00 00", 64)]), self.family, self.read, clock=lambda: 0.0)
        self.assertEqual(out3.kind, "asleep")

        # Keyboard target 0x02 or invalid charging flag 0x02 rejected
        for bad in ("F0 30 02 00 00 00 00 00 50 00", "F0 30 01 00 00 00 00 00 50 02"):
            res = runner.run(FakeDevice([frame(bad, 64)]), self.family, self.read, clock=lambda: 0.0)
            self.assertNotEqual(res.kind, "reading")


class AsusRogHarpe2MiniTests(unittest.TestCase):
    def setUp(self):
        self.family = families.load()["asus_rog_harpe2_mini"]
        self.read = self.family.reads[0]

    def test_report03_mi03_battery_and_interface_guard(self):
        # 03 12 07 00 00 <pct@5> 00 00 00 00 <chg@10>
        dev = FakeDevice([frame("03 12 07 00 00 44 00 00 00 00 00", 64)])
        out = runner.run(dev, self.family, self.read, clock=lambda: 0.0)
        self.assertEqual((out.kind, out.level, out.charging), ("reading", 68, False))
        self.assertEqual(dev.writes, [bytes.fromhex("03 12 07").ljust(64, b"\0")])

        for chg_hex in ("01", "02"):
            out_chg = runner.run(FakeDevice([frame(f"03 12 07 00 00 5C 00 00 00 00 {chg_hex}", 64)]), self.family, self.read, clock=lambda: 0.0)
            self.assertEqual((out_chg.kind, out_chg.level, out_chg.charging), ("reading", 92, True))

        out_asleep = runner.run(FakeDevice([frame("03 12 07 01 00 00 00 00 00 00 00", 64)]), self.family, self.read, clock=lambda: 0.0)
        self.assertEqual(out_asleep.kind, "asleep")

        # MI_02 ignored without I/O; MI_03 succeeds
        row = collection(
            vendor_id=0x0B05, product_id=0x1E32, product_string="ROG HARPE II ACE MINI",
            interface_number=2, usage_page=0xFF01, usage=0x0001, path=b"rog-mi02",
            physical_id=r"pnp:usb\vid_0b05&pid_1e32\mouse",
            input_report_length=64, output_report_length=64,
            input_report_sizes={"3": 64}, output_report_sizes={"3": 64},
        )
        untouchable = UntouchableDevice()
        self.assertEqual(poll_family(self.family, [row], untouchable)[0], [])
        self.assertEqual(untouchable.calls, [])

        row_mi03 = dict(row, interface_number=3, path=b"rog-mi03")
        statuses, _ = poll_family(self.family, [row_mi03], FakeDevice([frame("03 12 07 00 00 50 00 00 00 00 00", 64)]))
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].charging), ("ROG HARPE II ACE MINI", 80, False))


class DareuJm24gExtTests(unittest.TestCase):
    def setUp(self):
        loaded = families.load()
        self.base = loaded["dareu_jm_24g"]
        self.ext = loaded["dareu_jm_24g_ext"]
        self.read = self.ext.reads[0]

    def test_11_sibling_pids_disjoint_from_base_and_gate_battery(self):
        base_pids = {d.product_id for d in self.base.devices}
        ext_pids = {d.product_id for d in self.ext.devices}
        self.assertEqual(len(base_pids), 5)
        self.assertEqual(len(ext_pids), 11)
        self.assertEqual(base_pids & ext_pids, set())

        # Online gate -> battery 74% charging
        dev = FakeDevice([jm_frame17("08 03 00 00 00 01 01"), jm_frame17("08 04 00 00 00 02 4A 01")])
        out = runner.run(dev, self.ext, self.read, clock=lambda: 0.0)
        self.assertEqual((out.kind, out.level, out.charging), ("reading", 74, True))
        self.assertEqual(len(dev.writes), 2)

        # Offline gate -> asleep, battery query never sent
        dev_off = FakeDevice([jm_frame17("08 03 00 00 00 01 00")])
        out_off = runner.run(dev_off, self.ext, self.read, clock=lambda: 0.0)
        self.assertEqual(out_off.kind, "asleep")
        self.assertEqual(len(dev_off.writes), 1)

        # Bad checksum rejected
        bad_bat = jm_frame17("08 04 00 00 00 02 4A 00")
        bad_bat[16] ^= 0x01
        out_bad = runner.run(FakeDevice([jm_frame17("08 03 00 00 00 01 01"), bad_bat]), self.ext, self.read, clock=lambda: 0.0)
        self.assertNotEqual(out_bad.kind, "reading")


class ExtendedFamiliesTests(unittest.TestCase):
    def setUp(self):
        self.loaded = families.load()

    def test_ninjutso_ten_air_pro_added_and_sora_v3_lock_kept(self):
        fam = self.loaded["ninjutso_sora_v3"]
        by_pid = {d.product_id: d for d in fam.devices}
        self.assertEqual(by_pid[0xEB02].product_string, "Ninjutso Sora V3")
        for pid in (0xEB03, 0xE021, 0xEB01, 0xE020, 0xEA01):
            self.assertIn(pid, by_pid)
            self.assertIsNone(by_pid[pid].product_string)
        self.assertTrue(fam.prefer_product_name)

        row = collection(
            vendor_id=0x093A, product_id=0xEB03, product_string="Ninjutso Ten Air Pro",
            usage_page=0xFF01, usage=0x0001, path=b"ninj-eb03",
            physical_id=r"pnp:usb\vid_093a&pid_eb03\recv",
            input_report_length=0, output_report_length=0, feature_report_length=16,
            input_report_sizes={}, output_report_sizes={}, feature_report_sizes={"6": 16},
        )
        reply = frame("06 12 00 00 01 00 00 00 51", 16)
        statuses, _ = poll_family(fam, [row], FakeDevice([reply]))
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level), ("Ninjutso Ten Air Pro", 81))

    def test_rongyuan_extended_pids_and_exclusions(self):
        fam = self.loaded["rongyuan"]
        listed = {(d.vendor_id, d.product_id) for d in fam.devices}
        for pair in ((0x3151, 0x5029), (0x3151, 0x4007), (0x391D, 0x1A34), (0x391D, 0x2017), (0x39AB, 0x7000), (0x39AB, 0x9019)):
            self.assertIn(pair, listed)
        self.assertEqual(fam.probe_vendor_ids, (0x3151, 0x374A, 0x38EE, 0x391D, 0x39AB))
        self.assertTrue({0x3020, 0x4015, 0x4026, 0x5007, 0x5026}.issubset(set(fam.exclude_product_ids)))
        for pid in (0x3020, 0x4015, 0x4026, 0x5007, 0x5026):
            row = collection(
                vendor_id=0x3151, product_id=pid, product_string="Wired USB",
                usage_page=0xFFFF, usage=0x0002, path=b"ry-excl",
                physical_id=rf"pnp:usb\vid_3151&pid_{pid:04x}\kbd",
                input_report_length=0, output_report_length=0, feature_report_length=65,
                input_report_sizes={}, output_report_sizes={}, feature_report_sizes={"0": 65},
            )
            untouchable = UntouchableDevice()
            self.assertEqual(poll_family(fam, [row], untouchable)[0], [])
            self.assertEqual(untouchable.calls, [])

    def test_skn_ultralink_extended_and_d107_lock_kept(self):
        fam = self.loaded["skn_ultralink_8k"]
        by_pid = {(d.vendor_id, d.product_id): d for d in fam.devices}
        self.assertEqual(by_pid[(0x362D, 0xD107)].product_string, "Wireless Link-KM")
        self.assertIn((0x362D, 0xD108), by_pid)
        self.assertIn((0x362D, 0xFF09), by_pid)
        # B6 E2 receiver status frame (linked=1, charging=1, level=66%)
        out = runner.run(FakeDevice([frame("B6 E2 01 01 01 42", 64)]), fam, fam.reads[0], clock=lambda: 0.0)
        self.assertEqual((out.kind, out.level, out.charging), ("reading", 66, True))

    def test_xiberia_actions_c010_and_f027_fail_closed_when_output_zero(self):
        fam = self.loaded["xiberia_actions_4801"]
        self.assertEqual([r.name for r in fam.reads], ["battery_556501", "t10_status"])
        self.assertEqual(fam.probe_vendor_ids, (0x36F9,))
        by_pid = {(d.vendor_id, d.product_id): d for d in fam.devices}
        self.assertEqual(by_pid[(0x36F9, 0xC010)].product_string, "XIBERIA K03S")
        self.assertEqual(by_pid[(0x36F9, 0xF027)].product_string, "XIBERIA K03S V2 PRO")

        # ver=1507 (#4278): constant-only Output 64B (output_report_sizes=None, output_constant_only=True)
        row_1507 = collection(
            vendor_id=0x36F9, product_id=0xC010, product_string="XIBERIA K03S",
            usage_page=0xFF90, usage=0x0001, path=b"xib-c010-1507",
            physical_id=r"pnp:usb\vid_36f9&pid_c010\1507",
            input_report_length=64, output_report_length=64,
            input_report_sizes={"85": 64}, output_report_sizes=None,
            output_constant_only=True,
        )
        statuses, _ = poll_family(fam, [row_1507], FakeDevice([frame("55 65 4E 02", 64)]))
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 78)

        # Receiver false-100% frame (55 65 00 64) must be rejected by battery_556501
        self.assertEqual(runner.parse(fam.reads[0].reply, frame("55 65 00 64", 64)).kind, "rejected")

        # ver=1528 (#4020): Output=0B -> MUST fail closed with zero HID writes!
        row_1528 = dict(row_1507, path=b"xib-c010-1528", physical_id=r"pnp:usb\vid_36f9&pid_c010\1528",
                        output_report_length=0, output_constant_only=False)
        untouchable = UntouchableDevice()
        statuses_1528, _ = poll_family(fam, [row_1528], untouchable)
        self.assertEqual(statuses_1528, [])
        self.assertEqual(untouchable.calls, [])

    def test_crociris_eweadn_and_vgn_v98pro_relaxation(self):
        croc = self.loaded["crociris_x7"]
        self.assertIn((0x36F9, 0xAA22), {(d.vendor_id, d.product_id) for d in croc.devices})

        beiyin = self.loaded["eweadn_beiyin"]
        beiyin_ids = {(d.vendor_id, d.product_id) for d in beiyin.devices}
        for pid in (0x1204, 0x1001, 0x1003):
            self.assertIn((0x41E4, pid), beiyin_ids)

        # vgn_v98pro_v3_wired: productString lock relaxed, accepts custom/updated firmware product string
        vgn = self.loaded["vgn_v98pro_v3_wired"]
        self.assertIsNone(vgn.devices[0].product_string)
        row = collection(
            vendor_id=0x258A, product_id=0x024E, product_string="VGN V98Pro V3 Wired",
            interface_number=1, usage_page=0xFF02, usage=0x0001, path=b"vgn-024e",
            physical_id=r"pnp:usb\vid_258a&pid_024e\kbd",
            input_report_length=0, output_report_length=0, feature_report_length=520,
            input_report_sizes={}, output_report_sizes={}, feature_report_sizes={"9": 520},
        )
        reply = frame("09 87 00 00 01 00 02 00 50 11", 520)
        statuses, _ = poll_family(vgn, [row], FakeDevice([reply]))
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].charging), ("VGN V98Pro V3 Wired", 80, True))


if __name__ == "__main__":
    unittest.main()

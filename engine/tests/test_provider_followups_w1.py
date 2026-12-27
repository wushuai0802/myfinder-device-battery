"""Offline regression tests for Lane D (W1 independent provider follow-ups).

Covers:
1. #4178 Ninjutso Sora V2 8K (1915:AE15 74B dynamic compact routing) & #4174/#4163 (1915:AE1C fail-closed)
2. #4236 Generic Rongyuan 3151:5026 keyboard fallback in veekos_shine60 (strictly passive zero-write)
3. #3975 Rapoo 24AE:145A nRF54L multi-collection passive selection & dock frame safety
4. #4253/#4274/#4222 291D:385D (VK S1 Naruto / MCHOSE V9 PRO / G9 Pro) charging level + VK S1 name + BLK P1 guard
5. #4249 HyperX Cloud Flight 2 Wireless (03F0:0AC1) extended stale threshold, cached retention & passive diagnostics

No real HID hardware or vendor binaries are touched.
"""
from __future__ import annotations

from contextlib import contextmanager
from pathlib import Path
import sys
import time
from types import SimpleNamespace
import unittest
from unittest.mock import MagicMock, patch

WORKTREE_ROOT = Path(__file__).resolve().parents[2]
ENGINE_DIR = WORKTREE_ROOT / "engine"
if str(ENGINE_DIR) != (sys.path[0] if sys.path else ""):
    sys.path.insert(0, str(ENGINE_DIR))

import _hidstub  # noqa: F401, E402
import battery_hid  # noqa: E402
import hid_guard  # noqa: E402
from providers import (  # noqa: E402
    hyperx_flight2,
    mchose_headset,
    ninjutso_legacy,
    rapoo,
    veekos_shine60,
)

sys.path.insert(0, str(WORKTREE_ROOT))
try:
    from tools.check_code_hygiene import check_provider_ast_guards
finally:
    sys.path.pop(0)


class WorktreeImportIntegrityTests(unittest.TestCase):
    def test_all_target_providers_loaded_from_current_worktree(self):
        expected_dir = (ENGINE_DIR / "providers").resolve()
        for mod in (ninjutso_legacy, veekos_shine60, rapoo, mchose_headset, hyperx_flight2):
            loaded = Path(mod.__file__).resolve()
            self.assertEqual(loaded.parent, expected_dir, f"{mod.__name__} loaded from wrong tree: {loaded}")

    def test_passive_providers_pass_ast_zero_write_guards(self):
        for name, mod in (
            ("veekos_shine60", veekos_shine60),
            ("rapoo", rapoo),
            ("hyperx_flight2", hyperx_flight2),
        ):
            self.assertIn(name, hid_guard.PASSIVE_READ_ONLY_PROVIDERS)
            errors: list[str] = []
            src = Path(mod.__file__).read_text(encoding="utf-8")
            raw_count = check_provider_ast_guards(src, Path(f"engine/providers/{name}.py"), name, errors)
            self.assertEqual(errors, [], f"AST guard errors for {name}: {errors}")
            self.assertEqual(raw_count, 0, f"Raw hid.device() regression in {name}")


class NinjutsoFollowupTests(unittest.TestCase):
    @staticmethod
    def _compact_reply(level=73, charging=1):
        frame = [4] + [0] * 73
        frame[16], frame[17] = level, charging
        total = sum(frame[:71])
        frame[72], frame[73] = total & 0xFF, (total >> 8) & 0xFF
        return frame

    @staticmethod
    def _full_reply(level=82, charging=0):
        frame = [4] + [0] * 703
        frame[16], frame[17] = level, charging
        total = sum(frame[:701])
        frame[702], frame[703] = total & 0xFF, (total >> 8) & 0xFF
        return frame

    @staticmethod
    def _profile_reply(profile=2):
        frame = [5] + [0] * 31
        frame[9] = profile
        return frame

    @contextmanager
    def _fixture(self, frames, inventory):
        writes, reads, opened, closed = [], [], [], []
        queue = list(frames)

        class _Dev:
            def open_path(self, path):
                self.path = path
                opened.append(path)

            def send_feature_report(self, frame):
                writes.append(list(frame))
                return len(frame)

            def get_feature_report(self, report_id, length):
                reads.append((report_id, length))
                return queue.pop(0) if queue else []

            def close(self):
                closed.append(self.path)

        fake_hid = SimpleNamespace(device=_Dev)
        with patch.object(battery_hid, "hid", fake_hid), \
                patch.object(battery_hid.hidlist, "enumerate", return_value=inventory), \
                patch.object(ninjutso_legacy, "time", SimpleNamespace(sleep=lambda _s: None)):
            yield SimpleNamespace(writes=writes, reads=reads, opened=opened, closed=closed)

    def test_issue_4178_ae15_8k_74b_uses_compact_protocol_and_passes_hid_guard(self):
        info = {
            "vendor_id": 0x1915,
            "product_id": 0xAE15,
            "usage_page": 0xFFA0,
            "usage": 0x0001,
            "interface_number": 1,
            "product_string": "Ninjutso Sora V2 8K",
            "physical_id": r"pnp:usb\vid_1915&pid_ae15\sora8k",
            "path": rb"\\?\hid#vid_1915&pid_ae15&mi_01&col03#sora8k",
            "feature_report_length": 74,
            "feature_report_sizes": {"4": 74, "5": 32},
        }
        with self._fixture([self._profile_reply(3), self._compact_reply(73, 1)], [info]) as bus:
            status, = ninjutso_legacy.NinjutsoLegacyProvider().poll()
        self.assertEqual((status.name, status.level, status.charging, status.charging_known),
                         ("Ninjutso Sora V2 8K", 73, True, True))
        self.assertEqual(bus.reads, [(5, 32), (4, 74)])
        self.assertEqual([len(w) for w in bus.writes], [32, 74])
        self.assertEqual(bus.opened, bus.closed)

        policy = hid_guard.policy_for("ninjutso_legacy")
        for frame in bus.writes:
            self.assertIsNone(policy.feature_validator(bytes(frame)))

    def test_ae15_legacy_704b_wired_still_works_and_mismatches_fail_closed(self):
        legacy_ae15 = {
            "vendor_id": 0x1915,
            "product_id": 0xAE15,
            "usage_page": 0xFFA0,
            "usage": 0x0001,
            "product_string": "Ninjutso Sora V2",
            "physical_id": r"pnp:usb\vid_1915&pid_ae15\legacy",
            "path": rb"\\?\hid#vid_1915&pid_ae15&mi_01&col03#legacy",
            "feature_report_length": 704,
            "feature_report_sizes": {"4": 704, "5": 32},
        }
        with self._fixture([self._profile_reply(1), self._full_reply(82, 0)], [legacy_ae15]) as bus:
            status, = ninjutso_legacy.NinjutsoLegacyProvider().poll()
        self.assertEqual((status.name, status.level, status.charging), ("Ninjutso Sora V2", 82, False))
        self.assertEqual(bus.reads, [(5, 32), (4, 704)])

        mismatches = [
            dict(legacy_ae15, feature_report_length=74, feature_report_sizes={"4": 74, "5": 32}),
            dict(legacy_ae15, product_string="Ninjutso Sora V2 8K"),
            dict(legacy_ae15, product_id=0xAE1C, product_string="Ninjutso Sora V2 8K",
                 feature_report_length=74, feature_report_sizes={"4": 74, "5": 32}),
            dict(legacy_ae15, product_id=0xAE8A, product_string="Ninjutso Sora V2"),
        ]
        for bad in mismatches:
            with self.subTest(bad=bad), self._fixture([self._profile_reply(), self._compact_reply()], [bad]) as bus:
                self.assertEqual(ninjutso_legacy.NinjutsoLegacyProvider().poll(), [])
                self.assertEqual((bus.opened, bus.writes), ([], []))

    def test_issues_4174_4163_ae1c_invalid_state_stays_fail_closed_no_extra_state_write(self):
        ae1c = {
            "vendor_id": 0x1915,
            "product_id": 0xAE1C,
            "interface_number": 1,
            "usage_page": 0xFFA0,
            "usage": 0x0001,
            "product_string": "Ninjutso Sora V2",
            "physical_id": r"pnp:usb\vid_1915&pid_ae1c\unit",
            "path": rb"\\?\hid#vid_1915&pid_ae1c&mi_01&col04#unit",
            "input_report_length": 0,
            "output_report_length": 0,
            "feature_report_length": 704,
            "feature_report_proof": "descriptor",
            "feature_report_sizes": {"4": 704, "5": 32},
        }
        offline_state = [5, 0x15, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0] + [0] * 19
        provider = ninjutso_legacy.NinjutsoLegacyProvider()
        with self._fixture([offline_state, []], [ae1c]) as bus:
            self.assertEqual(provider.poll(), [])
        self.assertEqual(bus.writes[0], list(ninjutso_legacy.STATE_QUERY))
        self.assertEqual(bus.writes.count(list(ninjutso_legacy.STATE_QUERY)), 1)
        self.assertIn("no valid Sora V2 status; using legacy read", provider.diagnostics())


class VeekosRongyuan5026FollowupTests(unittest.TestCase):
    @staticmethod
    def _row(**changes):
        base = {
            "vendor_id": 0x3151,
            "product_id": 0x5026,
            "interface_number": 2,
            "usage_page": 0xFFFF,
            "usage": 0x0002,
            "product_string": "2.4G Wireless Keyboard",
            "physical_id": r"pnp:usb\vid_3151&pid_5026\generic",
            "path": rb"\\?\hid#vid_3151&pid_5026&mi_02#generic",
            "input_report_length": 0,
            "output_report_length": 0,
            "feature_report_length": 65,
            "feature_report_sizes": {"0": 65},
        }
        return dict(base, **changes)

    def _poll(self, rows, dev):
        with patch.object(battery_hid.hidlist, "enumerate", return_value=rows), \
                patch.object(battery_hid.hid, "device", return_value=dev) as factory:
            return veekos_shine60.Shine60Provider().poll(), factory

    def test_issue_4236_generic_rongyuan_5026_reads_status_page_without_writes(self):
        # Slot 0x01 keyboard active: level=64 at byte 2, asleep=0 at byte 4
        ry_kb = bytearray(65)
        ry_kb[0], ry_kb[1], ry_kb[2], ry_kb[4], ry_kb[7], ry_kb[9] = 0x00, 0x00, 64, 0x00, 0x01, 0x00
        dev = MagicMock()
        dev.get_feature_report.return_value = bytes(ry_kb)
        cards, factory = self._poll([self._row()], dev)
        card, = cards
        factory.assert_called_once()
        self.assertEqual((card.name, card.level, card.kind, card.charging_known),
                         ("2.4G Wireless Keyboard", 64, "keyboard", False))
        dev.get_feature_report.assert_called_once_with(0, 65)
        dev.write.assert_not_called()
        dev.send_feature_report.assert_not_called()
        dev.close.assert_called_once()

        # Slot 0x03 keyboard active and slot 0x02 secondary active
        ry_slot3 = bytearray(65)
        ry_slot3[2], ry_slot3[7] = 91, 0x03
        self.assertEqual(veekos_shine60.parse_rongyuan_status(bytes(ry_slot3)), (91, False, ""))

        ry_slot2 = bytearray(65)
        ry_slot2[3], ry_slot2[7] = 52, 0x02
        self.assertEqual(veekos_shine60.parse_rongyuan_status(bytes(ry_slot2)), (52, False, ""))

        # Shine-style status page fallback also works for generic report 0
        shine_page = bytes([0x00, 0x00, 77, 100]) + bytes(61)
        dev2 = MagicMock()
        dev2.get_feature_report.return_value = shine_page
        card2, = self._poll([self._row()], dev2)[0]
        self.assertEqual((card2.name, card2.level), ("2.4G Wireless Keyboard", 77))

    def test_generic_rongyuan_rejects_asleep_zero_bad_header_bool_and_report_83(self):
        # Asleep byte4==1 / byte5==1 -> rejected
        asleep_kb = bytearray(65)
        asleep_kb[2], asleep_kb[4], asleep_kb[7] = 80, 1, 0x01
        self.assertIsNone(veekos_shine60.parse_rongyuan_status(bytes(asleep_kb)))

        asleep_m = bytearray(65)
        asleep_m[3], asleep_m[5], asleep_m[7] = 80, 1, 0x02
        self.assertIsNone(veekos_shine60.parse_rongyuan_status(bytes(asleep_m)))

        # All zeros, bad byte1/byte9 mask, out-of-range percent, bool element
        self.assertIsNone(veekos_shine60.parse_rongyuan_status(bytes(65)))
        bad_b1 = bytearray(65)
        bad_b1[1], bad_b1[2], bad_b1[7] = 0x02, 50, 0x01
        self.assertIsNone(veekos_shine60.parse_rongyuan_status(bytes(bad_b1)))
        bad_b9 = bytearray(65)
        bad_b9[2], bad_b9[7], bad_b9[9] = 50, 0x01, 0x01
        self.assertIsNone(veekos_shine60.parse_rongyuan_status(bytes(bad_b9)))
        bool_frame = [0, 0, True, 0, 0, 0, 0, 1] + [0] * 57
        self.assertIsNone(veekos_shine60.parse_rongyuan_status(bool_frame))

        # Generic non-Veekos device exposing only report 0x83 or empty product string must not open
        for bad_row in (
            self._row(feature_report_sizes={"131": 65}),
            self._row(product_string=""),
            self._row(product_string="   "),
            self._row(interface_number=1),
        ):
            with self.subTest(bad_row=bad_row):
                cards, factory = self._poll([bad_row], MagicMock())
                self.assertEqual(cards, [])
                factory.assert_not_called()

    def test_veekos_original_name_and_behavior_unchanged(self):
        row = self._row(product_string="Veekos 2.4G Wireless Keyboard", feature_report_sizes={"131": 65})
        dev = MagicMock()
        dev.get_feature_report.return_value = bytes([0x83, 0x00, 58, 100]) + bytes(61)
        card, = self._poll([row], dev)[0]
        self.assertEqual((card.name, card.level), ("Veekos Shine 60", 58))
        dev.get_feature_report.assert_called_once_with(0x83, 65)


class Rapoo145AFollowupTests(unittest.TestCase):
    def test_issue_3975_145a_multi_collection_picks_only_ff00_0002_and_parses_safely(self):
        physical = r"pnp:usb\vid_24ae&pid_145a\issue3975"
        inventory = [
            {
                "vendor_id": 0x24AE, "product_id": 0x145A, "physical_id": physical,
                "path": b"145a:col05", "usage_page": 0xFF00, "usage": 0x000E,
                "input_report_length": 33, "input_report_sizes": {"6": 33},
            },
            {
                "vendor_id": 0x24AE, "product_id": 0x145A, "physical_id": physical,
                "path": b"145a:col06", "usage_page": 0xFF00, "usage": 0x000F,
                "input_report_length": 0, "input_report_sizes": None,
            },
            {
                "vendor_id": 0x24AE, "product_id": 0x145A, "physical_id": physical,
                "path": b"145a:col09", "usage_page": 0xFF00, "usage": 0x0002,
                "input_report_length": 19, "input_report_sizes": {"7": 19},
            },
            {
                "vendor_id": 0x24AE, "product_id": 0x145A, "physical_id": physical,
                "path": b"145a:mi02", "usage_page": 0xFF00, "usage": 0x0001,
                "input_report_length": 513, "input_report_sizes": {"0": 513},
            },
        ]
        # 0x07, link nibble 0x00 (2.4G), 1600 DPI (0x0640), state=2 (charging), level=88%
        frame = [0x07, 0x10, 0x01, 0x40, 0x06, 0x40, 0x06, 0x02, 88] + [0] * 10
        opened = []

        class _Dev:
            def open_path(self, path):
                opened.append(path)

            def read(self, length, timeout_ms):
                return frame if opened else []

            def close(self):
                pass

            def write(self, *args):
                raise AssertionError("rapoo must never write")

            def send_feature_report(self, *args):
                raise AssertionError("rapoo must never send_feature_report")

        prov = rapoo.RapooProvider()
        try:
            with patch.object(rapoo.hidlist, "enumerate", return_value=inventory), \
                    patch.object(rapoo.hid, "device", side_effect=_Dev):
                status, = prov.poll()
            self.assertEqual(opened, [b"145a:col09"])
            self.assertEqual((status.level, status.charging, status.charging_known, status.verification_level),
                             (88, True, True, "C"))
            self.assertEqual(status.dpi["current"], 1600)
            # Defensive short/malformed frame guard on _decode_dock_frame
            for bad in (None, b"", b"\x07", [0x07], [0x07, True] + [0] * 17):
                self.assertIsNone(prov._decode_dock_frame(bad))
        finally:
            prov.close()


class MchoseHeadsetFollowupTests(unittest.TestCase):
    @staticmethod
    def _inventory(product_string, physical="unit-1"):
        return [
            {
                "vendor_id": 0x291D, "product_id": 0x385D, "usage_page": 0xFF22, "usage": 1,
                "input_report_length": 0, "output_report_length": 0,
                "feature_report_length": 64, "feature_report_sizes": {"170": 64},
                "path": (physical + "-ff22").encode(), "physical_id": physical,
                "product_string": product_string,
            },
            {
                "vendor_id": 0x291D, "product_id": 0x385D, "usage_page": 0xFF90, "usage": 1,
                "input_report_length": 64, "output_report_length": 64,
                "path": (physical + "-ff90").encode(), "physical_id": physical,
                "product_string": product_string,
            },
        ]

    @contextmanager
    def _fixture(self, frames, inventory, fw_version=(0, 0, 0, 9)):
        bat_queue = list(frames)
        fw_reply = [0xAA, 0x01] + list(fw_version) + [0] * 58
        now = [0.0]

        class _Dev:
            def open_path(self, path):
                self.path = path

            def send_feature_report(self, pkt):
                return len(pkt)

            def get_feature_report(self, rid, length):
                return list(fw_reply)

            def write(self, pkt):
                return len(pkt)

            def read(self, length, timeout_ms):
                now[0] += 0.01
                return bat_queue.pop(0) if bat_queue else []

            def close(self):
                pass

        with patch.object(mchose_headset.hid, "device", side_effect=_Dev), \
                patch.object(mchose_headset.hidlist, "enumerate", side_effect=lambda vid=0: [
                    d for d in inventory if not vid or d["vendor_id"] == vid]), \
                patch.object(mchose_headset, "time", SimpleNamespace(monotonic=lambda: now[0], sleep=lambda _s: None)), \
                patch("topology.usb_parent", return_value=None):
            yield

    def test_issues_4253_4274_4222_state_00_reports_valid_charging_level_and_vk_s1_names(self):
        cases = (
            ("VK S1 Naruto", (0, 0, 0, 9), "VK S1 Naruto", 76),
            ("  VK S1  ", (0, 0, 0, 9), "Valkyrie VK S1", 63),
            ("MCHOSE V9 PRO", (0, 0, 1, 2), "MCHOSE V9 PRO", 88),
            ("MCHOSE G9 Pro", (0, 0, 0, 7), "MCHOSE G9 PRO", 54),
        )
        for product_string, fw, expected_name, level in cases:
            with self.subTest(product_string=product_string):
                inv = self._inventory(product_string)
                charging_frame = [0x55, 0x65, level, 0x00] + [0] * 60
                prov = mchose_headset.MchoseHeadsetProvider()
                with self._fixture([charging_frame], inv, fw_version=fw):
                    status, = prov.poll()
                self.assertEqual(
                    (status.name, status.level, status.charging, status.charging_known, status.online, status.level_unavailable),
                    (expected_name, level, True, True, True, False),
                )

    def test_state_00_zero_or_invalid_level_and_state_03_stay_unavailable_and_blk_p1_blocked(self):
        # level=0 / 255 on state 0x00 and any level on state 0x03 must stay unavailable
        for state, level in ((0x00, 0), (0x00, 101), (0x00, 255), (0x03, 75)):
            with self.subTest(state=state, level=level):
                inv = self._inventory("VK S1 Naruto")
                frame = [0x55, 0x65, level, state] + [0] * 60
                prov = mchose_headset.MchoseHeadsetProvider()
                with self._fixture([frame], inv, fw_version=(0, 0, 0, 9)):
                    status, = prov.poll()
                self.assertIsNone(status.level)
                self.assertTrue(status.level_unavailable)
                self.assertTrue(status.charging)

        # VK S1 with old firmware < 0008 must not raise KeyError on guidance lookup
        inv_old_vk = self._inventory("VK S1 Naruto")
        prov_old = mchose_headset.MchoseHeadsetProvider()
        with self._fixture([[0x55, 0x65, 80, 0x02] + [0] * 60], inv_old_vk, fw_version=(0, 0, 0, 5)):
            self.assertEqual(prov_old.poll(), [])
        self.assertIn("接收器固件低于 0008", " ".join(prov_old.diagnostics()))

        # Old BLK P1 hardware must remain strictly zero-I/O blocked
        for p1_name in ("MCHOSE S9 PRO", "MCHOSE G9", "MCHOSE V9"):
            inv_p1 = self._inventory(p1_name)
            prov_p1 = mchose_headset.MchoseHeadsetProvider()
            with patch.object(mchose_headset.hidlist, "enumerate", side_effect=lambda vid=0: inv_p1 if vid == 0x291D else []), \
                    patch.object(mchose_headset.hid, "device", side_effect=AssertionError("must not open BLK P1")), \
                    patch("topology.usb_parent", return_value=None):
                self.assertEqual(prov_p1.poll(), [])
            self.assertIn("BLK P1", " ".join(prov_p1.diagnostics()))


class HyperxFlight2FollowupTests(unittest.TestCase):
    @staticmethod
    def _info(physical=r"pnp:usb\vid_03f0&pid_0ac1\cf2"):
        return {
            "vendor_id": 0x03F0,
            "product_id": 0x0AC1,
            "usage_page": 0xFF90,
            "usage": 0xFF00,
            "input_report_length": 64,
            "physical_id": physical,
            "path": rb"\\?\hid#vid_03f0&pid_0ac1&mi_03&col04#cf2",
        }

    def test_issue_4249_stale_threshold_extended_and_cached_reading_retained(self):
        self.assertGreaterEqual(hyperx_flight2.STALE_SECONDS, 600.0)
        self.assertGreaterEqual(hyperx_flight2.CACHE_STALE_SECONDS, 600.0)

        info = self._info()
        clock = [1000.0]

        class _SilentDev:
            def open_path(self, path):
                pass

            def read(self, length, timeout_ms):
                time.sleep(0.01)
                return []

            def close(self):
                pass

        prov = hyperx_flight2.HyperxFlight2Provider()
        try:
            # Seed a pushed battery reading at t=1000.0s
            st = hyperx_flight2._HeadsetState()
            self.assertTrue(
                hyperx_flight2.apply_pushed_frame(
                    st, bytes([0xFB, 0x13, 0x00, 84]), "2026-12-27T08:00:00Z", now_monotonic=1000.0
                )
            )
            self.assertTrue(hyperx_flight2.apply_pushed_frame(st, bytes([0xFB, 0x09, 0x01])))
            prov._states[info["physical_id"]] = st

            with patch.object(hyperx_flight2, "hid", object()), \
                    patch.object(hyperx_flight2.hidlist, "enumerate", return_value=[info]), \
                    patch.object(hyperx_flight2, "open_hid_device", return_value=_SilentDev()), \
                    patch.object(hyperx_flight2.time, "monotonic", side_effect=lambda: clock[0]):
                # At t=1240s (240s idle > old 120s): still fresh online reading, NOT unavailable
                clock[0] = 1240.0
                [fresh] = prov.poll()
                self.assertEqual((fresh.level, fresh.charging, fresh.online, fresh.cached), (84, True, True, False))
                self.assertTrue(fresh.connection_known)
                self.assertTrue(fresh.charging_known)

                # At t=1650s (650s idle > 600s): retained as cached card, NOT dropped to []
                clock[0] = 1650.0
                [cached] = prov.poll()
                self.assertEqual((cached.level, cached.online, cached.cached, cached.wake_on_input),
                                 (84, True, True, True))
                self.assertEqual(cached.measured_at_utc, "2026-12-27T08:00:00Z")
                self.assertFalse(cached.connection_known)
                self.assertFalse(cached.charging_known)
                self.assertIn("cached battery reading", " ".join(prov.diagnostics()))

                # Fresh pushed frame immediately clears cached state
                clock[0] = 1700.0
                with prov._lock:
                    hyperx_flight2.apply_pushed_frame(
                        prov._states[info["physical_id"]],
                        bytes([0x51, 0x02, 79]),
                        "2026-12-27T08:11:40Z",
                        now_monotonic=1700.0,
                    )
                [refreshed] = prov.poll()
                self.assertEqual((refreshed.level, refreshed.cached, refreshed.online), (79, False, True))

                # Unplug clears state completely
                with patch.object(hyperx_flight2.hidlist, "enumerate", return_value=[]):
                    self.assertEqual(prov.poll(), [])
                self.assertEqual(prov._states, {})
        finally:
            prov.close()

    def test_issue_4249_heartbeat_only_reports_waiting_diagnostic_instead_of_blank_error(self):
        info = self._info()
        hb = bytes([0x45, 0x02, 0x00, 0x00]) + bytes(60)
        frames = [hb] * 10

        class _HbDev:
            def open_path(self, path):
                pass

            def read(self, length, timeout_ms):
                if frames:
                    return list(frames.pop(0))
                time.sleep(0.01)
                return []

            def close(self):
                pass

        prov = hyperx_flight2.HyperxFlight2Provider()
        try:
            with patch.object(hyperx_flight2, "hid", object()), \
                    patch.object(hyperx_flight2.hidlist, "enumerate", return_value=[info]), \
                    patch.object(hyperx_flight2, "open_hid_device", return_value=_HbDev()):
                self.assertEqual(prov.poll(), [])
                time.sleep(0.05)
                self.assertEqual(prov.poll(), [])
            diag = " ".join(prov.diagnostics())
            self.assertIn("awaiting headset battery push", diag)
            self.assertIn("heartbeats", diag)
        finally:
            prov.close()


if __name__ == "__main__":
    unittest.main()

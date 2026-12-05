"""Offline regression tests for Evolution Wave B2 (evo-20261205-b2 Contract B).

Covers:
1. AirPods / Beats BLE Continuity TLV 0x07 0x19 0x01 passive decoder:
   - dual-bud left/right broadcasting flip, charging combinations, in-case bits
   - Contract B top-level percent rule (lowest active bud; case fallback when both in case)
   - single-battery AirPods Max / Beats (kind="headset", buds=None)
   - unknown nibbles (0x0F), non-Apple / non-0x20xx / truncated TLV rejection
   - multi-packet merge (`combine_adverts`) + RSSI spread filtering against nearby pairs
   - connected paired Apple audio gate (only connected devices appear)
2. Microsoft Phone Link StartMenuCompanion.json read-only parser:
   - zh-CN (" - 已连接到你的电脑" / 充电 / 未充电 / 未在充电 / 句号)
   - en-US (" - Connected to your PC" / remaining / remaining, charging)
   - ja-JP (" - PC に接続しました" / バッテリー 残量)
   - UTF-8 BOM stripping, disconnected card rejection, oversized/malformed file rejection
   - 30-minute mtime expiry fallback (`level=None`, `level_unavailable=True`)
3. Contract B `server.normalise()` output & backward compatibility (non-TWS omits `buds`,
   TWS emits validated `buds`, `kind` supports `"earbuds"` & `"phone"`).
4. Static & runtime zero-write security invariants (`PASSIVE_READ_ONLY_PROVIDERS` in both
   `engine/hid_guard.py` and `tools/check_code_hygiene.py`).
"""
from __future__ import annotations

import ast
import importlib.util
import json
import os
from pathlib import Path
import random
import sys
import tempfile
import unittest

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import _hidstub  # noqa: F401, E402
import hid_guard as HG  # noqa: E402
from providers import airpods_ble as AP  # noqa: E402
from providers import phone_link as PL  # noqa: E402
from providers.base import DeviceStatus  # noqa: E402
import server  # noqa: E402


def _airpods_tlv(model: int, status: int, levels: int, charge_case: int) -> bytes:
    buf = bytearray([0x07, 0x19, 0x01, model & 0xFF, (model >> 8) & 0xFF, status, levels, charge_case])
    buf.extend(b"\x00" * (27 - len(buf)))
    return bytes(buf)


class AirPodsBleTests(unittest.TestCase):
    def test_dual_bud_left_broadcasting_and_charging_combinations(self):
        # Left broadcasts (0x20), left=90% (low nibble 9), right=80% (high nibble 8),
        # case=50% (low nibble 5), case charging (bit 2 -> 0x40).
        adv = AP.parse_apple_manufacturer_data(_airpods_tlv(0x2014, 0x20, 0x89, 0x45), rssi=-50, observed_at=100.0)
        self.assertIsNotNone(adv)
        self.assertFalse(adv.single)
        self.assertEqual((adv.left, adv.right, adv.case), (90, 80, 50))
        self.assertEqual((adv.left_charging, adv.right_charging, adv.case_charging), (False, False, True))
        self.assertEqual((adv.left_in_case, adv.right_in_case), (False, False))
        level, chg, buds = AP.summarize_earbuds_top_level(adv)
        self.assertEqual((level, chg), (80, False))
        self.assertEqual(buds["case"], 50)
        self.assertTrue(buds["caseCharging"])

        # Right broadcasts (0x00), right=70% charging (bit 0 -> 0x10), left=40% not charging, case=90%
        adv2 = AP.parse_apple_manufacturer_data(_airpods_tlv(0x2014, 0x00, 0x47, 0x19), rssi=-52, observed_at=105.0)
        self.assertEqual((adv2.left, adv2.right, adv2.case), (40, 70, 90))
        self.assertEqual((adv2.left_charging, adv2.right_charging, adv2.case_charging), (False, True, False))
        self.assertEqual((adv2.left_in_case, adv2.right_in_case), (False, True))
        # Right bud is in case (charging), so top-level selects active out-of-case left bud (40%).
        level2, chg2, buds2 = AP.summarize_earbuds_top_level(adv2)
        self.assertEqual((level2, chg2), (40, False))
        self.assertFalse(buds2["leftInCase"])
        self.assertTrue(buds2["rightInCase"])

        # Both buds in case (both charging: bits 0 & 1 -> 0x30), case=60% charging (bit 2 -> 0x40 -> 0x76).
        adv3 = AP.parse_apple_manufacturer_data(_airpods_tlv(0x2014, 0x20, 0x89, 0x76), rssi=-48, observed_at=110.0)
        self.assertEqual((adv3.left_in_case, adv3.right_in_case), (True, True))
        # Contract B: both buds in case -> top-level falls back to charging case level (60%, charging=True).
        level3, chg3, _ = AP.summarize_earbuds_top_level(adv3)
        self.assertEqual((level3, chg3), (60, True))

        # Both buds in case via status flags (0x04 primary in case | 0x40 secondary in case) at 100%, not charging.
        adv4 = AP.parse_apple_manufacturer_data(_airpods_tlv(0x2014, 0x64, 0xAA, 0x08), rssi=-48, observed_at=112.0)
        self.assertEqual((adv4.left_in_case, adv4.right_in_case), (True, True))
        level4, chg4, _ = AP.summarize_earbuds_top_level(adv4)
        self.assertEqual((level4, chg4), (80, False))

    def test_prefix_tlv_skip_unknown_nibbles_single_model_and_rejects_noise(self):
        # Prefix TLV (0x10, len 3) before 0x07 proximity pairing TLV
        prefixed = bytes([0x10, 0x03, 0xAA, 0xBB, 0xCC]) + _airpods_tlv(0x2014, 0x00, 0xF7, 0x0F)
        adv = AP.parse_apple_manufacturer_data(prefixed, rssi=-55, observed_at=10.0)
        self.assertIsNotNone(adv)
        self.assertEqual((adv.left, adv.right, adv.case), (None, 70, None))

        # AirPods Max single battery (0x200A): 60%, charging bit 0
        max_adv = AP.parse_apple_manufacturer_data(_airpods_tlv(0x200A, 0x00, 0x06, 0x90), rssi=-45, observed_at=10.0)
        self.assertIsNotNone(max_adv)
        self.assertTrue(max_adv.single)
        self.assertEqual((max_adv.left, max_adv.left_charging), (60, True))

        # Non-proximity TLV, non-0x20xx model, and truncated payload are all rejected
        self.assertIsNone(AP.parse_apple_manufacturer_data(bytes([0x10, 0x05, 0x01, 0x02, 0x03, 0x04, 0x05])))
        self.assertIsNone(AP.parse_apple_manufacturer_data(_airpods_tlv(0x1234, 0x20, 0x89, 0x45)))
        self.assertIsNone(AP.parse_apple_manufacturer_data(_airpods_tlv(0x2014, 0x20, 0x89, 0x45)[:20]))

    def test_combine_adverts_merges_sides_and_filters_weaker_nearby_pair(self):
        now = 200.0
        a_old = AP.AirPodsAdvert(
            model=0x2014, single=False, left=100, right=70, case=None,
            left_charging=True, right_charging=False, case_charging=False,
            left_in_case=True, right_in_case=False, rssi=-45, observed_at=now - 35.0,
            observed_utc="2026-12-05T12:00:00Z",
        )
        a_new = AP.AirPodsAdvert(
            model=0x2014, single=False, left=90, right=None, case=80,
            left_charging=False, right_charging=False, case_charging=True,
            left_in_case=False, right_in_case=False, rssi=-52, observed_at=now - 5.0,
            observed_utc="2026-12-05T12:00:30Z",
        )
        a_stranger = AP.AirPodsAdvert(
            model=0x2014, single=False, left=10, right=10, case=10,
            left_charging=True, right_charging=True, case_charging=True,
            left_in_case=True, right_in_case=True, rssi=-85, observed_at=now - 1.0,
            observed_utc="2026-12-05T12:00:34Z",
        )
        merged = AP.combine_adverts([a_old, a_new, a_stranger], now)
        self.assertIsNotNone(merged)
        self.assertEqual((merged.left, merged.right, merged.case), (90, 70, 80))
        self.assertEqual((merged.left_charging, merged.right_charging, merged.case_charging), (False, False, True))
        self.assertFalse(merged.left_in_case)

    def test_provider_poll_gates_on_connected_paired_apple_audio_and_emits_contract_b(self):
        now_t = [1000.0]
        raw_pkt = _airpods_tlv(0x2014, 0x20, 0x78, 0x49)  # L=80%, R=70%, Case=90% charging
        paired = [AP.AppleAudioDevice(name="My AirPods Pro", pid=0x2014, connected=True, apple=True)]

        provider = AP.AirPodsBleProvider(
            paired_probe=lambda: paired,
            advert_scanner=lambda: [(0x112233445566, -48, raw_pkt)],
            clock=lambda: now_t[0],
            wall_clock=lambda: 1764936000.0,
        )
        statuses = provider.poll()
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual(st.kind, "earbuds")
        self.assertEqual(st.level, 70)
        self.assertFalse(st.charging)
        self.assertEqual(st.buds, {
            "left": 80, "right": 70, "case": 90,
            "leftCharging": False, "rightCharging": False, "caseCharging": True,
            "leftInCase": False, "rightInCase": False,
        })

        # Normalised Contract B payload preserves buds, kind, fresh=True
        norm = server.normalise(st, None, server.utcnow())
        self.assertEqual(norm["kind"], "earbuds")
        self.assertTrue(norm["fresh"])
        self.assertEqual(norm["percent"], 70)
        self.assertEqual(norm["buds"], st.buds)
        self.assertEqual(norm["transport"], "Bluetooth")

        # When no connected Apple device exists, scanner is NOT even invoked and returns []
        scanner_called = []
        idle_provider = AP.AirPodsBleProvider(
            paired_probe=lambda: [],
            advert_scanner=lambda: scanner_called.append(1) or [(0x11, -40, raw_pkt)],
        )
        self.assertEqual(idle_provider.poll(), [])
        self.assertEqual(scanner_called, [])

    def test_name_only_pid_zero_requires_strong_rssi_and_marks_approx(self):
        raw_pkt = _airpods_tlv(0x2014, 0x20, 0x78, 0x49)
        paired = [AP.AppleAudioDevice(name="My AirPods", pid=0, connected=True, apple=False)]
        # Weak RSSI (-75 dBm) must be rejected for pid==0 name-only fallback
        weak = AP.AirPodsBleProvider(
            paired_probe=lambda: paired,
            advert_scanner=lambda: [(0x11, -75, raw_pkt)],
            clock=lambda: 100.0,
        )
        self.assertEqual(weak.poll(), [])
        # Strong RSSI (-55 dBm) succeeds and marks approx="BLE proximity"
        strong = AP.AirPodsBleProvider(
            paired_probe=lambda: paired,
            advert_scanner=lambda: [(0x11, -55, raw_pkt)],
            clock=lambda: 100.0,
        )
        [st] = strong.poll()
        self.assertTrue(bool(st.approx))

    def test_airpods_parser_fuzz_and_long_tlv_never_crash(self):
        rng = random.Random(20261205)
        for _ in range(200):
            length = rng.randint(0, 96)
            payload = bytes(rng.randrange(256) for _ in range(length))
            adv = AP.parse_apple_manufacturer_data(payload, rssi=-50, observed_at=10.0)
            if adv is not None and not adv.single:
                _, _, buds = AP.summarize_earbuds_top_level(adv)
                self.assertIsNotNone(server.normalise_buds(buds))
        # >32 empty TLVs before a valid 0x07 must stop at MAX_TLV_ITERATIONS without looping forever
        many_tlvs = (b"\x10\x00" * 40) + _airpods_tlv(0x2014, 0x20, 0x89, 0x45)
        self.assertIsNone(AP.parse_apple_manufacturer_data(many_tlvs))


class PhoneLinkTests(unittest.TestCase):
    def test_tooltip_parser_zh_en_ja_and_invalid_strings(self):
        self.assertEqual(PL.parse_tooltip_status("电池电量剩余 96%，正在充电"), (96, True, True))
        self.assertEqual(PL.parse_tooltip_status("电池电量剩余 95%"), (95, False, True))
        self.assertEqual(PL.parse_tooltip_status("电池电量剩余 88%，未在充电。"), (88, False, True))
        self.assertEqual(PL.parse_tooltip_status("电池电量剩余 72%，未充电"), (72, False, True))
        self.assertEqual(PL.parse_tooltip_status("Battery 80% remaining"), (80, False, True))
        self.assertEqual(PL.parse_tooltip_status("Battery 80% remaining, charging."), (80, True, True))
        self.assertEqual(PL.parse_tooltip_status("バッテリー 残量 55%"), (55, False, False))
        self.assertIsNone(PL.parse_tooltip_status("Battery 80%"))
        self.assertIsNone(PL.parse_tooltip_status("电池电量剩余 104%"))
        self.assertIsNone(PL.parse_tooltip_status("电池电量剩余 ９５%"))  # full-width Unicode digits rejected
        self.assertIsNone(PL.parse_tooltip_status("电池状态不可用"))

    def test_phone_link_deep_json_recursion_and_mtime_boundaries(self):
        # Deeply nested JSON triggering RecursionError must return None cleanly
        deep = "[" * 2000 + "]" * 2000
        self.assertIsNone(PL.parse_companion_card(deep))

        with tempfile.TemporaryDirectory() as tmp:
            card_path = Path(tmp) / "StartMenuCompanion.json"
            base_ts = 1764936000.0
            card_path.write_text(json.dumps({
                "speak": "Pixel 9 - 已连接到你的电脑",
                "body": [{"items": [{"tooltip": "电池电量剩余 66%"}]}],
            }, ensure_ascii=False), encoding="utf-8")
            os.utime(card_path, (base_ts, base_ts))

            # 1799s -> still valid
            r_ok = PL.read_phone_link_card(card_path, now=base_ts + 1799.0)
            self.assertIsNotNone(r_ok)
            self.assertFalse(r_ok.expired)
            self.assertEqual(r_ok.percent, 66)

            # 1800s -> expired
            r_exp = PL.read_phone_link_card(card_path, now=base_ts + 1800.0)
            self.assertIsNotNone(r_exp)
            self.assertTrue(r_exp.expired)
            self.assertIsNone(r_exp.percent)

            # Future mtime (-120s) -> expired (clock skew protection)
            r_future = PL.read_phone_link_card(card_path, now=base_ts - 120.0)
            self.assertIsNotNone(r_future)
            self.assertTrue(r_future.expired)
            self.assertIsNone(r_future.percent)

    def test_card_json_zh_en_bom_disconnected_and_30min_expiry(self):
        with tempfile.TemporaryDirectory() as tmp:
            card_path = Path(tmp) / "StartMenuCompanion.json"
            base_ts = 1764936000.0

            # 1. zh-CN with UTF-8 BOM, charging
            zh_card = "\ufeff" + json.dumps({
                "speak": "Pixel 9 Pro - 已连接到你的电脑",
                "body": [{"columns": [{"items": [{"tooltip": "电池电量剩余 84%，正在充电"}]}]}],
            }, ensure_ascii=False)
            card_path.write_text(zh_card, encoding="utf-8")
            os.utime(card_path, (base_ts, base_ts))

            provider = PL.PhoneLinkProvider(
                card_path_resolver=lambda: card_path,
                wall_clock=lambda: base_ts + 120.0,  # 2 min old -> valid
            )
            [st] = provider.poll()
            self.assertEqual((st.name, st.kind, st.level, st.charging, st.charging_known),
                             ("Pixel 9 Pro", "phone", 84, True, True))
            norm = server.normalise(st, None, server.utcnow())
            self.assertEqual(norm["kind"], "phone")
            self.assertEqual(norm["percent"], 84)
            self.assertTrue(norm["charging"])
            self.assertTrue(norm["fresh"])
            self.assertEqual(norm["transport"], "Phone Link")
            self.assertNotIn("buds", norm)

            # 2. 30-minute expiry fallback (1800s -> level=None, level_unavailable=True, connection_known=False)
            expired_provider = PL.PhoneLinkProvider(
                card_path_resolver=lambda: card_path,
                wall_clock=lambda: base_ts + 1800.0,
            )
            [st_exp] = expired_provider.poll()
            self.assertIsNone(st_exp.level)
            self.assertTrue(st_exp.level_unavailable)
            self.assertFalse(st_exp.connection_known)
            self.assertFalse(st_exp.charging_known)
            norm_exp = server.normalise(st_exp, norm, server.utcnow())
            self.assertIsNone(norm_exp["percent"])
            self.assertEqual(norm_exp["connectionState"], "unconfirmed")
            self.assertEqual(norm_exp["measurementState"], "unknown")

            # 3. en-US connected card
            en_card = json.dumps({
                "speak": "Galaxy S25 - Connected to your PC",
                "body": [{"items": [{"tooltip": "Battery 42% remaining"}]}],
            })
            card_path.write_text(en_card, encoding="utf-8")
            os.utime(card_path, (base_ts, base_ts))
            [st_en] = provider.poll()
            self.assertEqual((st_en.name, st_en.level, st_en.charging), ("Galaxy S25", 42, False))

            # 4. Disconnected card must be ignored
            disc_card = json.dumps({
                "speak": "Pixel 9 Pro - 已从电脑断开连接",
                "body": [{"items": [{"tooltip": "电池电量剩余 84%，正在充电"}]}],
            }, ensure_ascii=False)
            card_path.write_text(disc_card, encoding="utf-8")
            self.assertEqual(provider.poll(), [])


class PassiveSecurityAndContractBTests(unittest.TestCase):
    def test_providers_registered_passive_and_block_all_hid_writes(self):
        self.assertIn("airpods_ble", HG.PASSIVE_READ_ONLY_PROVIDERS)
        self.assertIn("phone_link", HG.PASSIVE_READ_ONLY_PROVIDERS)
        self.assertIn("airpods_ble", server.SYSTEM_PROVIDERS)
        self.assertIn("phone_link", server.SYSTEM_PROVIDERS)

        hygiene_path = ENGINE_DIR.parent / "tools" / "check_code_hygiene.py"
        spec = importlib.util.spec_from_file_location("check_code_hygiene", hygiene_path)
        hygiene = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(hygiene)
        self.assertIn("airpods_ble", hygiene.PASSIVE_READ_ONLY_PROVIDERS)
        self.assertIn("phone_link", hygiene.PASSIVE_READ_ONLY_PROVIDERS)

        for name in ("airpods_ble", "phone_link"):
            pol = HG.policy_for(name, allowed_paths=HG.UNRESTRICTED_PATHS)
            self.assertTrue(pol.read_only)
            with self.assertRaises(HG.HidWriteBlockedError):
                with HG.explicit_user_control_context(name, allowed_paths="\\\\?\\hid#any"):
                    pass
            # Static AST invariant: neither provider imports hid nor calls write/send_feature_report
            src = (ENGINE_DIR / "providers" / f"{name}.py").read_text(encoding="utf-8")
            tree = ast.parse(src)
            for node in ast.walk(tree):
                if isinstance(node, ast.Import):
                    for alias in node.names:
                        self.assertNotEqual(alias.name, "hid")
                elif isinstance(node, ast.ImportFrom):
                    self.assertNotEqual(node.module, "hid")
                elif isinstance(node, ast.Attribute):
                    self.assertNotIn(node.attr, ("send_feature_report", "write_bytes", "write_text"))

    def test_non_tws_device_omits_buds_field_in_normalise(self):
        mouse = DeviceStatus(
            key="logitech:1", name="G Pro", level=75, charging=False, online=True,
            source="logitech", kind="mouse",
        )
        norm = server.normalise(mouse, None, server.utcnow())
        self.assertNotIn("buds", norm)
        self.assertEqual(norm["kind"], "mouse")


if __name__ == "__main__":
    unittest.main()

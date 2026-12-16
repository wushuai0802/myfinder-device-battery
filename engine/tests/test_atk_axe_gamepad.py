"""Unit tests for the ATK AXE gamepad reader's pure helpers."""
from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest.mock import patch

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

from providers.atk_axe_gamepad import (  # noqa: E402
    AtkAxeGamepadProvider,
    COLLECTION,
    DEVICES,
    QUERIES,
    REPORT_BYTES,
    _level_to_percent,
    decode_battery_level,
    display_name,
    matches_collection,
    reports_proven,
)
from providers import atk_axe_gamepad  # noqa: E402
import diagnostics_projection  # noqa: E402
import hid_guard  # noqa: E402
import known_ids  # noqa: E402
from battery_hid import parse_report_descriptor  # noqa: E402


class AtkAxeGamepadTests(unittest.TestCase):
    def test_captured_67_percent_reply_decodes_to_bucket_7(self):
        # USBPcap hub2_battery.pcap packet 16590, reply payload (15 bytes).
        payload = bytes.fromhex("c503af98379a30d41718a25ff71039")
        self.assertEqual(decode_battery_level(payload), 7)
        self.assertEqual(_level_to_percent(7), (67, False))

    def test_bucket_code_table_is_explicit_and_fails_closed(self):
        base = bytearray(bytes.fromhex("c503af98379a30d41718a25ff71039"))
        expected = {0x0: 3, 0x1: 7, 0x2: 1, 0x5: 5, 0x6: 2, 0x7: 6, 0xC: 4, 0xD: 8}
        for code, level in expected.items():
            payload = bytearray(base)
            payload[8] = (code << 4) | 0x07
            self.assertEqual(decode_battery_level(bytes(payload)), level)
        for code in (0x3, 0x4, 0x8, 0x9, 0xA, 0xB, 0xE, 0xF):
            payload = bytearray(base)
            payload[8] = (code << 4) | 0x07
            self.assertIsNone(decode_battery_level(bytes(payload)))

    def test_bad_payload_is_rejected(self):
        self.assertIsNone(decode_battery_level(b""))
        self.assertIsNone(decode_battery_level(bytes(14)))
        self.assertIsNone(decode_battery_level(bytes(16)))

    def test_level_bucket_mapping(self):
        self.assertEqual(_level_to_percent(1), (0, True))
        self.assertEqual(_level_to_percent(4), (100, True))
        self.assertEqual(_level_to_percent(5), (0, False))
        self.assertEqual(_level_to_percent(7), (67, False))
        self.assertEqual(_level_to_percent(8), (100, False))

    def test_invalid_levels_are_ignored(self):
        self.assertEqual(_level_to_percent(0), (None, None))
        self.assertEqual(_level_to_percent(9), (None, None))

    def test_collection_match_is_strict(self):
        for vendor, product in DEVICES:
            self.assertTrue(
                matches_collection(
                    {
                        "vendor_id": vendor,
                        "product_id": product,
                        "usage_page": COLLECTION[0],
                        "usage": COLLECTION[1],
                    }
                )
            )
        self.assertFalse(
            matches_collection(
                {
                    "vendor_id": 0x413D,
                    "product_id": 0x2131,
                    "usage_page": 0x0001,
                    "usage": 0x0006,
                }
            )
        )

    def test_hid_guard_accepts_only_read_only_query(self):
        policy = hid_guard.policy_for("atk_axe_gamepad")
        for query in QUERIES:
            frame = bytes([0x80, 0xF9, 0x01, 0x00, 0x0B]) + query
            frame += bytes(REPORT_BYTES - len(frame))
            self.assertIsNone(policy.write_validator(frame))
        # Arbitrary 11-byte payload must be blocked by hardened allowlist.
        bogus = bytes([0x80, 0xF9, 0x01, 0x00, 0x0B]) + bytes([0xAA] * 11)
        bogus += bytes(REPORT_BYTES - len(bogus))
        self.assertIsNotNone(policy.write_validator(bogus))
        frame = bytes([0x80, 0xF9, 0x01, 0x00, 0x0B]) + QUERIES[0] + bytes(REPORT_BYTES - 16)
        self.assertIsNotNone(policy.write_validator(frame[:3] + b"\x01" + frame[4:]))
        self.assertIsNotNone(policy.feature_validator(frame))

    def test_runtime_descriptor_proves_64_byte_80_81(self):
        descriptor = bytes.fromhex(
            "0610FF0901A10185800901150025FF7508953F9102858109018102C0"
        )
        parsed = parse_report_descriptor(descriptor)
        self.assertEqual(parsed[COLLECTION]["output"], {"128": REPORT_BYTES})
        self.assertEqual(parsed[COLLECTION]["input"], {"129": REPORT_BYTES})
        self.assertTrue(reports_proven({
            "output_report_sizes": parsed[COLLECTION]["output"],
            "input_report_sizes": parsed[COLLECTION]["input"],
            "output_report_length": REPORT_BYTES,
            "input_report_length": REPORT_BYTES,
        }))

    def test_report_proof_requires_exact_64_byte_ids(self):
        good = {
            "output_report_sizes": {"128": REPORT_BYTES},
            "input_report_sizes": {"129": REPORT_BYTES},
            "output_report_length": REPORT_BYTES,
            "input_report_length": REPORT_BYTES,
        }
        self.assertTrue(reports_proven(good))
        for key, value in (
            ("output_report_sizes", {"128": 63}),
            ("input_report_sizes", {"129": 65}),
            ("output_report_length", 63),
            ("input_report_length", 65),
        ):
            bad = dict(good)
            bad[key] = value
            self.assertFalse(reports_proven(bad))

    def test_registration_and_diagnostics(self):
        self.assertEqual(known_ids.TABLES["atk_axe_gamepad"], ("IDENTITIES",))
        index = known_ids.build_index()
        self.assertNotIn("atk_axe_gamepad", index["unparsed"])
        rows = {(row["vendorId"], row["productId"]) for row in index["devices"]
                if row["provider"] == "atk_axe_gamepad"}
        self.assertEqual(rows, {(0x413D, 0x2131), (0x373B, 0x10FC)})
        self.assertIn("atk_axe_gamepad", diagnostics_projection.PROJECTED_DIAGNOSTIC_PROVIDERS)
        self.assertIn("atk_axe_gamepad", diagnostics_projection.FIXED_FIRST_DIAGNOSTIC_PROVIDERS)

    def test_shared_413d_uses_neutral_name_while_atk_wired_keeps_brand_name(self):
        """#2421: 413D:2131 is a shared OEM receiver (ATK Axe, 炽壳魔术师, etc.)."""
        for generic in ("Controller", "Controller (XBOX 360 For Windows)", "Gamepad", "", "   ", None):
            with self.subTest(product=generic):
                self.assertEqual(
                    display_name({"vendor_id": 0x413D, "product_id": 0x2131, "product_string": generic}),
                    "2.4G 无线手柄（413D）",
                )
        self.assertEqual(
            display_name({"vendor_id": 0x413D, "product_id": 0x2131, "product_string": "  Magic Gamepad Pro  "}),
            "Magic Gamepad Pro",
        )
        self.assertEqual(
            display_name({"vendor_id": 0x373B, "product_id": 0x10FC, "product_string": "Controller"}),
            "ATK 战斧手柄",
        )

    def test_poll_names_and_short_write_skips_read_wait(self):
        payload = bytes.fromhex("c503af98379a30d41718a25ff71039")

        class FakeDev:
            def __init__(self, fail_first_write=False):
                self.fail_first_write = fail_first_write
                self.writes = 0
                self.read_timeouts = []
                self.last_seq = 0
                self.closed = 0

            def open_path(self, path):
                pass

            def write(self, data):
                self.writes += 1
                self.last_seq = data[2]
                if self.fail_first_write and self.writes == 1:
                    return -1
                return len(data)

            def read(self, size, timeout_ms=0):
                self.read_timeouts.append(timeout_ms)
                if timeout_ms == 1:
                    return b""
                return bytes([0x81, 0xF9, self.last_seq, 0x00, len(payload)]) + payload + bytes(REPORT_BYTES - 20)

            def close(self):
                self.closed += 1

        shared_info = {
            "vendor_id": 0x413D,
            "product_id": 0x2131,
            "usage_page": COLLECTION[0],
            "usage": COLLECTION[1],
            "product_string": "Controller",
            "physical_id": r"pnp:usb\vid_413d&pid_2131\shared1",
            "path": rb"\\?\hid#vid_413d&pid_2131&mi_01#shared1",
            "output_report_sizes": {"128": REPORT_BYTES},
            "input_report_sizes": {"129": REPORT_BYTES},
            "output_report_length": REPORT_BYTES,
            "input_report_length": REPORT_BYTES,
        }
        dev = FakeDev(fail_first_write=True)
        prov = AtkAxeGamepadProvider()
        with patch.object(atk_axe_gamepad, "hid", object()), \
             patch.object(atk_axe_gamepad.hidlist, "enumerate", side_effect=lambda v: [shared_info] if v == 0x413D else []), \
             patch.object(atk_axe_gamepad.hid_guard, "open_device", return_value=dev):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].charging, statuses[0].approx),
                         ("2.4G 无线手柄（413D）", 67, False, "coarse"))
        self.assertEqual(dev.writes, 4)
        # First attempt failed write -> must NOT block waiting on a query read (>1ms);
        # second attempt completes 1 initial + (CONFIRM_READS - 1) agreement reads.
        self.assertEqual(len([t for t in dev.read_timeouts if t > 1]), 3)
        self.assertLessEqual(max(dev.read_timeouts), atk_axe_gamepad.READ_WINDOW_MS)
        self.assertEqual(dev.closed, 2)

        wired_info = dict(
            shared_info,
            vendor_id=0x373B,
            product_id=0x10FC,
            physical_id=r"pnp:usb\vid_373b&pid_10fc\atk1",
            path=rb"\\?\hid#vid_373b&pid_10fc&mi_01#atk1",
        )
        dev2 = FakeDev()
        with patch.object(atk_axe_gamepad, "hid", object()), \
             patch.object(atk_axe_gamepad.hidlist, "enumerate", side_effect=lambda v: [wired_info] if v == 0x373B else []), \
             patch.object(atk_axe_gamepad.hid_guard, "open_device", return_value=dev2):
            wired_statuses = AtkAxeGamepadProvider().poll()
        self.assertEqual(len(wired_statuses), 1)
        self.assertEqual(wired_statuses[0].name, "ATK 战斧手柄")

    def test_clone_random_replies_issue_2462_fail_closed(self):
        """#2462: clone 413D:2131 gamepads return random byte[8] across repeated queries."""
        shared_info = {
            "vendor_id": 0x413D,
            "product_id": 0x2131,
            "usage_page": COLLECTION[0],
            "usage": COLLECTION[1],
            "product_string": "Controller",
            "physical_id": r"pnp:usb\vid_413d&pid_2131\clone1",
            "path": rb"\\?\hid#vid_413d&pid_2131&mi_01#clone1",
            "output_report_sizes": {"128": REPORT_BYTES},
            "input_report_sizes": {"129": REPORT_BYTES},
            "output_report_length": REPORT_BYTES,
            "input_report_length": REPORT_BYTES,
        }

        class SequenceDev:
            def __init__(self, byte8_seq):
                self.byte8_seq = list(byte8_seq)
                self.last_seq = 0
                self.queries = 0

            def open_path(self, path):
                pass

            def write(self, data):
                self.last_seq = data[2]
                return len(data)

            def read(self, size, timeout_ms=0):
                if timeout_ms == 1:
                    return b""
                b8 = self.byte8_seq[self.queries % len(self.byte8_seq)]
                self.queries += 1
                payload = bytes.fromhex("c503af98379a30d4") + bytes([b8]) + bytes.fromhex("18a25ff71039")
                return bytes([0x81, 0xF9, self.last_seq, 0x00, len(payload)]) + payload + bytes(REPORT_BYTES - 20)

            def close(self):
                pass

        for label, seq, expect_queries in (
            ("full_issue_2462_capture", [0x49, 0x76, 0x3C, 0xD5, 0xD2, 0x92], 1),
            ("two_matching_d_nibbles_then_92", [0xD5, 0xD2, 0x92], 3),
            ("differing_valid_nibbles", [0x17, 0x76], 2),
        ):
            with self.subTest(case=label):
                dev = SequenceDev(seq)
                prov = AtkAxeGamepadProvider()
                with patch.object(atk_axe_gamepad, "hid", object()), \
                     patch.object(atk_axe_gamepad.hidlist, "enumerate", side_effect=lambda v: [shared_info] if v == 0x413D else []), \
                     patch.object(atk_axe_gamepad.hid_guard, "open_device", return_value=dev):
                    statuses = prov.poll()
                self.assertEqual(len(statuses), 1)
                self.assertIsNone(statuses[0].level)
                self.assertTrue(statuses[0].level_unavailable)
                self.assertFalse(statuses[0].charging_known)
                self.assertEqual(dev.queries, expect_queries)
                self.assertTrue(any("inconsistent battery replies" in d for d in prov.diagnostics()))

        # Cross-attempt disagreement after a confirmation timeout must fail closed,
        # and stale/wrong-sequence frames must be ignored rather than counted as payload.
        class MixedTimeoutAndStaleDev:
            def __init__(self):
                self.last_seq = 0
                self.step = 0

            def open_path(self, path):
                pass

            def write(self, data):
                self.last_seq = data[2]
                return len(data)

            def read(self, size, timeout_ms=0):
                if timeout_ms == 1:
                    return b""
                self.step += 1
                if self.step == 1:
                    # First query: stale wrong-sequence frame then valid 0x17 (bucket 7)
                    stale = bytearray(REPORT_BYTES)
                    stale[0:5] = [0x81, 0xF9, (self.last_seq + 10) & 0xFF, 0x00, 15]
                    return bytes(stale)
                if self.step == 2:
                    b8 = 0x17
                elif self.step <= 2 + atk_axe_gamepad.MAX_READS:
                    return b""
                else:
                    b8 = 0x76
                payload = bytes.fromhex("c503af98379a30d4") + bytes([b8]) + bytes.fromhex("18a25ff71039")
                return bytes([0x81, 0xF9, self.last_seq, 0x00, len(payload)]) + payload + bytes(REPORT_BYTES - 20)

            def close(self):
                pass

        mixed = MixedTimeoutAndStaleDev()
        prov_mix = AtkAxeGamepadProvider()
        with patch.object(atk_axe_gamepad, "hid", object()), \
             patch.object(atk_axe_gamepad.hidlist, "enumerate", side_effect=lambda v: [shared_info] if v == 0x413D else []), \
             patch.object(atk_axe_gamepad.hid_guard, "open_device", return_value=mixed):
            out_mix = prov_mix.poll()
        self.assertEqual(len(out_mix), 1)
        self.assertIsNone(out_mix[0].level)
        self.assertTrue(out_mix[0].level_unavailable)
        self.assertTrue(any("inconsistent battery replies" in d for d in prov_mix.diagnostics()))

    def test_casefold_grouping_strict_types_nonfinite_clock_and_guard_isolation(self):
        # 1. Non-dict, unhashable fields, and bool usage=True fail closed without TypeError.
        for bad in (
            None,
            "junk",
            {"vendor_id": [0x413D], "product_id": 0x2131, "usage_page": 0xFF10, "usage": 1},
            {"vendor_id": 0x413D, "product_id": 0x2131, "usage_page": 0xFF10, "usage": True},
        ):
            self.assertFalse(matches_collection(bad))
        self.assertEqual(display_name(None), "2.4G 无线手柄（413D）")
        self.assertEqual(display_name({"vendor_id": [0x413D], "product_id": 0x2131}), "2.4G 无线手柄（413D）")

        base_info = {
            "vendor_id": 0x413D,
            "product_id": 0x2131,
            "usage_page": 0xFF10,
            "usage": 0x0001,
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"129": 64},
            "output_report_sizes": {"128": 64},
            "physical_id": r"pnp:usb\vid_413d&pid_2131\pad1",
            "path": b"axe-ok",
            "product_string": "Controller",
        }

        # 2. Mixed-case duplicate physical_id collapses into ambiguous group; NUL/blank paths and None enumerate fail closed.
        dup_u = dict(base_info, physical_id=r"PNP:USB\VID_413D&PID_2131\PAD1", path=b"p1")
        dup_l = dict(base_info, physical_id=r"pnp:usb\vid_413d&pid_2131\pad1", path=b"p2")
        with patch.object(atk_axe_gamepad, "hid", object()), \
             patch.object(atk_axe_gamepad.hidlist, "enumerate", return_value=[dup_u, dup_l]), \
             patch.object(atk_axe_gamepad.hid_guard, "open_device", side_effect=AssertionError("must not open")):
            self.assertEqual(AtkAxeGamepadProvider().poll(), [])

        with patch.object(atk_axe_gamepad, "hid", object()), \
             patch.object(atk_axe_gamepad.hidlist, "enumerate", return_value=[
                 dict(base_info, path=b"bad\x00p"), dict(base_info, physical_id="p2", path=b"   ")
             ]), \
             patch.object(atk_axe_gamepad.hid_guard, "open_device", side_effect=AssertionError("must not open")):
            self.assertEqual(AtkAxeGamepadProvider().poll(), [])

        with patch.object(atk_axe_gamepad, "hid", object()), \
             patch.object(atk_axe_gamepad.hidlist, "enumerate", return_value=None):
            self.assertEqual(AtkAxeGamepadProvider().poll(), [])

        # 3. HidWriteBlockedError aborts immediately (no 4x retry) and isolates sibling; non-finite clock + noisy close work.
        payload = bytes.fromhex("c503af98379a30d41718a25ff71039")  # bucket 7 -> 67%

        class _OkDev:
            def __init__(self):
                self.last_seq = 0

            def open_path(self, _p):
                pass

            def write(self, data):
                self.last_seq = data[2]
                return len(data)

            def read(self, _n, timeout=0):
                if timeout == 1:
                    return b""
                return bytes([0x81, 0xF9, self.last_seq, 0x00, len(payload)]) + payload + bytes(REPORT_BYTES - 20)

            def close(self):
                raise ValueError("closed")

        blocked_calls = {"n": 0}
        b_info = dict(base_info, physical_id=r"pnp:usb\vid_413d&pid_2131\pad0", path=b"axe-blocked")
        ok_info = dict(base_info, physical_id=r"pnp:usb\vid_413d&pid_2131\pad1", path=b"axe-ok")

        def _guarded(_name, allowed_paths=()):
            if b"axe-blocked" in allowed_paths:
                blocked_calls["n"] += 1
                raise hid_guard.HidWriteBlockedError("blocked")
            return _OkDev()

        with patch.object(atk_axe_gamepad, "hid", object()), \
             patch.object(atk_axe_gamepad.hidlist, "enumerate", side_effect=lambda v: [None, b_info, ok_info] if v == 0x413D else []), \
             patch.object(atk_axe_gamepad.hid_guard, "open_device", side_effect=_guarded), \
             patch.object(atk_axe_gamepad.time, "monotonic", return_value=float("nan")):
            statuses = AtkAxeGamepadProvider().poll()
        self.assertEqual(blocked_calls["n"], 1)
        self.assertEqual([s.level for s in statuses], [None, 67])

        # 4. Transient hardware write failure (-1) still retries and recovers on padded write return (> len(frame)).
        flaky_writes = {"n": 0}

        class _RetryPadDev(_OkDev):
            def write(self, data):
                flaky_writes["n"] += 1
                self.last_seq = data[2]
                if flaky_writes["n"] == 1:
                    return -1
                return len(data) + 1

        with patch.object(atk_axe_gamepad, "hid", object()), \
             patch.object(atk_axe_gamepad.hidlist, "enumerate", side_effect=lambda v: [ok_info] if v == 0x413D else []), \
             patch.object(atk_axe_gamepad.hid_guard, "open_device", side_effect=lambda _n, allowed_paths=(): _RetryPadDev()):
            retry_statuses = AtkAxeGamepadProvider().poll()
        self.assertGreaterEqual(flaky_writes["n"], 3)
        self.assertEqual([s.level for s in retry_statuses], [67])


if __name__ == "__main__":
    unittest.main()

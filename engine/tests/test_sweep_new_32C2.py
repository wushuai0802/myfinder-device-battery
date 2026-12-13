"""Offline regression tests for 32C2:0027 OnMicro HS6219 / BYKC6239 via inphic_hs6219."""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import _hidstub  # noqa: E402, F401
from battery_hid import report_descriptor_proof  # noqa: E402
import families  # noqa: E402
from families import runner as family_runner  # noqa: E402
from families.spec import Report  # noqa: E402
import hid_guard  # noqa: E402
import known_ids  # noqa: E402
from providers import families as families_provider  # noqa: E402
from providers import inphic as inphic_provider  # noqa: E402
import server  # noqa: E402


EXPECTED_REQUEST = bytes.fromhex("0E 20 00 00 00 00 00 00 00 00 00 00 00 00 00 00")


def _pad32(hex_prefix: str) -> bytes:
    raw = bytes.fromhex(hex_prefix)
    assert len(raw) <= 32
    return raw + bytes(32 - len(raw))


def _reply(b8: int, b9: int, *, report_id: int = 0x0E, cmd: int = 0x20,
           b2_to_7: bytes = b"\x03\x13\x20\x07\x10\x00") -> bytes:
    frame = bytearray(32)
    frame[0] = report_id
    frame[1] = cmd
    frame[2:8] = b2_to_7
    frame[8] = b8
    frame[9] = b9
    return bytes(frame)


def _hs6219_inventory(
    *,
    product: str = "2.4G Wireless Receiver",
    with_siblings: bool = True,
    with_extra_unproven_ff0f: bool = False,
) -> list[dict]:
    """Realistic #2274/#2800 Windows HID inventory for 32C2:0027."""
    parent = r"pnp:usb\vid_32c2&pid_0027\5&hs6219-rx"
    common = {
        "vendor_id": 0x32C2,
        "product_id": 0x0027,
        "product_string": product,
        "manufacturer_string": "HS6219",
        "release_number": 0x0200,
        "physical_id": parent,
    }
    rows = [
        dict(
            common,
            interface_number=2,
            usage_page=0xFF0F,
            usage=0x0001,
            path=b"hs6219-mi02-col03",
            input_report_length=32,
            output_report_length=16,
            input_report_sizes={"14": 32},
            output_report_sizes={"14": 16},
        ),
    ]
    if with_extra_unproven_ff0f:
        rows.append(
            dict(
                common,
                interface_number=2,
                usage_page=0xFF0F,
                usage=0x0001,
                path=b"hs6219-mi02-col04-unproven",
                input_report_length=64,
                output_report_length=64,
                input_report_sizes={"15": 64},
                output_report_sizes={"15": 64},
            )
        )
    if with_siblings:
        rows.extend([
            dict(common, interface_number=0, usage_page=0x0001, usage=0x0006,
                 path=b"hs6219-mi00", input_report_length=9, output_report_length=2),
            dict(common, interface_number=1, usage_page=0x0001, usage=0x0002,
                 path=b"hs6219-mi01", input_report_length=7),
            dict(common, interface_number=2, usage_page=0x0001, usage=0x0006,
                 path=b"hs6219-mi02-col01", input_report_length=16),
            dict(common, interface_number=2, usage_page=0x000C, usage=0x0001,
                 path=b"hs6219-mi02-col02", input_report_length=3),
        ])
    return rows


class _FakeOutputDevice:
    def __init__(self, replies=(), *, short_write: bool = False):
        self._replies = [bytes(r) for r in replies]
        self.short_write = short_write
        self.opened: list[bytes] = []
        self.writes: list[bytes] = []
        self.reads: list[tuple[int, int]] = []
        self.closed = 0

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        frame = bytes(data)
        self.writes.append(frame)
        return 8 if self.short_write else len(frame)

    def read(self, length, timeout_ms=0):
        self.reads.append((length, timeout_ms))
        return self._replies.pop(0) if self._replies else b""

    def send_feature_report(self, _data):
        raise AssertionError("inphic_hs6219 must not send feature reports")

    def get_feature_report(self, _report_id, _length):
        raise AssertionError("inphic_hs6219 must not query feature reports")

    def close(self):
        self.closed += 1


class SweepNew32C2Tests(unittest.TestCase):
    def test_collection_identity_descriptor_proof_and_isolation(self):
        loaded = families.builtin_families()
        fam = loaded["inphic_hs6219"]
        self.assertEqual(fam.level, "C")
        self.assertEqual(fam.kind, "mouse")
        self.assertFalse(fam.probe)
        self.assertEqual(fam.interface, 2)
        self.assertEqual(fam.collections, ((0xFF0F, 0x0001),))
        self.assertEqual(fam.input_report, Report(0x0E, 32))
        self.assertEqual(fam.output_report, Report(0x0E, 16))
        self.assertIsNone(fam.feature_report)
        self.assertEqual(len(fam.reads), 1)
        self.assertEqual(fam.reads[0].transport, "output")
        self.assertEqual(fam.reads[0].request, EXPECTED_REQUEST)
        self.assertEqual(len(EXPECTED_REQUEST), 16)

        self.assertIn(0x32C2, server.PROVIDER_VIDS["families"])
        self.assertTrue(families.wants_caps(0x32C2, 0x0027, 0xFF0F, 0x0001))
        for page, usage in ((0x0001, 0x0006), (0x0001, 0x0002), (0x000C, 0x0001), (0xFFB5, 0x0001)):
            self.assertFalse(families.wants_caps(0x32C2, 0x0027, page, usage))
        self.assertEqual(
            families.listed_fallback_directions(0x32C2, 0x0027, 0xFF0F, 0x0001),
            ("input", "output"),
        )

        # Raw vendor collection descriptor fragment verified in open-inphic-driver@834ee5f5.
        raw_vendor_desc = bytes.fromhex(
            "06 0f ff 09 01 a1 01 85 0e 09 02 15 00 26 ff 00 "
            "75 08 95 1f 81 02 09 02 15 00 26 ff 00 75 08 95 "
            "0f 91 02 c0"
        )
        parsed, reason = report_descriptor_proof(raw_vendor_desc, target=(0xFF0F, 0x0001))
        self.assertIsNone(reason)
        self.assertEqual(parsed, {(0xFF0F, 0x0001): {"input": {"14": 32}, "output": {"14": 16}, "feature": {}}})

        # Disjoint from raigor_1ea7 (32C2:0066) and legacy providers.inphic (7768:*).
        raigor = loaded["raigor_1ea7"]
        self.assertIsNone(raigor.device_for(0x32C2, 0x0027, "2.4G Wireless Receiver"))
        self.assertIsNone(fam.device_for(0x32C2, 0x0066, "2.4G Wireless"))
        self.assertIsNone(fam.device_for(0x32C2, 0x0024, "USB Gaming Mouse"))

        idx = {(d["provider"], d["vendorId"], d["productId"]): d for d in known_ids.build_index()["devices"]}
        self.assertEqual(idx[("families", 0x32C2, 0x0027)]["kind"], "mouse")
        self.assertEqual(idx[("families", 0x32C2, 0x0027)]["name"], "2.4G 无线鼠标（HS6219）")

        for product in ("2.4G Wireless Receiver", "HS6219 2.4G Wireless Receiver", ""):
            inv = _hs6219_inventory(product=product, with_siblings=True, with_extra_unproven_ff0f=True)
            chosen, notes = families.select(inv)
            self.assertEqual(len(chosen), 1, notes)
            self.assertEqual(chosen[0][0].id, "inphic_hs6219")
            self.assertEqual(chosen[0][2]["path"], b"hs6219-mi02-col03")

        # Legacy InphicProvider must never touch 32C2:0027.
        dev_legacy = _FakeOutputDevice([_reply(0x64, 0x8C)])
        inv = _hs6219_inventory()
        with patch.object(inphic_provider.hidlist, "enumerate", return_value=inv), \
             patch.object(inphic_provider.hid_guard, "open_device", return_value=dev_legacy):
            self.assertEqual(inphic_provider.InphicProvider().poll(), [])
        self.assertEqual((dev_legacy.opened, dev_legacy.writes), ([], []))

    def test_mismatched_identity_interface_collection_or_caps_sends_nothing(self):
        inv_full = _hs6219_inventory()
        col03 = next(r for r in inv_full if r["path"] == b"hs6219-mi02-col03")
        no_col03 = [r for r in inv_full if r["path"] != b"hs6219-mi02-col03"]
        defects = [
            no_col03,
            [dict(col03, vendor_id=0x32C3)],
            [dict(col03, product_id=0x0024)],  # wired USB mouse: 0x20 returns settings, not battery
            [dict(col03, product_id=0x0026)],  # Bluetooth ID
            [dict(col03, product_id=0x0066)],  # raigor 1ea7/32c2 mouse
            [dict(col03, interface_number=0)],
            [dict(col03, interface_number=1)],
            [dict(col03, interface_number=-1)],
            [dict(col03, usage_page=0xFF0F, usage=0x0002)],
            [dict(col03, usage_page=0xFF00, usage=0x0001)],
            [dict(col03, usage_page=0xFFB5, usage=0x0001)],
            [dict(col03, input_report_length=31, input_report_sizes={"14": 31})],
            [dict(col03, input_report_length=64, input_report_sizes={"14": 64})],
            [dict(col03, output_report_length=15, output_report_sizes={"14": 15})],
            [dict(col03, output_report_length=32, output_report_sizes={"14": 32})],
            [dict(col03, input_report_sizes=None)],
            [dict(col03, output_report_sizes=None)],
            [dict(col03, input_report_sizes={"15": 32})],
            [dict(col03, output_report_sizes={"15": 16})],
            [dict(col03, input_report_sizes={"0": 32})],
            [dict(col03, path=b"")],
            [dict(col03, physical_id="")],
            [dict(col03, physical_id="collection:unknown")],
            [col03, dict(col03, path=b"hs6219-mi02-col03-dup")],  # ambiguous duplicate FF0F:0001
        ]
        for bad_inv in defects:
            with self.subTest(bad_inv=bad_inv):
                dev = _FakeOutputDevice([_reply(0x64, 0x8C)])
                prov = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 100.0)
                with patch.object(families_provider.hid, "device", return_value=dev), \
                     patch.object(families_provider.hidlist, "enumerate",
                                  side_effect=lambda vid=0, rows=bad_inv: [r for r in rows if r["vendor_id"] == vid]):
                    self.assertEqual(prov.poll(), [])
                self.assertEqual((dev.opened, dev.writes, dev.reads), ([], [], []))

    def test_valid_query_and_battery_charging_decode_with_transient_skip(self):
        policy = hid_guard.policy_for("families", allowed_paths=(b"hs6219-mi02-col03",))
        self.assertTrue(policy.allow_write)

        # Real captures from BatteryHub #1141, open-inphic-driver, and Octans #144.
        cap_100_dischg = _pad32("0E 20 03 13 20 07 10 00 64 8C")
        cap_100_chg = _pad32("0E 20 03 13 20 07 10 00 E4 8C")
        cap_80_dischg = _pad32("0E 20 00 00 00 00 00 00 50 80")
        cap_75_dischg = _pad32("0E 20 03 13 20 07 10 00 4B 8C")
        cap_75_chg = _pad32("0E 20 03 13 20 07 10 00 CB 8C")
        cap_1_dischg = _pad32("0E 20 03 13 20 07 10 00 01 8C")
        cap_1_chg = _pad32("0E 20 03 13 20 07 10 00 81 8C")
        transient_00_80 = _pad32("0E 20 03 13 20 07 10 00 00 80")
        echo_32 = EXPECTED_REQUEST + bytes(16)
        unrelated_60 = _pad32("0E 60 00 83 C1 F2 F2 F2 41 00")

        cases = [
            ([cap_100_dischg], 100, False),
            ([cap_100_chg], 100, True),
            ([cap_80_dischg], 80, False),
            ([cap_75_dischg], 75, False),
            ([cap_75_chg], 75, True),
            ([cap_1_dischg], 1, False),
            ([cap_1_chg], 1, True),
            ([echo_32, unrelated_60, transient_00_80, cap_75_dischg], 75, False),
            ([transient_00_80, cap_100_chg], 100, True),
        ]
        inv = _hs6219_inventory(with_siblings=True, with_extra_unproven_ff0f=True)
        for replies, expected_level, expected_charging in cases:
            with self.subTest(expected_level=expected_level, expected_charging=expected_charging, n=len(replies)):
                dev = _FakeOutputDevice(replies)
                prov = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 100.0)
                with patch.object(families_provider.hid, "device", return_value=dev), \
                     patch.object(families_provider.hidlist, "enumerate",
                                  side_effect=lambda vid=0: inv if vid == 0x32C2 else []):
                    statuses = prov.poll()
                self.assertEqual(len(statuses), 1)
                st = statuses[0]
                self.assertEqual(
                    (st.name, st.level, st.charging, st.charging_known, st.kind,
                     st.connection_known, st.verification_level, st.model_source),
                    ("2.4G 无线鼠标（HS6219）", expected_level, expected_charging, True,
                     "mouse", True, "C", "family:inphic_hs6219"),
                )
                self.assertEqual(dev.opened, [b"hs6219-mi02-col03"])
                self.assertEqual(dev.closed, 1)
                self.assertEqual(dev.writes, [EXPECTED_REQUEST])
                self.assertEqual(len(dev.reads), len(replies))
                self.assertTrue(all(length == 32 for length, _ in dev.reads))

    def test_offline_transient_0080_out_of_range_and_bad_frames_rejected(self):
        fam = families.builtin_families()["inphic_hs6219"]
        read = fam.reads[0]
        inv = _hs6219_inventory(with_siblings=False)

        # Offline replies (online bit b[9]&0x80 == 0) must yield asleep (never stale 100%).
        offline_frames = [
            _pad32("0E 20 00 00 00 00 00 00 64 0C"),  # open-inphic-driver offline sample
            _pad32("0E 20 03 13 20 07 10 00 E4 0C"),  # BatteryHub #1141 radio-offline while charging
            _pad32("0E 20 03 13 20 07 10 00 00 00"),
        ]
        for frame in offline_frames:
            with self.subTest(offline=frame[:10].hex(" ")):
                self.assertEqual(family_runner.parse(read.reply, frame).kind, "asleep")
                dev = _FakeOutputDevice([frame])
                prov = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 100.0)
                with patch.object(families_provider.hid, "device", return_value=dev), \
                     patch.object(families_provider.hidlist, "enumerate",
                                  side_effect=lambda vid=0: inv if vid == 0x32C2 else []):
                    self.assertEqual(prov.poll(), [])
                self.assertEqual(dev.writes, [EXPECTED_REQUEST])

        # Transient 00 80 / 80 8C, percent > 100, wrong lengths, wrong report/cmd -> rejected.
        bad_frames = [
            b"",
            _pad32("0E 20 03 13 20 07 10 00 64 8C")[:10],     # truncated 10B < 32B
            _pad32("0E 20 03 13 20 07 10 00 64 8C")[:31],     # short 31B
            _pad32("0E 20 03 13 20 07 10 00 64 8C") + b"\x00",  # oversized 33B
            _pad32("0E 20 03 13 20 07 10 00 00 80"),          # BatteryHub #1141 transient 00 80
            _pad32("0E 20 03 13 20 07 10 00 80 8C"),          # charging=1, pct=0
            _pad32("0E 20 03 13 20 07 10 00 65 8C"),          # 101%
            _pad32("0E 20 03 13 20 07 10 00 E5 8C"),          # 101% + charging bit
            _pad32("0E 20 03 13 20 07 10 00 FF 8C"),          # 127% + charging bit
            _reply(0x64, 0x8C, report_id=0x0F),               # wrong report ID
            _reply(0x64, 0x8C, cmd=0x60),                     # settings reply 0x60
            _reply(0x64, 0x8C, cmd=0x21),                     # receiver info 0x21
            _reply(0x64, 0x8C, cmd=0x2D),                     # pairing record 0x2D
        ]
        for frame in bad_frames:
            with self.subTest(bad=frame[:10].hex(" "), length=len(frame)):
                self.assertEqual(family_runner.parse(read.reply, frame).kind, "rejected")

        dev_bad = _FakeOutputDevice(bad_frames[:8])
        prov_bad = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 100.0)
        with patch.object(families_provider.hid, "device", return_value=dev_bad), \
             patch.object(families_provider.hidlist, "enumerate",
                          side_effect=lambda vid=0: inv if vid == 0x32C2 else []):
            self.assertEqual(prov_bad.poll(), [])
        self.assertEqual(dev_bad.writes, [EXPECTED_REQUEST])

        # Short write must report anomaly and not read.
        dev_short = _FakeOutputDevice([_pad32("0E 20 03 13 20 07 10 00 64 8C")], short_write=True)
        prov_short = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 100.0)
        with patch.object(families_provider.hid, "device", return_value=dev_short), \
             patch.object(families_provider.hidlist, "enumerate",
                          side_effect=lambda vid=0: inv if vid == 0x32C2 else []):
            self.assertEqual(prov_short.poll(), [])
        self.assertEqual(dev_short.writes, [EXPECTED_REQUEST])
        self.assertEqual(dev_short.reads, [])
        self.assertEqual(dev_short.closed, 1)


if __name__ == "__main__":
    unittest.main()

"""Offline unit tests for Valkyrie VK 99 Max V2 2.4G (374A:A281) in rongyuan."""
from __future__ import annotations

import sys
import unittest
from pathlib import Path
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import _hidstub  # noqa: E402, F401
import families  # noqa: E402
import known_ids  # noqa: E402
from families import runner  # noqa: E402
from providers import families as families_provider  # noqa: E402


class _FakeRongyuanHid:
    """Fake hidapi device recording feature writes and returning scripted frames."""

    def __init__(self, replies=()):
        self._replies = [list(item) for item in replies]
        self.opened = []
        self.feature_sets = []
        self.feature_gets = []
        self.writes = []
        self.closed = 0

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def send_feature_report(self, data):
        self.feature_sets.append(bytes(data))
        return len(data)

    def get_feature_report(self, report_id, length):
        self.feature_gets.append((report_id, length))
        return self._replies.pop(0) if self._replies else []

    def close(self):
        self.closed += 1


def _frame(hex_prefix, length=65):
    return list(bytes.fromhex(hex_prefix).ljust(length, b"\0"))


def _vk99_row(**overrides):
    row = {
        "vendor_id": 0x374A,
        "product_id": 0xA281,
        "product_string": "VK 99 Max V2",
        "interface_number": 2,
        "usage_page": 0xFFFF,
        "usage": 0x0002,
        "path": b"vk99-mi02-ffff-0002",
        "physical_id": r"pnp:usb\vid_374a&pid_a281\5&vk99",
        "feature_report_length": 65,
        "feature_report_sizes": {"0": 65},
    }
    row.update(overrides)
    return row


class TestRongyuanVk99MaxV2(unittest.TestCase):
    def setUp(self):
        self.ry = families.load()["rongyuan"]

    def _poll(self, rows, fake):
        prov = families_provider.FamiliesProvider(running=lambda _names: False)
        with patch.object(
            families_provider.hidlist,
            "enumerate",
            side_effect=lambda qvid=0: [r for r in rows if r["vendor_id"] == qvid],
        ), patch.object(
            families_provider.hid, "device", return_value=fake
        ), patch.object(
            families, "active", return_value=[self.ry]
        ):
            return prov.poll(), prov

    def test_selection_proof_and_exact_request_bytes(self):
        self.assertEqual(self.ry.level, "C")
        self.assertTrue(self.ry.prefer_product_name)
        dev_row = self.ry.device_for(0x374A, 0xA281, "VK 99 Max V2")
        self.assertIsNotNone(dev_row)
        self.assertEqual(dev_row.name, "2.4G 接收器")
        self.assertTrue(families.wants_caps(0x374A, 0xA281, 0xFFFF, 0x0002))
        self.assertEqual(
            families.listed_fallback_directions(0x374A, 0xA281, 0xFFFF, 0x0002),
            ("feature",),
        )

        index_entries = {(r["provider"], r["vendorId"], r["productId"]) for r in known_ids.build_index()["devices"]}
        self.assertIn(("families", 0x374A, 0xA281), index_entries)

        # Unrelated or unproved collections must result in zero opens and zero sends.
        unmatched_cases = [
            [_vk99_row(interface_number=1, usage_page=0xFFFF, usage=0x0001,
                       feature_report_length=0, feature_report_sizes=None)],
            [_vk99_row(interface_number=1, usage_page=0x000C, usage=0x0001,
                       feature_report_length=0, feature_report_sizes=None)],
            [_vk99_row(feature_report_length=0, feature_report_sizes=None)],
            [_vk99_row(feature_report_length=64, feature_report_sizes={"0": 64})],
            [_vk99_row(feature_report_length=65, feature_report_sizes={"1": 65})],
            [_vk99_row(physical_id="collection:only")],
            [_vk99_row(path=b"vk99-a"), _vk99_row(path=b"vk99-b")],
            [_vk99_row(product_id=0xA280)],  # wired VK 99 Max V2 PID is not enrolled here
        ]
        for rows in unmatched_cases:
            with self.subTest(rows=rows):
                fake = _FakeRongyuanHid([_frame("00 01 4E 00 00 01 01 01 00 00")])
                statuses, _ = self._poll(rows, fake)
                self.assertEqual(statuses, [])
                self.assertEqual(fake.opened, [])
                self.assertEqual(fake.feature_sets, [])
                self.assertEqual(fake.feature_gets, [])
                self.assertEqual(fake.writes, [])

        # Valid unique collection sends bare 00 F7 + 63x00 (65B) once and queries Feature 00.
        fake = _FakeRongyuanHid([_frame("00 01 4E 00 00 01 01 01 00 00")])
        statuses, _ = self._poll([_vk99_row()], fake)
        self.assertEqual(len(statuses), 1)
        status = statuses[0]
        self.assertEqual(status.name, "VK 99 Max V2")
        self.assertEqual(status.kind, "keyboard")
        self.assertEqual(status.level, 78)
        self.assertFalse(status.charging)
        self.assertFalse(status.charging_known)
        self.assertEqual(status.verification_level, "C")
        self.assertEqual(fake.feature_sets, [bytes([0x00, 0xF7]) + bytes(63)])
        self.assertEqual(fake.feature_gets, [(0x00, 65)])
        self.assertEqual(fake.writes, [])

        # Blank product_string falls back to listed device name.
        fallback_fake = _FakeRongyuanHid([_frame("00 00 64 00 00 01 01 01 00 00")])
        statuses_fb, _ = self._poll([_vk99_row(product_string="")], fallback_fake)
        self.assertEqual(len(statuses_fb), 1)
        self.assertEqual((statuses_fb[0].name, statuses_fb[0].level), ("2.4G 接收器", 100))

    def test_valid_reply_layouts_and_asleep_states(self):
        # Keyboard paired (reply[7]=0x01) and both paired (reply[7]=0x03) read reply[2], online reply[4]==0x00.
        for hex_reply, expected_level in (
            ("00 01 4E 00 00 01 01 01 00 00", 78),
            ("00 00 01 00 00 01 01 01 00 02", 1),   # reply[1]=0 and reply[9]=2 ((9&1)==0) valid
            ("00 01 64 32 00 00 01 03 00 00", 100), # both paired -> keyboard percent reply[2]=100
            ("00 01 00 52 01 00 01 02 00 00", 82),  # mouse-only paired -> mouse percent reply[3]=82
        ):
            with self.subTest(hex_reply=hex_reply):
                outcome = runner.run(_FakeRongyuanHid([_frame(hex_reply)]), self.ry, self.ry.reads[0])
                self.assertEqual(outcome.kind, "reading")
                self.assertEqual(outcome.level, expected_level)
                self.assertFalse(outcome.charging)
                self.assertFalse(outcome.charging_known)

        # Asleep/offline returns asleep outcome and produces no card on poll().
        for asleep_hex in (
            "00 01 4E 00 01 01 01 01 00 00",  # keyboard offline (reply[4]==1)
            "00 01 4E 20 01 00 01 03 00 00",  # both paired, keyboard offline
            "00 01 00 52 00 01 01 02 00 00",  # mouse-only paired, mouse offline (reply[5]==1)
        ):
            with self.subTest(asleep_hex=asleep_hex):
                fake = _FakeRongyuanHid([_frame(asleep_hex)])
                outcome = runner.run(fake, self.ry, self.ry.reads[0])
                self.assertEqual(outcome.kind, "asleep")
                statuses, _ = self._poll([_vk99_row()], _FakeRongyuanHid([_frame(asleep_hex)]))
                self.assertEqual(statuses, [])

    def test_rejects_malformed_and_invalid_replies(self):
        bad_frames = [
            _frame("00 F7 00 00 00 00 00 00 00 00"),        # request echo (reply[1]=0xF7)
            _frame("F7 00 4E 00 00 01 01 01 00 00"),        # wrong report ID / echoed request
            _frame("01 01 4E 00 00 01 01 01 00 00"),        # wrong report ID
            _frame("00 02 4E 00 00 01 01 01 00 00"),        # reply[1] & 0xFE != 0
            _frame("00 01 4E 00 00 01 01 01 00 01"),        # RFBoot flag set (reply[9] & 0x01 == 1)
            _frame("00 00 00 00 00 00 00 00 00 00"),        # zeroed / unpaired (reply[7]==0)
            _frame("00 01 4E 00 00 01 01 04 00 00"),        # unknown paired mode (reply[7]==4)
            _frame("00 01 00 00 00 01 01 01 00 00"),        # percent 0 out of [1, 100]
            _frame("00 01 65 00 00 01 01 01 00 00"),        # percent 101 out of [1, 100]
            _frame("00 01 4E 00 02 01 01 01 00 00"),        # invalid online flag (reply[4]==2)
            _frame("00 01 4E 00 00 01 01 01 00 00", 64),    # wrong frame length (64B instead of 65B)
        ]
        for bad in bad_frames:
            with self.subTest(bad=bytes(bad[:12]).hex(" ")):
                outcome = runner.run(_FakeRongyuanHid([bad]), self.ry, self.ry.reads[0])
                self.assertEqual(outcome.kind, "rejected")
                statuses, _ = self._poll([_vk99_row()], _FakeRongyuanHid([bad]))
                self.assertEqual(statuses, [])


if __name__ == "__main__":
    unittest.main()

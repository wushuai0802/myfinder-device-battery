"""Offline regression tests for 2026-12-11 Triage Wave 2:
- #2719 AULA L9 (38A6:28FD "AULA Receiver") & aula_x5 kind=mouse correction (38A6:28F9/28FD)
- #2730 / #2524 OnMicro 32C2:0066 ("M2 MAX-2.4G" / "2.4G Wireless") in raigor_1ea7
"""
from __future__ import annotations

import pathlib
import sys
import unittest

ENGINE = pathlib.Path(__file__).resolve().parents[1]
TESTS = pathlib.Path(__file__).resolve().parent
for p in (str(TESTS), str(ENGINE)):
    if p not in sys.path:
        sys.path.insert(0, p)

import _hidstub  # noqa: F401
import known_ids
from test_families import FakeDevice, collection, families, poll


class Triage20261211Wave2Tests(unittest.TestCase):
    def test_aula_l9_38a6_28fd_product_gate_mouse_kind_and_protocol(self):
        loaded = families.load()
        spec = loaded["aula_x5"]
        self.assertEqual(spec.kind, "mouse")
        match = spec.device_for(0x38A6, 0x28FD, "AULA Receiver")
        self.assertIsNotNone(match)
        self.assertEqual(match.name, "狼蛛 L9")
        self.assertIsNone(spec.device_for(0x38A6, 0x28FD, "Other Receiver"))

        row = collection(
            vendor_id=0x38A6, product_id=0x28FD, product_string="AULA Receiver",
            usage_page=0xFFA8, usage=2, path=b"aula-l9-ffa8",
            physical_id=r"pnp:usb\vid_38a6&pid_28fd\rx1",
            input_report_length=64, output_report_length=64,
            input_report_sizes={"10": 64}, output_report_sizes={"11": 64},
        )
        gate_on = bytes([0x0A, 0xD0, 0x00, 0x00, 0x01]) + bytes(59)
        bat = bytearray(64)
        bat[0:4] = bytes([0x0A, 0x81, 0x00, 0x00])
        bat[17] = 0x00
        bat[18] = 84
        dev = FakeDevice(replies=[gate_on, bytes(bat)])
        statuses, _ = poll([row], dev)
        self.assertEqual(len(statuses), 1)
        self.assertEqual(
            (statuses[0].name, statuses[0].kind, statuses[0].level, statuses[0].charging, statuses[0].charging_known),
            ("狼蛛 L9", "mouse", 84, False, False),
        )
        self.assertEqual([w[:2] for w in dev.writes], [b"\x0b\xd0", b"\x0b\x81"])

        bat_chg = bytearray(bat)
        bat_chg[17] = 0x01
        bat_chg[18] = 92
        dev_chg = FakeDevice(replies=[gate_on, bytes(bat_chg)])
        statuses_chg, _ = poll([row], dev_chg)
        self.assertEqual(
            (statuses_chg[0].name, statuses_chg[0].kind, statuses_chg[0].level,
             statuses_chg[0].charging, statuses_chg[0].charging_known),
            ("狼蛛 L9", "mouse", 92, True, True),
        )

        # Gate offline (0A D0 .. 00 00) must stop cleanly without sending 0B 81.
        gate_off = bytes([0x0A, 0xD0, 0x02, 0x00, 0x00]) + bytes(59)
        dev_off = FakeDevice(replies=[gate_off])
        statuses_off, _ = poll([row], dev_off)
        self.assertEqual(statuses_off, [])
        self.assertEqual([w[:2] for w in dev_off.writes], [b"\x0b\xd0"])

        # Product-string mismatch or unproven report length must fail closed with zero writes.
        wrong_prod = dict(row, product_string="Other Receiver")
        dev_wrong = FakeDevice(replies=[gate_on, bytes(bat)])
        self.assertEqual(poll([wrong_prod], dev_wrong)[0], [])
        self.assertEqual(dev_wrong.writes, [])

        bad_row = dict(row, input_report_sizes={"10": 32})
        dev_bad = FakeDevice(replies=[gate_on, bytes(bat)])
        statuses_bad, _ = poll([bad_row], dev_bad)
        self.assertEqual(statuses_bad, [])
        self.assertEqual(dev_bad.writes, [])

    def test_onmicro_32c2_0066_status_command_and_prefer_product_name(self):
        row = collection(
            vendor_id=0x32C2, product_id=0x0066, product_string="M2 MAX-2.4G",
            usage_page=0xFFB5, usage=1, path=b"32c2-0066-ffb5",
            physical_id=r"pnp:usb\vid_32c2&pid_0066\rx1",
            input_report_length=8, output_report_length=8,
            input_report_sizes={"181": 8}, output_report_sizes={"181": 8},
        )
        # #2969: the heartbeat/register byte is a link flag (0x40), never a level; only the
        # status command B5 01 answers with the percent at byte 3 (acer-popgo-companion, battery-hub).
        link = bytes([0xB5, 0x67, 0x00, 0x00, 0x00, 0x00, 0x01, 0x40])
        status = bytes([0xB5, 0x01, 0x01, 78, 0x00, 0x00, 0x00, 0x00])
        dev = FakeDevice(replies=[link, status])
        statuses, _ = poll([row], dev)
        self.assertEqual(len(statuses), 1)
        self.assertEqual(
            (statuses[0].name, statuses[0].kind, statuses[0].level, statuses[0].charging_known),
            ("M2 MAX-2.4G", "mouse", 78, False),
        )
        self.assertEqual(dev.writes, [bytes([0xB5, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00])])
        batt_reg = status

        dev2 = FakeDevice(replies=[link, bytes([0xB5, 0x05, 0x94, 0x04, 0x00, 0x00, 0x40, 0x00])])
        self.assertEqual(poll([row], dev2)[0], [])

        # Unproven report ID or output length fails closed without writing.
        bad_id = dict(row, input_report_sizes={"99": 8}, output_report_sizes={"99": 8})
        dev3 = FakeDevice(replies=[batt_reg])
        self.assertEqual(poll([bad_id], dev3)[0], [])
        self.assertEqual(dev3.writes, [])

        bad_len = dict(row, output_report_sizes={"181": 16})
        dev4 = FakeDevice(replies=[batt_reg])
        self.assertEqual(poll([bad_len], dev4)[0], [])
        self.assertEqual(dev4.writes, [])

    def test_known_ids_index_includes_20261211_wave2_entries(self):
        index = known_ids.build_index()
        self.assertNotIn("families", index["unparsed"])
        rows = {(r["provider"], r["vendorId"], r["productId"], r["kind"]) for r in index["devices"]}
        self.assertIn(("families", 0x38A6, 0x28F9, "mouse"), rows)
        self.assertIn(("families", 0x38A6, 0x28FD, "mouse"), rows)
        self.assertIn(("families", 0x32C2, 0x0066, "mouse"), rows)


if __name__ == "__main__":
    unittest.main()

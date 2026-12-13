"""Offline regression tests for BY-tech MouseUni (IPI 雾 372E:10F9 / wired 372E:10F8)."""
from __future__ import annotations

from pathlib import Path
import sys
from unittest.mock import patch
import unittest

ENGINE = Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import _hidstub  # noqa: E402, F401
import battery_hid  # noqa: E402
import catalog  # noqa: E402
import families  # noqa: E402
from families import runner as family_runner  # noqa: E402
from families.spec import Report  # noqa: E402
import known_ids  # noqa: E402
from providers import eweadn_s9pro  # noqa: E402
from providers import families as families_provider  # noqa: E402


def _pad64(hex_prefix: str) -> bytes:
    raw = bytes.fromhex(hex_prefix)
    return raw + bytes(64 - len(raw))


HANDSHAKE_REQ = _pad64("08 FD 00 FA")
HANDSHAKE_OK = _pad64("08 FD 00 23 00 00 00 00 02 01 10 00 40 84")
STATUS_REQ = _pad64("08 02 00 00 00 F5")
STATUS_31_DISCHARGING = _pad64("08 02 00 00 04 01 01 1F 00 D0")
STATUS_31_CHARGING = _pad64("08 02 00 00 04 01 01 9F 00 50")
STATUS_OFFLINE = _pad64("08 02 00 00 04 01 00 00 00 F0")
STATUS_BAD_CHECKSUM = _pad64("08 02 00 00 04 01 01 1F 00 D1")
PUSH_CONNECT = _pad64("08 29 02 00 01 01 CA")
PUSH_BATTERY = _pad64("08 29 05 00 02 1F 00 A8")


def _wu_inventory(pid: int = 0x10F9):
    parent = rf"pnp:usb\vid_372e&pid_{pid:04x}\wu-mouse-a"
    common = dict(
        vendor_id=0x372E,
        product_id=pid,
        product_string="WU-mouse",
        physical_id=parent,
    )
    rows = [
        dict(common, interface_number=0, usage_page=0x0001, usage=0x0002,
             path=b"wu-mi00", input_report_length=8, feature_report_length=2),
        dict(common, interface_number=2, usage_page=0xFF00, usage=0x0001,
             path=b"wu-mi02-col03", feature_report_length=6),
        dict(common, interface_number=2, usage_page=0xFF00, usage=0x0001,
             path=b"wu-mi02-col04", feature_report_length=1032),
        dict(common, interface_number=2, usage_page=0xFF01, usage=0x0001,
             path=b"wu-mi02-col05", feature_report_length=8),
        dict(common, interface_number=3, usage_page=0xFF01, usage=0x0000,
             path=b"wu-mi03-col01", input_report_length=64, output_report_length=64,
             input_report_sizes={"9": 64}, output_report_sizes={"9": 64}),
        dict(common, interface_number=3, usage_page=0xFF00, usage=0x0001,
             path=b"wu-mi03-col02", feature_report_length=64,
             feature_report_sizes={"3": 64}, feature_report_proof="caps"),
        dict(common, interface_number=3, usage_page=0xFF04, usage=0x0001,
             path=b"wu-mi03-col04-r08", input_report_length=64, output_report_length=64,
             input_report_sizes={"8": 64}, output_report_sizes={"8": 64},
             input_report_proof="caps", output_report_proof="caps"),
    ]
    if pid == 0x10F9:
        # Wireless 372E:10F9 exposes an additional FF04:0001 collection for Report 0x0A.
        rows.append(dict(
            common, interface_number=3, usage_page=0xFF04, usage=0x0001,
            path=b"wu-mi03-col03-r0a", input_report_length=64, output_report_length=64,
            input_report_sizes={"10": 64}, output_report_sizes={"10": 64},
            input_report_proof="caps", output_report_proof="caps",
        ))
    return rows


class _FakeUniDevice:
    def __init__(self, reads=(), open_error=None):
        self._reads = list(reads)
        self.open_error = open_error
        self.opened = []
        self.writes = []
        self.closed = 0

    def open_path(self, path):
        if self.open_error is not None:
            raise self.open_error
        self.opened.append(path)

    def write(self, data):
        frame = bytes(data)
        self.writes.append(frame)
        return len(frame)

    def read(self, length, timeout_ms=0):
        assert length == 64
        return self._reads.pop(0) if self._reads else b""

    def send_feature_report(self, _data):
        raise AssertionError("bytech_mouse_uni must never send STALLing Feature 0x03")

    def get_feature_report(self, _report_id, _length):
        raise AssertionError("bytech_mouse_uni must never query Feature 0x03")

    def close(self):
        self.closed += 1


class BytechMouseUniTests(unittest.TestCase):
    def test_family_schema_collections_and_inventory_selection(self):
        fam = families.builtin_families()["bytech_mouse_uni"]
        self.assertEqual(fam.verification_level if hasattr(fam, "verification_level") else fam.level, "C")
        self.assertEqual(fam.kind, "mouse")
        self.assertEqual(fam.interface, 3)
        self.assertEqual(fam.collections, ((0xFF04, 0x0001),))
        self.assertEqual(fam.input_report, Report(8, 64))
        self.assertEqual(fam.output_report, Report(8, 64))
        self.assertEqual(fam.stand_aside_for, ())
        self.assertEqual([(d.vendor_id, d.product_id) for d in fam.devices], [(0x372E, 0x10F9), (0x372E, 0x10F8)])

        for pid in (0x10F9, 0x10F8):
            inv = _wu_inventory(pid)
            chosen, notes = families.select(inv)
            self.assertEqual(len(chosen), 1, (pid, notes))
            selected_fam, selected_dev, selected_info = chosen[0]
            self.assertEqual(selected_fam.id, "bytech_mouse_uni")
            self.assertEqual((selected_dev.vendor_id, selected_dev.product_id, selected_dev.name),
                             (0x372E, pid, "IPI 雾"))
            self.assertEqual(selected_info["path"], b"wu-mi03-col04-r08")

            # Legacy eweadn_s9pro must never touch 372E:10F9 or 372E:10F8 even with Feature 03 proven.
            with patch.object(battery_hid, "hid", _FakeUniDevice()), \
                    patch.object(battery_hid.hidlist, "enumerate", return_value=inv):
                self.assertEqual(eweadn_s9pro.EweadnS9ProProvider().poll(), [])

    def test_real_capture_replay_with_interleaved_pushes_and_exact_writes(self):
        for pid in (0x10F9, 0x10F8):
            inv = _wu_inventory(pid)
            # Interleave unsolicited pushes before handshake and before status reply.
            fake = _FakeUniDevice(reads=[
                PUSH_CONNECT,
                HANDSHAKE_OK,
                PUSH_BATTERY,
                STATUS_31_DISCHARGING,
            ])
            prov = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 0.0)
            with patch.object(families_provider.hidlist, "enumerate",
                              side_effect=lambda vid=0, rows=inv: [r for r in rows if r["vendor_id"] == vid]), \
                 patch.object(families_provider.hid, "device", return_value=fake):
                statuses = prov.poll()
            self.assertEqual(len(statuses), 1)
            status = statuses[0]
            self.assertEqual(
                (status.name, status.level, status.charging, status.charging_known,
                 status.verification_level, status.model_source),
                ("IPI 雾", 31, False, True, "C", "family:bytech_mouse_uni"),
            )
            self.assertEqual(fake.opened, [b"wu-mi03-col04-r08"])
            self.assertEqual(fake.writes, [HANDSHAKE_REQ, STATUS_REQ])
            self.assertEqual(fake.closed, 1)

    def test_charging_offline_bad_checksum_sleep_and_browser_contention(self):
        fam = families.builtin_families()["bytech_mouse_uni"]
        read = fam.reads[0]

        chg = family_runner.parse(read.reply, STATUS_31_CHARGING)
        self.assertEqual((chg.kind, chg.level, chg.charging, chg.charging_known), ("reading", 31, True, True))

        asleep = family_runner.parse(read.reply, STATUS_OFFLINE)
        self.assertEqual(asleep.kind, "asleep")

        bad = family_runner.parse(read.reply, STATUS_BAD_CHECKSUM)
        self.assertEqual((bad.kind, bad.note), ("rejected", "reply checksum"))

        # Asleep mouse (gate silent): sends only 08 FD 00 FA (never 08 02), not retired across rounds.
        inv = _wu_inventory(0x10F9)
        prov_sleep = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 0.0)
        for _ in range(4):
            fake_silent = _FakeUniDevice(reads=[])
            with patch.object(families_provider.hidlist, "enumerate",
                              side_effect=lambda vid=0: [r for r in inv if r["vendor_id"] == vid]), \
                 patch.object(families_provider.hid, "device", return_value=fake_silent):
                self.assertEqual(prov_sleep.poll(), [])
            if fake_silent.writes:
                self.assertEqual(fake_silent.writes, [HANDSHAKE_REQ])
        unit = families.memory_key(inv[0]["physical_id"])
        mem_entry = prov_sleep.memory._devices[("bytech_mouse_uni", unit)]
        self.assertEqual(mem_entry.retired, set())

        # IPI Hub WebHID exclusive lock (SHARING_VIOLATION on open_path): logs open failed, never retires.
        prov_busy = families_provider.FamiliesProvider(running=lambda _names: False, clock=lambda: 0.0)
        fake_busy = _FakeUniDevice(open_error=OSError("sharing violation"))
        with patch.object(families_provider.hidlist, "enumerate",
                          side_effect=lambda vid=0: [r for r in inv if r["vendor_id"] == vid]), \
             patch.object(families_provider.hid, "device", return_value=fake_busy):
            self.assertEqual(prov_busy.poll(), [])
        self.assertIn("bytech_mouse_uni: open failed; nothing sent", prov_busy.diagnostics())
        self.assertEqual(prov_busy.memory._devices[("bytech_mouse_uni", unit)].retired, set())

    def test_catalog_and_known_ids_routing(self):
        self.assertEqual(catalog.validate_catalog()["errors"], [])
        rows = {
            (d["vendorId"], d["productId"]): d
            for d in known_ids.build_index()["devices"]
            if d["vendorId"] == 0x372E
        }
        for pid in (0x10F9, 0x10F8):
            self.assertIn((0x372E, pid), rows)
            self.assertEqual(rows[(0x372E, pid)]["provider"], "families")
            self.assertEqual(rows[(0x372E, pid)]["name"], "IPI 雾")


if __name__ == "__main__":
    unittest.main()

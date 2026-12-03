"""Offline regressions for 2026-12-03 evening Wave 1 device batch."""
import os
import sys
import unittest
from unittest.mock import patch

ENGINE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
if ENGINE not in sys.path:
    sys.path.insert(0, ENGINE)
TESTS_DIR = os.path.dirname(os.path.abspath(__file__))
if TESTS_DIR not in sys.path:
    sys.path.insert(0, TESTS_DIR)

import _hidstub  # noqa: E402, F401
import families
from families import runner
from providers import logitech, lunafury, pulsar
import server
from test_families import FakeDevice, collection, poll


def _pad(hex_str, length):
    raw = bytearray.fromhex(hex_str)
    if len(raw) < length:
        raw.extend(b"\x00" * (length - len(raw)))
    return list(raw[:length])


class LunafuryPongZeroTests(unittest.TestCase):
    def _row(self, pid=0x0086, page=0xFFA0, usage=1, feature_sizes=None):
        return {
            "vendor_id": 0x373E,
            "product_id": pid,
            "product_string": "PONG ZERO 8K",
            "usage_page": page,
            "usage": usage,
            "interface_number": 1,
            "path": rf"\\?\hid#vid_373e&pid_{pid:04x}&mi_01#pong".encode(),
            "physical_id": rf"pnp:usb\vid_373e&pid_{pid:04x}\serial01",
            "feature_report_length": 65,
            "feature_report_sizes": {"0": 65} if feature_sizes is None else feature_sizes,
            "feature_report_proof": "caps",
        }

    def test_pong_zero_0086_reads_battery_and_charging(self):
        class _FakeDev:
            def __init__(self):
                self.sent = []
                self.closed = False

            def open_path(self, path):
                self.path = path

            def send_feature_report(self, data):
                self.sent.append(bytes(data))
                return len(data)

            def get_feature_report(self, rid, length):
                resp = bytearray(65)
                resp[0] = 0x00
                resp[1] = 0xA1
                resp[4] = 0x02
                resp[6] = 0x83
                resp[7] = 0x01  # charging
                resp[8] = 84    # 84%
                return list(resp)

            def close(self):
                self.closed = True

        fake = _FakeDev()
        with patch.object(lunafury.hidlist, "enumerate", return_value=[self._row()]), \
             patch.object(lunafury.hid, "device", return_value=fake), \
             patch.object(lunafury.time, "sleep"):
            statuses = lunafury.LunafuryProvider().poll()
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual(st.level, 84)
        self.assertIs(st.charging, True)
        self.assertIn("PONG ZERO 8K", st.name)
        self.assertEqual(len(fake.sent), 1)
        self.assertEqual(fake.sent[0][:7], bytes.fromhex("00 00 00 02 02 00 83"))
        self.assertTrue(fake.closed)

    def test_pong_zero_0086_unproven_feature_zero_writes(self):
        with patch.object(lunafury.hidlist, "enumerate", return_value=[self._row(feature_sizes={})]), \
             patch.object(lunafury.hid, "device") as mock_dev:
            statuses = lunafury.LunafuryProvider().poll()
        self.assertEqual(statuses, [])
        mock_dev.assert_not_called()


class VgnDragonfly3MasterWiredTests(unittest.TestCase):
    def test_wired_1005_enrolled_and_folded_with_wireless_1a05(self):
        self.assertIn((0x391D, 0x1005), pulsar.VGN_Y2_STRICT_IDS)
        self.assertEqual(pulsar.PIDS[0x391D][0x1005], "VGN Dragonfly 3 Master")
        self.assertEqual(
            server.CHARGING_TWINS.get((0x391D, 0x1005)),
            (0x391D, 0x1A05),
        )

    def test_wired_1005_reads_compx_reply_and_rejects_unproven(self):
        reply = bytearray(17)
        reply[0] = 0x08
        reply[1] = 0x04
        reply[5] = 0x02
        reply[6] = 77  # 77%
        reply[7] = 1   # charging
        reply[16] = (0x55 - sum(reply[:16])) & 0xFF

        row = {
            "vendor_id": 0x391D,
            "product_id": 0x1005,
            "product_string": "VGN Dragonfly 3 Master",
            "usage_page": 0xFF02,
            "usage": 0x0002,
            "interface_number": 1,
            "path": rb"\\?\hid#vid_391d&pid_1005&mi_01#master",
            "physical_id": r"pnp:usb\vid_391d&pid_1005\wired01",
            "input_report_length": 17,
            "output_report_length": 17,
            "input_report_sizes": {"8": 17},
            "output_report_sizes": {"8": 17},
            "input_report_proof": "caps",
            "output_report_proof": "caps",
        }

        class _FakeCompX:
            def __init__(self):
                self.writes = []

            def open_path(self, path):
                pass

            def set_nonblocking(self, flag):
                pass

            def write(self, data):
                self.writes.append(bytes(data))
                return len(data)

            def read(self, n, timeout_ms=0):
                return list(reply)

            def close(self):
                pass

        fake = _FakeCompX()
        with patch.object(pulsar.hidlist, "enumerate",
                          side_effect=lambda vid=0: [row] if vid in (0, 0x391D) else []), \
             patch.object(pulsar.hid, "device", return_value=fake):
            statuses = pulsar.PulsarProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 77)
        self.assertIs(statuses[0].charging, True)
        self.assertIs(statuses[0].charging_known, True)
        self.assertEqual(len(fake.writes), 1)

        unproven = dict(row, output_report_sizes={})
        with patch.object(pulsar.hidlist, "enumerate",
                          side_effect=lambda vid=0: [unproven] if vid in (0, 0x391D) else []), \
             patch.object(pulsar.hid, "device") as mock_dev:
            self.assertEqual(pulsar.PulsarProvider().poll(), [])
        mock_dev.assert_not_called()


class LogitechBluetoothHidppTests(unittest.TestCase):
    def _bt_row(self, pid=0xB01C, name="G603", page=0xFF43, usage=0x0202,
                in_sizes=None, out_sizes=None, path=None):
        if path is None:
            path = (
                rf"\\?\hid#{{00001812-0000-1000-8000-00805f9b34fb}}_dev_vid&02046d_pid&{pid:04x}"
                rf"#9&1234abcd&0&0002#{{4d1e55b2-f16f-11cf-88cb-001111000030}}"
            ).encode()
        return {
            "vendor_id": 0x046D,
            "product_id": pid,
            "product_string": name,
            "usage_page": page,
            "usage": usage,
            "path": path,
            "physical_id": rf"pnp:bthenum\vid_046d&pid_{pid:04x}\node1",
            "input_report_length": 20,
            "output_report_length": 20,
            "input_report_sizes": {"17": 20} if in_sizes is None else in_sizes,
            "output_report_sizes": {"17": 20} if out_sizes is None else out_sizes,
            "input_report_proof": "caps",
            "output_report_proof": "caps",
        }

    def test_bt_g603_ff43_0202_uses_direct_ff_and_skips_hidpp10(self):
        # 1) Root ping on dev 0xFF -> HID++ 2.0 (v4.5)
        # 2) Root getFeature(0x1004) -> index 0x07
        # 3) Unified battery (0x07) get_status -> level 68%, charging status 0 (discharging)
        def _responder(sent):
            rep = bytearray(20)
            rep[0] = 0x11
            rep[1] = sent[1]  # 0xFF
            rep[2] = sent[2]  # feature idx
            rep[3] = sent[3]  # fn|sw
            if sent[2] == 0x00 and (sent[3] >> 4) == 0x01:
                # Ping reply: v4.5, echo ping byte
                rep[4] = 4
                rep[5] = 5
                rep[6] = sent[6]
                return bytes(rep)
            if sent[2] == 0x00 and (sent[3] >> 4) == 0x00:
                fid = (sent[4] << 8) | sent[5]
                if fid == 0x1004:
                    rep[4] = 0x07
                return bytes(rep)
            if sent[2] == 0x07 and (sent[3] >> 4) == 0x01:
                rep[4] = 68  # level
                rep[5] = 68  # next_level
                rep[6] = 0   # discharging
                return bytes(rep)
            return b""

        class _BtHid:
            def __init__(self):
                self.writes = []
                self.queue = []

            def open_path(self, path):
                pass

            def set_nonblocking(self, flag):
                pass

            def write(self, data):
                raw = bytes(data)
                self.writes.append(raw)
                ans = _responder(raw)
                if ans:
                    self.queue.append(list(ans))
                return len(raw)

            def read(self, n, timeout_ms=0):
                if self.queue:
                    return self.queue.pop(0)
                return []

            def close(self):
                pass

        fake = _BtHid()
        with patch.object(logitech.hidlist, "enumerate", return_value=[self._bt_row()]), \
             patch.object(logitech.hid, "device", return_value=fake):
            statuses = logitech.LogitechProvider().poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 68)
        self.assertIs(statuses[0].charging, False)
        self.assertTrue(all(w[0] == 0x11 and w[1] == 0xFF for w in fake.writes))
        # Ensure zero HID++ 1.0 register reads (0x81 / 0x83) were sent
        self.assertFalse(any(w[2] in (0x81, 0x83) for w in fake.writes))

    def test_bt_unproven_or_duplicate_collection_opens_nothing(self):
        unproven = self._bt_row(out_sizes={})
        dup1 = self._bt_row(
            path=rb"\\?\hid#{00001812-0000-1000-8000-00805f9b34fb}_dev_vid&02046d_pid&b01c#9&1234abcd&0&0002#{guid}"
        )
        dup2 = self._bt_row(
            path=rb"\\?\hid#{00001812-0000-1000-8000-00805f9b34fb}_dev_vid&02046d_pid&b01c#9&1234abcd&0&0003#{guid}"
        )
        with patch.object(logitech.hid, "device") as mock_dev:
            with patch.object(logitech.hidlist, "enumerate", return_value=[unproven]):
                self.assertEqual(logitech.LogitechProvider().poll(), [])
            with patch.object(logitech.hidlist, "enumerate", return_value=[dup1, dup2]):
                self.assertEqual(logitech.LogitechProvider().poll(), [])
        mock_dev.assert_not_called()


class Wave1DeclarativeFamiliesTests(unittest.TestCase):
    def _family(self, fid):
        fams = {f.id: f for f in families.load().values()}
        self.assertIn(fid, fams)
        return fams[fid]

    def _active(self, fid):
        fam = self._family(fid)
        return patch.object(families, "active", return_value=[fam])

    def test_epos_h3pro_dongle_online_offline_and_wired(self):
        # Dongle online -> 76%
        conn_ok = _pad("01 EB FE 01 00 04 00 00 00 06 00 00 00 01 00 09 00 01", 107)
        batt_ok = _pad("01 EB FE 01 00 04 00 04 00 06 00 00 00 12 00 03 00 4C 00", 107)
        row_dongle = collection(
            vendor_id=0x1395, product_id=0x0303, product_string="EPOS H3PRO Dongle",
            interface_number=3, usage_page=0xFFFF, usage=0x0001,
            input_report_length=107, output_report_length=107,
            input_report_sizes={"1": 107}, output_report_sizes={"1": 107},
            physical_id=r"pnp:usb\vid_1395&pid_0303\epos1", path=b"epos-dongle",
        )
        with self._active("epos_h3pro_dongle"):
            dev = FakeDevice([conn_ok, batt_ok])
            statuses, _ = poll([row_dongle], dev)
            self.assertEqual(len(statuses), 1)
            self.assertEqual(statuses[0].level, 76)
            self.assertIs(statuses[0].charging_known, False)
            self.assertEqual(len(dev.writes), 2)

            # Offline gate -> stops after gate, never sends battery query
            conn_off = _pad("01 EB FE 01 00 04 00 00 00 06 00 00 00 01 00 09 00 00", 107)
            dev_off = FakeDevice([conn_off])
            statuses_off, _ = poll([row_dongle], dev_off)
            self.assertEqual(statuses_off, [])
            self.assertEqual(len(dev_off.writes), 1)

        # Wired direct query -> 91%
        wired_ok = _pad("01 EB FE 01 00 04 00 00 00 06 00 00 00 12 00 03 00 5B 00", 107)
        row_wired = collection(
            vendor_id=0x1395, product_id=0x0101, product_string="EPOS H3PRO Hybrid",
            interface_number=3, usage_page=0xFFFF, usage=0x0001,
            input_report_length=107, output_report_length=107,
            input_report_sizes={"1": 107}, output_report_sizes={"1": 107},
            physical_id=r"pnp:usb\vid_1395&pid_0101\epos2", path=b"epos-wired",
        )
        with self._active("epos_h3pro_wired"):
            dev_w = FakeDevice([wired_ok])
            statuses_w, _ = poll([row_wired], dev_w)
            self.assertEqual(len(statuses_w), 1)
            self.assertEqual(statuses_w[0].level, 91)
            self.assertEqual(len(dev_w.writes), 1)

    def test_akko_ff1c_charging_discharging_and_asleep(self):
        row = collection(
            vendor_id=0x38EE, product_id=0x0024, product_string="Akko 8K Receiver",
            usage_page=0xFF1C, usage=0x0092,
            input_report_length=64, output_report_length=64,
            input_report_sizes={"4": 64}, output_report_sizes={"4": 64},
            physical_id=r"pnp:usb\vid_38ee&pid_0024\akko1", path=b"akko-ff1c",
        )
        with self._active("akko_ff1c"):
            rep_chg = _pad("04 00 00 1A 06 00 00 00 52 01", 64)
            statuses, _ = poll([row], FakeDevice([rep_chg]))
            self.assertEqual(len(statuses), 1)
            self.assertEqual(statuses[0].level, 82)
            self.assertIs(statuses[0].charging, True)
            self.assertEqual(statuses[0].kind, "mouse")

            # Asleep (0%) -> no status
            rep_zero = _pad("04 00 00 1A 06 00 00 00 00 00", 64)
            statuses_zero, _ = poll([row], FakeDevice([rep_zero]))
            self.assertEqual(statuses_zero, [])

    def test_cherry_evision_and_mx3s_ff1c(self):
        row_k63 = collection(
            vendor_id=0x046A, product_id=0x0144, product_string="CHERRY XTRFY K63W Pro",
            usage_page=0xFF1C, usage=0x0092,
            input_report_length=64, output_report_length=64,
            input_report_sizes={"4": 64}, output_report_sizes={"4": 64},
            physical_id=r"pnp:usb\vid_046a&pid_0144\k63", path=b"cherry-k63",
        )
        with self._active("cherry_evision_ff1c"):
            gate_on = _pad("04 AA 00 AA 00 00 00 00 FF", 64)
            batt = _pad("04 A0 00 9A 06 00 00 00 41 00", 64)
            dev = FakeDevice([gate_on, batt])
            statuses, _ = poll([row_k63], dev)
            self.assertEqual(len(statuses), 1)
            self.assertEqual(statuses[0].level, 65)
            self.assertIs(statuses[0].charging, False)

            gate_off = _pad("04 AA 00 AA 00 00 00 00 00", 64)
            dev_off = FakeDevice([gate_off])
            self.assertEqual(poll([row_k63], dev_off)[0], [])
            self.assertEqual(len(dev_off.writes), 1)

        row_mx3s = collection(
            vendor_id=0x046A, product_id=0x00EA, product_string="CHERRY MX 3.0S",
            usage_page=0xFF1C, usage=0x0092,
            input_report_length=64, output_report_length=64,
            input_report_sizes={"4": 64}, output_report_sizes={"4": 64},
            physical_id=r"pnp:usb\vid_046a&pid_00ea\mx3s", path=b"cherry-mx3s",
        )
        with self._active("cherry_mx3s_ff1c"):
            batt_mx = _pad("04 72 00 1A 03 00 00 00 58 01", 64)
            statuses_mx, _ = poll([row_mx3s], FakeDevice([batt_mx]))
            self.assertEqual(len(statuses_mx), 1)
            self.assertEqual(statuses_mx[0].level, 88)
            self.assertIs(statuses_mx[0].charging, True)

    def test_sony_pulse3d_passive_zero_writes(self):
        row = collection(
            vendor_id=0x054C, product_id=0x0D5E, product_string="PULSE 3D Wireless Headset",
            usage_page=0xFF01, usage=0x0020,
            input_report_length=8, output_report_length=0,
            input_report_sizes={"176": 8}, output_report_sizes={},
            physical_id=r"pnp:usb\vid_054c&pid_0d5e\pulse3d", path=b"sony-pulse3d",
        )
        with self._active("sony_pulse3d_passive"):
            # Connected (byte4 & 0x08 == 0x08), 72% (0x48)
            dev_ok = FakeDevice([[0xB0, 0x00, 0x00, 72, 0x08, 0x00, 0x00, 0x00]])
            statuses, _ = poll([row], dev_ok)
            self.assertEqual(len(statuses), 1)
            self.assertEqual(statuses[0].level, 72)
            self.assertEqual(dev_ok.writes, [])

            # Disconnected (byte4 & 0x08 == 0x00) -> no status, zero writes
            dev_off = FakeDevice([[0xB0, 0x00, 0x00, 72, 0x00, 0x00, 0x00, 0x00]])
            self.assertEqual(poll([row], dev_off)[0], [])
            self.assertEqual(dev_off.writes, [])

            # Charging sentinel 0x80 (128 > 100) -> rejected/skipped, zero writes
            dev_chg = FakeDevice([[0xB0, 0x00, 0x00, 0x80, 0x08, 0x00, 0x00, 0x00]])
            self.assertEqual(poll([row], dev_chg)[0], [])
            self.assertEqual(dev_chg.writes, [])


if __name__ == "__main__":
    unittest.main()

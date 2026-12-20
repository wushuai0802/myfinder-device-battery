"""Offline protocol and provider checks for Dareu 2.4G JM receiver (260D:1156)."""
import json
import unittest
from pathlib import Path
from unittest.mock import patch

from test_families import FakeDevice, collection, poll
import families
from families import runner, spec


DOCUMENT = json.loads(
    (Path(families.__file__).with_name("builtin") / "dareu_jm_24g.json").read_text(encoding="utf-8")
)
GATE_REQUEST = bytes.fromhex("08 03 00 00 00 00 00 00 00 00 00 00 00 00 00 00 4A")
BATTERY_REQUEST = bytes.fromhex("08 04 00 00 00 00 00 00 00 00 00 00 00 00 00 00 49")


def frame17(head_hex=""):
    head = bytes.fromhex(head_hex) if head_hex else b""
    return list(head + bytes(17 - len(head)))


def receiver(**changes):
    row = collection(
        vendor_id=0x260D, product_id=0x1156,
        product_string="2.4G Wireless Receiver",
        usage_page=0xFF02, usage=0x0002, path=b"dareu-1156-ff02",
        physical_id=r"pnp:usb\vid_260d&pid_1156\receiver",
        input_report_length=17, output_report_length=17,
        input_report_sizes={"8": 17}, output_report_sizes={"8": 17},
    )
    row.update(changes)
    return row


def gate_reply(online=1):
    reply = frame17("08 03 00 00 00 01")
    reply[6] = online
    reply[16] = (0x55 - sum(reply[:16])) & 0xFF
    return reply


def battery_reply(percent=75, status=0):
    reply = frame17("08 04 00 00 00 02")
    reply[6] = percent
    reply[7] = status
    reply[16] = (0x55 - sum(reply[:16])) & 0xFF
    return reply


class DareuJm24gTests(unittest.TestCase):
    def setUp(self):
        self.family = spec.parse_family(DOCUMENT)
        self.read = self.family.reads[0]

    def run_frames(self, replies):
        device = FakeDevice(replies)
        outcome = runner.run(device, self.family, self.read, clock=lambda: 0.0)
        self.assertEqual(device.feature_sets, [])
        self.assertEqual(device.feature_gets, [])
        return outcome, device

    def poll_rows(self, rows, device):
        mouse = receiver(usage_page=1, usage=2, path=b"dareu-1156-mouse")
        with patch.object(families, "families", return_value={self.family.id: self.family}):
            return poll([mouse] + rows, device)

    def test_builtin_identity_and_report_spec(self):
        loaded = families.load()
        self.assertIn("dareu_jm_24g", loaded)
        self.assertEqual(self.family.level, "C")
        self.assertEqual(self.family.kind, "mouse")
        self.assertFalse(self.family.probe)
        self.assertEqual(len(self.family.devices), 5)
        by_pid = {d.product_id: d for d in self.family.devices}
        self.assertEqual(set(by_pid), {0x1114, 0x1156, 0x1175, 0x1257, 0x1261})
        self.assertEqual((by_pid[0x1114].vendor_id, by_pid[0x1114].name, by_pid[0x1114].product_string),
                         (0x260D, "Dareu 2.4G 鼠标", "2.4G Wireless Receiver"))
        self.assertEqual((by_pid[0x1156].vendor_id, by_pid[0x1156].product_string),
                         (0x260D, "2.4G Wireless Receiver"))
        self.assertEqual((by_pid[0x1175].vendor_id, by_pid[0x1175].name, by_pid[0x1175].product_string),
                         (0x260D, "Dareu A950 Air", "DAREU Receiver"))
        self.assertEqual((by_pid[0x1257].vendor_id, by_pid[0x1257].name, by_pid[0x1257].product_string),
                         (0x260D, "Dareu 2.4G 鼠标", "DAREU Receiver"))
        self.assertEqual((by_pid[0x1261].vendor_id, by_pid[0x1261].name, by_pid[0x1261].product_string),
                         (0x260D, "Dareu TM290", "DAREU Receiver"))
        self.assertEqual(self.family.collections, ((0xFF02, 0x0002),))
        self.assertEqual((self.family.input_report.report_id, self.family.input_report.length), (8, 17))
        self.assertEqual((self.family.output_report.report_id, self.family.output_report.length), (8, 17))
        self.assertIsNone(self.family.feature_report)
        self.assertEqual(sum(GATE_REQUEST) & 0xFF, 0x55)
        self.assertEqual(sum(BATTERY_REQUEST) & 0xFF, 0x55)

    def test_gate_online_then_battery_and_charging_states(self):
        for percent in (0, 63, 100):
            for status, expected_charging in ((0, False), (1, True), (2, True)):
                with self.subTest(percent=percent, status=status):
                    outcome, device = self.run_frames([gate_reply(1), battery_reply(percent, status)])
                    self.assertEqual(outcome.kind, "reading")
                    self.assertEqual(outcome.level, percent)
                    self.assertEqual(outcome.charging, expected_charging)
                    self.assertTrue(outcome.charging_known)
                    self.assertEqual(device.writes, [GATE_REQUEST, BATTERY_REQUEST])

    def test_skips_0a_push_events_and_echoes(self):
        event_0a = frame17("08 0A 01 02 03 04 55 00")
        outcome, device = self.run_frames([
            list(GATE_REQUEST),
            event_0a,
            gate_reply(1),
            list(BATTERY_REQUEST),
            event_0a,
            battery_reply(88, 1),
        ])
        self.assertEqual(outcome.kind, "reading")
        self.assertEqual(outcome.level, 88)
        self.assertTrue(outcome.charging)
        self.assertTrue(outcome.charging_known)
        self.assertEqual(device.writes, [GATE_REQUEST, BATTERY_REQUEST])

    def test_gate_offline_returns_asleep_without_battery_query(self):
        outcome, device = self.run_frames([gate_reply(0)])
        self.assertEqual(outcome.kind, "asleep")
        self.assertIsNone(outcome.level)
        self.assertEqual(device.writes, [GATE_REQUEST])

    def test_gate_silent_or_malformed_never_sends_battery_query(self):
        corrupted_online = gate_reply(1)
        corrupted_online[16] ^= 0x01
        corrupted_offline = gate_reply(0)
        corrupted_offline[16] ^= 0x01
        bad_gates = [
            [],
            gate_reply(1)[:16],
            gate_reply(1) + [0],
            list(GATE_REQUEST),
            corrupted_online,
            corrupted_offline,
            frame17("09 03 00 00 00 01 01"),
            frame17("08 04 00 00 00 01 01"),
            gate_reply(2),
            gate_reply(0xFF),
        ]
        for idx, bad in enumerate(bad_gates):
            with self.subTest(case=idx):
                outcome, device = self.run_frames([bad])
                self.assertIn(outcome.kind, ("silent", "rejected"))
                self.assertEqual(device.writes, [GATE_REQUEST])

    def test_invalid_battery_replies_fail_closed(self):
        corrupted_battery = battery_reply(50, 0)
        corrupted_battery[6] = 51  # stale checksum
        bad_replies = [
            [],
            battery_reply(50, 0)[:16],
            battery_reply(50, 0) + [0],
            list(BATTERY_REQUEST),
            corrupted_battery,
            frame17("09 04 00 00 00 02 32 00"),
            frame17("08 05 00 00 00 02 32 00"),
            battery_reply(101, 0),
            battery_reply(0xFF, 0),
            battery_reply(50, 3),
            battery_reply(50, 0xFF),
        ]
        for idx, bad in enumerate(bad_replies):
            with self.subTest(case=idx):
                outcome, device = self.run_frames([gate_reply(1), bad])
                self.assertIn(outcome.kind, ("silent", "rejected"))
                self.assertIsNone(outcome.level)
                self.assertEqual(device.writes, [GATE_REQUEST, BATTERY_REQUEST])

    def test_provider_selection_and_fail_closed_descriptor_gates(self):
        good_device = FakeDevice([gate_reply(1), battery_reply(91, 0)])
        statuses, _ = self.poll_rows([receiver()], good_device)
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 91)
        self.assertFalse(statuses[0].charging)
        self.assertTrue(statuses[0].charging_known)
        self.assertEqual(good_device.writes, [GATE_REQUEST, BATTERY_REQUEST])

        # Sibling FF04:0002 / FF03:0000 / FF05:0000 collections do not cause ambiguity.
        siblings = [
            receiver(),
            receiver(usage_page=0xFF03, usage=0x0000, path=b"dareu-1156-ff03"),
            receiver(usage_page=0xFF04, usage=0x0002, path=b"dareu-1156-ff04"),
            receiver(usage_page=0xFF05, usage=0x0000, path=b"dareu-1156-ff05"),
        ]
        sibling_dev = FakeDevice([gate_reply(1), battery_reply(64, 2)])
        statuses, _ = self.poll_rows(siblings, sibling_dev)
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 64)
        self.assertTrue(statuses[0].charging)

        blocked_cases = [
            [receiver(product_id=0x1074)],
            [receiver(product_string="Other Receiver")],
            [receiver(usage_page=0xFF04, usage=0x0002)],
            [receiver(input_report_sizes={"8": 16})],
            [receiver(output_report_sizes={"8": 64})],
            [receiver(input_report_sizes=None)],
            [receiver(output_report_sizes=None)],
            [receiver(physical_id="path:unparented")],
            [receiver(path=b"a"), receiver(path=b"b")],
        ]
        for idx, rows in enumerate(blocked_cases):
            with self.subTest(blocked=idx):
                dev = FakeDevice([gate_reply(1), battery_reply(50, 0)])
                out, _ = self.poll_rows(rows, dev)
                self.assertEqual(out, [])
                self.assertEqual(dev.writes, [])

    def test_a950_air_1175_live_capture_and_gates(self):
        a950 = receiver(
            product_id=0x1175,
            product_string="DAREU Receiver",
            path=b"dareu-1175-ff02",
            physical_id=r"pnp:usb\vid_260d&pid_1175\6&549c502&0&3",
        )
        mouse = dict(a950, usage_page=1, usage=2, path=b"dareu-1175-mouse")
        captured_gate = list(bytes.fromhex("08030000000101699e4d000000000000f4"))
        captured_bat = list(bytes.fromhex("0804000000025f00100a000000000000ce"))
        dev = FakeDevice([captured_gate, captured_bat])
        with patch.object(families, "families", return_value={self.family.id: self.family}):
            statuses, _ = poll([mouse, a950], dev)
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].charging, statuses[0].charging_known),
                         ("Dareu A950 Air", 95, False, True))
        self.assertEqual(dev.writes, [GATE_REQUEST, BATTERY_REQUEST])

        for bad in (
            dict(a950, product_string="2.4G Wireless Receiver"),
            dict(a950, physical_id=r"pnp:usb\vid_260d&pid_1156\6&549c502&0&3"),
            dict(a950, physical_id="path:unparented"),
        ):
            bad_dev = FakeDevice([captured_gate, captured_bat])
            with patch.object(families, "families", return_value={self.family.id: self.family}):
                out, _ = poll([mouse, bad], bad_dev)
            self.assertEqual(out, [])
            self.assertEqual(bad_dev.writes, [])

    def test_260d_1114_tm265_receiver_reads_battery(self):
        self.assertIn(("dareu_jm_24g", 0x260D, 0x1114), families._RECEIVER_PARENTS)
        rx = receiver(
            product_id=0x1114,
            product_string="2.4G Wireless Receiver",
            path=b"dareu-1114-ff02",
            physical_id=r"pnp:usb\vid_260d&pid_1114\6&1114&0&5",
        )
        mouse = dict(rx, usage_page=1, usage=2, path=b"dareu-1114-mouse")
        dev = FakeDevice([gate_reply(1), battery_reply(82, 1)])
        with patch.object(families, "families", return_value={self.family.id: self.family}):
            statuses, _ = poll([mouse, rx], dev)
        self.assertEqual(len(statuses), 1)
        self.assertEqual(
            (statuses[0].name, statuses[0].level, statuses[0].charging, statuses[0].charging_known),
            ("Dareu 2.4G 鼠标", 82, True, True),
        )
        self.assertEqual(dev.writes, [GATE_REQUEST, BATTERY_REQUEST])

    def test_a950_air_1175_single_id_caps_fallback_proof(self):
        """#3477 (Win10 ver=0300): when battery_caps and raw descriptor fail, read-only HidP init proof 0x08/17B selects dareu_jm_24g."""
        import ctypes as c
        from types import SimpleNamespace
        from unittest.mock import MagicMock
        import standardhid
        import topology

        def _fake_discover_with_caps(feature_len=0, init_supported=True, exact_map=None):
            fake_attrs = topology._Attributes(c.sizeof(topology._Attributes), 0x260D, 0x1175, 0x0300)
            fake_caps = standardhid.Caps(
                usage=0x0002, page=0xFF02, input=17, output=17, feature=feature_len,
                reserved=(c.c_ushort * 17)(), links=0, ib=1, iv=0, id=0,
                ob=1, ov=0, od=0, fb=0, fv=0, fd=0,
            )
            path = r"\\?\hid#vid_260d&pid_1175&mi_01&col05#7&12345&0&0000"
            raw_row = {
                "path": path.encode("ascii"),
                "vendor_id": 0x260D,
                "product_id": 0x1175,
                "release_number": 0x0300,
                "usage_page": 0xFF02,
                "usage": 0x0002,
                "interface_number": 1,
                "product_string": "DAREU Receiver",
                "manufacturer_string": "Compx",
                "physical_id": r"pnp:usb\vid_260d&pid_1175\6&3477&0&1",
                "input_report_length": 17,
                "output_report_length": 17,
                "feature_report_length": feature_len,
            }

            fake_kernel = MagicMock()
            fake_kernel.CreateFileW.return_value = 123
            fake_kernel.CloseHandle.return_value = 1
            fake_hid = MagicMock()
            def _get_attrs(h, ref):
                c.memmove(ref, c.byref(fake_attrs), c.sizeof(fake_attrs))
                return 1

            def _get_caps(data_val, ref):
                c.memmove(ref, c.byref(fake_caps), c.sizeof(fake_caps))
                return 0x00110000

            def _get_prod(h, buf, n):
                raw_s = "DAREU Receiver".encode("utf-16le") + b"\x00\x00"
                c.memmove(buf, raw_s, len(raw_s))
                return 1

            def _get_mfr(h, buf, n):
                raw_s = "Compx".encode("utf-16le") + b"\x00\x00"
                c.memmove(buf, raw_s, len(raw_s))
                return 1

            fake_hid.HidD_GetAttributes.side_effect = _get_attrs
            fake_hid.HidD_GetPreparsedData.side_effect = lambda h, ref: (
                setattr(ref._obj, "value", 456) or 1
            )
            fake_hid.HidD_FreePreparsedData.return_value = 1
            fake_hid.HidP_GetCaps.side_effect = _get_caps
            fake_hid.HidD_GetProductString.side_effect = _get_prod
            fake_hid.HidD_GetManufacturerString.side_effect = _get_mfr
            fake_hid.HidD_GetSerialNumberString.return_value = 0
            init_calls = []

            def _fake_init(hid_dll, data_val, report_id, length):
                init_calls.append((report_id, length))
                return init_supported

            exact_calls = []

            def _fake_exact(hid_dll, data_val, caps_val, direction, initialized_id=None):
                exact_calls.append((direction, initialized_id))
                if exact_map is None:
                    return {"8": 17} if initialized_id == 0x08 else None
                return exact_map.get((direction, initialized_id))

            def _fake_windll(name, **kwargs):
                return fake_kernel if name == "kernel32" else fake_hid

            with patch.object(topology, "os", SimpleNamespace(name="nt")), \
                 patch.object(topology.c, "WinDLL", side_effect=_fake_windll, create=True), \
                 patch.object(topology, "enrich", side_effect=lambda inv, excl: [dict(inv[0], physical_id=raw_row["physical_id"])]), \
                 patch.object(topology, "_descriptor_fallback") as mock_fb, \
                 patch.object(topology, "_windows_report_id_supported", side_effect=_fake_init), \
                 patch.object(topology, "_exact_caps_maximum", side_effect=_fake_exact), \
                 patch("battery_hid.battery_caps", return_value={"input_report_sizes": None, "output_report_sizes": None}):
                topology._descriptor_cache.clear()
                topology._descriptor_paths = frozenset()
                res = topology.discover([path], full=True)
            return res, mock_fb, init_calls, exact_calls

        rows, mock_fb, init_calls, exact_calls = _fake_discover_with_caps()
        self.assertEqual(mock_fb.call_count, 1)
        self.assertEqual(init_calls, [(0x08, 17)])
        self.assertEqual(exact_calls, [(0, 0x08), (1, 0x08)])
        self.assertEqual(len(rows), 1)
        self.assertEqual(rows[0]["input_report_sizes"], {"8": 17})
        self.assertEqual(rows[0]["output_report_sizes"], {"8": 17})
        self.assertEqual(rows[0]["input_report_proof"], "caps")
        self.assertEqual(rows[0]["output_report_proof"], "caps")
        chosen, notes = families.select(rows)
        self.assertEqual(len(chosen), 1, notes)
        self.assertEqual(chosen[0][0].id, "dareu_jm_24g")

        # Fail-closed: unsupported report ID 0x08 -> sizes stay None and not selected.
        rows_no_id, _, _, exact_no_id = _fake_discover_with_caps(init_supported=False)
        self.assertEqual(exact_no_id, [])
        self.assertIsNone(rows_no_id[0].get("input_report_sizes"))
        chosen_no_id, _ = families.select(rows_no_id)
        self.assertEqual(chosen_no_id, [])

        # Fail-closed: non-zero feature_report_length blocks single-id fallback.
        rows_feat, _, init_feat, exact_feat = _fake_discover_with_caps(feature_len=8)
        self.assertEqual(init_feat, [])
        self.assertEqual(exact_feat, [])
        self.assertIsNone(rows_feat[0].get("input_report_sizes"))
        chosen_feat, _ = families.select(rows_feat)
        self.assertEqual(chosen_feat, [])


if __name__ == "__main__":
    unittest.main()

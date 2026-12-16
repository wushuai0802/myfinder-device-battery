"""Offline hardening regression tests for Batch F headset & system providers.

Covers phone_link, sony_inzone_h9, hyperx_flight2, atk_n9_serial, and xinput.
No real HID, serial, or XInput hardware is accessed.
"""
from __future__ import annotations

import json
import math
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import _hidstub  # noqa: F401, E402
from providers import (  # noqa: E402
    atk_n9_serial,
    hyperx_flight2,
    phone_link,
    sony_inzone_h9,
    xinput,
)


class BatchFHardeningTests(unittest.TestCase):
    # ------------------------------------------------------------------
    # 1. phone_link
    # ------------------------------------------------------------------
    def test_phone_link_nan_inf_and_out_of_range_timestamps_never_crash_or_bypass_expiry(self):
        card = {
            "speak": "Pixel 9 - Connected to your PC",
            "body": [{"tooltip": "Battery 78% remaining"}],
        }
        with tempfile.TemporaryDirectory() as tmp:
            p = Path(tmp) / "StartMenuCompanion.json"
            p.write_text(json.dumps(card), encoding="utf-8")
            self.assertIsNone(phone_link.read_phone_link_card(p, now=float("nan")))
            self.assertIsNone(phone_link.read_phone_link_card(p, now=float("inf")))
            self.assertIsNone(phone_link.read_phone_link_card(p, now=True))
            self.assertIsNone(phone_link.read_phone_link_card(123))  # type: ignore[arg-type]
            self.assertIsNone(phone_link._utc_iso(1e20))
            self.assertIsNone(phone_link._utc_iso(float("nan")))
            # Valid card via str path still works cleanly (Red Line 2 compatible).
            r = phone_link.read_phone_link_card(str(p), now=p.stat().st_mtime + 10.0)  # type: ignore[arg-type]
            self.assertIsNotNone(r)
            assert r is not None
            self.assertEqual((r.name, r.percent, r.expired), ("Pixel 9", 78, False))

    # ------------------------------------------------------------------
    # 2. sony_inzone_h9
    # ------------------------------------------------------------------
    def test_sony_inzone_h9_parsers_and_poll_sanitization(self):
        with self.assertRaises(ValueError):
            sony_inzone_h9.make_hci_request(True, 1)
        self.assertIsNone(sony_inzone_h9.parse_connected_event(None))  # type: ignore[arg-type]
        self.assertIsNone(sony_inzone_h9.parse_battery_event(None))  # type: ignore[arg-type]
        self.assertIsNone(sony_inzone_h9.parse_connected_event(b"short"))
        self.assertEqual(sony_inzone_h9.MAX_EXCHANGE_READS, 2048)

        # Enum error must not leak private exception text into diagnostics.
        def bad_enum():
            raise OSError("C:\\Users\\secret\\private-path")

        prov_err = sony_inzone_h9.SonyInzoneH9Provider(enumerate_ports=bad_enum)
        self.assertEqual(prov_err.poll(), [])
        self.assertEqual(prov_err.diagnostics(), ["INZONE H9/H7 port enumeration failed"])
        self.assertNotIn("secret", " ".join(prov_err.diagnostics()))

        # Malformed entries and per-port I/O exceptions do not break subsequent valid ports.
        def mixed_ports():
            return [
                None,
                ("only-one",),
                (r"pnp:usb\vid_054c&pid_0e53\a", "COM3"),
                (r"pnp:usb\vid_054c&pid_0e53\A", "COM4"),  # case-insensitive duplicate physical
                (r"pnp:usb\vid_054c&pid_0e53\b", "COM5"),
            ]

        def fake_query(com_port):
            if com_port == "COM3":
                raise OSError("private-com-error")
            return "ok", (67, True)

        prov = sony_inzone_h9.SonyInzoneH9Provider(enumerate_ports=mixed_ports, query_port=fake_query)
        statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].level, statuses[0].charging), (67, True))
        self.assertNotIn("private-com-error", " ".join(prov.diagnostics()))

    # ------------------------------------------------------------------
    # 3. hyperx_flight2
    # ------------------------------------------------------------------
    def test_hyperx_flight2_error_redaction_and_malformed_inventory(self):
        class _FailOpenDev:
            def open_path(self, path):
                raise OSError("\\\\?\\hid#secret-serial-12345")

            def close(self):
                pass

        info = {
            "vendor_id": 0x03F0, "product_id": 0x0AC1,
            "usage_page": 0xFF90, "usage": 0xFF00,
            "input_report_length": 64,
            "path": b"flight2-ok", "physical_id": "pnp:usb\\vid_03f0&pid_0ac1\\1",
        }
        prov = hyperx_flight2.HyperxFlight2Provider()
        try:
            with patch.object(hyperx_flight2, "hid", object()), \
                    patch.object(hyperx_flight2.hidlist, "enumerate", return_value=[
                        None,
                        {"vendor_id": 0x03F0, "product_id": [0x0AC1]},
                        dict(info, path=b"bad\x00path", physical_id="pnp:usb\\vid_03f0&pid_0ac1\\2"),
                        info,
                    ]), \
                    patch.object(hyperx_flight2, "open_hid_device", return_value=_FailOpenDev()):
                self.assertEqual(prov.poll(), [])
            diag_text = " ".join(prov.diagnostics())
            self.assertIn("HyperX Flight 2 HID open failed", diag_text)
            self.assertNotIn("secret-serial-12345", diag_text)
        finally:
            prov.close()

    # ------------------------------------------------------------------
    # 4. atk_n9_serial
    # ------------------------------------------------------------------
    def test_atk_n9_serial_redline_write_and_malformed_inputs(self):
        with self.assertRaises(ValueError):
            atk_n9_serial.build_request(True)
        self.assertIsNone(atk_n9_serial.extract_matching_frame(None, atk_n9_serial.parse_status_frame))  # type: ignore[arg-type]

        status_reply = bytes([0x04, 0x00, 0x04, 0x00, 0x01]) + bytes(59)
        bat_reply = bytes([0x04, 0x00, 0x03, 0x00, 0x37]) + bytes(59)  # 55%

        class _PaddedSerial:
            def __init__(self, writes, reads):
                self.writes = list(writes)
                self.reads = list(reads)
                self.closed = False

            def purge(self, *, rx=True, tx=False):
                pass

            def write(self, data):
                return self.writes.pop(0) if self.writes else len(data)

            def read(self, size):
                return self.reads.pop(0) if self.reads else b""

            def close(self):
                self.closed = True

        # Red Line 1: write count >= FRAME_BYTES succeeds; non-int / <=0 / short fails safely.
        p_ok = _PaddedSerial([65, 64], [status_reply, bat_reply])
        prov = atk_n9_serial.AtkN9SerialProvider(
            enumerate_ports=lambda: [None, ("pnp:usb\\vid_373b&pid_1204\\1", "COM4")],
            open_port=lambda _c: p_ok,
        )
        with patch.object(atk_n9_serial.hidlist, "enumerate", return_value=[
            None,
            {"vendor_id": 0x373B, "product_id": [0x1204]},
            {"vendor_id": 0x373B, "product_id": 0x1204, "physical_id": "pnp:usb\\vid_373b&pid_1204\\1"},
        ]):
            [st] = prov.poll()
        self.assertEqual((st.level, st.charging), (55, False))
        self.assertTrue(p_ok.closed)

        for bad_w in (-1, 0, 63, True, None):
            with self.subTest(bad_w=bad_w):
                p_bad = _PaddedSerial([bad_w], [status_reply])
                prov_bad = atk_n9_serial.AtkN9SerialProvider(
                    enumerate_ports=lambda: [("pnp:usb\\vid_373b&pid_1204\\1", "COM4")],
                    open_port=lambda _c: p_bad,
                )
                with patch.object(atk_n9_serial.hidlist, "enumerate", return_value=[]):
                    self.assertEqual(prov_bad.poll(), [])
                self.assertTrue(p_bad.closed)

    # ------------------------------------------------------------------
    # 5. xinput
    # ------------------------------------------------------------------
    def test_xinput_slot_exception_does_not_abort_remaining_slots(self):
        def fake_state(slot, state_ptr):
            if slot == 0:
                raise OSError("driver hiccup")
            return 0 if slot == 1 else 1167

        def fake_bat(slot, devtype, bat_ptr):
            bat_ptr._obj.BatteryType = xinput.BATTERY_TYPE_NIMH
            bat_ptr._obj.BatteryLevel = 3
            return 0

        prov = xinput.XInputProvider()
        prov._functions = (fake_state, fake_bat)
        statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].key, statuses[0].level), ("xinput:1", 100))
        self.assertIn("slot 0: state query failed", prov.diagnostics())


if __name__ == "__main__":
    unittest.main()

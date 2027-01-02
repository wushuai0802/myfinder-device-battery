"""Tests for declarative controls v2 framework and dareu_jm_24g polling-rate adapter (R-06-B)."""
from __future__ import annotations

import os
import sys
import unittest
from dataclasses import replace

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import _hidstub  # noqa: E402, F401
import families
from families import controls as fam_controls
from families.controls import dareu_jm_24g as jm_ctrl
import hid_guard
import server
from device_pack import parse_pack
from providers import families as fam_provider
from test_dareu_jm_24g import battery_reply, gate_reply, receiver
from test_families import FakeDevice, poll

PHYSICAL = "pnp:usb\\vid_260d&pid_1156\\fixture-ctrl"


class FakeControlDevice:
    """In-memory CompX 17B mouse supporting battery + polling-rate read/write."""

    def __init__(self, rate_hz=1000, *, drop_write_reply=False, ignore_write=False, fail_post_read=False):
        self.rate_code = jm_ctrl.POLLING_HZ_TO_CODE[rate_hz]
        self.drop_write_reply = drop_write_reply
        self.ignore_write = ignore_write
        self.fail_post_read = fail_post_read
        self.writes: list[bytes] = []
        self._queue: list[bytes] = []
        self._post_write = False

    def open_path(self, _path):
        pass

    def close(self):
        pass

    def write(self, data):
        frame = bytes(data)
        self.writes.append(frame)
        cmd = frame[1]
        addr = (frame[3] << 8) | frame[4]
        if cmd == 0x03:
            self._queue.append(bytes(gate_reply()))
        elif cmd == 0x04:
            self._queue.append(bytes(battery_reply()))
        elif cmd == 0x08 and addr == 0x0000:
            if self._post_write and self.fail_post_read:
                return len(frame)
            code = self.rate_code
            self._queue.append(jm_ctrl._frame(0x08, 0x0000, 2, (code, (0x55 - code) & 0xFF)))
        elif cmd == 0x07 and addr == 0x0000:
            self._post_write = True
            code = frame[6]
            if not self.ignore_write and code in jm_ctrl.POLLING_CODE_TO_HZ:
                self.rate_code = code
            if not self.drop_write_reply:
                self._queue.append(jm_ctrl._frame(0x07, 0x0000, 2, (code, (0x55 - code) & 0xFF)))
        return len(frame)

    def read(self, _length, _timeout_ms=0):
        if self._queue:
            return list(self._queue.pop(0))
        return []

    def send_feature_report(self, _data):
        raise AssertionError("unexpected feature write")

    def get_feature_report(self, _rid, _length):
        return []

    def get_input_report(self, _rid, _length):
        return []


class FamiliesControlsV2Tests(unittest.TestCase):
    def setUp(self):
        self.addCleanup(families.set_pack_families, ())
        self.addCleanup(families.set_probe_enabled, False)

    def _info(self, pid=0x1156):
        return receiver(product_id=pid, physical_id=PHYSICAL, path=b"dareu-ctrl-path")

    def _make_target(self, dev, info):
        statuses, _ = poll([info], dev)
        self.assertEqual(len(statuses), 1)
        return statuses[0]

    def _dispatch(self, info, target, op, value, *, device_pack=server.EMPTY_PACK, expected=None):
        cmd = {
            "provider": "families",
            "physicalId": PHYSICAL,
            "inventory": [info],
            "target": target,
            "op": op,
            "value": value,
        }
        if expected is not None:
            cmd["expectedLiveValue"] = expected
        return server.dispatch_control(fam_provider.FamiliesProvider(), cmd, device_pack=device_pack)

    def test_read_and_switch_polling_rate_roundtrip(self):
        info = self._info()
        dev = FakeControlDevice(rate_hz=1000)
        status = self._make_target(dev, info)
        self.assertEqual(status.controls["currentPollingHz"], 1000)
        self.assertEqual(status.controls["pollingRatesHz"], [125, 250, 500, 1000])
        self.assertTrue(status.controls["canSetPollingRate"])
        self.assertFalse(any(w[1] == 0x07 for w in dev.writes))

        from unittest.mock import patch

        with patch.object(fam_provider.hid, "device", return_value=dev):
            # Switch 1000 -> 500
            res1 = self._dispatch(info, status.control_target, "set_polling_rate", 500, expected=1000)
            self.assertTrue(res1["success"], res1)
            self.assertFalse(res1["outcomeUnknown"])
            self.assertEqual(res1["confirmedValue"], 500)
            self.assertEqual(dev.rate_code, jm_ctrl.POLLING_HZ_TO_CODE[500])

            # Switch 500 -> 1000 using fresh target token
            res2 = self._dispatch(info, res1["target"], "set_polling_rate", 1000, expected=500)
            self.assertTrue(res2["success"], res2)
            self.assertEqual(res2["confirmedValue"], 1000)

    def test_expected_live_value_mismatch_aborts_with_zero_writes(self):
        info = self._info()
        dev = FakeControlDevice(rate_hz=500)
        status = self._make_target(dev, info)
        dev.writes.clear()

        from unittest.mock import patch

        with patch.object(fam_provider.hid, "device", return_value=dev):
            res = self._dispatch(info, status.control_target, "set_polling_rate", 250, expected=1000)
        self.assertFalse(res["success"])
        self.assertFalse(res["outcomeUnknown"])
        self.assertEqual(res["error"], "control_current_changed")
        self.assertEqual(res["confirmedValue"], 500)
        self.assertFalse(any(w[1] == 0x07 for w in dev.writes))

    def test_readback_mismatch_or_disconnect_returns_unknown_without_retry(self):
        from unittest.mock import patch

        for kwargs, expected_err in (
            ({"ignore_write": True}, "control_readback_mismatch"),
            ({"fail_post_read": True}, "control_readback_unconfirmed"),
        ):
            with self.subTest(expected_err=expected_err):
                info = self._info()
                dev = FakeControlDevice(rate_hz=1000, **kwargs)
                status = self._make_target(dev, info)
                dev.writes.clear()

                with patch.object(fam_provider.hid, "device", return_value=dev):
                    res = self._dispatch(info, status.control_target, "set_polling_rate", 500, expected=1000)
                self.assertFalse(res["success"])
                self.assertTrue(res["outcomeUnknown"])
                self.assertEqual(res["error"], expected_err)
                # Strictly at most 1 write command; zero automatic retries
                self.assertEqual(sum(1 for w in dev.writes if w[1] == 0x07), 1)

    def test_invalid_hz_and_unlisted_frames_blocked_by_hid_guard(self):
        info = self._info()
        dev = FakeControlDevice(rate_hz=1000)
        status = self._make_target(dev, info)
        dev.writes.clear()

        from unittest.mock import patch

        with patch.object(fam_provider.hid, "device", return_value=dev):
            for bad_hz in (4000, 8000, 999, 0, True):
                res = self._dispatch(info, status.control_target, "set_polling_rate", bad_hz)
                self.assertFalse(res["success"])
                self.assertEqual(res["error"], "control_invalid_value")
        self.assertEqual(dev.writes, [])

        # Direct hid_guard check: write frame targeting wrong address (0x0004) or wrong value (4000 Hz) is blocked
        bad_addr_frame = jm_ctrl._frame(0x07, 0x0004, 2, (1, 0x54))
        bad_code_frame = jm_ctrl._frame(0x07, 0x0000, 2, (99, (0x55 - 99) & 0xFF))
        with patch.object(fam_provider.hid, "device", return_value=dev):
            with hid_guard.explicit_user_control_context(
                "families", allowed_paths=(info["path"],), control_op="set_polling_rate", max_writes_per_scope=2
            ):
                guarded = hid_guard.open_device("families", allowed_paths=(info["path"],))
                guarded.open_path(info["path"])
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    guarded.write(bad_addr_frame)
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    guarded.write(bad_code_frame)

            # Background poll lane (no control_op) strictly rejects CMD_WRITE_BUFFER
            poll_write_frame = jm_ctrl._frame(0x07, 0x0000, 2, (2, 0x53))
            bg = hid_guard.open_device("families", allowed_paths=(info["path"],))
            bg.bind_family_queries(info["path"], families.builtin_families()["dareu_jm_24g"],
                                   list(families.builtin_families()["dareu_jm_24g"].reads), None, False)
            bg.open_path(info["path"])
            with self.assertRaises(hid_guard.HidWriteBlockedError):
                bg.write(poll_write_frame)

    def test_pack_family_ref_allows_set_polling_rate_but_custom_family_has_no_adapter(self):
        import json
        base = families.builtin_families()["dareu_jm_24g"]
        pack_doc = json.dumps({
            "format": "myfinder-device-pack",
            "loader": 2,
            "packVersion": 2027010299,
            "keyId": "test",
            "createdAt": "2027-01-02T00:00:00Z",
            "entries": [],
            "disabled": [],
            "families": [{
                "familyRef": "dareu_jm_24g",
                "familyRevision": families.family_revision("dareu_jm_24g"),
                "devices": [{"vendorId": "260D", "productId": "1165", "name": "Dareu CM610 V2 MAX"}],
            }],
        })
        pack = parse_pack(pack_doc)
        self.assertTrue(pack.loaded)
        families.set_pack_families(pack.families, pack.family_refs)
        info = self._info(pid=0x1165)
        dev = FakeControlDevice(rate_hz=1000)
        status = self._make_target(dev, info)
        view = server.normalise(status, {}, server.utcnow(), device_pack=pack)
        self.assertIn("set_polling_rate", view["packControlOps"])
        self.assertTrue(view["controls"]["canSetPollingRate"])
        self.assertTrue(server._pack_command_allowed(pack, "families", [info], status.control_target, "set_polling_rate"))
        self.assertFalse(server._pack_command_allowed(pack, "families", [info], status.control_target, "set_backlight"))
        # A replaced (non-builtin-bound) family object never reaches any control adapter
        self.assertIsNone(fam_controls.adapter_for(replace(base)))


if __name__ == "__main__":
    unittest.main()

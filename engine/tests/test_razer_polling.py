"""Razer polling-rate read, write and read-back; in-memory mice only, no HID access."""
import dataclasses
import sys
import types
import unittest
from pathlib import Path
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
for entry in (str(ROOT), str(ROOT / "tests")):
    if entry not in sys.path:
        sys.path.insert(0, entry)

import _hidstub  # noqa: E402, F401
import hid_guard  # noqa: E402
from providers import razer as R, razer_v4 as V4  # noqa: E402
from test_razer_dpi import ClassicDpiMouse, FakeHidBus, V4DpiMouse, _packet, classic_info, v4_info  # noqa: E402

LEGACY_PID = 0x00B7
CONTROL_KEYS = {
    "supported", "pollingRatesHz", "currentPollingHz", "canSetPollingRate", "onboardMode", "canSwitchOnboardMode",
    "onboardPreflightOk", "onboardPreflightReason", "activeProfileSlot", "profileSlotCount", "canSwitchProfileSlot",
    "canPersistOnboardDpi", "keyLayoutMode", "canSwitchKeyLayout", "backlightLevel", "maxBacklightLevel",
    "canSetBacklight", "webDriverUrl", "webDriverLabel", "targetToken", "checkedAtUtc", "error"}


class RateMixin:
    """Adds the 0x00 polling commands to the shared DPI fakes."""

    def __init__(self, *args, divisor=8, status=0x02, **kwargs):
        super().__init__(*args, **kwargs)
        self.divisor, self.rate_status = divisor, status
        self.write_status, self.apply, self.mute_after_write = 0x02, True, False
        self.rate_writes = []

    def handle_send(self, raw):
        req = bytes(raw[1:])
        tid, size, cls, cid = req[1], req[5], req[6], req[7]
        if cls != 0x00 or cid not in (0x85, 0xC0, 0x05, 0x40):
            return super().handle_send(raw)
        self.requests.append(req)
        args = req[8:8 + size]
        if cid in (0x05, 0x40):
            self.rate_writes.append((tid, cid, bytes(args)))
            if self.apply:
                self.divisor = args[-1]
            self.queue.append(_packet(self.write_status, tid, size, cls, cid, args))
        elif self.mute_after_write and self.rate_writes:
            self.queue.append(_packet(R.STATUS_TIMEOUT, tid, size, cls, cid))
        else:
            body = bytes([self.divisor]) if cid == 0x85 else bytes([args[0], self.divisor])
            self.queue.append(_packet(self.rate_status, tid, size, cls, cid, body))
        return 91


class ClassicMouse(RateMixin, ClassicDpiMouse):
    pass


class V4Mouse(RateMixin, V4DpiMouse):
    pass


@dataclasses.dataclass
class StatusWithControls(R.DeviceStatus):
    controls: object = None
    control_target: object = None


class RazerPollingTests(unittest.TestCase):
    def setUp(self):
        clock = types.SimpleNamespace(time=R.time.time, sleep=lambda _s: None)
        for target, name, value in ((R, "time", clock), (V4, "time", clock)):
            patcher = patch.object(target, name, value)
            patcher.start()
            self.addCleanup(patcher.stop)
        self.addCleanup(setattr, R.hid, "device", R.hid.device)

    def _bind(self, info, mouse):
        R.hid.device = FakeHidBus({info["path"]: mouse}).factory()

    def _classic(self, pid, **kwargs):
        info = classic_info(pid=pid)
        mouse = ClassicMouse(**kwargs)
        self._bind(info, mouse)
        return info, mouse

    def _capture(self, info, tid=0x1F):
        dev = hid_guard.open_device("razer", allowed_paths=(info["path"],), allow_dpi_write=True)
        dev.open_path(info["path"])
        try:
            return R.build_controls(dev, info, tid)
        finally:
            dev.close()

    def _capture_v4(self, info):
        dev = hid_guard.open_device("razer", allowed_paths=(info["path"],), allow_dpi_write=True)
        dev.open_path(info["path"])
        try:
            return V4.capture_controls(dev, info, info["product_id"], info["physical_id"], info["path"],
                                       R.web_portal(info["product_id"]))
        finally:
            dev.close()

    # ---- reads ------------------------------------------------------------------------------
    def test_legacy_read_builds_the_shared_controls_shape(self):
        info, _ = self._classic(LEGACY_PID, divisor=0x02)
        controls, target, status = self._capture(info)
        self.assertEqual((set(controls), status), (CONTROL_KEYS, R.STATUS_OK))
        self.assertEqual(controls["pollingRatesHz"], [125, 500, 1000])
        self.assertEqual((controls["currentPollingHz"], controls["canSetPollingRate"]), (500, True))
        self.assertEqual(controls["webDriverUrl"], "https://control.openmouse.app/")
        self.assertIsNone(controls["targetToken"])
        self.assertEqual((target["path"], target["tid"]), (info["path"], 0x1F))

    def test_extended_and_v4_reads_offer_up_to_8000(self):
        rates = [125, 500, 1000, 2000, 4000, 8000]
        info, _ = self._classic(0x00C1, divisor=0x01)
        controls, target, _ = self._capture(info)
        self.assertEqual((controls["pollingRatesHz"], controls["currentPollingHz"]), (rates, 8000))
        self.assertIsNotNone(target)
        info = v4_info()
        self._bind(info, V4Mouse(divisor=0x02))
        controls, target = self._capture_v4(info)
        self.assertEqual((controls["pollingRatesHz"], controls["currentPollingHz"]), (rates, 4000))
        self.assertEqual((controls["canSetPollingRate"], target["branch"]), (True, "v4"))

    def test_any_status_but_ok_or_an_unknown_rate_is_never_settable(self):
        for case in ({"status": R.STATUS_NOT_SUPPORTED}, {"status": 0x03}, {"divisor": 0x07}, {"divisor": 0}):
            for pid in (LEGACY_PID, 0x00C1):
                with self.subTest(case=case, pid=hex(pid)):
                    info, _ = self._classic(pid, **case)
                    controls, target, _ = self._capture(info)
                    self.assertEqual((controls["canSetPollingRate"], controls["currentPollingHz"], target),
                                     (False, None, None))
                    self.assertEqual(controls["error"], "control_read_failed")
            with self.subTest(case=case, pid="v4"):
                info = v4_info()
                self._bind(info, V4Mouse(**case))
                controls, target = self._capture_v4(info)
                self.assertEqual((controls["canSetPollingRate"], target), (False, None))
                self.assertEqual(controls["webDriverLabel"], "OpenMouse")

    # ---- writes -----------------------------------------------------------------------------
    def test_legacy_write_is_sent_once_and_confirmed(self):
        info, mouse = self._classic(LEGACY_PID, divisor=0x01)
        _, target, _ = self._capture(info)
        result = R.RazerProvider().set_control(target, "set_polling_rate", 125, inventory=[info])
        self.assertEqual((result["success"], result["confirmedValue"], result["error"]), (True, 125, None))
        self.assertEqual(mouse.rate_writes, [(0x1F, 0x05, b"\x08")])
        self.assertEqual(mouse.opens, mouse.closes)

    def test_extended_write_ends_with_the_model_commit(self):
        for pid, commit_tid in ((0x00C1, 0x1F), (0x00B3, 0xFF)):
            with self.subTest(pid=hex(pid)):
                info, mouse = self._classic(pid, divisor=0x08)
                _, target, _ = self._capture(info)
                result = R.set_control([info], target, "set_polling_rate", 4000)
                self.assertTrue(result["success"], result)
                self.assertEqual(mouse.rate_writes, [(0x1F, 0x40, b"\x00\x02"), (commit_tid, 0x40, b"\x01\x02")])

    def test_extended_commit_rejected_or_lost_is_unconfirmed(self):
        for commit_status in (0x03, R.STATUS_TIMEOUT):
            with self.subTest(commit_status=commit_status):
                info, mouse = self._classic(0x00BE, divisor=0x08)
                _, target, _ = self._capture(info)
                orig = mouse.handle_send

                def send_with_failed_commit(raw):
                    req = bytes(raw[1:])
                    if req[6] == 0x00 and req[7] == 0x40 and req[8] == 0x01:
                        mouse.rate_writes.append((req[1], req[7], req[8:8 + req[5]]))
                        if commit_status == R.STATUS_TIMEOUT:
                            mouse.queue.append(_packet(R.STATUS_TIMEOUT, req[1], req[5], req[6], req[7]))
                        else:
                            mouse.queue.append(_packet(commit_status, req[1], req[5], req[6], req[7], req[8:8 + req[5]]))
                        return 91
                    return orig(raw)

                mouse.handle_send = send_with_failed_commit
                result = R.set_control([info], target, "set_polling_rate", 4000)
                self.assertFalse(result["success"], result)
                self.assertTrue(result["outcomeUnknown"], result)
                self.assertEqual(result["error"], "control_readback_unconfirmed")

    def test_v4_write_uses_selector_one_only(self):
        info, mouse = v4_info(), V4Mouse(divisor=0x08)
        self._bind(info, mouse)
        _, target = self._capture_v4(info)
        result = R.set_control([info], target, "set_polling_rate", 8000)
        self.assertEqual((result["success"], result["confirmedValue"]), (True, 8000))
        self.assertEqual(mouse.rate_writes, [(0x1F, 0x40, b"\x01\x01")])

    def test_same_rate_writes_nothing(self):
        info, mouse = self._classic(LEGACY_PID, divisor=0x01)
        _, target, _ = self._capture(info)
        self.assertTrue(R.set_control([info], target, "set_polling_rate", 1000)["success"])
        self.assertEqual(mouse.rate_writes, [])

    def test_only_a_matching_read_back_is_success(self):
        cases = (({"write_status": 0x03, "apply": False}, "control_write_rejected", False, 1000),
                 ({"apply": False}, "control_readback_mismatch", True, 1000),
                 ({"mute_after_write": True}, "control_readback_unconfirmed", True, None))
        for change, error, unknown, confirmed in cases:
            with self.subTest(error=error):
                info, mouse = self._classic(LEGACY_PID, divisor=0x01)
                _, target, _ = self._capture(info)
                for name, value in change.items():
                    setattr(mouse, name, value)
                result = R.set_control([info], target, "set_polling_rate", 500)
                self.assertEqual((result["success"], result["error"], result["outcomeUnknown"],
                                  result["confirmedValue"]), (False, error, unknown, confirmed))
                self.assertEqual(len(mouse.rate_writes), 1)

    def test_refusals_open_nothing(self):
        info, mouse = self._classic(LEGACY_PID, divisor=0x01)
        _, target, _ = self._capture(info)
        opened = mouse.opens
        moved = dict(info, path=b"other")
        cases = (([info], target, "set_backlight", 1, "control_unsupported_op"),
                 ([info], target, "set_polling_rate", 8000, "control_unsupported_value"),
                 ([info], target, "set_polling_rate", True, "control_unsupported_value"),
                 ([info], target, "set_polling_rate", "500", "control_unsupported_value"),
                 ([info], None, "set_polling_rate", 500, "control_invalid_target"),
                 ([info], dict(target, tid=0x55), "set_polling_rate", 500, "control_invalid_target"),
                 ([moved], target, "set_polling_rate", 500, "control_target_changed"),
                 ([info, dict(info)], target, "set_polling_rate", 500, "control_target_changed"),
                 ([], target, "set_polling_rate", 500, "control_target_changed"))
        for inventory, bound, op, value, error in cases:
            with self.subTest(error=error, value=value):
                result = R.set_control(inventory, bound, op, value)
                self.assertEqual((result["success"], result["error"]), (False, error))
        self.assertEqual((mouse.opens, mouse.rate_writes), (opened, []))

    def test_models_with_disputed_encoding_are_not_offered(self):
        self.assertFalse(R.POLLING_EXCLUDED & R.POLLING_MICE)
        self.assertLessEqual(set(R.EXTENDED_COMMIT_TID), R.POLLING_MICE)
        for pid in R.POLLING_EXCLUDED:
            target = {"provider": "razer", "branch": "classic", "product_id": pid, "tid": 0x1F}
            self.assertEqual(R.set_control([], target, "set_polling_rate", 500)["error"], "control_invalid_target")

    # ---- background poll --------------------------------------------------------------------
    def _poll(self, info, mouse):
        self._bind(info, mouse)
        with patch.object(R, "hidlist", types.SimpleNamespace(enumerate=lambda _vid=0: [info])):
            return R.RazerProvider().poll()

    def _polling_commands(self, mouse):
        return [r[7] for r in mouse.requests if r[6] == 0x00]

    def test_poll_sends_no_polling_command_while_the_firewall_does_not_list_it(self):
        def deny(frame):
            return "not listed" if frame[7] == 0x00 else None
        for info, mouse in ((classic_info(pid=LEGACY_PID), ClassicMouse()), (v4_info(), V4Mouse())):
            with self.subTest(pid=hex(info["product_id"])), patch.object(R, "STATUS_HAS_CONTROLS", True), \
                    patch.dict(hid_guard._POLL_CHECKS, {"razer": (None, deny)}):
                self.assertEqual(len(self._poll(info, mouse)), 1)
                self.assertEqual(self._polling_commands(mouse), [])

    def test_poll_after_the_merge_reads_the_rate_and_never_writes_it(self):
        listed = {0x85, 0xC0}

        def allow_reads(frame):
            return None if frame[7] != 0x00 or frame[8] in listed else "not a read"
        for info, mouse, command in ((classic_info(pid=LEGACY_PID), ClassicMouse(divisor=0x01), 0x85),
                                     (classic_info(pid=0x00C1), ClassicMouse(divisor=0x08), 0xC0),
                                     (v4_info(), V4Mouse(divisor=0x08), 0xC0)):
            with self.subTest(pid=hex(info["product_id"])), patch.object(R, "STATUS_HAS_CONTROLS", True), \
                    patch.object(R, "DeviceStatus", StatusWithControls), \
                    patch.object(V4, "DeviceStatus", StatusWithControls), \
                    patch.dict(hid_guard._POLL_CHECKS, {"razer": (None, allow_reads)}):
                cards = self._poll(info, mouse)
                self.assertEqual(cards[0].controls["currentPollingHz"], 1000)
                self.assertTrue(cards[0].control_target)
                self.assertEqual(self._polling_commands(mouse), [command])
                self.assertEqual(mouse.rate_writes, [])

    def test_no_rate_read_without_the_status_fields(self):
        with patch.object(R, "STATUS_HAS_CONTROLS", False):
            self.assertFalse(R._poll_may_read_rate(0x1F, LEGACY_PID))


if __name__ == "__main__":
    unittest.main()

"""Device controls: public contract, lease, HID firewall and the Logitech operations.

Every HID object is an in-memory fake; no real device is enumerated, opened or written.
"""
import json
import os
import sys
import unittest
from dataclasses import asdict
from unittest.mock import patch

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import _hidstub  # noqa: E402, F401
import hid_guard as HG
import server
from isolation import wire_decode, wire_encode
from providers import logitech as L
from providers.base import DeviceStatus
from test_logitech import FakeBus, FakeHidpp, entry
from test_logitech_dpi import LONG, SHORT, SUPPORTED, crc16

PHYSICAL = "pnp:usb\\vid_046d&pid_c547\\fixture"
DPI, PROFILES, RATE, EXTENDED_RATE = 10, 13, 14, 15        # feature indexes of the fake mouse
WRITES = {(PROFILES, fn) for fn in (1, 3, 6, 7, 8, 12)} | {(RATE, 2), (EXTENDED_RATE, 3), (DPI, 3)}
FORMATS = (2, 3, 4, 5, 6, 7, 8, 10)


def seal(data):
    data = bytearray(data)
    data[-2:] = crc16(data[:-2]).to_bytes(2, "big")
    return bytes(data)


def profile(fmt, dpis=(400, 800, 1600, 0, 0), default=1, buttons=True, lod=2):
    data = bytearray(b"\xff" * 255)
    v6 = fmt in (6, 7, 8)
    data[2 if v6 else 1] = default
    for i, dpi in enumerate(dpis):
        raw = dpi.to_bytes(2, "little")
        if v6:
            data[4 + 5 * i:9 + 5 * i] = raw + raw + bytes([lod])
        else:
            data[3 + 2 * i:5 + 2 * i] = raw
        if fmt == 10:
            data[0x56 + 2 * i:0x58 + 2 * i] = raw
    if buttons:
        start = 0x30 if v6 else 0x20
        data[start:start + 12] = bytes([0x80, 1, 0, 1, 0x80, 1, 0, 2, 0x80, 1, 0, 4])
    return seal(data)


class Mouse(FakeBus):
    """A stateful HID++ mouse with DPI, onboard profiles and a report-rate feature."""

    def __init__(self, fmt=7, mode=1, rate=EXTENDED_RATE):
        features = {L.F_NAME: (3, {2: [3]}), L.F_INFO: (2, {0: [1, 0x12, 0x34, 0x56, 0x78]}),
                    L.F_UNIFIED: (6, {1: [75, 4, 0]}), L.F_DPI: (DPI, {}), L.F_PROFILES: (PROFILES, {})}
        if rate:
            features[L.F_REPORT_RATE if rate == RATE else L.F_EXTENDED_REPORT_RATE] = (rate, {})
        self.device = FakeHidpp(features, name="PRO X Wireless")
        super().__init__({LONG: ({1: self.device}, SHORT)})
        self.fmt, self.mode, self.sector, self.dpi, self.index = fmt, mode, 1, 800, 1
        self.sectors = {n: profile(fmt) for n in (1, 2, 3)}
        self.sectors[0] = bytes([0, 1, 1, 255, 0, 2, 1, 255, 0, 3, 0, 255]).ljust(255, b"\xff")
        self.hz, self.calls, self.address, self.buffer = 1000, [], None, b""
        self.ignore, self.reject, self.silent = set(), set(), set()

    def sent(self):
        return [call for call in self.calls if call[:2] in WRITES]

    def write(self, path, data):
        feature, fn, p = data[2], data[3] >> 4, data[4:]
        if feature not in (DPI, PROFILES, RATE, EXTENDED_RATE) or path != LONG or self.device.silent:
            return super().write(path, data)
        self.calls.append((feature, fn, tuple(p)))
        if (feature, fn) in self.reject:
            return self._error(path, 1, feature, data[3], 5)
        reply = [0] if (feature, fn) in self.ignore else self.answer(feature, fn, p)
        if (feature, fn) not in self.silent:
            self._reply(path, 1, feature, data[3], reply)

    def answer(self, feature, fn, p):
        if feature == DPI:
            if fn == 0:
                return [1]
            if fn == 1:
                return SUPPORTED
            if fn == 3:
                self.dpi = p[1] << 8 | p[2]
            return [0, self.dpi >> 8, self.dpi & 255, 3, 32]
        if feature == RATE:
            if fn == 2:
                self.hz = 1000 // p[0]
            return [0x8B] if fn == 0 else [1000 // self.hz]
        if feature == EXTENDED_RATE:
            if fn == 3:
                self.hz = L.RATE_HZ[p[0]]
            return [0, 0x7F] if fn == 1 else [L.RATE_HZ.index(self.hz)]
        if fn == 0:
            return [1, self.fmt, 1, 5, 1, 5, 16, 0, 255]
        if fn == 1:
            self.mode = p[0]
        elif fn == 2:
            return [self.mode]
        elif fn == 3:
            self.sector = p[0] << 8 | p[1]
        elif fn == 4:
            return [self.sector >> 8, self.sector & 255]
        elif fn == 5:
            at = p[2] << 8 | p[3]
            return list(self.sectors[p[0] << 8 | p[1]][at:at + 16])
        elif fn == 6:
            self.address, self.buffer = p[0] << 8 | p[1], b""
        elif fn == 7:
            self.buffer += bytes(p)
        elif fn == 8:
            self.sectors[self.address] = self.buffer[:255]
        elif fn == 11:
            return [self.index]
        elif fn == 12:
            self.index = p[0]
        return [0]


INVENTORY = [dict(entry(0xC547, 0xFF00, usage, path, "USB Receiver"), vendor_id=0x046D, physical_id=PHYSICAL)
             for usage, path in ((1, SHORT), (2, LONG))]


class Child:
    """The reader child, in process: the same dispatch, through the same JSON encoding."""

    def __init__(self):
        self.provider, self.commands, self.reply, self.fail = L.LogitechProvider(), [], None, False

    def start(self, command, budget):
        command = json.loads(json.dumps(command, default=wire_encode), object_hook=wire_decode)
        self.commands.append(command)
        if command["action"] == "topology":
            reply = {"inventory": INVENTORY}
        elif command["action"] == "query":
            self.provider._read_dpi_enabled = command["readDpi"]
            statuses = server.scoped_poll(self.provider, command["inventory"], command["physicalId"])
            reply = {"statuses": [asdict(s) for s in statuses], "checkedAtUtc": server.utcnow(), "candidateCount": 1}
        else:
            reply = server.dispatch_control(self.provider, command)
            if self.fail:
                raise OSError("pipe lost after dispatch")
        self.reply = json.loads(json.dumps(reply, default=wire_encode), object_hook=wire_decode)

    def result(self):
        reply, self.reply = self.reply, None
        return reply

    def close(self):
        self.reply = None


class Fixture(unittest.TestCase):
    def use(self, mouse):
        self.mouse = mouse
        original = L._Channel.request
        for item in (patch.object(L.hid, "device", mouse.device_class()), patch.object(L, "RATE_SETTLE", 0),
                     patch.object(L._Channel, "request",
                                  lambda ch, i, f, n, p=(), timeout=None: original(ch, i, f, n, p, timeout=.01))):
            item.start()
            self.addCleanup(item.stop)
        return mouse

    def poll(self):
        [status] = server.scoped_poll(L.LogitechProvider(), INVENTORY, PHYSICAL)
        return status

    def control(self, op, value, target=None):
        target = target or self.poll().control_target
        self.mouse.calls.clear()
        return server.dispatch_control(L.LogitechProvider(), {
            "provider": "logitech", "physicalId": PHYSICAL, "inventory": INVENTORY,
            "target": target, "op": op, "value": value})


class LogitechControlTests(Fixture):
    def test_poll_reports_capabilities_and_only_reads(self):
        for rate in (RATE, EXTENDED_RATE):
            with self.subTest(rate=rate):
                mouse = self.use(Mouse(rate=rate))
                controls = self.poll().controls
                self.assertEqual(mouse.sent(), [])
                self.assertEqual(controls["pollingRatesHz"],
                                 [125, 250, 500, 1000] if rate == RATE else list(L.RATE_HZ))
                self.assertEqual((controls["currentPollingHz"], controls["onboardMode"]), (1000, "onboard"))
                self.assertEqual((controls["activeProfileSlot"], controls["profileSlotCount"]), (1, 3))
                self.assertEqual(controls["enabledProfileSlots"], [1, 2])
                self.assertTrue(controls["onboardPreflightOk"])
                self.assertEqual(controls["webDriverUrl"], "https://control.openmouse.app/")

    def test_device_without_the_features_offers_no_control(self):
        mouse = Mouse(rate=None)
        del mouse.device.features[L.F_PROFILES]
        self.use(mouse)
        controls = self.poll().controls
        self.assertIsNone(controls["pollingRatesHz"])
        self.assertFalse(any(controls[flag] for flag, _field in server.CONTROL_FIELDS.values()))
        self.assertEqual(self.control("set_profile_slot", 2)["error"], "control_unsupported")
        self.assertEqual(mouse.sent(), [])

    def test_polling_rate_is_read_back_on_both_features(self):
        for rate, call in ((RATE, (RATE, 2, 2)), (EXTENDED_RATE, (EXTENDED_RATE, 3, 2))):
            with self.subTest(rate=rate):
                mouse = self.use(Mouse(rate=rate))
                result = self.control("set_polling_rate", 500)
                self.assertTrue(result["success"], result["error"])
                self.assertEqual((result["confirmedValue"], result["controls"]["currentPollingHz"]), (500, 500))
                self.assertEqual([(f, n, p[0]) for f, n, p in mouse.sent()], [call])

    def test_polling_rate_failures(self):
        for table, error, unknown in (("ignore", "control_readback_mismatch", False),
                                      ("reject", "control_requires_host_mode", False)):
            with self.subTest(table=table):
                mouse = self.use(Mouse())
                getattr(mouse, table).add((EXTENDED_RATE, 3))
                result = self.control("set_polling_rate", 500)
                self.assertEqual((result["success"], result["error"], result["outcomeUnknown"]), (False, error, unknown))
                self.assertEqual((len(mouse.sent()), mouse.mode), (1, 1))
        mouse = self.use(Mouse())
        for bad in (333, True, "500", None):
            self.assertEqual(self.control("set_polling_rate", bad)["error"], "control_invalid_value")
            self.assertEqual(mouse.sent(), [])

    def test_profile_slot(self):
        mouse = self.use(Mouse())
        result = self.control("set_profile_slot", 2)
        self.assertTrue(result["success"], result["error"])
        self.assertEqual((mouse.sector, result["confirmedValue"], result["controls"]["activeProfileSlot"]), (2, 2, 2))
        self.assertEqual([call[:2] for call in mouse.sent()], [(PROFILES, 3)])
        for value, error in ((3, "control_profile_slot_disabled"), (0, "control_invalid_value"),
                             (4, "control_invalid_value"), (True, "control_invalid_value")):
            self.assertEqual(self.control("set_profile_slot", value)["error"], error)
            self.assertEqual(mouse.sent(), [])
        mouse.ignore.add((PROFILES, 3))
        self.assertEqual(self.control("set_profile_slot", 1)["error"], "control_readback_mismatch")

    def test_profile_slot_with_blank_buttons_is_refused(self):
        mouse = self.use(Mouse())
        mouse.sectors[2] = profile(7, buttons=False)
        self.assertEqual(self.control("set_profile_slot", 2)["error"], "onboard_buttons_blank")
        self.assertEqual(mouse.sent(), [])

    def test_onboard_preflight(self):
        for fmt in FORMATS:
            with self.subTest(fmt=fmt):
                self.assertIsNone(L.onboard_preflight(profile(fmt), fmt))
                self.assertEqual(L.onboard_preflight(profile(fmt, buttons=False), fmt), "onboard_buttons_blank")
                zeroed = bytearray(profile(fmt, buttons=False))
                start, end = (0x30, 0x60) if fmt in (6, 7, 8) else (0x20, 0x56 if fmt == 10 else 0x60)
                zeroed[start:end] = bytes(end - start)
                self.assertEqual(L.onboard_preflight(seal(zeroed), fmt), "onboard_buttons_blank")
                self.assertEqual(L.onboard_preflight(profile(fmt, dpis=(0,) * 5), fmt), "onboard_dpi_empty")
                broken = bytearray(profile(fmt))
                broken[5] ^= 1
                self.assertEqual(L.onboard_preflight(broken, fmt), "onboard_crc_invalid")
        for fmt in (0, 1, 9, 11):
            self.assertEqual(L.onboard_preflight(profile(7), fmt), "onboard_format_unverified")

    def test_onboard_mode_needs_a_usable_profile_but_host_does_not(self):
        broken = bytearray(profile(7))
        broken[5] ^= 1
        for sector, reason in ((profile(7, buttons=False), "onboard_buttons_blank"),
                               (bytes(broken), "onboard_crc_invalid"),
                               (profile(7, dpis=(0,) * 5), "onboard_dpi_empty")):
            with self.subTest(reason=reason):
                mouse = self.use(Mouse(mode=2))
                mouse.sectors[1] = sector
                controls = self.poll().controls
                self.assertEqual((controls["onboardPreflightOk"], controls["onboardPreflightReason"]), (False, reason))
                self.assertEqual(self.control("set_onboard_mode", "onboard")["error"], reason)
                self.assertEqual((mouse.sent(), mouse.mode), ([], 2))
                mouse.mode = 1
                result = self.control("set_onboard_mode", "host")
                self.assertTrue(result["success"], result["error"])
                self.assertEqual(mouse.mode, 2)
        mouse = self.use(Mouse(mode=2))
        result = self.control("set_onboard_mode", "onboard")
        self.assertTrue(result["success"], result["error"])
        self.assertEqual((mouse.mode, result["confirmedValue"], result["controls"]["onboardMode"]),
                         (1, "onboard", "onboard"))
        self.assertEqual([call[:2] for call in mouse.sent()], [(PROFILES, 1)])

    def test_unknown_format_is_refused(self):
        mouse = self.use(Mouse(fmt=9, mode=2))
        self.assertEqual(self.poll().controls["onboardPreflightReason"], "onboard_format_unverified")
        self.assertEqual(self.control("set_onboard_mode", "onboard")["error"], "onboard_format_unverified")
        self.assertEqual(mouse.sent(), [])

    def test_persist_dpi_changes_one_stage_and_the_crc_in_every_format(self):
        for fmt in FORMATS:
            with self.subTest(fmt=fmt):
                mouse = self.use(Mouse(fmt=fmt))
                before, others = mouse.sectors[1], {n: mouse.sectors[n] for n in (0, 2, 3)}
                result = self.control("persist_onboard_dpi", 1200)
                self.assertTrue(result["success"], result["error"])
                self.assertEqual(result["confirmedValue"], 1200)
                after = mouse.sectors[1]
                self.assertEqual(L.parse_onboard_dpi(after, fmt)[0], (400, 1200, 1600, 0, 0))
                self.assertEqual(crc16(after[:-2]), int.from_bytes(after[-2:], "big"))
                at = 9 if fmt in (6, 7, 8) else 5
                allowed = {at, at + 1, 253, 254}
                allowed |= {at + 2, at + 3} if fmt in (6, 7, 8) else {0x58, 0x59} if fmt == 10 else set()
                self.assertLessEqual({i for i in range(255) if before[i] != after[i]}, allowed)
                if fmt == 10:
                    self.assertEqual(after[0x58:0x5A], (1200).to_bytes(2, "little"))
                self.assertEqual({n: mouse.sectors[n] for n in (0, 2, 3)}, others)
                self.assertNotIn((PROFILES, 1), [call[:2] for call in mouse.sent()])

    def test_persist_current_dpi_and_no_needless_flash_write(self):
        mouse = self.use(Mouse(mode=2))
        self.assertEqual(self.control("persist_onboard_dpi", None)["confirmedValue"], 800)
        self.assertEqual(mouse.sent(), [])                     # 800 is already stored
        mouse.dpi = 1600
        result = self.control("persist_onboard_dpi", None)
        self.assertEqual((result["success"], result["confirmedValue"]), (True, 1600))
        self.assertEqual(L.parse_onboard_dpi(mouse.sectors[1], 7)[0][1], 1600)
        self.assertEqual({call[1] for call in mouse.sent()}, {6, 7, 8})   # host mode: nothing is reloaded

    def test_persist_failures(self):
        mouse = self.use(Mouse())
        for bad in (1234, 60, True, "800"):
            self.assertEqual(self.control("persist_onboard_dpi", bad)["error"], "control_invalid_value")
            self.assertEqual(mouse.sent(), [])
        mouse.ignore.add((PROFILES, 8))                       # acknowledged, never stored
        result = self.control("persist_onboard_dpi", 1200)
        self.assertEqual((result["error"], result["confirmedValue"]), ("control_readback_mismatch", 800))
        mouse.ignore.clear()
        mouse.reject.add((PROFILES, 6))
        result = self.control("persist_onboard_dpi", 1200)
        self.assertEqual((result["error"], result["outcomeUnknown"]), ("control_rejected", False))
        mouse.reject.clear()
        real = mouse.answer
        def torn(feature, fn, p):
            reply = real(feature, fn, p)
            if (feature, fn) == (PROFILES, 8):
                mouse.sectors[1] = mouse.sectors[1][:100] + b"\xff" * 155
            return reply
        mouse.answer = torn
        result = self.control("persist_onboard_dpi", 1200)
        self.assertEqual((result["error"], result["outcomeUnknown"]), ("control_readback_unconfirmed", True))

    def test_format_10_with_separate_axes_is_not_editable(self):
        mouse = self.use(Mouse(fmt=10))
        data = bytearray(mouse.sectors[1])
        data[0x58:0x5A] = (1600).to_bytes(2, "little")
        mouse.sectors[1] = seal(data)
        self.assertFalse(self.poll().controls["canPersistOnboardDpi"])
        self.assertEqual(self.control("persist_onboard_dpi", 1200)["error"], "dpi_onboard_stage_unsupported")
        self.assertEqual(mouse.sent(), [])

    def test_another_unit_or_silent_device_is_never_written(self):
        mouse = self.use(Mouse())
        target = self.poll().control_target
        mouse.device.features[L.F_INFO] = (2, {0: [1, 9, 9, 9, 9]})
        self.assertEqual(self.control("set_polling_rate", 500, target)["error"], "control_target_changed")
        mouse.device.silent = True
        self.assertEqual(self.control("set_polling_rate", 500, target)["error"], "control_device_unavailable")
        self.assertEqual(mouse.sent(), [])

    def test_persist_dpi_refuses_before_flash_write_when_preflight_exceeds_time_budget(self):
        mouse = self.use(Mouse(mode=2))
        mouse.dpi = 1600
        target = self.poll().control_target
        real_init = L._ControlSession.__init__
        def aged_init(session, *args, **kwargs):
            real_init(session, *args, **kwargs)
            session.started_at -= 5.0
        with patch.object(L._ControlSession, "__init__", aged_init):
            result = self.control("persist_onboard_dpi", None, target)
        self.assertEqual((result["success"], result["error"]), (False, "control_budget_exceeded"))
        self.assertEqual([call[:2] for call in mouse.sent()], [])


class FirewallTests(unittest.TestCase):
    class Raw:
        def __init__(self):
            self.replies, self.writes = [], []

        def open_path(self, path):
            pass

        def write(self, data):
            self.writes.append(bytes(data))
            return len(data)

        def read(self, *_args):
            return self.replies.pop(0) if self.replies else []

    def handle(self, op="", control=True, features=()):
        policy = HG.policy_for("logitech", allowed_paths=[LONG], allow_dpi_write=control, control_op=op)
        raw = self.Raw()
        dev = HG.GuardedHidDevice(raw, policy)
        dev.open_path(LONG)
        for index, feature in features:
            dev.write(self.frame(0, 0, feature >> 8, feature & 255))
            raw.replies.append([0x11, 1, 0, 0x0A, index] + [0] * 15)
            dev.read(64)
        raw.writes.clear()
        return dev, raw

    @staticmethod
    def frame(feature, fn, *params):
        return [0x11, 1, feature, fn << 4 | 0xA] + list(params) + [0] * (16 - len(params))

    def refused(self, dev, *frame):
        with self.assertRaises(HG.HidWriteBlockedError):
            dev.write(self.frame(*frame))

    def test_directory_sector_is_blocked_in_every_lane(self):
        lanes = [dict(control=False), {}] + [dict(op=op) for op in HG.control_ops_for("logitech")]
        for lane in lanes:
            for features in ((), ((PROFILES, L.F_PROFILES),)):
                with self.subTest(lane=lane, features=features):
                    dev, raw = self.handle(features=features, **lane)
                    self.refused(dev, PROFILES, 6, 0, 0, 0, 0, 0, 255)
                    self.assertEqual(raw.writes, [])
        dev, _raw = self.handle(features=((PROFILES, L.F_PROFILES),))
        self.refused(dev, PROFILES, 6, 0, 0, 0x40, 0, 0, 255)       # any offset

    def test_firmware_and_reset_features_cannot_be_looked_up(self):
        for feature in (0x00C0, 0x00C1, 0x00C2, 0x00C3, 0x00D0, 0x1802, 0x1814, 0x1E00):
            for lane in (dict(control=False), {}, dict(op="set_onboard_mode")):
                dev, _raw = self.handle(**lane)
                self.refused(dev, 0, 0, feature >> 8, feature & 255)

    def test_poll_and_dpi_lanes_cannot_use_the_new_writes(self):
        known = ((PROFILES, L.F_PROFILES), (RATE, L.F_REPORT_RATE), (EXTENDED_RATE, L.F_EXTENDED_REPORT_RATE))
        for control in (False, True):
            dev, raw = self.handle(control=control, features=known)
            for call in ((PROFILES, 1, 1), (PROFILES, 1, 2), (RATE, 2, 1), (EXTENDED_RATE, 3, 3)):
                self.refused(dev, *call)
            self.assertEqual(raw.writes, [])
        dev, _raw = self.handle(control=False, features=known)
        for fn in (3, 6, 7, 8, 12):
            self.refused(dev, PROFILES, fn, 0, 1)

    def test_each_operation_opens_only_its_own_function(self):
        known = ((PROFILES, L.F_PROFILES), (RATE, L.F_REPORT_RATE), (EXTENDED_RATE, L.F_EXTENDED_REPORT_RATE))
        frames = {"set_onboard_mode": (PROFILES, 1, 1), "set_profile_slot": (PROFILES, 3, 0, 2),
                  "persist_onboard_dpi": (PROFILES, 6, 0, 1, 0, 0, 0, 255), "set_polling_rate": (EXTENDED_RATE, 3, 3)}
        for op in frames:
            dev, raw = self.handle(op=op, features=known)
            for other, frame in frames.items():
                if other == op or (op, other) == ("persist_onboard_dpi", "set_profile_slot"):
                    self.assertEqual(dev.write(self.frame(*frame)), 20)
                else:
                    self.refused(dev, *frame)
            self.refused(dev, 9, 1, 1)                               # an index nobody looked up
        dev, _raw = self.handle(op="persist_onboard_dpi", features=known)
        self.refused(dev, PROFILES, 6, 0, 6, 0, 0, 0, 255)           # a macro sector
        dev, _raw = self.handle(op="set_onboard_mode", features=known)
        self.refused(dev, PROFILES, 1, 0)

    def test_only_registered_providers_and_operations_get_a_lane(self):
        for name in (*HG.PASSIVE_READ_ONLY_PROVIDERS, *HG.SYSTEM_NON_HID_PROVIDERS, "unknown", None, []):
            self.assertEqual(HG.control_ops_for(name), frozenset())
        self.assertEqual(HG.control_ops_for("razer"), frozenset({"set_polling_rate"}))
        self.assertEqual(HG.control_ops_for("aula_f87v2c"), frozenset({"set_key_layout", "set_backlight"}))
        for name, op in (("fa6x_passive", "set_polling_rate"), ("razer", "set_backlight"),
                         ("logitech", "set_backlight"), ("logitech", "factory_reset")):
            with self.assertRaises(HG.HidWriteBlockedError):
                with HG.explicit_user_control_context(name, allowed_paths=[LONG], control_op=op):
                    pass
        with HG.guard_hid_context("logitech", allowed_paths=[LONG]):
            with self.assertRaises(HG.HidWriteBlockedError):
                with HG.explicit_user_control_context("logitech", allowed_paths=[LONG], control_op="set_onboard_mode"):
                    pass

    def test_dispatch_hook(self):
        class Provider:
            calls = []

            def set_control(self, target, op, value):
                self.calls.append((target, op, value, HG.active_policy()))
                return {"success": True, "confirmedValue": value}

        command = {"provider": "keychron", "physicalId": PHYSICAL, "target": {"unit": 1}, "op": "set_key_layout",
                   "value": "mac", "inventory": [dict(INVENTORY[1], vendor_id=0x3434)]}
        self.assertEqual(server.dispatch_control(Provider(), command)["error"], "control_unsupported")
        row = HG.replace(HG.PROVIDER_WRITE_CAPABILITIES["keychron"], control_ops=frozenset({"set_key_layout"}))
        with patch.object(HG, "PROVIDER_WRITE_CAPABILITIES", {**HG.PROVIDER_WRITE_CAPABILITIES, "keychron": row}):
            self.assertEqual(server.dispatch_control(Provider(), command)["error"], "control_unsupported")
            with patch.dict(HG._CONTROL_CHECKS, keychron=lambda op: (None, None)):
                self.assertTrue(server.dispatch_control(Provider(), command)["success"])
                [(target, op, value, policy)] = Provider.calls
                self.assertEqual((target, op, value, policy.control_op), ({"unit": 1}, "set_key_layout", "mac", "set_key_layout"))
                self.assertEqual(policy.tier, HG.WriteTier.TIER_2_EXPLICIT_USER_CONTROL)
                self.assertEqual(policy.allowed_paths, {LONG.decode().lower()})
                self.assertEqual(server.dispatch_control(object(), command)["error"], "control_unsupported")
                self.assertEqual(server.dispatch_control(Provider(), dict(command, inventory=[]))["error"], "disconnected")


class ContractTests(unittest.TestCase):
    def test_projection_checks_every_field(self):
        value = {"supported": True, "pollingRatesHz": [1000, 125, 125, True, "x", 9000], "currentPollingHz": 1000,
                 "canSetPollingRate": True, "onboardMode": "weird", "canSwitchOnboardMode": True,
                 "profileSlotCount": 3, "activeProfileSlot": 4, "canSwitchProfileSlot": "yes", "maxBacklightLevel": 5,
                 "backlightLevel": 9, "canSetBacklight": True, "targetToken": "a" * 64, "secret": "path",
                 "error": r"C:\Users\someone"}
        out = server.normalise_controls(value, "logitech")
        self.assertEqual((out["pollingRatesHz"], out["canSetPollingRate"]), ([125, 1000], True))
        self.assertEqual((out["onboardMode"], out["canSwitchOnboardMode"], out["activeProfileSlot"]), (None, False, None))
        self.assertFalse(out["canSwitchProfileSlot"] or out["canSetBacklight"])       # not a bool; not registered
        self.assertEqual((out["targetToken"], out["error"], out["backlightLevel"]), (None, "control_error", None))
        self.assertNotIn("secret", out)
        self.assertFalse(server.normalise_controls(value, "rapoo")["canSetPollingRate"])
        for bad in (None, [], {}, {"supported": 1}):
            self.assertIsNone(server.normalise_controls(bad, "logitech"))

    def test_web_driver_allowlist(self):
        self.assertEqual(server.safe_web_driver_url(L.WEB_DRIVER_URL), L.WEB_DRIVER_URL)
        for bad in ("http://control.openmouse.app/", "https://evil.example/", "https://control.openmouse.app.evil.example/",
                    "https://control.openmouse.app@evil.example/", "https://u@control.openmouse.app/",
                    "https://control.openmouse.app:444/", "https://control.openmouse.app/\n", "javascript:alert(1)",
                    "https://evil.example\\@control.openmouse.app/", "https://[bad/", None, 5):
            self.assertIsNone(server.safe_web_driver_url(bad), bad)


class EngineTests(Fixture):
    def setUp(self):
        self.use(Mouse())
        self.child = Child()
        self.engine = server.BatteryEngine(process_factory=lambda: self.child)
        self.engine.providers = ["logitech"]
        # both slots share one in-process child, so nothing may run in parallel
        self.engine.children = [self.child, self.child]
        self.addCleanup(self.engine.close)
        paths = patch.object(self.engine._hidlist, "interface_paths",
                             lambda: frozenset(d["path"].decode().lower() for d in INVENTORY))
        paths.start()
        self.addCleanup(paths.stop)
        self.clock = 0.0
        real = server.time.monotonic
        clock = patch.object(server.time, "monotonic", lambda: real() + self.clock)
        clock.start()
        self.addCleanup(clock.stop)

    def refresh(self, **kwargs):
        snapshot = self.engine.poll(force=True, **kwargs)
        [device] = snapshot["devices"]
        self.mouse.calls.clear()
        self.child.commands.clear()
        return device, snapshot

    def send(self, device, op, value, token=None):
        return self.engine.set_control(device["id"], token or device["controls"]["targetToken"], op, value, 7, 3)

    def assert_refused(self, snapshot, error):
        self.assertEqual((snapshot["controlResult"]["success"], snapshot["controlResult"]["error"]), (False, error))
        self.assertEqual(self.mouse.sent(), [])
        self.assertNotIn("set_control", [c["action"] for c in self.child.commands])

    def test_public_json_has_a_token_and_no_target(self):
        device, snapshot = self.refresh()
        self.assertRegex(device["controls"]["targetToken"], r"^[a-f0-9]{64}$")
        text = json.dumps(snapshot)
        for private in ("control_target", "controlTarget", "dpi_target", "12345678", "gpw-fixture", "long_path"):
            self.assertNotIn(private, text)
        self.assertTrue(all(v["controls"]["targetToken"] is None for v in self.engine.previous.values()))
        again, _snapshot = self.refresh()
        self.assertEqual(again["controls"]["targetToken"], device["controls"]["targetToken"])   # same unit

    def test_success_updates_the_card(self):
        device, _snapshot = self.refresh()
        snapshot = self.send(device, "set_polling_rate", 500)
        result = snapshot["controlResult"]
        self.assertTrue(result["success"], result["error"])
        self.assertEqual((snapshot["requestId"], snapshot["generation"]), (7, 3))
        self.assertEqual(set(result), {"deviceId", "targetToken", "op", "requestedValue", "confirmedValue", "success",
                                       "outcomeUnknown", "error", "checkedAtUtc"})
        self.assertEqual((result["requestedValue"], result["confirmedValue"], self.mouse.hz), (500, 500, 500))
        [after] = snapshot["devices"]
        self.assertEqual(after["controls"]["currentPollingHz"], 500)
        self.assertEqual(after["measuredAtUtc"], device["measuredAtUtc"])        # not a battery reading
        self.assertTrue(self.send(after, "set_onboard_mode", "host")["controlResult"]["success"])
        self.assertNotIn("dpi_target", json.dumps(snapshot))

    def test_lease_expiry_and_mismatch(self):
        device, _snapshot = self.refresh()
        self.assert_refused(self.send(device, "set_polling_rate", 500, "b" * 64), "stale_target")
        self.clock = 89
        [live] = self.engine._snapshot()["devices"]
        self.assertTrue(live["controls"]["canSetPollingRate"])
        self.clock = 91
        self.assert_refused(self.send(device, "set_polling_rate", 500), "stale_target")
        [expired] = self.engine._snapshot()["devices"]
        self.assertIsNone(expired["controls"]["targetToken"])
        self.assertFalse(expired["controls"]["canSetPollingRate"])

    def test_another_unit_gets_another_token(self):
        device, _snapshot = self.refresh()
        self.mouse.device.features[L.F_INFO] = (2, {0: [1, 9, 9, 9, 9]})
        other = self.engine.poll(force=True)
        tokens = {d["controls"]["targetToken"] for d in other["devices"] if d["controls"]}
        self.assertNotIn(device["controls"]["targetToken"], tokens)

    def test_bad_requests(self):
        device, _snapshot = self.refresh()
        for op, value, error in (("factory_reset", 1, "control_unknown_op"), ("set_polling_rate", 333, "control_invalid_value"),
                                 ("set_polling_rate", True, "invalid_request"), ("set_profile_slot", 9, "control_invalid_value"),
                                 ("set_profile_slot", 3, "control_profile_slot_disabled"), ("set_backlight", 1, "control_unsupported"),
                                 ("set_key_layout", "mac", "control_unsupported"), ("set_onboard_mode", "x", "control_invalid_value"),
                                 ("persist_onboard_dpi", 5, "control_invalid_value"), ("set_polling_rate", [500], "invalid_request"),
                                 ({"a": 1}, 1, "invalid_request")):
            with self.subTest(op=op, value=value):
                self.assert_refused(self.send(device, op, value), error)
        self.assert_refused(self.engine.set_control("nope", "a" * 64, "set_polling_rate", 500), "invalid_request")

    def test_switched_off_device_control(self):
        device, _snapshot = self.refresh()
        token = device["controls"]["targetToken"]
        off, _snapshot = self.refresh(read_dpi=False)
        self.assertIsNone(off["controls"])
        self.assertEqual(self.engine._control_targets, {})
        self.assert_refused(self.send(device, "set_polling_rate", 500, token), "device_control_disabled")

    def test_lost_child_is_an_unknown_outcome(self):
        device, _snapshot = self.refresh()
        self.child.fail = True
        snapshot = self.send(device, "set_polling_rate", 500)
        result = snapshot["controlResult"]
        self.assertEqual((result["success"], result["outcomeUnknown"], result["error"]), (False, True, "outcome_unknown"))
        [after] = snapshot["devices"]
        self.assertIsNone(after["controls"]["currentPollingHz"])
        self.assertIsNone(after["controls"]["targetToken"])
        self.assertEqual(len(self.mouse.sent()), 1)

    def test_passive_provider_is_denied_even_with_forged_controls(self):
        device, _snapshot = self.refresh()
        self.engine.provider_by_id[device["id"]] = "rapoo"
        self.assert_refused(self.send(device, "set_polling_rate", 500), "control_unsupported")
        forged = DeviceStatus("rapoo:1", "Mouse", 50, source="rapoo", controls=dict(self.poll().controls))
        self.assertFalse(server.normalise(forged, None, server.utcnow())["controls"]["canSetPollingRate"])

    def test_command_reaches_the_engine(self):
        import io
        import types
        command = {"command": "set_control", "requestId": 4, "generation": 2, "deviceId": "device-" + "1" * 24,
                   "targetToken": "a" * 64, "op": "set_polling_rate", "value": 500}
        out = io.StringIO()
        with patch.object(server, "BatteryEngine", lambda **_kw: self.engine), patch.object(sys, "argv", ["server.py"]), \
                patch.object(sys, "stdin", io.StringIO(json.dumps(command) + "\n")), patch.object(sys, "stdout", out):
            server.main()
        reply = json.loads(out.getvalue())
        self.assertEqual((reply["requestId"], reply["controlResult"]["error"]), (4, "stale_target"))


if __name__ == "__main__":
    unittest.main(verbosity=2)

"""Tests for providers/asus.py. No hardware is needed.

The fake mouse answers the battery command 12 07 the way G-Helper's AsusMouse.cs
reads it: the echo, the battery in byte 5 and charging in byte 10 of the report
(bytes 4 and 9 once hidapi leaves out report id 0).

Run from the repository root:

    python -m unittest discover -s tests
"""
import os
import sys
import types
import unittest

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import _hidstub  # noqa: E402, F401

from providers import asus as A  # noqa: E402


def reply(level, charging=0, report_id=False):
    r = [0x12, 0x07, 0x00, 0x00, level, 0x00, 0x00, 0x00, 0x00, charging] + [0] * 54
    return ([0x00] + r) if report_id else r


class FakeMouse:
    """mode: "answer", "error" (ff aa), "zeros", "silent", "events" (button reports first)."""

    def __init__(self, level=87, charging=0, mode="answer", report_id=False, answer_on=1):
        self.level, self.charging, self.mode = level, charging, mode
        self.report_id = report_id
        self.answer_on = answer_on      # answer the n-th request only
        self.writes = []
        self.queue = [[0x12, 0x01, 0x00, 0x04]]      # a stale button report, to be drained
        self.nonblocking = False
        self.opened = 0

    def on_write(self, data):
        self.writes.append(list(data))
        if list(data[:3]) != A.REQUEST or len(self.writes) < self.answer_on:
            return
        if self.mode == "answer":
            self.queue.append(reply(self.level, self.charging, self.report_id))
        elif self.mode == "events":
            self.queue += [[0x12, 0x01, 0, 0], [0x12, 0x00, 0x00, 0x00, 0x02],
                           reply(self.level, self.charging)]
        elif self.mode == "error":
            self.queue.append([0xFF, 0xAA] + [0] * 62)
        elif self.mode == "zeros":
            self.queue.append([0] * 64)

    def on_read(self):
        return self.queue.pop(0) if self.queue else []


class FakeBus:
    def __init__(self, mice):
        self.mice = mice

    def device_class(self):
        bus = self

        class FakeDevice:
            def open_path(self, path):
                self.m = bus.mice[path]
                self.m.opened += 1

            def set_nonblocking(self, on):
                self.m.nonblocking = bool(on)

            def write(self, data):
                self.m.on_write(data)
                return len(data)

            def read(self, n, timeout=None):
                return self.m.on_read()

            def close(self):
                pass

        return FakeDevice


def issue_81_entries(pid=0x1A72):
    # the collections of the Gladius III Wireless AimPoint in issue #81
    return [
        {"product_id": pid, "interface_number": 0, "usage_page": 0xFF01, "usage": 1,
         "path": b"if0-ff01", "product_string": "ROG GIII WIRELESS AIMPOINT"},
        {"product_id": pid, "interface_number": 2, "usage_page": 0xFFC1, "usage": 1,
         "path": b"if2-ffc1", "product_string": "ROG GIII WIRELESS AIMPOINT"},
        {"product_id": pid, "interface_number": 2, "usage_page": 0x0001, "usage": 6,
         "path": b"if2-kbd", "product_string": "ROG GIII WIRELESS AIMPOINT"},
    ]


class ProviderTest(unittest.TestCase):
    def setUp(self):
        self._saved = (A.hid.device, A.hidlist)

    def tearDown(self):
        A.hid.device, A.hidlist = self._saved

    def poll(self, entries, mice):
        A.hid.device = FakeBus(mice).device_class()
        A.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: list(entries))
        return A.AsusProvider().poll()


class ParseTest(unittest.TestCase):
    def test_percent(self):
        self.assertEqual(A.parse_reply(reply(87), A.PERCENT), (87, False, ""))
        self.assertEqual(A.parse_reply(reply(40, 1), A.PERCENT), (40, True, ""))

    def test_report_id_in_front(self):
        self.assertEqual(A.parse_reply(reply(87, report_id=True), A.PERCENT), (87, False, ""))

    def test_steps(self):
        self.assertEqual(A.parse_reply(reply(3), A.STEPS), (75, False, "about 75%"))
        self.assertEqual(A.parse_reply(reply(4, 1), A.STEPS), (100, True, "about 100%, charging"))
        self.assertIsNone(A.parse_reply(reply(5), A.STEPS))

    def test_standby_is_not_empty(self):
        # G-Helper: battery 0 without charging = the mouse is in standby
        self.assertIsNone(A.parse_reply(reply(0), A.PERCENT))
        self.assertEqual(A.parse_reply(reply(0, 1), A.PERCENT), (0, True, ""))

    def test_other_reports_are_not_levels(self):
        self.assertIsNone(A.parse_reply([0x12, 0x01, 0, 0, 55, 0, 0, 0, 0, 0], A.PERCENT))
        self.assertIsNone(A.parse_reply([0xFF, 0xAA] + [0] * 20, A.PERCENT))
        self.assertIsNone(A.parse_reply(reply(101), A.PERCENT))
        self.assertIsNone(A.parse_reply([0x12, 0x07, 0, 0], A.PERCENT))     # too short

    def test_every_model_has_a_known_scale(self):
        for pid, (name, scale) in A.KNOWN.items():
            self.assertIn(scale, (A.PERCENT, A.STEPS), hex(pid))


class PollTest(ProviderTest):
    def test_gladius_iii_aimpoint_issue_81(self):
        mouse = FakeMouse(level=87)
        res = self.poll(issue_81_entries(), {b"if0-ff01": mouse})
        self.assertEqual([(r.name, r.level, r.charging, r.kind, r.source) for r in res],
                         [("ROG Gladius III Aimpoint", 87, False, "mouse", "asus")])
        self.assertEqual(len(mouse.writes[0]), 65)
        self.assertEqual(mouse.writes[0][:3], [0x00, 0x12, 0x07])
        self.assertEqual(set(mouse.writes[0][3:]), {0})
        self.assertEqual(len(mouse.writes), 1)

    def test_only_the_vendor_collection_of_interface_0_is_opened(self):
        # a mouse collection on interface 0 as well: it must not get the request
        entries = [dict(issue_81_entries()[0], usage_page=0x0001, usage=2, path=b"if0-mouse")]
        entries += issue_81_entries()
        mice = {p: FakeMouse() for p in (b"if0-mouse", b"if0-ff01", b"if2-ffc1", b"if2-kbd")}
        self.poll(entries, mice)
        self.assertEqual({p: m.opened for p, m in mice.items()},
                         {b"if0-mouse": 0, b"if0-ff01": 1, b"if2-ffc1": 0, b"if2-kbd": 0})

    def test_button_and_profile_reports_are_skipped(self):
        res = self.poll(issue_81_entries(), {b"if0-ff01": FakeMouse(level=64, mode="events")})
        self.assertEqual([r.level for r in res], [64])

    def test_error_zeros_and_silence_give_no_icon(self):
        for mode in ("error", "zeros", "silent"):
            mouse = FakeMouse(mode=mode)
            self.assertEqual(self.poll(issue_81_entries(), {b"if0-ff01": mouse}), [], mode)
            self.assertLessEqual(len(mouse.writes), A.WRITE_ATTEMPTS, mode)

    def test_error_and_zeros_are_final_answers(self):
        # "ff aa" (command not known) and all zeros (asleep) are not repeated
        for mode in ("error", "zeros"):
            mouse = FakeMouse(mode=mode)
            self.poll(issue_81_entries(), {b"if0-ff01": mouse})
            self.assertEqual(len(mouse.writes), 1, mode)

    def test_second_request_is_answered(self):
        mouse = FakeMouse(level=50, answer_on=2)
        res = self.poll(issue_81_entries(), {b"if0-ff01": mouse})
        self.assertEqual([r.level for r in res], [50])
        self.assertEqual(len(mouse.writes), 2)

    def test_cable_and_receiver_share_one_icon(self):
        rx = issue_81_entries(0x1A72)[0]
        cable = dict(issue_81_entries(0x1A70)[0], path=b"cable")
        for order in ([rx, cable], [cable, rx]):          # the charging reading wins either way
            res = self.poll(order, {b"if0-ff01": FakeMouse(level=80),
                                    b"cable": FakeMouse(level=81, charging=1)})
            self.assertEqual([(r.level, r.charging) for r in res], [(81, True)])

    def test_older_model_shows_an_approximate_level(self):
        e = [dict(issue_81_entries()[0], product_id=0x1960)]    # ROG Keris Wireless
        res = self.poll(e, {b"if0-ff01": FakeMouse(level=2)})
        self.assertEqual([(r.name, r.level, r.approx) for r in res],
                         [("ROG Keris Wireless", 50, "about 50%")])

    def test_unknown_asus_devices_are_not_opened(self):
        e = [dict(issue_81_entries()[0], product_id=0x1ACE)]    # OMNI receiver: not included
        mouse = FakeMouse()
        self.assertEqual(self.poll(e, {b"if0-ff01": mouse}), [])
        self.assertEqual(mouse.opened, 0)

    def test_prefers_ff01_usage1_and_stops_on_first_reply_and_skips_wrong_length(self):
        other_vendor = dict(issue_81_entries()[0], usage_page=0xFF02, usage=1, path=b"if0-ff02")
        bad_len = dict(issue_81_entries()[0], usage_page=0xFF01, usage=1, path=b"if0-badlen",
                       output_report_length=32, input_report_length=32)
        good = dict(issue_81_entries()[0], usage_page=0xFF01, usage=1, path=b"if0-ff01",
                    output_report_length=65, input_report_length=65)
        mice = {b"if0-ff02": FakeMouse(level=10), b"if0-badlen": FakeMouse(level=20), b"if0-ff01": FakeMouse(level=73)}
        res = self.poll([other_vendor, bad_len, good], mice)
        self.assertEqual([r.level for r in res], [73])
        self.assertEqual(mice[b"if0-ff01"].opened, 1)
        self.assertEqual(mice[b"if0-ff02"].opened, 0)
        self.assertEqual(mice[b"if0-badlen"].opened, 0)

    def test_short_write_keeps_retry_loop_and_read_error_aborts_cleanly(self):
        # A short/failed write is logged; as on main, each attempt still reads once.
        for bad_ret in (0, -1, 10, None):
            writes = [0]
            reads = [0]

            class ShortDev:
                def open_path(self, path):
                    pass

                def set_nonblocking(self, on):
                    pass

                def write(self, data):
                    writes[0] += 1
                    return bad_ret

                def read(self, n, timeout=None):
                    if timeout:
                        reads[0] += 1
                    return []

                def close(self):
                    pass

            A.hid.device = ShortDev
            A.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: issue_81_entries())
            prov = A.AsusProvider()
            self.assertEqual(prov.poll(), [], bad_ret)
            self.assertEqual(writes[0], A.WRITE_ATTEMPTS, bad_ret)
            self.assertEqual(reads[0], A.WRITE_ATTEMPTS, bad_ret)

        class ReadErrDev:
            def open_path(self, path):
                pass

            def set_nonblocking(self, on):
                pass

            def write(self, data):
                return len(data)

            def read(self, n, timeout=None):
                if timeout:
                    raise OSError("usb timeout")
                return []

            def close(self):
                pass

        A.hid.device = ReadErrDev
        A.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: issue_81_entries())
        prov_err = A.AsusProvider()
        self.assertEqual(prov_err.poll(), [])
        self.assertTrue(any("read:" in line for line in prov_err.diagnostics()))

    def test_malformed_inventory_bool_interface_and_none_usage_are_safe(self):
        good = dict(issue_81_entries()[0], usage=None)
        bad = [
            None,
            {"product_id": 0x1A72, "interface_number": False, "usage_page": 0xFF01, "usage": 1, "path": b"bool-if"},
            {"product_id": "1a72", "interface_number": 0, "usage_page": 0xFF01, "usage": 1, "path": b"str-pid"},
            {"product_id": 0x1A72, "interface_number": 0, "usage_page": 0xFF01, "usage": 1, "path": b""},
        ]
        res = self.poll(bad + [good], {b"if0-ff01": FakeMouse(level=61)})
        self.assertEqual([r.level for r in res], [61])


class AsusDpiTests(unittest.TestCase):
    def setUp(self):
        self._saved = (A.hid.device, A.hidlist)

    def tearDown(self):
        A.hid.device, A.hidlist = self._saved

    @staticmethod
    def _entry(pid=0x1A72, path=b"if0-ff01", physical=r"pnp:usb\vid_0b05&pid_1a72\1"):
        return {
            "vendor_id": 0x0B05,
            "product_id": pid,
            "interface_number": 0,
            "usage_page": 0xFF01,
            "usage": 1,
            "physical_id": physical,
            "path": path,
            "serial_number": "sn-asus",
            "product_string": "ROG MOUSE",
        }

    @staticmethod
    def _make_bus(frames_by_cmd, write_return=None):
        writes = []

        class DpiDev:
            def open_path(self, path):
                pass

            def set_nonblocking(self, on):
                pass

            def write(self, data):
                head = tuple(data[:4])
                writes.append(bytes(data))
                if write_return is not None and head[:3] == (0x00, 0x51, 0x31):
                    return write_return
                for key, payload in frames_by_cmd.items():
                    if head[:len(key)] == key:
                        self._next = list(payload)
                        break
                return len(data)

            def read(self, n, timeout=None):
                val = getattr(self, "_next", [])
                self._next = []
                return val

            def close(self):
                pass

        return DpiDev, writes

    def test_dpi_step_offset_formula_uses_step_not_min_dpi(self):
        prof = [0x12, 0x00] + [0] * 62
        prof[10] = 0
        prof[11] = 1
        # raw=15 with step=50 and min_dpi=100 -> 15*50 + 50 = 800 (not 850)
        raw_vals = [15, 31, 63, 127]
        dpi = [0x12, 0x04, 0x02, 0x00] + [0] * 60
        for idx, raw in enumerate(raw_vals):
            off = 4 + idx * 4
            dpi[off], dpi[off + 1] = raw & 0xFF, raw >> 8
            dpi[off + 2], dpi[off + 3] = raw & 0xFF, raw >> 8
        bat = reply(82, 0)
        dev_cls, _ = self._make_bus({
            (0x00, 0x12, 0x07): bat,
            (0x00, 0x12, 0x00): prof,
            (0x00, 0x12, 0x04): dpi,
        })
        A.hid.device = lambda: dev_cls()
        A.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: [self._entry(0x1A72)])
        status, = A.AsusProvider().poll()
        self.assertEqual(status.dpi["stages"], [800, 1600, 3200, 6400])
        self.assertEqual(status.dpi["current"], 800)
        self.assertEqual((status.dpi["minDpi"], status.dpi["maxDpi"], status.dpi["stepDpi"]), (100, 36000, 50))

    def test_dynamic_dpi_stage_count_for_keris_ii_origin_wired(self):
        prof = [0x12, 0x00] + [0] * 62
        prof[10] = 0
        prof[11] = 2
        prof[18] = 3  # CanChangeDPICount: 3 active stages
        dpi = [0x12, 0x04, 0x02, 0x00] + [0] * 60
        for idx, raw in enumerate((7, 15, 31, 63)):
            off = 4 + idx * 4
            dpi[off], dpi[off + 1] = raw, 0
            dpi[off + 2], dpi[off + 3] = raw, 0
        bat = reply(90, 1)
        info = self._entry(0x1C0C, physical=r"pnp:usb\vid_0b05&pid_1c0c\1")
        dev_cls, _ = self._make_bus({
            (0x00, 0x12, 0x07): bat,
            (0x00, 0x12, 0x00): prof,
            (0x00, 0x12, 0x04): dpi,
        })
        A.hid.device = lambda: dev_cls()
        A.hidlist = types.SimpleNamespace(enumerate=lambda vid=0: [info])
        status, = A.AsusProvider().poll()
        self.assertEqual(status.name, "ROG Keris II Origin")
        self.assertEqual(status.dpi["stages"], [400, 800, 1600])
        self.assertEqual(status.dpi["current"], 800)
        self.assertEqual(status.dpi["maxDpi"], 42000)

        prof_bad = list(prof)
        prof_bad[11] = 4  # stage 4 invalid when count == 3
        dev_bad, _ = self._make_bus({(0x00, 0x12, 0x00): prof_bad, (0x00, 0x12, 0x04): dpi})
        with self.assertRaisesRegex(ValueError, "dpi_invalid_active_stage"):
            A._dpi_state(dev_bad(), info)

    def test_new_wired_pids_enrolled_and_legacy_steps_excluded(self):
        self.assertEqual(len(A.ASUS_DPI_MODELS), 25)
        for pid in (0x1C0C, 0x1D4C, 0x1B63, 0x1B67):
            self.assertIn(pid, A.KNOWN)
            self.assertIn(pid, A.ASUS_DPI_MODELS)
        for legacy in (0x18E5, 0x1960, 0x1908, 0x1949):
            self.assertIn(legacy, A.KNOWN)
            self.assertNotIn(legacy, A.ASUS_DPI_MODELS)

    def test_set_device_dpi_red_line_1_write_lengths(self):
        prof = [0x12, 0x00] + [0] * 62
        prof[10] = 0
        prof[11] = 1
        dpi = [0x12, 0x04, 0x02, 0x00] + [0] * 60
        for idx, raw in enumerate((7, 15, 31, 63)):
            off = 4 + idx * 4
            dpi[off], dpi[off + 1] = raw, 0
            dpi[off + 2], dpi[off + 3] = raw, 0
        info = self._entry(0x1C0C, physical=r"pnp:usb\vid_0b05&pid_1c0c\1")
        dev_read, _ = self._make_bus({(0x00, 0x12, 0x00): prof, (0x00, 0x12, 0x04): dpi})
        _, target, _ = A._dpi_state(dev_read(), info)
        token = A._dpi_token(target)

        for zero_ret in (0, -1, False):
            dev_fail, _ = self._make_bus({(0x00, 0x12, 0x00): prof, (0x00, 0x12, 0x04): dpi}, write_return=zero_ret)
            A.hid.device = lambda cls=dev_fail: cls()
            res = A.set_device_dpi([info], target, 800, 400, token)
            self.assertEqual((res["success"], res["error"], res["outcomeUnknown"]),
                             (False, "dpi_write_failed", False), zero_ret)

        dev_short, _ = self._make_bus({(0x00, 0x12, 0x00): prof, (0x00, 0x12, 0x04): dpi}, write_return=10)
        A.hid.device = lambda: dev_short()
        res = A.set_device_dpi([info], target, 800, 400, token)
        self.assertEqual((res["success"], res["error"], res["outcomeUnknown"]),
                         (False, "dpi_readback_unconfirmed", True))


if __name__ == "__main__":
    unittest.main()

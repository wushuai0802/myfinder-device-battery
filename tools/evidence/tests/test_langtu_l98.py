"""Offline L98 evidence checks: only descriptor-bound GET or passive reads."""
import ast
from contextlib import redirect_stderr, redirect_stdout
from io import StringIO
import json
from pathlib import Path
import sys
import unittest
from unittest.mock import Mock, patch

HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE.parents[1] / "engine")]
try:
    import langtu_l98 as tool
finally:
    del sys.path[:2]


def row(hardware, version, name, usage, lengths, reports):
    path = f"hid#vid_1a2c&pid_{hardware}#private#guid"
    return path, {"version": version, "product": name, "usagePage": "FF01", "usage": usage,
                  "InputReportByteLength": lengths[0], "OutputReportByteLength": lengths[1],
                  "FeatureReportByteLength": lengths[2], "errors": [],
                  "reports": [{"type": k, "reportId": rid, "reportByteLength": n}
                              for k, rid, n in reports]}


class EvidenceTests(unittest.TestCase):
    def setUp(self):
        self.usb, wired = row("484a&mi_01&col07", "0110", "USB Gaming Keyboard", "0001",
                              (0, 8, 8), [("output", "07", 8), ("feature", "07", 8)])
        self.status, buttons = row("7fff&mi_01&col04", "0000", "2.4G Wireless Device", "FF01",
                                   (4, 0, 0), [("input", "06", 4)])
        self.data, stream = row("7fff&mi_02", "0000", "2.4G Wireless Device", "0001",
                                (65, 65, 0), [("input", "00", 65), ("output", "00", 65)])
        self.rows = {self.usb: wired, self.status: buttons, self.data: stream}
        self.api = Mock()
        self.api.paths.side_effect = lambda: [*self.rows, "hid#vid_1a2c&pid_7fff&mi_00#kbd#guid"]
        self.api.describe.side_effect = lambda p, _: self.rows[p]
        self.guard = self.enterContext(patch.object(tool.hid_guard, "open_device", side_effect=self.open))
        self.frames = {self.usb: [[7] + [0] * 7], self.status: [], self.data: []}
        self.time = 0
        self.handles = {}

    def open(self, provider, *, allowed_paths):
        self.assertTrue(tool.hid_guard.policy_for(provider, allowed_paths=allowed_paths).read_only)
        path, = allowed_paths
        p = path.decode()
        handle = Mock(spec=["open_path", "get_product_string", "read", "get_feature_report", "close"])
        handle.get_product_string.return_value = self.rows[p]["product"]
        handle.get_feature_report.side_effect = lambda *_: self.frames[p].pop(0)

        def read(length, timeout):
            self.assertNotEqual(p, self.usb)
            self.assertEqual(length, self.rows[p]["InputReportByteLength"])
            self.assertTrue(1 <= timeout <= 50)
            self.time += timeout / 1000
            return self.frames[p].pop(0) if self.frames[p] else []

        handle.read.side_effect = read
        self.handles[p] = handle
        return tool.hid_guard.GuardedHidDevice(handle, tool.hid_guard.policy_for(provider, allowed_paths=[path]))

    def listen(self):
        return tool.sample(self.api, seconds=1, clock=lambda: self.time, reference=77)

    def test_usb_one_get_zero_is_not_a_level(self):
        self.assertEqual(tool.sample(self.api, seconds=None), {"01": {"reports": 1, "zero_payload": 1}})
        self.assertEqual(list(self.handles), [self.usb])
        dev = self.handles[self.usb]
        dev.get_feature_report.assert_called_once_with(7, 8)
        dev.read.assert_not_called()
        dev.close.assert_called_once()

    def test_invalid_feature_fails_closed_and_releases_handle(self):
        for frame in ([], [7] * 7, [6] * 8, [7] * 9):
            self.frames[self.usb] = [frame]
            with self.assertRaisesRegex(tool.Unproven, "unexpected_report"):
                tool.sample(self.api, seconds=None)
            self.handles[self.usb].close.assert_called_once()

    def test_receiver_silence_is_not_a_level(self):
        self.assertEqual(self.listen(), {"01": {"reports": 0}, "02": {"reports": 0}})
        self.assertNotIn(self.usb, self.handles)
        for dev in self.handles.values():
            dev.get_feature_report.assert_not_called()
            dev.close.assert_called_once()

    def test_synthetic_frames_only_reveal_common_offsets(self):
        self.frames[self.status] = [[6, 77, 0, 77]]
        self.frames[self.data] = [[77, 77] + [0] * 62, [33, 77] + [0] * 62]
        self.assertEqual(self.listen(), {"01": {"reports": 1, "button_array": 1},
                                        "02": {"reports": 2, "nonzero_payload": 2,
                                               "common_reference_offsets": [1]}})

    def test_wrong_input_id_or_unstripped_padding_rejected(self):
        for ch, frame in ((tool.STATUS, [5, 0, 0, 0]), (tool.DATA, [0] * 65)):
            with self.assertRaises(tool.Unproven):
                tool.summarize(ch, frame, None)

    def test_descriptor_mismatch_or_duplicate_never_opens(self):
        for key, value in (("usagePage", "0001"), ("usage", "0006"), ("version", "0001"),
                           ("product", "Other"), ("InputReportByteLength", 64),
                           ("errors", ["path_attributes_mismatch"]), ("reports", [])):
            with self.subTest(key=key), patch.dict(self.rows[self.data], {key: value}):
                with self.assertRaises(tool.Unproven):
                    self.listen()
        self.rows[self.data.replace("private", "other")] = self.rows[self.data]
        with self.assertRaisesRegex(tool.Unproven, "ambiguous"):
            self.listen()
        self.guard.assert_not_called()

    def test_missing_or_changed_usb_identity_never_opens(self):
        self.rows[self.usb]["reports"][1]["reportId"] = "08"
        with self.assertRaisesRegex(tool.Unproven, "descriptor_mismatch"):
            tool.sample(self.api, seconds=None)
        del self.rows[self.usb]
        with self.assertRaisesRegex(tool.Unproven, "not_present"):
            tool.sample(self.api, seconds=None)
        self.guard.assert_not_called()

    def test_receiver_removal_is_not_silence(self):
        self.api.paths.side_effect = [list(self.rows), [self.usb]]
        with self.assertRaisesRegex(tool.Unproven, "not_present"):
            self.listen()
        for dev in self.handles.values():
            dev.close.assert_called_once()

    def test_path_changes_after_get_discard_the_sample(self):
        replacement = self.usb.replace("private", "new")
        self.rows[replacement] = self.rows[self.usb]
        self.api.paths.side_effect = [[self.usb], [replacement]]
        with self.assertRaisesRegex(tool.Unproven, "device_changed"):
            tool.sample(self.api, seconds=None)
        self.handles[self.usb].get_feature_report.assert_called_once_with(7, 8)
        self.handles[self.usb].close.assert_called_once()

    def test_incomplete_receiver_never_opens(self):
        del self.rows[self.status]
        with self.assertRaisesRegex(tool.Unproven, "incomplete"):
            self.listen()
        self.guard.assert_not_called()

    def test_cli_reference_match_is_not_a_reading(self):
        self.frames[self.usb] = [[7, 90, 100, 0, 0, 0, 0, 0]]
        with patch.object(tool.os, "name", "nt"), patch.object(
                tool.hid_inventory, "WindowsInventory", return_value=self.api), redirect_stdout(StringIO()) as out:
            tool.main(["--usb-get", "--reference", "100"])
        self.assertEqual(json.loads(out.getvalue()), {
            "transport": "usb", "interfaces": {"01": {"reports": 1, "nonzero_payload": 1,
                                                      "common_reference_offsets": [2]}},
            "battery": None, "charging": None})

    def test_cli_does_not_leak_hid_exceptions(self):
        self.api.paths.side_effect = OSError(self.usb)
        with patch.object(tool.os, "name", "nt"), patch.object(
                tool.hid_inventory, "WindowsInventory", return_value=self.api), redirect_stderr(StringIO()) as err:
            with self.assertRaises(SystemExit) as raised:
                tool.main(["--receiver", "1"])
        self.assertEqual(raised.exception.code, 1)
        self.assertNotIn("private", err.getvalue())
        self.assertIn("unavailable", err.getvalue())

    def test_no_raw_open_or_output_api(self):
        tree = ast.parse(Path(tool.__file__).read_text(encoding="utf-8"))
        names = {node.attr for node in ast.walk(tree) if isinstance(node, ast.Attribute)}
        self.assertFalse(names & {"write", "device", "send_feature_report", "send_output_report",
                                  "set_output_report", "get_input_report", "HidD_SetFeature"})

    def test_cli_requires_one_bounded_mode(self):
        for args in ([], ["--receiver", "0"], ["--receiver", "181"], ["--usb-get", "--receiver", "1"],
                     ["--usb-get", "--reference", "0"], ["--usb-get", "--reference", "101"]):
            with self.subTest(args=args), redirect_stderr(StringIO()), self.assertRaises(SystemExit):
                tool.main(args)
        self.guard.assert_not_called()


if __name__ == "__main__":
    unittest.main()

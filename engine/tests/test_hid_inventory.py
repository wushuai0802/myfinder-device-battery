"""Offline tests for the metadata-only export and its output."""

import ctypes as c
from importlib.util import module_from_spec, spec_from_file_location
import json
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch


TOOL = Path(__file__).resolve().parents[1] / "hid_inventory.py"
SPEC = spec_from_file_location("hid_inventory", TOOL)
inventory = module_from_spec(SPEC)
SPEC.loader.exec_module(inventory)

INSTANCE = "9&FIXTUREINSTANCE&0&0000"
PATH = r"\\?\hid#vid_05ac&pid_024f&mi_03&col01#" + INSTANCE + "#{4d1e55b2-f16f-11cf-88cb-001111000030}"
OTHER = r"\\?\hid#vid_1234&pid_abcd#DIFFERENT#{4d1e55b2-f16f-11cf-88cb-001111000030}"


def value(report_id, bits, count, *, alias=False):
    return inventory.ValueCaps(report_id=report_id, bit_size=bits, report_count=count, is_alias=alias)


def button(report_id, *, variable=False, first=0, last=0):
    return inventory.ButtonCaps(
        report_id=report_id, bit_field=2 if variable else 0,
        is_range=True, bounds=(inventory.WORD * 8)(0, 0, 0, 0, 0, 0, first, last),
    )


class InventoryTests(unittest.TestCase):
    def test_source_excludes_every_forbidden_device_api(self):
        source = TOOL.read_text(encoding="utf-8")
        for name in (
            "write(", "send_feature_report", "get_feature_report", "get_input_report",
            "HidD_SetFeature", "HidD_GetFeature", "HidD_SetOutputReport",
            "HidD_GetInputReport", "WriteFile", "DeviceIoControl",
        ):
            self.assertNotIn(name, source)
        self.assertEqual(c.sizeof(inventory.Caps), 64)
        self.assertEqual(c.sizeof(inventory.ValueCaps), 72)
        self.assertEqual(c.sizeof(inventory.ButtonCaps), 72)

    def test_setupapi_uses_present_hid_interfaces_and_releases_the_list(self):
        api = inventory.WindowsInventory.__new__(inventory.WindowsInventory)
        expected_path_bytes = (len(PATH) + 1) * c.sizeof(c.c_wchar)
        header_bytes = c.sizeof(inventory.DWORD)

        def enum(device_list, device_info, guid, index, interface):
            self.assertEqual((device_list, device_info, guid._obj, interface._obj.size),
                             (11, None, inventory.HID_GUID, c.sizeof(inventory.InterfaceData)))
            return index == 0

        def detail(device_list, _interface, buffer, size, required, _device_info):
            self.assertEqual(device_list, 11)
            if buffer is None:
                required._obj.value = header_bytes + expected_path_bytes
                return False
            self.assertEqual(size, header_bytes + expected_path_bytes)
            self.assertEqual(c.cast(buffer, c.POINTER(inventory.DWORD))[0],
                             8 if c.sizeof(inventory.HANDLE) == 8 else 6)
            c.memmove(c.addressof(buffer) + header_bytes, c.create_unicode_buffer(PATH), expected_path_bytes)
            return True

        api.setup = SimpleNamespace(
            SetupDiGetClassDevsW=Mock(return_value=11),
            SetupDiEnumDeviceInterfaces=enum,
            SetupDiGetDeviceInterfaceDetailW=detail,
            SetupDiDestroyDeviceInfoList=Mock(),
        )
        with patch.object(c, "get_last_error", return_value=259, create=True):
            self.assertEqual(list(api.paths()), [PATH])
        _, enumerator, parent, flags = api.setup.SetupDiGetClassDevsW.call_args.args
        self.assertEqual((enumerator, parent, flags), (None, None, 0x12))
        api.setup.SetupDiDestroyDeviceInfoList.assert_called_once_with(11)

    def test_mocked_caps_filter_format_access_and_redaction(self):
        api = inventory.WindowsInventory.__new__(inventory.WindowsInventory)
        api.paths = lambda: [OTHER, PATH]
        api.kernel = SimpleNamespace(CreateFileW=Mock(return_value=17), CloseHandle=Mock())
        values = {
            0: [value(0x11, 8, 6), value(0x11, 8, 6, alias=True)],
            1: [value(2, 16, 2), value(5, 8, 2)],
            2: [value(0, 8, 64)],
        }
        buttons = {0: [button(0x11, variable=True, first=10, last=17)]}

        def attrs(_handle, ptr):
            ptr._obj.vid, ptr._obj.pid, ptr._obj.version = 0x05AC, 0x024F, 0x0110
            return True

        def string(text):
            def read(_handle, buffer, _length):
                buffer.value = text
                return True
            return read

        def preparsed(_handle, ptr):
            ptr._obj.value = 23
            return True

        def caps(_data, ptr):
            report_caps = ptr._obj
            report_caps.usage, report_caps.page = 1, 0xFF13
            report_caps.input, report_caps.output, report_caps.feature = 8, 5, 65
            report_caps.input_values, report_caps.input_buttons = 2, 1
            report_caps.output_values, report_caps.feature_values = 2, 1
            return inventory.HIDP_SUCCESS

        def capabilities(source):
            def read(report_type, fields, count, _data):
                entries = source[report_type]
                self.assertEqual(count._obj.value, len(entries))
                for index, field in enumerate(entries):
                    fields[index] = field
                return inventory.HIDP_SUCCESS
            return read

        api.hid = SimpleNamespace(
            HidD_GetAttributes=attrs,
            HidD_GetProductString=string("INFI75-1.1 SN: UNIT-PRIVATE"),
            HidD_GetManufacturerString=string("Fixture Makers " + INSTANCE),
            HidD_GetPreparsedData=preparsed,
            HidP_GetCaps=caps,
            HidP_GetValueCaps=capabilities(values),
            HidP_GetButtonCaps=capabilities(buttons),
            HidD_FreePreparsedData=Mock(),
        )
        export = inventory.collect_inventory(api, inventory.hex_word("05ac"), inventory.hex_word("0x024f"))
        self.assertEqual(export["filter"], {"vid": "05AC", "pid": "024F"})
        row, = export["interfaces"]
        self.assertEqual({key: row[key] for key in ("vid", "pid", "mi", "col", "usagePage", "usage", "version")},
                         {"vid": "05AC", "pid": "024F", "mi": "03", "col": "01",
                          "usagePage": "FF13", "usage": "0001", "version": "0110"})
        self.assertEqual([row[kind + "ReportByteLength"] for kind in inventory.REPORT_TYPES], [8, 5, 65])
        self.assertEqual([(r["type"], r["reportId"], r["reportByteLength"], r["minimumReportByteLength"])
                          for r in row["reports"]],
                         [("input", "11", 8, 8), ("output", "02", 5, 5),
                          ("output", "05", None, 3), ("feature", "00", 65, 65)])
        self.assertEqual((row["product"], row["manufacturer"], row["errors"]),
                         ("INFI75-1.1 [private]", "Fixture Makers [private]", []))
        encoded = json.dumps(export)
        for fragment in (INSTANCE, "UNIT-PRIVATE", "4d1e55b2"):
            self.assertNotIn(fragment, encoded)
        api.kernel.CreateFileW.assert_called_once_with(PATH, 0, 3, None, 3, 0, None)
        api.kernel.CloseHandle.assert_called_once_with(17)
        api.hid.HidD_FreePreparsedData.assert_called_once()
        self.assertEqual(api.hid.HidD_FreePreparsedData.call_args.args[0].value, 23)

    def test_partial_and_array_caps_leave_unproven_lengths_explicit(self):
        report, = inventory.report_lengths("input", 8, [value(1, 8, 2)], [], complete=False)
        self.assertEqual((report["reportByteLength"], report["minimumReportByteLength"], report["lengthBasis"]),
                         (None, 3, "incomplete_caps"))
        report, = inventory.report_lengths("feature", 65, [], [button(0, first=0, last=255)])
        self.assertEqual((report["reportId"], report["reportByteLength"], report["minimumReportByteLength"]),
                         ("00", 65, None))
        self.assertEqual(report["lengthBasis"], "single_id_caps_maximum")
        report, = inventory.report_lengths("output", 3, [value(1, 8, 8)], [])
        self.assertEqual((report["reportByteLength"], report["minimumReportByteLength"], report["lengthBasis"]),
                         (None, None, "inconsistent_caps"))

    def test_output_stays_outside_application_data(self):
        with tempfile.TemporaryDirectory(prefix="inventory-output-") as temp:
            directory = Path(temp)
            app_data = directory / "MyFinderDeviceBattery"
            with self.assertRaisesRegex(ValueError, "outside"):
                inventory.output_target(app_data / "infi75.txt", app_data)
            output = inventory.output_target(directory / "infi75.txt", app_data)
            sample = {"schema": 1, "interfaces": []}
            inventory.save_inventory(output, sample)
            self.assertEqual(json.loads(output.read_text(encoding="utf-8")), sample)
            self.assertFalse(app_data.exists())

    def test_compact_inventory_prioritizes_unadapted_and_vendor_pages_within_budget(self):
        sample = {
            "schema": 1,
            "filter": {"vid": None, "pid": None},
            "interfaces": [
                {
                    "vid": "046D", "pid": "C539", "mi": "00", "col": "01",
                    "version": "0100", "usagePage": "0001", "usage": "0002",
                    "product": "Standard Mouse", "manufacturer": "Logitech",
                    "InputReportByteLength": 8, "OutputReportByteLength": 0, "FeatureReportByteLength": 0,
                    "reports": [{"type": "input", "reportId": "00", "reportByteLength": 8, "minimumReportByteLength": 5, "lengthBasis": "single_id_caps_maximum"}],
                    "errors": [],
                },
                {
                    "vid": "1234", "pid": "5678", "mi": "01", "col": "02",
                    "version": "0200", "usagePage": "FF00", "usage": "0001",
                    "product": "Other Vendor Device", "manufacturer": "Other",
                    "InputReportByteLength": 64, "OutputReportByteLength": 64, "FeatureReportByteLength": 0,
                    "reports": [], "errors": [],
                },
                {
                    "vid": "3554", "pid": "FA09", "mi": "01", "col": "05",
                    "version": "0110", "usagePage": "FF02", "usage": "0002",
                    "product": r"INFI75 SN: SECRET-123 C:\Users\alice\file.txt", "manufacturer": "Vendor",
                    "InputReportByteLength": 17, "OutputReportByteLength": 17, "FeatureReportByteLength": 17,
                    "reports": [{"type": "feature", "reportId": "08", "reportByteLength": 17, "minimumReportByteLength": 17, "lengthBasis": "caps_maximum"}],
                    "errors": [],
                },
            ],
        }
        env, full_compact = inventory.build_compact_inventory(
            sample, max_chars=4000, priority_vid_pids="3554:fa09,invalid"
        )
        self.assertEqual((env["total"], env["included"], env["omitted"]), (3, 3, 0))
        self.assertEqual(env["interfaces"][0]["vid"], "3554")
        self.assertEqual(env["interfaces"][1]["vid"], "1234")
        self.assertEqual(env["interfaces"][2]["vid"], "046D")
        self.assertNotIn("SECRET-123", full_compact)
        self.assertNotIn(r"C:\Users\alice", full_compact)
        self.assertLessEqual(len(full_compact), 4000)

        # Tight budget keeps the prioritized unadapted FF02 interface and reports exact omission count
        tight_env, tight_text = inventory.build_compact_inventory(
            sample, max_chars=360, priority_vid_pids=["3554:FA09"]
        )
        self.assertLessEqual(len(tight_text), 360)
        parsed = json.loads(tight_text)
        self.assertEqual(parsed["total"], 3)
        self.assertEqual(parsed["included"], 1)
        self.assertEqual(parsed["omitted"], 2)
        self.assertEqual(parsed["interfaces"][0]["vid"], "3554")
        self.assertEqual(parsed["interfaces"][0]["up"], "FF02")

    def test_clean_field_strips_unpaired_utf16_surrogates_for_utf8_save(self):
        dirty = "Keyboard \ud83d\u0007 Pro"
        cleaned = inventory.clean_field(dirty)
        self.assertEqual(cleaned, "Keyboard    Pro")
        with tempfile.TemporaryDirectory(prefix="inventory-surrogate-") as temp:
            target = Path(temp) / "out.txt"
            inventory.save_inventory(target, {"schema": 1, "interfaces": [{"product": cleaned}]})
            loaded = json.loads(target.read_text(encoding="utf-8"))
            self.assertEqual(loaded["interfaces"][0]["product"], "Keyboard    Pro")

    def test_paths_skips_single_broken_interface_and_keeps_valid_ones(self):
        api = inventory.WindowsInventory.__new__(inventory.WindowsInventory)
        expected_path_bytes = (len(PATH) + 1) * c.sizeof(c.c_wchar)
        header_bytes = c.sizeof(inventory.DWORD)
        calls = {"index": 0}

        def enum(_list, _info, _guid, index, _iface):
            calls["index"] = index
            return index in (0, 1)

        def detail(_list, _iface, buffer, size, required, _info):
            if calls["index"] == 0:
                if buffer is None:
                    required._obj.value = 0
                return False
            if buffer is None:
                required._obj.value = header_bytes + expected_path_bytes
                return False
            c.memmove(c.addressof(buffer) + header_bytes, c.create_unicode_buffer(PATH), expected_path_bytes)
            return True

        api.setup = SimpleNamespace(
            SetupDiGetClassDevsW=Mock(return_value=11),
            SetupDiEnumDeviceInterfaces=enum,
            SetupDiGetDeviceInterfaceDetailW=detail,
            SetupDiDestroyDeviceInfoList=Mock(),
        )
        with patch.object(c, "get_last_error", return_value=259, create=True):
            self.assertEqual(list(api.paths()), [PATH])

    def test_describe_marks_product_timeout_without_hanging(self):
        api = inventory.WindowsInventory.__new__(inventory.WindowsInventory)
        api.kernel = SimpleNamespace(CreateFileW=Mock(return_value=19), CloseHandle=Mock())

        def attrs(_handle, ptr):
            ptr._obj.vid, ptr._obj.pid, ptr._obj.version = 0x1234, 0xABCD, 0x0001
            return True

        api.hid = SimpleNamespace(
            HidD_GetAttributes=attrs,
            HidD_GetProductString=Mock(),
            HidD_GetManufacturerString=Mock(),
            HidD_GetPreparsedData=Mock(return_value=False),
        )
        with patch.object(inventory.WindowsInventory, "_read_hid_string", return_value=(None, True)):
            row = api.describe(PATH, inventory.path_fields(PATH))
        self.assertIn("product_timeout", row["errors"])
        api.kernel.CloseHandle.assert_not_called()

    def test_resolve_data_directory_handles_missing_localappdata(self):
        with patch.dict("os.environ", {}, clear=True):
            resolved = inventory.resolve_data_directory()
            if resolved is not None:
                self.assertEqual(resolved.name, "MyFinderDeviceBattery")
        # Path.home() reads USERPROFILE on Windows and HOME on POSIX; set both so the
        # home-directory fallback is exercised on every platform.
        with patch.dict("os.environ", {"USERPROFILE": "/tmp/user-home", "HOME": "/tmp/user-home"}, clear=True):
            resolved_home = inventory.resolve_data_directory()
            self.assertEqual(resolved_home, Path("/tmp/user-home") / "AppData" / "Local" / "MyFinderDeviceBattery")
        with patch.dict("os.environ", {"LOCALAPPDATA": "/tmp/local", "MYFINDER_DATA_DIR": "/tmp/custom-myfinder"}, clear=True):
            dirs = inventory.resolve_data_directories()
            self.assertEqual(len(dirs), 2)
            self.assertEqual(dirs[0], Path("/tmp/local") / "MyFinderDeviceBattery")
            self.assertEqual(dirs[1], Path("/tmp/custom-myfinder"))
        # Whitespace-only locations are treated as absent instead of creating stray dirs.
        with patch.dict("os.environ", {"LOCALAPPDATA": "   ", "USERPROFILE": "/tmp/user-home", "HOME": "/tmp/user-home",
                                       "MYFINDER_DATA_DIR": "  "}, clear=True):
            dirs = inventory.resolve_data_directories()
            self.assertEqual(dirs, [Path("/tmp/user-home") / "AppData" / "Local" / "MyFinderDeviceBattery"])

    def test_clean_field_strips_bidi_and_separators_before_redaction(self):
        # Bidi format chars embedded inside path/serial tokens must not evade redaction
        self.assertEqual(inventory.clean_field("Mouse \u202eC:\\Users\\alice\\file.txt\u2028ok"), "Mouse [path]")
        self.assertEqual(inventory.clean_field("Dev ser\u200eial: ABC123\u2066"), "Dev [private]")
        self.assertEqual(inventory.clean_field(None), "")

    def test_path_fields_matches_bluetooth_vid_pid_and_paths_caps_buffer_size(self):
        bt_path = r"\\?\hid#{00001812-0000-1000-8000-00805f9b34fb}_dev_vid&02046d_pid&b034&col02#8&123#{4d1e55b2}"
        self.assertEqual(
            inventory.path_fields(bt_path),
            {"vid": "046D", "pid": "B034", "mi": None, "col": "02"},
        )

        # Oversized detail buffer (> MAX_INTERFACE_DETAIL_BYTES) must be skipped without allocation
        api = inventory.WindowsInventory.__new__(inventory.WindowsInventory)
        calls = {"index": 0}

        def enum(_list, _dev, _guid, index, _iface):
            calls["index"] = index
            return index == 0

        def detail(_list, _iface, buffer, size, required, _info):
            if buffer is None:
                required._obj.value = inventory.MAX_INTERFACE_DETAIL_BYTES + 1024
                return False
            self.fail("oversized detail buffer must never be allocated")

        api.setup = SimpleNamespace(
            SetupDiGetClassDevsW=Mock(return_value=11),
            SetupDiEnumDeviceInterfaces=enum,
            SetupDiGetDeviceInterfaceDetailW=detail,
            SetupDiDestroyDeviceInfoList=Mock(),
        )
        with patch.object(c, "get_last_error", return_value=259, create=True):
            self.assertEqual(list(api.paths()), [])

    def test_read_hid_string_atomic_handoff_and_save_rejects_reparse_links(self):
        import threading

        gate = threading.Event()
        closed = []

        def slow_reader(handle, buf, size):
            gate.wait(timeout=2.0)
            buf.value = "late"
            return True

        text, timed_out = inventory.WindowsInventory._read_hid_string(
            slow_reader, 99, close_handle=closed.append, timeout_s=0.02
        )
        self.assertTrue(timed_out)
        self.assertIsNone(text)
        gate.set()
        # Give daemon worker a moment to observe abandoned=True and close handle
        deadline = inventory.time.monotonic() + 1.0
        while not closed and inventory.time.monotonic() < deadline:
            inventory.time.sleep(0.01)
        self.assertEqual(closed, [99])

        with tempfile.TemporaryDirectory() as tmp:
            out = Path(tmp) / "inv.json"
            with patch.object(inventory, "_is_link_or_reparse", side_effect=lambda p: p == out):
                with self.assertRaises(ValueError):
                    inventory.save_inventory(out, {"interfaces": []})
                with self.assertRaises(ValueError):
                    inventory.output_target(out, [])

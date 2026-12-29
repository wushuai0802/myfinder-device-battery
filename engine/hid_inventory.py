"""Export Windows HID interface metadata using zero-access handles."""

from __future__ import annotations

import argparse
import ctypes as c
from itertools import count
import json
import os
from pathlib import Path
import re
import stat
import sys
import tempfile
import threading
import time
import unicodedata


WORD = c.c_uint16
BYTE = c.c_uint8
DWORD = c.c_uint32
HANDLE = c.c_void_p
INVALID_HANDLE = HANDLE(-1).value
HIDP_SUCCESS = 0x00110000
REPORT_TYPES = ("Input", "Output", "Feature")
MAX_INTERFACE_DETAIL_BYTES = 65536


class Guid(c.Structure):
    _fields_ = [("a", DWORD), ("b", WORD), ("c", WORD), ("d", BYTE * 8)]


HID_GUID = Guid(0x4D1E55B2, 0xF16F, 0x11CF,
                (BYTE * 8)(0x88, 0xCB, 0x00, 0x11, 0x11, 0x00, 0x00, 0x30))


class InterfaceData(c.Structure):
    _fields_ = [("size", DWORD), ("guid", Guid), ("flags", DWORD), ("reserved", HANDLE)]


class Attributes(c.Structure):
    _fields_ = [("size", DWORD), ("vid", WORD), ("pid", WORD), ("version", WORD)]


class Caps(c.Structure):
    _fields_ = (
        [(name, WORD) for name in ("usage", "page", "input", "output", "feature")]
        + [("reserved", WORD * 17), ("link_nodes", WORD)]
        + [(kind + "_" + field, WORD) for kind in ("input", "output", "feature")
           for field in ("buttons", "values", "indices")]
    )


COMMON_CAP_FIELDS = [
    ("page", WORD), ("report_id", BYTE), ("is_alias", BYTE), ("bit_field", WORD),
    ("link", WORD), ("link_usage", WORD), ("link_page", WORD), ("is_range", BYTE),
    ("string_range", BYTE), ("designator_range", BYTE), ("absolute", BYTE),
]


class ValueCaps(c.Structure):
    _fields_ = COMMON_CAP_FIELDS + [
        ("has_null", BYTE), ("reserved", BYTE), ("bit_size", WORD), ("report_count", WORD),
        ("reserved2", WORD * 5), ("units_exponent", DWORD), ("units", DWORD),
        ("logical_min", c.c_int32), ("logical_max", c.c_int32),
        ("physical_min", c.c_int32), ("physical_max", c.c_int32), ("bounds", WORD * 8),
    ]


class ButtonCaps(c.Structure):
    _fields_ = COMMON_CAP_FIELDS + [("reserved", DWORD * 10), ("bounds", WORD * 8)]


# Match the focus of FeedbackReport.CleanField, while also removing the
# enumerated instance segment if a descriptor string repeats it.
FIELD_REDACTIONS = (
    (r"""(?:[a-z]:[\\/]|\\\\|(?:hid|usb|bthenum|bthledevice)[\\#]|(?<!\w)/(?:[^\s/]+/))[^\r\n"']*""",
     "[path]"),
    (r"""(?:\b(?:serial(?:[_ -]?number)?|s/n|sn|physical[_ -]?id|process[_ -]?id|pid|instance[_ -]?(?:id|time)|endpoint[_ -]?(?:id|name))\b|序列号|进程号)\s*[:=#：]?\s*(?:"[^"]*"|'[^']*'|[^\s]+)""",
     "[private]"),
    (r"\bdevice-[a-f0-9]{24}\b|\b[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\b|\b(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}\b|\b\d{4}-\d{2}-\d{2}T\S+",
     "[device]"),
)

# Descriptor strings arrive for every interface on each inventory pass; compile
# the redaction rules once instead of looking them up through re's pattern cache.
_FIELD_REDACTIONS = tuple(
    (re.compile(pattern, re.IGNORECASE), replacement)
    for pattern, replacement in FIELD_REDACTIONS
)

# Standard USB `vid_XXXX`, Bluetooth HID `vid&02XXXX` / `vid&XXXX`, plus mi/col.
_PATH_FIELD_PATTERNS = (
    ("vid", 4, re.compile(r"(?:^|[&_])vid[_&]([0-9a-f]{4,8})(?:[&_]|$)", re.IGNORECASE)),
    ("pid", 4, re.compile(r"(?:^|[&_])pid[_&]([0-9a-f]{4})(?:[&_]|$)", re.IGNORECASE)),
    ("mi", 2, re.compile(r"(?:^|[&_])mi_([0-9a-f]{2})(?:[&_]|$)", re.IGNORECASE)),
    ("col", 2, re.compile(r"(?:^|[&_])col_?([0-9a-f]{2})(?:[&_]|$)", re.IGNORECASE)),
)


def clean_field(value, instance=""):
    if not isinstance(value, str):
        value = "" if value is None else str(value)
    # Strip invisible format/Bidi controls first so they cannot split paths or serial tokens.
    category = unicodedata.category
    value = "".join(ch for ch in value if category(ch) != "Cf")
    for pattern, replacement in _FIELD_REDACTIONS:
        value = pattern.sub(replacement, value)
    if instance:
        value = re.sub(re.escape(instance), "[private]", value, flags=re.IGNORECASE)
    out = []
    for ch in value[:80]:
        kind = category(ch)
        if kind == "Cf":
            continue
        out.append(" " if kind in ("Cc", "Cs", "Zl", "Zp") else ch)
    return "".join(out).strip()


def path_fields(path):
    parts = path.split("#")
    hardware = parts[1] if len(parts) > 1 else ""
    fields = {}
    for label, width, pattern in _PATH_FIELD_PATTERNS:
        match = pattern.search(hardware)
        fields[label] = match[1][-width:].upper() if match else None
    return fields


def report_lengths(kind, maximum, values, buttons, complete=True):
    """Summarize the data bits exposed by the Windows capabilities."""
    bits_by_id = {}
    for field in values:
        bits = bits_by_id.setdefault(field.report_id, 0)
        if not field.is_alias:
            bits_by_id[field.report_id] = bits + field.bit_size * field.report_count
    for field in buttons:
        bits = bits_by_id.setdefault(field.report_id, 0)
        # Variable buttons contribute one bit per data index. Array caps give
        # possible selectors without their element width or number of slots.
        if not field.is_alias and field.bit_field & 2:
            indices = field.bounds[7] - field.bounds[6] + 1 if field.is_range else 1
            bits_by_id[field.report_id] = bits + max(0, indices)

    reports = []
    for report_id, data_bits in sorted(bits_by_id.items()):
        minimum = (data_bits + 7) // 8 + 1 if data_bits else None
        length = None
        basis = "data_bits_only"
        if minimum is not None and minimum > maximum:
            minimum = None
            basis = "inconsistent_caps"
        elif complete and maximum and (minimum == maximum or len(bits_by_id) == 1):
            length = maximum
            basis = "caps_maximum" if minimum == maximum else "single_id_caps_maximum"
        elif not complete:
            basis = "incomplete_caps"
        reports.append({
            "type": kind, "reportId": f"{report_id:02X}",
            "reportByteLength": length, "minimumReportByteLength": minimum,
            "lengthBasis": basis,
        })
    return reports


class WindowsInventory:
    def __init__(self):
        self.setup = c.WinDLL("setupapi", winmode=0x00000800, use_last_error=True)
        self.kernel = c.WinDLL("kernel32", winmode=0x00000800, use_last_error=True)
        self.hid = c.WinDLL("hid", winmode=0x00000800, use_last_error=True)

        def bind(library, name, returns, *args):
            function = getattr(library, name)
            function.restype = returns
            function.argtypes = args

        bind(self.setup, "SetupDiGetClassDevsW", HANDLE, c.POINTER(Guid), c.c_wchar_p,
             HANDLE, DWORD)
        bind(self.setup, "SetupDiEnumDeviceInterfaces", c.c_int, HANDLE, HANDLE,
             c.POINTER(Guid), DWORD, c.POINTER(InterfaceData))
        bind(self.setup, "SetupDiGetDeviceInterfaceDetailW", c.c_int, HANDLE,
             c.POINTER(InterfaceData), HANDLE, DWORD, c.POINTER(DWORD), HANDLE)
        bind(self.setup, "SetupDiDestroyDeviceInfoList", c.c_int, HANDLE)
        bind(self.kernel, "CreateFileW", HANDLE, c.c_wchar_p, DWORD, DWORD, HANDLE,
             DWORD, DWORD, HANDLE)
        bind(self.kernel, "CloseHandle", c.c_int, HANDLE)
        bind(self.hid, "HidD_GetAttributes", BYTE, HANDLE, c.POINTER(Attributes))
        bind(self.hid, "HidD_GetProductString", BYTE, HANDLE, HANDLE, DWORD)
        bind(self.hid, "HidD_GetManufacturerString", BYTE, HANDLE, HANDLE, DWORD)
        bind(self.hid, "HidD_GetPreparsedData", BYTE, HANDLE, c.POINTER(HANDLE))
        bind(self.hid, "HidD_FreePreparsedData", BYTE, HANDLE)
        bind(self.hid, "HidP_GetCaps", c.c_int32, HANDLE, c.POINTER(Caps))
        bind(self.hid, "HidP_GetValueCaps", c.c_int32, c.c_int, c.POINTER(ValueCaps),
             c.POINTER(WORD), HANDLE)
        bind(self.hid, "HidP_GetButtonCaps", c.c_int32, c.c_int, c.POINTER(ButtonCaps),
             c.POINTER(WORD), HANDLE)

    def paths(self):
        flags = 0x02 | 0x10  # Present devices, device-interface mode.
        devices = self.setup.SetupDiGetClassDevsW(c.byref(HID_GUID), None, None, flags)
        if devices in (None, INVALID_HANDLE):
            raise c.WinError(c.get_last_error())
        try:
            for index in count():
                info = InterfaceData(size=c.sizeof(InterfaceData))
                if not self.setup.SetupDiEnumDeviceInterfaces(
                    devices, None, c.byref(HID_GUID), index, c.byref(info)
                ):
                    error = c.get_last_error()
                    if error == 259:  # ERROR_NO_MORE_ITEMS
                        break
                    raise c.WinError(error)
                size = DWORD()
                detail = self.setup.SetupDiGetDeviceInterfaceDetailW
                detail(devices, c.byref(info), None, 0, c.byref(size), None)
                min_size = 8 if c.sizeof(HANDLE) == 8 else 6
                if size.value < min_size or size.value > MAX_INTERFACE_DETAIL_BYTES:
                    continue
                buffer = c.create_string_buffer(size.value)
                c.cast(buffer, c.POINTER(DWORD))[0] = min_size
                if not detail(devices, c.byref(info), buffer, size.value, None, None):
                    continue
                path = c.wstring_at(c.addressof(buffer) + c.sizeof(DWORD))
                if path:
                    yield path
        finally:
            self.setup.SetupDiDestroyDeviceInfoList(devices)

    @staticmethod
    def _read_caps(function, value_type, report_type, expected, data):
        if not expected:
            return []
        values = (value_type * expected)()
        actual = WORD(expected)
        status = function(report_type, values, c.byref(actual), data)
        if status != HIDP_SUCCESS or actual.value != expected:
            return None
        return list(values)

    @staticmethod
    def _read_hid_string(reader, handle, close_handle=None, timeout_s=1.5):
        value = c.create_unicode_buffer(128)
        lock = threading.Lock()
        state = {"ok": False, "done": False, "abandoned": False}

        def _worker():
            ok = False
            try:
                ok = bool(reader(handle, value, c.sizeof(value)))
            except (OSError, ValueError):
                ok = False
            finally:
                with lock:
                    state["ok"] = ok
                    state["done"] = True
                    should_close = state["abandoned"]
                if should_close and close_handle is not None:
                    try:
                        close_handle(handle)
                    except OSError:
                        pass

        thread = threading.Thread(target=_worker, daemon=True)
        thread.start()
        thread.join(timeout_s)
        with lock:
            if not state["done"]:
                state["abandoned"] = True
                return None, True
            return (value.value if state["ok"] else None), False

    def describe(self, path, fields):
        row = {
            **fields, "product": None, "manufacturer": None, "version": None,
            "usagePage": None, "usage": None, "reports": [], "errors": [],
            **{kind + "ReportByteLength": None for kind in REPORT_TYPES},
        }
        errors = row["errors"]
        # Desired access 0, shared read/write, open existing.
        handle = self.kernel.CreateFileW(path, 0, 3, None, 3, 0, None)
        if handle in (None, INVALID_HANDLE):
            errors.append("open_failed")
            return row
        stalled = False
        try:
            attrs = Attributes(size=c.sizeof(Attributes))
            if self.hid.HidD_GetAttributes(handle, c.byref(attrs)):
                row["version"] = f"{attrs.version:04X}"
                if ((fields["vid"] and fields["vid"] != f"{attrs.vid:04X}")
                        or (fields["pid"] and fields["pid"] != f"{attrs.pid:04X}")):
                    errors.append("path_attributes_mismatch")
            else:
                errors.append("attributes_unavailable")

            parts = path.split("#")
            instance = parts[2] if len(parts) > 3 else ""
            for key, reader in (("product", self.hid.HidD_GetProductString),
                                ("manufacturer", self.hid.HidD_GetManufacturerString)):
                text, timed_out = self._read_hid_string(reader, handle, self.kernel.CloseHandle)
                if timed_out:
                    stalled = True
                    errors.append(key + "_timeout")
                    break
                if text:
                    row[key] = clean_field(text, instance) or None

            if stalled:
                return row

            data = HANDLE()
            if not self.hid.HidD_GetPreparsedData(handle, c.byref(data)):
                errors.append("preparsed_data_unavailable")
                return row
            try:
                caps = Caps()
                if self.hid.HidP_GetCaps(data, c.byref(caps)) != HIDP_SUCCESS:
                    errors.append("caps_unavailable")
                    return row
                row["usagePage"], row["usage"] = f"{caps.page:04X}", f"{caps.usage:04X}"
                for report_type, name in enumerate(REPORT_TYPES):
                    kind = name.lower()
                    maximum = getattr(caps, kind)
                    row[name + "ReportByteLength"] = maximum
                    values = self._read_caps(self.hid.HidP_GetValueCaps, ValueCaps,
                                             report_type, getattr(caps, kind + "_values"), data)
                    buttons = self._read_caps(self.hid.HidP_GetButtonCaps, ButtonCaps,
                                              report_type, getattr(caps, kind + "_buttons"), data)
                    complete = values is not None and buttons is not None
                    if not complete:
                        errors.append(kind + "_report_caps_unavailable")
                    row["reports"].extend(report_lengths(kind, maximum, values or [],
                                                         buttons or [], complete))
            finally:
                self.hid.HidD_FreePreparsedData(data)
        finally:
            if not stalled:
                self.kernel.CloseHandle(handle)
        return row


def collect_inventory(api, vid=None, pid=None):
    interfaces = []
    for path in api.paths():
        fields = path_fields(path)
        if (vid is None or fields["vid"] == vid) and (pid is None or fields["pid"] == pid):
            interfaces.append(api.describe(path, fields))
    return {"schema": 1, "filter": {"vid": vid, "pid": pid}, "interfaces": interfaces}


def parse_priority_vid_pids(raw):
    result = set()
    if not raw:
        return result
    tokens = raw.split(",") if isinstance(raw, str) else raw
    for token in tokens:
        text = str(token or "").strip().upper()
        if re.fullmatch(r"[0-9A-F]{4}:[0-9A-F]{4}", text):
            result.add(text)
    return result


def _is_vendor_page(page_hex):
    if not page_hex:
        return False
    try:
        return int(str(page_hex), 16) >= 0xFF00
    except ValueError:
        return False


def _interface_priority_key(row, priority_set):
    vid = (row.get("vid") or "").upper()
    pid = (row.get("pid") or "").upper()
    page = (row.get("usagePage") or "").upper()
    in_priority = f"{vid}:{pid}" in priority_set if (vid and pid) else False
    is_vendor = _is_vendor_page(page)
    is_standard = page in ("0001", "0007", "000C", "")
    if in_priority and is_vendor:
        tier = 0
    elif in_priority:
        tier = 1
    elif is_vendor:
        tier = 2
    elif not is_standard:
        tier = 3
    else:
        tier = 4
    return (tier, vid, pid, row.get("mi") or "", row.get("col") or "", page, row.get("usage") or "")


def _compact_report_token(report):
    kind = (report.get("type") or "?")[0].lower()
    rid = report.get("reportId") or "00"
    rlen = report.get("reportByteLength")
    mlen = report.get("minimumReportByteLength")
    basis = report.get("lengthBasis") or ""
    r_str = "-" if rlen is None else str(rlen)
    m_str = "-" if mlen is None else str(mlen)
    return f"{kind}:{rid}={r_str}/{m_str}" + (f"({basis})" if basis else "")


def _compact_interface(row):
    item = {}
    for src, dst in (
        ("vid", "vid"),
        ("pid", "pid"),
        ("mi", "mi"),
        ("col", "col"),
        ("version", "ver"),
        ("usagePage", "up"),
        ("usage", "u"),
    ):
        val = row.get(src)
        if val:
            item[dst] = str(val).upper()
    for src, dst in (("product", "prod"), ("manufacturer", "mfr")):
        val = row.get(src)
        if val:
            cleaned = clean_field(str(val))
            if cleaned:
                item[dst] = cleaned
    lengths = [row.get(kind + "ReportByteLength") for kind in REPORT_TYPES]
    if any(v is not None for v in lengths):
        item["len"] = [0 if v is None else int(v) for v in lengths]
    reports = row.get("reports") or []
    if reports:
        item["rep"] = [_compact_report_token(r) for r in reports]
    errors = row.get("errors") or []
    if errors:
        item["err"] = [str(e) for e in errors]
    return item


def build_compact_inventory(inventory, *, max_chars=14000, priority_vid_pids=None):
    """Build deterministic prioritized compact JSON strictly within max_chars."""
    budget = max(0, int(max_chars))
    priority_set = parse_priority_vid_pids(priority_vid_pids)
    raw_interfaces = list((inventory or {}).get("interfaces") or [])
    total = len(raw_interfaces)
    ordered = sorted(raw_interfaces, key=lambda r: _interface_priority_key(r, priority_set))

    def dump(items):
        envelope = {
            "schema": 1,
            "compact": True,
            "total": total,
            "included": len(items),
            "omitted": total - len(items),
            "interfaces": items,
        }
        return envelope, json.dumps(envelope, ensure_ascii=False, separators=(",", ":"))

    empty_env, empty_text = dump([])
    if budget < len(empty_text):
        return empty_env, ""

    included = []
    best_env, best_text = empty_env, empty_text
    for row in ordered:
        candidate = _compact_interface(row)
        included.append(candidate)
        env, text = dump(included)
        if len(text) <= budget:
            best_env, best_text = env, text
        else:
            included.pop()
            # Keep scanning later smaller entries? Stop to preserve deterministic priority prefix.
            break
    return best_env, best_text


def hex_word(value):
    if not re.fullmatch(r"(?:0x)?[0-9a-f]{1,4}", value, re.IGNORECASE):
        raise argparse.ArgumentTypeError("expected a hexadecimal VID or PID")
    return f"{int(value, 16):04X}"


def _is_link_or_reparse(path: Path) -> bool:
    if path.is_symlink():
        return True
    is_junction = getattr(path, "is_junction", None)
    if is_junction is not None and is_junction():
        return True
    try:
        st = os.lstat(path)
    except OSError:
        return False
    if stat.S_ISLNK(st.st_mode):
        return True
    reparse_flag = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x0400)
    return bool(getattr(st, "st_file_attributes", 0) & reparse_flag)


def _reject_links(path: Path) -> None:
    candidate = Path(path)
    for current in (candidate, *candidate.parents):
        if _is_link_or_reparse(current):
            raise ValueError(f"Refusing symlink/reparse output path: {current}")


def output_target(path, data_directory):
    _reject_links(Path(path))
    target = path.resolve()
    _reject_links(target)
    directories = data_directory if isinstance(data_directory, (list, tuple, set)) else [data_directory]
    for directory in directories:
        if directory and target.is_relative_to(Path(directory).resolve()):
            raise ValueError("Choose an output file outside the MyFinder application data directory.")
    return target


def resolve_data_directories():
    dirs = []
    local = os.environ.get("LOCALAPPDATA")
    if local and local.strip():
        dirs.append(Path(local.strip()) / "MyFinderDeviceBattery")
    else:
        try:
            home = Path.home()
        except RuntimeError:
            home = None
        if home is not None:
            dirs.append(home / "AppData" / "Local" / "MyFinderDeviceBattery")
    explicit = os.environ.get("MYFINDER_DATA_DIR")
    if explicit and explicit.strip():
        dirs.append(Path(explicit.strip()))
    return dirs


def resolve_data_directory():
    dirs = resolve_data_directories()
    return dirs[0] if dirs else None


def save_inventory(target, inventory):
    # Use a separate file so overwriting a destination never changes a sibling
    # hard link and an interrupted scan leaves the previous export intact.
    target = Path(target)
    _reject_links(target)
    payload = json.dumps(inventory, indent=2, ensure_ascii=False) + "\n"
    with tempfile.TemporaryDirectory(
        prefix=".hid-inventory-", dir=target.parent, ignore_cleanup_errors=True
    ) as directory:
        pending = Path(directory) / "inventory.txt"
        pending.write_text(payload, encoding="utf-8", errors="replace", newline="\n")
        for attempt in range(4):
            try:
                _reject_links(target)
                os.replace(pending, target)
                return
            except PermissionError:
                if attempt >= 3:
                    raise
                time.sleep(0.12)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--vid", type=hex_word)
    parser.add_argument("--pid", type=hex_word)
    dest = parser.add_mutually_exclusive_group(required=True)
    dest.add_argument("--out", type=Path)
    dest.add_argument("--stdout", action="store_true")
    parser.add_argument("--compact", action="store_true")
    parser.add_argument("--max-chars", type=int, default=14000)
    parser.add_argument("--priority", type=str, default=None)
    args = parser.parse_args()
    if os.name != "nt":
        parser.error("Windows SetupAPI is required.")
    try:
        if args.stdout:
            inventory = collect_inventory(WindowsInventory(), args.vid, args.pid)
            if args.compact:
                _, text = build_compact_inventory(
                    inventory,
                    max_chars=max(256, args.max_chars),
                    priority_vid_pids=args.priority,
                )
            else:
                text = json.dumps(inventory, indent=2, ensure_ascii=False)
            if hasattr(sys.stdout, "reconfigure"):
                sys.stdout.reconfigure(encoding="utf-8", errors="replace")
            print(text, flush=True)
            return
        target = output_target(args.out, resolve_data_directories())
        inventory = collect_inventory(WindowsInventory(), args.vid, args.pid)
        save_inventory(target, inventory)
    except (OSError, ValueError) as error:
        parser.error(str(error))
    print(f"Exported {len(inventory['interfaces'])} HID interfaces.")


if __name__ == "__main__":
    main()

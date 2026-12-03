"""Grade-C MT560 / MT760 candidate: receive independently dispatched BB inputs only.

- 24AE:1872 (Rapoo MT560): accepts the unique BB-proven FF00:000E or FF00:0002
  collection (#1371 hardware diagnostics show FF00:000E exposing BA/32 while
  FF00:0002 carries the 7-byte BB input report on newer firmware).
- 24AE:1870 (Rapoo MT760): strictly FF00:0002 only (#1463 live passive capture:
  BB B0 01 40 06 01 58 -> 88%, corroborated with RapooOfficeDev 1.2.1; zero writes).
"""
import re

from battery_hid import report_proof_summary
from providers.rapoo import RapooProvider, _sizes_summary

VID = 0x24AE
PIDS = {
    0x1870: "Rapoo MT760",
    0x1872: "Rapoo MT560",
}
COLLECTION = (0xFF00, 0x000E)
PASSIVE_COLLECTION_0002 = (0xFF00, 0x0002)
PID_COLLECTIONS = {
    0x1870: (PASSIVE_COLLECTION_0002,),
    0x1872: (COLLECTION, PASSIVE_COLLECTION_0002),
}
INPUT_ID = 0xBB


def parse_battery(raw):
    """Offsets include the report ID; charging is not established."""
    if (len(raw) < 7 or raw[0] != INPUT_ID or raw[1] != 0xB0
            or raw[5] != 1 or type(raw[6]) is not int
            or not 0 <= raw[6] <= 100):
        return None
    return raw[6], False, False


def _identity_consistent(value, prefix, pid):
    """Accept the Windows topology builder's exact receiver identity."""
    if isinstance(value, bytes):
        try:
            value = value.decode("ascii")
        except UnicodeDecodeError:
            return False
    if not isinstance(value, str) or not value:
        return False
    value = value.lower()
    if not value.startswith(prefix) or len(value) <= len(prefix):
        return False
    pid_hex = f"{pid:04x}"
    for key, expected in (("vid", "24ae"), ("pid", pid_hex)):
        values = re.findall(key + r"_([0-9a-f]{4})(?![0-9a-z])", value)
        if (len(values) != value.count(key + "_")
                or any(item != expected for item in values)):
            return False
    return True


def _has_valid_input_sizes(info):
    maximum = info.get("input_report_length")
    sizes = info.get("input_report_sizes")
    return (
        type(maximum) is int
        and 2 <= maximum <= 4096
        and isinstance(sizes, dict)
        and bool(sizes)
        and all(type(n) is int and 2 <= n <= maximum for n in sizes.values())
        and max(sizes.values()) == maximum
    )


class RapooMT560Provider(RapooProvider):
    name = "rapoo_mt560"
    product_ids = PIDS
    collection = COLLECTION
    input_id = INPUT_ID
    minimum_input_length = 7
    parse_input = staticmethod(parse_battery)
    parse_dpi_value = None

    def _allowed_collection(self, info):
        pid = info.get("product_id")
        return (
            info.get("vendor_id") == VID
            and pid in PID_COLLECTIONS
            and (info.get("usage_page"), info.get("usage")) in PID_COLLECTIONS[pid]
        )

    def _inventory_safe(self, inventory):
        # An unparented duplicate cannot safely be assigned to another receiver.
        # Keep the inventory for the inherited history/removal bookkeeping.
        paths = set()
        for info in inventory:
            if not self._allowed_collection(info):
                continue
            pid = info.get("product_id")
            pid_hex = f"{pid:04x}"
            physical = info.get("physical_id")
            path = info.get("path")
            if (not isinstance(physical, str) or not physical
                    or physical.startswith("collection:")
                    or not _identity_consistent(physical, f"pnp:usb\\vid_24ae&pid_{pid_hex}\\", pid)
                    or not (_identity_consistent(path, f"\\\\?\\hid#vid_24ae&pid_{pid_hex}&", pid)
                            or _identity_consistent(path, f"\\\\?\\hid#vid_24ae&pid_{pid_hex}#", pid))):
                self._diag.append("MT560/MT760 USB parent or path unproven; not opened")
                return False
            if path in paths:
                self._diag.append("ambiguous MT560/MT760 collection path; not opened")
                return False
            paths.add(path)
        return True

    def _pick(self, infos):
        candidates = [d for d in infos if self._allowed_collection(d)]
        if not candidates:
            self._diag.append("missing MT560/MT760 passive collection; not opened")
            return None
        key = str(self.input_id)
        for info in candidates:
            if not _has_valid_input_sizes(info):
                sizes = info.get("input_report_sizes")
                self._diag.append(
                    f"report {self.input_id:02X} unproven; sizes={_sizes_summary(sizes)}"
                    + report_proof_summary(info, "input", include_declared=True) + "; not opened"
                )
                return None
        bb_candidates = [
            d for d in candidates
            if type(d["input_report_sizes"].get(key)) is int
            and self.minimum_input_length <= d["input_report_sizes"][key] <= d["input_report_length"]
        ]
        if not bb_candidates:
            info = candidates[0]
            sizes = info.get("input_report_sizes")
            self._diag.append(
                f"report {self.input_id:02X} unproven; sizes={_sizes_summary(sizes)}"
                + report_proof_summary(info, "input", include_declared=True) + "; not opened"
            )
            return None
        if len(bb_candidates) != 1 or not bb_candidates[0].get("path"):
            self._diag.append("ambiguous MT560/MT760 BB collection; not opened")
            return None
        return bb_candidates[0]

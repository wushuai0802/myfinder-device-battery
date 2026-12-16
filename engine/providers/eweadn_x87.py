"""Read one documented X87 device-info page and verify its model before use.

Supports:
- Original EWEADN X87 (0C45:FEFE "2.4G Dongle", MI_03 FF60:0061, 33B/65B):
  read-only Huafenda identity page `00 AA 10 18 ...` checking model 2:5.
- EWEADN X87 Pro variant (#1514, 0C45:FEFE "2.4G Dongle", MI_03 FF60:0061, 33B):
  when the 33B MI_03 collection gives no Huafenda identity reply (empty or
  all-zero identity bytes), sends one documented read-only Sonix 33B query
  `00 20 01 00...00 21` and validates `20 01 00 <1..100> ... <sum_u8>`
  (exact additive checksum over bytes 0..30).
"""
import math
import re
import time

from battery_hid import BatteryHidProvider

VID = 0x0C45
PIDS = {0xFEFE: "前行者 EWEADN X87"}
USB_PARENT = re.compile(r"pnp:usb\\vid_0c45&pid_fefe(?:&rev_[0-9a-f]{4})?\\[^\\\s]+", re.I | re.ASCII)
PRODUCT = "2.4G Dongle"
INFO_REQUEST = bytes.fromhex("00 AA 10 18 00 00 00 01 00")
SONIX_REQUEST = bytes([0x00, 0x20, 0x01] + [0] * 29 + [0x21])
SONIX_WINDOW_MS = 600
SONIX_MAX_READS = 8


def matches_collection(info):
    return (info.get("vendor_id") == VID and info.get("product_id") in PIDS
            and info.get("product_string") == PRODUCT and info.get("interface_number") == 3
            and (info.get("usage_page"), info.get("usage")) == (0xFF60, 0x0061))


def parse_sonix_reply(reply):
    """Parse 32-byte unnumbered Sonix 20 01 battery reply with dynamic sum_u8 check."""
    if (not isinstance(reply, (bytes, bytearray, list, tuple))
            or len(reply) != 32
            or any(type(b) is not int or not 0 <= b <= 255 for b in reply)):
        return None
    if tuple(reply[:3]) != (0x20, 0x01, 0x00):
        return None
    if reply[31] != (sum(reply[:31]) & 0xFF):
        return None
    level = reply[3]
    if not 1 <= level <= 100:
        return None
    return level


def _should_try_sonix_fallback(reply, size):
    """Allow Sonix 20 01 fallback only on 33B receivers with silent or all-zero X87 identity."""
    if size != 33:
        return False
    if not reply:
        return True
    return (len(reply) == 32
            and tuple(reply[:2]) == (0x55, 0x10)
            and tuple(reply[3:5]) == (0, 0)
            and tuple(reply[20:25]) == (0, 0, 0, 0, 0))


class EweadnX87Provider(BatteryHidProvider):
    name = "eweadn_x87"
    vid, pids = VID, PIDS
    kind = "keyboard"

    def _pick(self, infos):
        targets = [d for d in infos if matches_collection(d)]
        if len(targets) != 1 or not targets[0].get("path"):
            return None
        info = targets[0]
        physical = info.get("physical_id") or ""
        length = info.get("output_report_length")
        if (not isinstance(physical, str) or not USB_PARENT.fullmatch(physical)
                or length not in (33, 65)
                or info.get("input_report_length") != length
                or info.get("input_report_sizes") != {"0": length}
                or info.get("output_report_sizes") != {"0": length}):
            return None
        return info

    def _query(self, dev, info):
        size = info["output_report_length"]
        # The vendor-compatible ping reads the first 24 bytes in one exchange.
        # The same page contains the exact keyboard identity and the battery.
        written = dev.write(INFO_REQUEST.ljust(size, b"\0"))
        if type(written) is not int or written <= 0 or written < size:
            return None
        reply = dev.read(size - 1, 600)
        if (len(reply) == size - 1 and tuple(reply[:2]) == (0x55, 0x10)
                and tuple(reply[3:5]) == (0, 0)
                and tuple(reply[20:25]) == (2, 0, 5, 0, 2)):
            level = reply[25]
            return (level, False, "") if 1 <= level <= 100 else None
        if not _should_try_sonix_fallback(reply, size):
            return None
        # X87 Pro (#1514): one read-only Sonix 33B 20 01 query, exact dynamic checksum.
        written = dev.write(SONIX_REQUEST)
        if type(written) is not int or written <= 0 or written < 33:
            return None
        deadline = time.monotonic() + SONIX_WINDOW_MS / 1000.0
        for _ in range(SONIX_MAX_READS):
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                break
            frame = dev.read(32, max(1, min(SONIX_WINDOW_MS, math.ceil(remaining * 1000))))
            if not frame:
                break
            level = parse_sonix_reply(frame)
            if level is not None:
                return level, False, ""
        return None

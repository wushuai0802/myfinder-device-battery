"""Keychron wireless devices over their receiver (Ultra-Link 8K) or cable, without
Keychron's own software.

Protocol from csutcliff/keychron-battery-dkms, which implements it for these ids:

  * 3434:d048  Keychron M5, over the cable
  * 3434:d028  the Ultra-Link 8K receiver

OpenMouse mouse-protocol da38edb5 (src/keychron/index.ts) confirms the same status exchange
on hardware, as an *output* report on FFC1:0001, for:

  * 3434:d060  Keychron M6, over the cable
  * 3434:d029  the Link-KM Type C receiver (also sold with the Nape Pro, which uses FF60)

Keychron does not expose a standard HID battery report, so the level comes from the
vendor protocol:

  * the vendor collection on interface 4 - the interface number is the only handle
    that module uses to find it, and a probe logs what is actually present.
  * request: a 64-byte *feature* report `b3 06 00 ...` (report id 0xB3, command
    0x06 status).
  * reply: a 64-byte input report on the interrupt endpoint: `b4 06 ... <level> ...`,
    the battery in byte 20, accepted only when it is 100 or less.
  * up to three attempts, 100 ms apart, with a 500 ms wait for each reply.

The reply carries no charging flag, so none is reported.
"""
from __future__ import annotations

import time
from typing import List, Optional

import hid

import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider, hexdump, log

KEYCHRON_VID = 0x3434

USAGE_PAGE = 0xFFC1
USAGE = 0x0001
VENDOR_COLLECTION = (USAGE_PAGE, USAGE)
VENDOR_INTERFACE = 4            # the interface the Linux DKMS module binds to

REPORT_ID_CMD = 0xB3
REPORT_ID_RESP = 0xB4
REPORT_ID_STATUS = 0xB6
CMD_STATUS = 0x06
CMD_STATUS_B6 = 0xE2
BATTERY_OFFSET = 20
REPORT_SIZE = 64

ATTEMPTS = 3
RETRY_DELAY = 0.1               # 100 ms between attempts
READ_TIMEOUT_MS = 500           # the module waits 500 ms for the reply
FLUSH_TIMEOUT_MS = 30
MAX_READS_PER_ATTEMPT = 8

PIDS = {
    0xD028: "Keychron Ultra-Link 8K",
    0xD048: "Keychron M5",
    0xD060: "Keychron M6",
    0xD029: "Keychron Link-KM Type C",
}
# Only the output exchange is documented for these: without descriptor proof send nothing.
OUTPUT_ONLY_PIDS = frozenset({0xD060, 0xD029})


def make_request() -> List[int]:
    return [REPORT_ID_CMD, CMD_STATUS] + [0x00] * (REPORT_SIZE - 2)


def parse_status(r):
    """Return `(level, charging)` from a Keychron B4/B6 reply, or None."""
    if not r or len(r) < 6:
        return None
    if r[0] == REPORT_ID_RESP and r[1] == CMD_STATUS and len(r) > BATTERY_OFFSET:
        raw = r[BATTERY_OFFSET]
        level = raw & 0x7F
        if 1 <= level <= 100:
            return level, bool(raw & 0x80)
        return None
    if r[0] == REPORT_ID_STATUS and r[1] == CMD_STATUS_B6:
        linked, charge_raw, level = r[3], r[4], r[5]
        if linked == 1 and 1 <= level <= 100:
            return level, charge_raw == 1
        return None
    return None


def parse_level(r) -> Optional[int]:
    """Percent from a status reply, or None when this is not one."""
    parsed = parse_status(r)
    if parsed is not None:
        return parsed[0]
    if r and len(r) > BATTERY_OFFSET and r[0] == REPORT_ID_RESP and r[1] == CMD_STATUS:
        if r[BATTERY_OFFSET] == 0:
            return 0
    return None


def _legacy_feature_proven(info):
    """One vendor collection able to carry Feature B3; never the standard mouse collection."""
    page, sizes = info.get("usage_page"), info.get("feature_report_sizes")
    vendor_page = isinstance(page, int) and 0xFF00 <= page <= 0xFFFF
    if (info.get("product_id") not in (0xD028, 0xD048) or info.get("interface_number") != VENDOR_INTERFACE
            or not vendor_page and page not in (None, 0)):
        return False
    if "feature_report_length" not in info and sizes is None:
        # An inventory without descriptor probing: only the vendor usage page can vouch for it.
        # topology.discover always records the length, so a probed mismatch never gets here.
        return vendor_page
    return (info.get("feature_report_length") == REPORT_SIZE
            and isinstance(sizes, dict) and sizes.get(str(REPORT_ID_CMD)) == REPORT_SIZE)


def _ffc1_output_proven(info: dict) -> bool:
    out_sizes = info.get("output_report_sizes")
    in_sizes = info.get("input_report_sizes")
    return (
        (info.get("usage_page"), info.get("usage")) == VENDOR_COLLECTION
        and info.get("output_report_length") == REPORT_SIZE
        and info.get("input_report_length") == REPORT_SIZE
        and isinstance(out_sizes, dict)
        and out_sizes.get(str(REPORT_ID_CMD)) == REPORT_SIZE
        and isinstance(in_sizes, dict)
        and (in_sizes.get(str(REPORT_ID_RESP)) == REPORT_SIZE
             or in_sizes.get(str(REPORT_ID_STATUS)) == REPORT_SIZE)
    )


class KeychronProvider(Provider):
    name = "keychron"

    def __init__(self):
        self._diag: List[str] = []
        self._public_diag: List[str] = []

    def _pick(self, infos: List[dict]):
        """Return `(info, use_output)` or `(None, False)`."""
        ffc1 = [d for d in infos if (d.get("usage_page"), d.get("usage")) == VENDOR_COLLECTION]
        if ffc1:
            proven = [d for d in ffc1 if _ffc1_output_proven(d)]
            if len(proven) == 1:
                return proven[0], True
            if infos[0].get("product_id") in OUTPUT_ONLY_PIDS:
                self._public_diag.append("FFC1:0001 Report B3/B4 unproven: nothing sent")
                return None, False
            if len(ffc1) == 1 and _legacy_feature_proven(ffc1[0]):
                return ffc1[0], False
            self._public_diag.append("FFC1:0001 Report B3/B4 unproven: nothing sent")
            return None, False
        legacy = [d for d in infos if d.get("interface_number") == VENDOR_INTERFACE]
        if len(legacy) == 1 and _legacy_feature_proven(legacy[0]):
            return legacy[0], False
        self._diag.append(f"  no FFC1:0001 or interface {VENDOR_INTERFACE} collection; nothing sent")
        self._public_diag.append("FFC1:0001 vendor collection missing: nothing sent")
        return None, False

    def _query(self, path: bytes, *, use_output: bool = False) -> Optional[List[int]]:
        dev = hid_guard.open_device(self.name, allowed_paths=(path,))
        try:
            dev.open_path(path)
        except (OSError, IOError) as e:
            self._diag.append(f"  open: {e}")
            self._public_diag.append("open failed on vendor collection")
            return None
        try:
            if use_output:
                try:
                    dev.set_nonblocking(1)
                    for _ in range(16):
                        if not dev.read(REPORT_SIZE):
                            break
                except (OSError, ValueError):
                    self._diag.append("  drain nonblocking skipped")
                finally:
                    try:
                        dev.set_nonblocking(0)
                    except (OSError, ValueError):
                        self._diag.append("  restore blocking skipped")
            for attempt in range(ATTEMPTS):
                if attempt:
                    time.sleep(RETRY_DELAY)
                req = make_request()
                try:
                    if use_output:
                        written = dev.write(req)
                    else:
                        written = dev.send_feature_report(req)
                except (OSError, IOError, ValueError) as e:
                    # Retry on the next attempt, as before #3012.
                    self._diag.append(f"  attempt {attempt + 1} send: {e}")
                    continue
                if type(written) is not int or written <= 0 or written < len(req) - 1:
                    self._diag.append(f"  attempt {attempt + 1} short/failed send ({written})")
                    if use_output:
                        continue
                    # Feature path: main ignored the send result and still read the status report.
                reads = MAX_READS_PER_ATTEMPT if use_output else 1
                for _ in range(reads):
                    try:
                        r = dev.read(REPORT_SIZE, READ_TIMEOUT_MS)
                    except (OSError, IOError, ValueError) as e:
                        self._diag.append(f"  attempt {attempt + 1} read: {e}")
                        break
                    if not r:
                        self._diag.append(f"  attempt {attempt + 1}: no reply")
                        break
                    self._diag.append(f"  attempt {attempt + 1} reply: {hexdump(r)}")
                    if parse_status(r) is not None or (not use_output and parse_level(r) is not None):
                        return list(r)
            self._diag.append("  no usable level in the replies")
            self._public_diag.append("no valid battery reply (asleep or silent)")
            return None
        finally:
            try:
                dev.close()
            except (OSError, ValueError) as e:
                self._diag.append(f"  close: {e}")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        self._public_diag = []
        if hid is None:
            return []
        try:
            infos = hidlist.enumerate(KEYCHRON_VID)
        except Exception as e:  # pragma: no cover
            log.warning("hid.enumerate(keychron): %s", e)
            return []
        valid_infos = [
            d for d in (infos or ())
            if isinstance(d, dict)
            and type(d.get("product_id")) is int
            and isinstance(d.get("path"), (bytes, bytearray))
            and bool(d["path"])
        ]
        out = []
        seen = set()
        for pid in PIDS:
            mine = [d for d in valid_infos if d["product_id"] == pid and d["path"] not in seen]
            if not mine:
                continue
            d, use_output = self._pick(mine)
            if d is None:
                continue
            seen.add(d["path"])
            name = PIDS[pid]
            up = d.get("usage_page")
            u = d.get("usage")
            self._diag.append(f"[Keychron] pid={pid:04x} '{name}' "
                              f"iface={d.get('interface_number')} "
                              f"{(up if type(up) is int else 0):04x}:{(u if type(u) is int else 0):04x} "
                              f"transport={'output' if use_output else 'feature'}")
            reply = self._query(d["path"], use_output=use_output)
            parsed = parse_status(reply)
            if parsed is not None:
                level, charging = parsed
                out.append(DeviceStatus(f"keychron:{pid:04x}", name, level, charging, True,
                                        "keychron", kind="mouse", charging_known=True))
                continue
            level = parse_level(reply) if not use_output else None
            if level is None:
                continue
            out.append(DeviceStatus(f"keychron:{pid:04x}", name, level, False, True,
                                    "keychron", kind="mouse", charging_known=False))
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

    def reader_diagnostics(self) -> List[str]:
        return list(self._public_diag)

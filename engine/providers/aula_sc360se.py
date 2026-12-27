"""AULA SC360SE / shared 249A:5C2F 2.4G & 248A:5D2E wired read-only battery reader (Grade C).

Protocol facts restated cleanly from static disassembly of the official AULA SC360SE
v1.0.0.2 desktop driver (AULA SC360SE.exe + MUI.dll; never executed, no code copied):
- Identities (config.xml):
  - 249A:5C2F (2.4G receiver, MI_02; shared OEM receiver across AULA SC360SE #1385
    and Valkyrie M3-Lite #1486/#1487/#1495 -> neutral display name).
  - 248A:5D2E (AULA SC360SE wired USB, MI_02).
- Allowed collections on MI_02 (HidP_GetCaps @ 0x411246):
  - FF01:0010 (seen on #1385 AULA SC360SE) or 0001:0000 (seen on #1486/#1495).
- Unnumbered report ID 0, exact 33-byte input and output reports (32-byte payload
  after hidapi strips leading report ID 0x00, confirmed @ 0x44d933).
- Passive-first listen (0x4364f2..0x4367e5):
  - 32B notify starting with C0 01 <percent:1..100> <charging:0/1> -> battery + charging.
- Read-only status query (0x44b630, 0x431dd0..0x43225c):
  - Write 33B: 00 10 00 ... 00 (trailing checksum at byte 32 = sum(buf[5..31]) & 0xFF = 0).
  - Reply 32B: reply[1] == 0x00, reply[14] != 0x00 (online; 00 = offline/asleep),
    reply[13] = percent (1..100), reply[12] = charging (01 = charging, 00 = not charging).
- Zero config/DPI/RGB/macro writes; stands aside while official AULA SC360SE.exe runs.
"""
from __future__ import annotations

import math
import re
import time
from typing import Dict, List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import report_proof_summary
from families import processes
from hid_guard import open_device
import vendor_coexist
from . import hidlist
from .base import DeviceStatus, Provider

PIDS: Dict[Tuple[int, int], str] = {
    (0x249A, 0x5C2F): "2.4G 无线鼠标（249A）",
    (0x248A, 0x5D2E): "AULA SC360SE (Wired)",
}
VIDS = (0x249A, 0x248A)
COLLECTIONS = ((0xFF01, 0x0010), (0x0001, 0x0000))
INTERFACE = 2
REPORT_LEN = 33
PAYLOAD_LEN = 32
PASSIVE_WINDOW_MS = 120
PASSIVE_READS = 4
QUERY_WINDOW_MS = 600
QUERY_READS = 16
STAND_ASIDE_PROCESSES = ("aula sc360se.exe",)


def make_status_request() -> List[int]:
    """33-byte unnumbered read-only status query (00 10 ... 00)."""
    frame = [0x00] * REPORT_LEN
    frame[1] = 0x10
    frame[32] = sum(frame[5:32]) & 0xFF
    return frame


def parse_notify(raw: object) -> Optional[Tuple[int, bool]]:
    """Parse 32-byte C0 01 wireless status push -> (percent, charging) or None.

    0% is intentionally ignored as an uninitialized/sleeping placeholder
    (matches official binary 0x4367cf `test al, al; je skip`).
    """
    if (not isinstance(raw, (bytes, bytearray, list, tuple))
            or len(raw) != PAYLOAD_LEN
            or any(type(b) is not int or not 0 <= b <= 255 for b in raw)):
        return None
    if raw[0] != 0xC0 or raw[1] != 0x01:
        return None
    level = raw[2]
    if not 1 <= level <= 100 or raw[3] not in (0, 1):
        return None
    return level, raw[3] == 1


def parse_status_reply(raw: object) -> Tuple[str, Optional[int], bool]:
    """Parse 32-byte reply to 00 10 status query -> (kind, percent, charging).

    kind is one of: 'reading', 'asleep', 'ignored'.
    """
    if (not isinstance(raw, (bytes, bytearray, list, tuple))
            or len(raw) != PAYLOAD_LEN
            or any(type(b) is not int or not 0 <= b <= 255 for b in raw)):
        return "ignored", None, False
    if not any(raw):
        return "ignored", None, False
    pushed = parse_notify(raw)
    if pushed is not None:
        return "reading", pushed[0], pushed[1]
    if raw[0] == 0xC0 and raw[1] == 0x02:
        return "asleep", None, False
    if raw[1] != 0x00:
        return "ignored", None, False
    # Reject echoed request (10 00 00 ...)
    if raw[0] == 0x10 and not any(raw[1:]):
        return "ignored", None, False
    if raw[14] not in (0x00, 0x01):
        return "ignored", None, False
    if raw[14] == 0x00:
        return "asleep", None, False
    level = raw[13]
    charging_byte = raw[12]
    if not 1 <= level <= 100 or charging_byte not in (0, 1):
        return "ignored", None, False
    return "reading", level, charging_byte == 1


def _valid_identity(info: dict) -> bool:
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    if (vid, pid) not in PIDS:
        return False
    physical = info.get("physical_id")
    path = info.get("path")
    if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    if re.fullmatch(
        rf"pnp:usb\\vid_{vid:04x}&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?\\[^\\\s]+",
        physical,
        re.I | re.ASCII,
    ) is None:
        return False
    if isinstance(path, bytes):
        try:
            path_text = path.decode("ascii")
        except UnicodeDecodeError:
            return False
    elif isinstance(path, str):
        path_text = path
    else:
        return False
    if not path_text or "\0" in path_text:
        return False
    return re.search(rf"(?:^|[#\\&])vid_{vid:04x}&pid_{pid:04x}(?:$|[#\\&])", path_text, re.I | re.ASCII) is not None


def _reports_proven(info: dict) -> bool:
    for direction in ("input", "output"):
        length = info.get(direction + "_report_length")
        sizes = info.get(direction + "_report_sizes")
        if type(length) is not int or length != REPORT_LEN:
            return False
        if sizes is None and info.get(direction + "_report_proof") != "failed":
            continue
        if (not isinstance(sizes, dict) or sizes != {"0": REPORT_LEN}
                or type(sizes.get("0")) is not int):
            return False
    return True


def matches_collection(info: dict) -> bool:
    return (
        (info.get("vendor_id"), info.get("product_id")) in PIDS
        and info.get("interface_number") == INTERFACE
        and (info.get("usage_page"), info.get("usage")) in COLLECTIONS
    )


class AulaSc360SeProvider(Provider):
    name = "aula_sc360se"

    def __init__(self, running=processes.running):
        self._diag: List[str] = []
        self._running = running

    def _pick(self, mine: List[dict]) -> Optional[dict]:
        candidates = [info for info in mine if matches_collection(info)]
        if not candidates:
            return None
        if len(candidates) != 1:
            self._diag.append("249A/248A MI_02 collection ambiguous: nothing sent")
            return None
        info = candidates[0]
        if not _valid_identity(info):
            self._diag.append("249A/248A USB parent or path unproven: nothing sent")
            return None
        if not _reports_proven(info):
            self._diag.append(
                "249A/248A unnumbered 33B reports unproven"
                + report_proof_summary(info, "input", include_declared=True)
                + report_proof_summary(info, "output", include_declared=True)
                + ": nothing sent"
            )
            return None
        return info

    def _query(self, info: dict) -> Optional[Tuple[int, bool]]:
        dev = open_device(self.name, allowed_paths=(info["path"],))
        try:
            dev.open_path(info["path"])
            # Passive-first listen for already-queued C0 01 notifications.
            deadline = time.monotonic() + PASSIVE_WINDOW_MS / 1000.0
            for _ in range(PASSIVE_READS):
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                raw = dev.read(PAYLOAD_LEN, max(1, min(PASSIVE_WINDOW_MS, math.ceil(remaining * 1000))))
                if not raw:
                    break
                pushed = parse_notify(raw)
                if pushed is not None:
                    return pushed
            # One read-only 00 10 status query; no write retry on failure.
            req = make_status_request()
            written = dev.write(req)
            if type(written) is not int or written <= 0 or written < REPORT_LEN:
                self._diag.append("249A/248A status query write short/failed; no retry")
                return None
            deadline = time.monotonic() + QUERY_WINDOW_MS / 1000.0
            for _ in range(QUERY_READS):
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                raw = dev.read(PAYLOAD_LEN, max(1, min(QUERY_WINDOW_MS, math.ceil(remaining * 1000))))
                if not raw:
                    break
                kind, level, charging = parse_status_reply(raw)
                if kind == "reading" and level is not None:
                    return level, charging
                if kind == "asleep":
                    self._diag.append("249A/248A mouse offline/asleep")
                    return None
            self._diag.append("249A/248A no valid status reply within deadline")
            return None
        except (OSError, ValueError):
            self._diag.append("249A/248A HID I/O failed")
            return None
        finally:
            try:
                dev.close()
            except OSError:
                self._diag.append("249A/248A HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            infos: List[dict] = []
            for vid in VIDS:
                infos.extend(hidlist.enumerate(vid))
        except OSError:
            self._diag.append("249A/248A enumeration failed")
            return []
        matching = [
            info for info in infos
            if (info.get("vendor_id"), info.get("product_id")) in PIDS
        ]
        if not matching:
            return []
        vendor_running = bool(self._running(STAND_ASIDE_PROCESSES))
        groups: Dict[str, List[dict]] = {}
        for info in matching:
            physical = info.get("physical_id") or ""
            if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
                continue
            groups.setdefault(physical, []).append(info)
        statuses: List[DeviceStatus] = []
        for physical, mine in sorted(groups.items()):
            picked = self._pick(mine)
            if picked is None:
                continue
            # #3416: the 33B read-only status query runs next to the official driver with
            # conflict backoff/quarantine and the per-device user override.
            decision = vendor_coexist.decide(self.name, physical, vendor_running,
                                             device_keys=(f"{self.name}:{physical}",))
            if decision.stand_aside:
                self._diag.append(f"AULA SC360SE official driver running; stepping aside ({decision.reason})")
                continue
            if decision.contended:
                self._diag.append(f"AULA SC360SE: {decision.reason}")
            result = self._query(picked)
            vendor_coexist.record(self.name, physical, decision, result is not None)
            if result is None:
                continue
            level, charging = result
            identity = (picked["vendor_id"], picked["product_id"])
            statuses.append(
                DeviceStatus(
                    f"{self.name}:{physical}",
                    PIDS[identity],
                    level,
                    charging,
                    True,
                    self.name,
                    kind="mouse",
                    physical_id=physical,
                    connection_known=True,
                    charging_known=True,
                    verification_level="C",
                    model_source=self.name,
                )
            )
        return statuses

    def diagnostics(self) -> List[str]:
        return list(self._diag)

    def reader_diagnostics(self) -> List[str]:
        return list(self._diag)

"""Razer Barracuda X (2022) 2.4G YS-Tech receiver (1532:0550) battery queries.

Protocol facts strictly follow MIT implementations verified on 1532:0550 hardware:
- nightdevx/barracuda-x-battery (`barracuda.py`, MIT)
- mehdibouchami/razer-barracuda-x-battery (`src/Protocol.cs`, MIT)

Scope and safety gates:
- Exact VID:PID `1532:0550` (YS-Tech bridge, #1275). Deliberately excludes `1532:0552`
  (Macronix bridge, which uses an app-mode switch without a documented undo) and leaves
  `barracuda.py` (`1532:053A` Barracuda Pro) untouched.
- Exact collection `FF00:0001` with resolved `pnp:usb` parent and runtime descriptor
  proof of bidirectional Report ID 0x02 at 64 bytes (`input_report_sizes["2"] == 64`
  and `output_report_sizes["2"] == 64`).
- Framing: `[02, 80, len, crcLo, crcHi, payload...]` padded to 64 bytes with
  CRC-16/XMODEM (poly 0x1021, init 0x0000) computed with bytes 3..4 zeroed. Each
  write is acknowledged via `get_input_report(0x02, 64)` (`'O'` accepted, `'F'` busy).
- Session discipline: switches receiver into remote mode (`50 41 0E seq 02 E1 01`),
  queries read-only customer-data `BATTERY (0x21)` and `CABLE (0x2A)` only after
  confirming a `status == 0` ACK, and unconditionally switches back to local mode
  (`50 41 0E seq 02 E1 00`) in `finally:`.
"""
from __future__ import annotations

import math
import re
import time
from typing import Callable, List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from battery_hid import clamp_timeout_ms, report_proof_summary
import hid_guard
from rate_gate import ReceiverRateGate
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x1532
PIDS = {
    0x0550: "Razer Barracuda X (2022)",
}
COLLECTION = (0xFF00, 0x0001)
REPORT_ID = 0x02
REPORT_BYTES = 64

CMD_BATTERY = 0x21
CMD_CABLE = 0x2A
REMOTE_GROUP = 0x0E
CUSTOMER_GROUP = 0x08

MAX_ACK_ATTEMPTS = 4
ACK_RETRY_SLEEP_S = 0.05
REMOTE_TIMEOUT_MS = 800
QUERY_TIMEOUT_MS = 1200
MAX_READS = 24
MAX_FRAME_BYTES = 256
MAX_BUFFER_BYTES = 512


def crc16_xmodem(data: bytes) -> int:
    crc = 0
    for byte in data:
        crc ^= byte << 8
        for _ in range(8):
            crc = ((crc << 1) ^ 0x1021) & 0xFFFF if (crc & 0x8000) else ((crc << 1) & 0xFFFF)
    return crc


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path
    if isinstance(path, str):
        return bool(path.strip()) and "\x00" not in path
    return False


def _valid_parent(physical: object, pid: object) -> bool:
    if type(pid) is not int or not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    return re.fullmatch(
        rf"pnp:usb\\vid_1532&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?(?:&mi_[0-9a-f]{{2}})?\\[^\\\s\x00-\x1f]{{1,256}}",
        physical,
        re.I | re.ASCII,
    ) is not None


def matches_collection(info: dict) -> bool:
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    up = info.get("usage_page")
    usage = info.get("usage")
    return (
        type(vid) is int and vid == VID
        and type(pid) is int and pid in PIDS
        and type(up) is int and type(usage) is int
        and (up, usage) == COLLECTION
    )


def reports_proven(info: dict) -> bool:
    if not isinstance(info, dict):
        return False
    in_len = info.get("input_report_length")
    out_len = info.get("output_report_length")
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    in_rep = in_sizes.get(str(REPORT_ID)) if isinstance(in_sizes, dict) else None
    out_rep = out_sizes.get(str(REPORT_ID)) if isinstance(out_sizes, dict) else None
    return (
        type(in_len) is int and in_len == REPORT_BYTES
        and type(out_len) is int and out_len == REPORT_BYTES
        and type(in_rep) is int and in_rep == REPORT_BYTES
        and type(out_rep) is int and out_rep == REPORT_BYTES
    )


def build_ys_frame(payload: bytes) -> bytes:
    if not isinstance(payload, (bytes, bytearray)) or not 1 <= len(payload) <= REPORT_BYTES - 5:
        raise ValueError("invalid YS-Tech payload length")
    frame = bytearray(REPORT_BYTES)
    frame[0] = REPORT_ID
    frame[1] = 0x80
    frame[2] = len(payload)
    frame[5:5 + len(payload)] = payload
    crc = crc16_xmodem(frame)
    frame[3] = crc & 0xFF
    frame[4] = (crc >> 8) & 0xFF
    return bytes(frame)


def build_remote_payload(seq: int, on: bool) -> bytes:
    if type(seq) is not int or not 1 <= seq <= 127:
        raise ValueError("invalid Barracuda X sequence number")
    return bytes((0x50, 0x41, REMOTE_GROUP, seq, 0x02, 0xE1, 1 if on else 0))


def build_get_payload(seq: int, cmd: int) -> bytes:
    if type(seq) is not int or not 1 <= seq <= 127:
        raise ValueError("invalid Barracuda X sequence number")
    if type(cmd) is not int or cmd not in (CMD_BATTERY, CMD_CABLE):
        raise ValueError("undocumented Barracuda X command forbidden")
    return bytes((0x50, 0x41, CUSTOMER_GROUP, seq, 0x03, cmd, 0x00, 0x00))


def ys_chunk(report: object) -> bytes:
    """Extract stream bytes from one YS-Tech input report `[02, len, payload...]`."""
    if not isinstance(report, (bytes, bytearray, list, tuple)) or len(report) < 2:
        return b""
    if not isinstance(report, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in report):
            return b""
    data = bytes(report)
    if data[0] != REPORT_ID:
        return b""
    length = data[1]
    if length == 0 or 2 + length > len(data):
        return b""
    return data[2:2 + length]


class FrameAssembler:
    """Reassembles 50 49 Airoha response frames from YS-Tech report chunks."""

    def __init__(self):
        self.buf = b""

    def feed(self, data: bytes) -> List[bytes]:
        if not data:
            return []
        self.buf += data
        if len(self.buf) > MAX_BUFFER_BYTES:
            self.buf = self.buf[-MAX_BUFFER_BYTES:]
        frames: List[bytes] = []
        while True:
            start = self.buf.find(b"\x50\x49")
            if start < 0:
                self.buf = self.buf[-1:] if self.buf.endswith(b"\x50") else b""
                return frames
            self.buf = self.buf[start:]
            if len(self.buf) < 10:
                return frames
            payload_len = self.buf[8] | (self.buf[9] << 8)
            end = 10 + payload_len
            if end > MAX_FRAME_BYTES:
                # Corrupt length field: skip past this 50 49 marker to prevent stall.
                self.buf = self.buf[2:]
                continue
            if len(self.buf) < end:
                return frames
            frames.append(self.buf[:end])
            self.buf = self.buf[end:]


def parse_remote_ack(frame: bytes, seq: int) -> Optional[int]:
    if len(frame) < 13 or frame[0:2] != b"\x50\x49":
        return None
    if frame[10] != REMOTE_GROUP or frame[11] != (0x80 | seq):
        return None
    return frame[12]


def parse_customer_get(frame: bytes, cmd: int) -> Optional[bytes]:
    if len(frame) < 13 or frame[0:2] != b"\x50\x49":
        return None
    if frame[2] != CUSTOMER_GROUP or frame[10] != cmd or frame[11] != 0x01:
        return None
    value_len = frame[12]
    if value_len == 0 or len(frame) < 13 + value_len:
        return None
    return frame[13:13 + value_len]


class BarracudaXProvider(Provider):
    name = "barracuda_x"

    def __init__(self, *, rate_gate: Optional[ReceiverRateGate] = None):
        self._diag: List[str] = []
        self._seq = 0
        self._gate = rate_gate if rate_gate is not None else ReceiverRateGate()

    def _next_seq(self) -> int:
        self._seq = self._seq % 127 + 1
        return self._seq

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("Barracuda X enumeration failed: nothing sent")
            return []

        if not inventory:
            return []

        groups = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            pid = info["product_id"]
            physical = info.get("physical_id")
            if not _valid_parent(physical, pid):
                self._diag.append("Barracuda X physical parent unproven: nothing sent")
                continue
            groups.setdefault((physical.casefold(), pid), []).append(info)

        results: List[DeviceStatus] = []
        for (phys_key, pid), entries in sorted(groups.items()):
            if len(entries) != 1 or not _valid_path(entries[0].get("path")):
                self._diag.append("Barracuda X FF00:0001 collection ambiguous: nothing sent")
                continue
            info = entries[0]
            physical = info["physical_id"]
            if not reports_proven(info):
                self._diag.append(
                    "Barracuda X report lengths unproven"
                    + report_proof_summary(info, "input")
                    + report_proof_summary(info, "output")
                    + ": nothing sent"
                )
                continue
            allowed, cached = self._gate.should_query(phys_key)
            if not allowed:
                self._diag.append("Barracuda X rate-gated; reusing cached state")
                if cached is not None:
                    results.append(cached)
                continue
            reading = self._query(info["path"])
            fresh = None
            if reading is not None:
                level, charging, charging_known = reading
                fresh = DeviceStatus(
                    key=f"{self.name}:{physical}",
                    name=PIDS[pid],
                    kind="headset",
                    source=self.name,
                    physical_id=physical,
                    level=level,
                    charging=charging,
                    charging_known=charging_known,
                    online=True,
                    verification_level="C",
                )
            off = (
                DeviceStatus(
                    key=f"{self.name}:{physical}",
                    name=PIDS[pid],
                    kind="headset",
                    source=self.name,
                    physical_id=physical,
                    level=None,
                    charging=False,
                    charging_known=False,
                    online=False,
                    connection_known=True,
                    level_unavailable=True,
                    verification_level="C",
                )
                if self._gate.has_good_reading(phys_key)
                else None
            )
            shown = self._gate.record_result(phys_key, fresh, off=off)
            if shown is not None:
                results.append(shown)
        return results

    def _send_ys_command(self, dev, payload: bytes) -> bool:
        frame = build_ys_frame(payload)
        for attempt in range(MAX_ACK_ATTEMPTS):
            if attempt:
                time.sleep(ACK_RETRY_SLEEP_S)
            wrote = dev.write(frame)
            if type(wrote) is not int or wrote <= 0 or wrote < REPORT_BYTES:
                return False
            status = dev.get_input_report(REPORT_ID, REPORT_BYTES)
            if not isinstance(status, (bytes, bytearray, list, tuple)) or len(status) < 2:
                return False
            rep_id, ack_byte = status[0], status[1]
            if type(rep_id) is not int or type(ack_byte) is not int or rep_id != REPORT_ID:
                return False
            if ack_byte == ord("O"):
                return True
            if ack_byte == ord("F"):
                continue
            return False
        return False

    def _exchange(
        self,
        dev,
        assembler: FrameAssembler,
        payload: bytes,
        matcher: Callable[[bytes], Optional[object]],
        timeout_ms: int,
    ) -> Tuple[bool, Optional[object]]:
        if not self._send_ys_command(dev, payload):
            return False, None
        start = time.monotonic()
        if not math.isfinite(start):
            self._diag.append("Barracuda X non-finite monotonic clock")
            return True, None
        deadline = start + timeout_ms / 1000.0
        for _ in range(MAX_READS):
            now = time.monotonic()
            if not math.isfinite(now):
                break
            remaining = deadline - now
            if remaining <= 0:
                break
            raw = dev.read(REPORT_BYTES, clamp_timeout_ms(remaining, timeout_ms))
            if not raw:
                break
            for frame in assembler.feed(ys_chunk(raw)):
                matched = matcher(frame)
                if matched is not None:
                    return True, matched
        return True, None

    def _query(self, path) -> Optional[Tuple[int, bool, bool]]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
        except (OSError, ValueError, hid_guard.HidWriteBlockedError):
            self._diag.append("Barracuda X open failed: nothing sent")
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("Barracuda X handle close failed")
            return None
        assembler = FrameAssembler()
        remote_entered = False
        try:
            seq_on = self._next_seq()
            accepted, ack_status = self._exchange(
                dev,
                assembler,
                build_remote_payload(seq_on, True),
                lambda frame: parse_remote_ack(frame, seq_on),
                REMOTE_TIMEOUT_MS,
            )
            if accepted and ack_status is None:
                # Bridge accepted E1 01 ('O') but the ACK frame timed out; still exit remote mode in finally.
                remote_entered = True
            if ack_status != 0:
                self._diag.append("Barracuda X remote mode not acknowledged (headset off or out of range)")
                return None
            remote_entered = True

            seq_bat = self._next_seq()
            _, bat_val = self._exchange(
                dev,
                assembler,
                build_get_payload(seq_bat, CMD_BATTERY),
                lambda frame: parse_customer_get(frame, CMD_BATTERY),
                QUERY_TIMEOUT_MS,
            )
            if not bat_val or not 0 <= bat_val[0] <= 100:
                self._diag.append("Barracuda X battery query returned no valid percent")
                return None
            level = bat_val[0]

            seq_chg = self._next_seq()
            _, chg_val = self._exchange(
                dev,
                assembler,
                build_get_payload(seq_chg, CMD_CABLE),
                lambda frame: parse_customer_get(frame, CMD_CABLE),
                QUERY_TIMEOUT_MS,
            )
            if chg_val and chg_val[0] in (0, 1):
                return level, chg_val[0] == 1, True
            return level, False, False
        except (OSError, ValueError, hid_guard.HidWriteBlockedError):
            self._diag.append("Barracuda X I/O failed")
            return None
        finally:
            if remote_entered:
                try:
                    seq_off = self._next_seq()
                    self._exchange(
                        dev,
                        assembler,
                        build_remote_payload(seq_off, False),
                        lambda frame: parse_remote_ack(frame, seq_off),
                        REMOTE_TIMEOUT_MS,
                    )
                except (OSError, ValueError, hid_guard.HidWriteBlockedError):
                    self._diag.append("Barracuda X remote mode exit failed")
            try:
                dev.close()
            except (OSError, ValueError):
                self._diag.append("Barracuda X handle close failed")

    def diagnostics(self) -> List[str]:
        return list(self._diag)

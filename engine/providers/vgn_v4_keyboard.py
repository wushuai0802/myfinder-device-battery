"""VGN V98Pro V4 / TIMI & GravaStar K98 PRO keyboard battery queries via official vendor-bytech SDK protocol.

Protocol derived from live VGN HUB (`hub.vgnlab.com/assets/index-t0bwHwFj.js` +
`vendor-bytech-Chc84dq5.js`, `class Mi` -> `un` protocol + `gi`/`hi` Wireless8K
transport), corroborated by `#530` real `391D:2A03` USBPcap & Windows HID inventory
showing MI_03 FF60:0061 Report ID 0x09 64B Input + 64B Output, and GravaStar K98 Pro
WebHID (`support.gravastar.com/k98pro-app/`, `device-C2fVxG9X.js` + `index-CGDkZAwr.js`
`ip`/`Kd`/`yp`, corroborated by `#1281` `372E:10E5` MI_02 FF60:0061 RID 0x09 64B I/O):
- 2.4G Wireless8K receivers: 391D:2A03 (#530 V98Pro V4 8K), 391D:2A04 (#702), 391D:2A0A (TIMI)
- Wired USB: 391D:200B, 391D:200C, 391D:201C (TIMI), 372E:10E5 (#1281 GravaStar K98 PRO),
  372E:10FE (GravaStar K98 PRO wired variant)

Transport and framing:
- Requires resolved `pnp:usb` parent, unique `FF60:0061` collection, and runtime
  descriptor proof of 64-byte Output and Input reports sharing one non-zero numbered
  Report ID `rid` (1..255, matching `Ot(device)` in vendor-bytech SDK).
- Inner read-only `getBatteryStatus` `un` command (63-byte body, plus leading `rid` = 64B):
  `[rid, 0x87, 0x00, 0x00, 0x01, 0x00, 0x00, <56 zeros>, crc]` where
  `crc = (255 - ((rid + sum(body[:62])) % 256)) & 0xFF`.
- Wired PIDs (`200B`/`200C`/`201C` and `372E:10E5`/`10FE`) send the 64-byte report
  directly (no write retries).
- 2.4G receiver PIDs (`2A03`/`2A04`/`2A0A`) first try the same direct 64-byte
  query/reply; firmware revisions that do not answer it fall back to wrapping
  the 64-byte `[rid] + body63` inner packet (`gi.doSend`) into the `hi`
  Wireless8K `0x66` framing layer (`maxByteSize=20`, `validDataSize=14`, 5 frames
  of 14+14+14+14+8 bytes, 3-bit `syncFlag`, additive checksum `sum(frame) & 0xFF`,
  padded to 64B Output reports) with per-frame ACK handshake (`length=0`) and
  multi-frame response reassembly back into the `un` reply.
- Extracts `level = body[6]` (1..100%) and charging flag `bool((body[7] & 0xF0) >> 4)`
  (kept `charging_known = False` pending `#530` real-hardware verification).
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

from battery_hid import clamp_timeout_ms, report_proof_summary
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x391D
ATK_VID = 0x373B
GRAVASTAR_VID = 0x372E
WIRELESS_8K_PIDS = frozenset((0x2A03, 0x2A04, 0x2A0A))
WIRED_PIDS = frozenset((0x200B, 0x200C, 0x201C))
PIDS = {
    0x2A03: "VGN V98Pro V4",
    0x2A04: "VGN V98Pro V4",
    0x2A0A: "VGN V98Pro V4 TIMI",
    0x200B: "VGN V98Pro V4",
    0x200C: "VGN V98Pro V4",
    0x201C: "VGN V98Pro V4 TIMI",
}
# ATK HUB 3.2.34 (bykb-keyboard-controller / bykb-advanced-keys.util,
# productIds 4674=0x1242, 4676=0x1244, 4683=0x124B, 4693=0x1255):
# ATK A87/A98/V75X Ultra & RS8 Neo share the FF60:0061 vendor-bytech 0x87/0x66
# Wireless8K framing wrapped in 20-byte HID reports (rid + 19B body).
ATK_PIDS = {
    (0x373B, 0x1242): "ATK A87 Ultra",
    (0x373B, 0x1244): "ATK A98 Ultra",
    (0x373B, 0x124B): "ATK V75X Ultra",
    (0x373B, 0x1255): "ATK RS8 Neo",
}
# GravaStar K98 Pro WebHID (`support.gravastar.com/k98pro-app/`, `device-C2fVxG9X.js`
# + `index-CGDkZAwr.js` `ip`/`Kd`/`yp`): wired PIDs 4325=0x10E5 (#1281 MI_02 FF60:0061
# RID 0x09, 64B I/O) and 4350=0x10FE share the exact 64B direct `0x87` protocol.
GRAVASTAR_PIDS = {
    (0x372E, 0x10E5): "GravaStar Mercury K98 PRO",
    (0x372E, 0x10FE): "GravaStar Mercury K98 PRO",
}
W8K_20B_REPORT_BYTES = 20
W8K_20B_DEVICES = frozenset(ATK_PIDS)
ALL_DEVICES = {
    **{(VID, pid): name for pid, name in PIDS.items()},
    **ATK_PIDS,
    **GRAVASTAR_PIDS,
}
COLLECTION = (0xFF60, 0x0061)
REPORT_BYTES = 64
BODY_BYTES = 63
CHECKSUM_INDEX = 62
VALID_DATA_MAX = 56
CMD_BATTERY = 0x87
BUBBLE_CMDS = frozenset((0xFE, 0x98, 0x94))
READ_TIMEOUT_MS = 1000
DIRECT_PROBE_TIMEOUT_MS = 400
# A 1 ms drain leaves unsolicited FF60:0061 bubble reports queued on some
# 391D:2A03 receivers; the next read then sees a stale frame instead of the
# battery reply. 10 ms is enough to empty the queue without a visible delay.
DRAIN_TIMEOUT_MS = 10
MAX_READS = 16
MAX_DRAIN_READS = 64

# Wireless8K framing (`class hi` + `class gi` in vendor-bytech-Chc84dq5.js)
W8K_HEADER = 0x66
W8K_VALID_DATA_SIZE = 14
W8K_ACK_TIMEOUT_MS = 150
W8K_MAX_FRAME_ATTEMPTS = 3
W8K_TOTAL_DEADLINE_S = 2.0
W8K_MAX_RX_READS = 64
W8K_MAX_CHUNKS = 8


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path
    if isinstance(path, str):
        return bool(path.strip()) and "\x00" not in path
    return False


def _valid_parent(physical: object, pid: object, vid: object = VID) -> bool:
    if (type(pid) is not int or type(vid) is not int
            or not isinstance(physical, str) or not physical
            or physical.casefold().startswith("collection:")):
        return False
    return re.fullmatch(
        rf"pnp:usb\\vid_{vid:04x}&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?(?:&mi_[0-9a-f]{{2}})?\\[^\\\s\x00-\x1f]{{1,256}}",
        physical,
        re.I | re.ASCII,
    ) is not None


def matches_collection(info: dict) -> bool:
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    up = info.get("usage_page")
    us = info.get("usage")
    return (
        type(vid) is int and type(pid) is int
        and (vid, pid) in ALL_DEVICES
        and type(up) is int and type(us) is int
        and (up, us) == COLLECTION
    )


def expected_report_bytes(info: dict) -> int:
    if not isinstance(info, dict):
        return REPORT_BYTES
    vid, pid = info.get("vendor_id"), info.get("product_id")
    if type(vid) is not int or type(pid) is not int:
        return REPORT_BYTES
    return W8K_20B_REPORT_BYTES if (vid, pid) in W8K_20B_DEVICES else REPORT_BYTES


def proven_report_id(info: dict) -> Optional[int]:
    """Extract the unique non-zero numbered Report ID proven at the model's byte size."""
    if not isinstance(info, dict):
        return None
    expected = expected_report_bytes(info)
    in_len = info.get("input_report_length")
    out_len_total = info.get("output_report_length")
    if type(in_len) is not int or in_len != expected or type(out_len_total) is not int or out_len_total != expected:
        return None
    out_sizes = info.get("output_report_sizes")
    in_sizes = info.get("input_report_sizes")
    if not isinstance(out_sizes, dict) or not isinstance(in_sizes, dict) or len(out_sizes) != 1:
        return None
    key, out_len = next(iter(out_sizes.items()))
    if (type(out_len) is not int or out_len != expected
            or not isinstance(key, str) or not 1 <= len(key) <= 3
            or not key.isascii() or not key.isdecimal()):
        return None
    rid = int(key)
    if not 1 <= rid <= 255 or key != str(rid):
        return None
    in_rep = in_sizes.get(key)
    if type(in_rep) is not int or in_rep != expected:
        return None
    return rid


def reports_proven(info: dict) -> bool:
    return proven_report_id(info) is not None


def calculate_crc(report_id: int, body: bytes) -> int:
    if len(body) != BODY_BYTES:
        raise ValueError("invalid vendor-bytech frame body length")
    total = report_id + sum(body[:CHECKSUM_INDEX])
    return (255 - (total % 256)) & 0xFF


def make_request(report_id: int) -> bytes:
    if type(report_id) is not int or not 1 <= report_id <= 255:
        raise ValueError("invalid vendor-bytech report ID")
    body = bytearray(BODY_BYTES)
    body[0] = CMD_BATTERY
    body[1] = 0x00
    body[2] = 0x00
    body[3] = 0x01
    body[4] = 0x00
    body[5] = 0x00
    body[CHECKSUM_INDEX] = calculate_crc(report_id, bytes(body))
    return bytes((report_id,)) + bytes(body)


def w8k_checksum(data: bytes) -> int:
    return sum(data) & 0xFF


def w8k_pad_report(report_id: int, payload: bytes, report_bytes: int = REPORT_BYTES) -> bytes:
    if type(report_id) is not int or not 1 <= report_id <= 255:
        raise ValueError("invalid Wireless8K report ID")
    body_bytes = report_bytes - 1
    if body_bytes <= 0 or len(payload) > body_bytes:
        raise ValueError("Wireless8K payload exceeds HID body")
    return bytes((report_id,)) + payload + bytes(body_bytes - len(payload))


def w8k_split_frames(
    inner: bytes,
    report_id: int,
    start_sync: int = 0,
    report_bytes: int = REPORT_BYTES,
) -> Tuple[List[Tuple[int, int, int, bytes]], int]:
    """Split a <=64B inner payload into Wireless8K 0x66 frames padded to `report_bytes`."""
    if not isinstance(inner, (bytes, bytearray)) or not 1 <= len(inner) <= REPORT_BYTES:
        raise ValueError("invalid Wireless8K inner payload length")
    chunks = [
        bytes(inner[offset:offset + W8K_VALID_DATA_SIZE])
        for offset in range(0, len(inner), W8K_VALID_DATA_SIZE)
    ]
    total = len(chunks)
    sync_flag = start_sync & 0x07
    frames: List[Tuple[int, int, int, bytes]] = []
    for index, chunk in enumerate(chunks, 1):
        sync_flag = (sync_flag + 1) & 0x07
        b0 = W8K_HEADER
        b1 = (total & 0x7F) | ((sync_flag & 0x04) << 5)
        b2 = (index & 0x7F) | ((sync_flag & 0x02) << 6)
        b3 = (len(chunk) & 0x7F) | ((sync_flag & 0x01) << 7)
        raw_frame = bytes((b0, b1, b2, b3)) + chunk
        raw_frame += bytes((w8k_checksum(raw_frame),))
        frames.append((sync_flag, total, index, w8k_pad_report(report_id, raw_frame, report_bytes)))
    return frames, sync_flag


def w8k_parse_frame(
    raw: object,
    report_id: int,
    report_bytes: int = REPORT_BYTES,
) -> Optional[Tuple[int, int, int, int, bytes, bytes]]:
    """Parse one `report_bytes` Wireless8K Input report into (sync, total, current, length, data, header4)."""
    if type(report_id) is not int or not 1 <= report_id <= 255:
        return None
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != report_bytes:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    frame = bytes(raw)
    if frame[0] != report_id:
        return None
    data = frame[1:]
    body_bytes = report_bytes - 1
    if len(data) != body_bytes or data[0] != W8K_HEADER:
        return None
    total = data[1] & 0x7F
    current = data[2] & 0x7F
    length = data[3] & 0x7F
    checksum_index = 4 + length
    if checksum_index >= body_bytes:
        return None
    if data[checksum_index] != w8k_checksum(data[:checksum_index]):
        return None
    sync_flag = ((data[1] & 0x80) >> 5) | ((data[2] & 0x80) >> 6) | ((data[3] & 0x80) >> 7)
    return sync_flag, total, current, length, data[4:checksum_index], data[:4]


def w8k_make_ack(report_id: int, header4: bytes, report_bytes: int = REPORT_BYTES) -> bytes:
    if len(header4) != 4:
        raise ValueError("invalid Wireless8K frame header")
    ack_head = bytes((header4[0], header4[1], header4[2], header4[3] & 0x80))
    ack = ack_head + bytes((w8k_checksum(ack_head),))
    return w8k_pad_report(report_id, ack, report_bytes)


def _validated_battery_envelope(body: object, report_id: int) -> Optional[Tuple[int, bool]]:
    """Validate one 63B `un` body (or 64B `[rid] + body`) battery reply, allowing 0..100."""
    if type(report_id) is not int or not 1 <= report_id <= 255:
        return None
    if not isinstance(body, (bytes, bytearray, list, tuple)):
        return None
    if not isinstance(body, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in body):
            return None
    raw = bytes(body)
    if len(raw) == REPORT_BYTES:
        if raw[0] != report_id:
            return None
        payload = raw[1:]
    elif len(raw) == BODY_BYTES:
        payload = raw
    else:
        return None
    if payload == make_request(report_id)[1:]:
        return None
    if payload[0] in BUBBLE_CMDS:
        return None
    if payload[0] != CMD_BATTERY or payload[1] != 0x00 or payload[3] != 0x01 or payload[4] != 0x00:
        return None
    data_len = payload[5]
    if not 2 <= data_len <= VALID_DATA_MAX:
        return None
    level = payload[6]
    if not 0 <= level <= 100:
        return None
    flags = payload[7]
    charging = bool((flags & 0xF0) >> 4)
    return level, charging


def parse_reply_body(body: object, report_id: int) -> Optional[Tuple[int, bool]]:
    """Parse a 63-byte `un` body (or 64-byte `[rid] + body`) battery status reply."""
    parsed = _validated_battery_envelope(body, report_id)
    if parsed is None or parsed[0] == 0:
        return None
    return parsed


def parse_reply(raw: object, report_id: int) -> Optional[Tuple[int, bool]]:
    """Parse one 64-byte vendor-bytech getBatteryStatus Input report (wired direct path)."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != REPORT_BYTES:
        return None
    return parse_reply_body(raw, report_id)


class VgnV4KeyboardProvider(Provider):
    name = "vgn_v4_keyboard"

    def __init__(self):
        self._diag: List[str] = []
        self._tx_sync: Dict[object, int] = {}

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = []
            for vendor in (VID, ATK_VID, GRAVASTAR_VID):
                for item in (hidlist.enumerate(vendor) or ()):
                    if isinstance(item, dict) and type(item.get("vendor_id")) is int and item["vendor_id"] == vendor:
                        inventory.append(item)
        except OSError:
            self._diag.append("VGN V4 keyboard enumeration failed: nothing sent")
            return []

        groups = {}
        for info in inventory:
            if not matches_collection(info):
                continue
            vid = info["vendor_id"]
            pid = info["product_id"]
            physical = info.get("physical_id")
            if not _valid_parent(physical, pid, vid):
                self._diag.append("VGN V4 USB parent unresolved: nothing sent")
                continue
            groups.setdefault((physical.casefold(), vid, pid), []).append(info)

        result = []
        for (_phys_key, vid, pid), candidates in sorted(groups.items()):
            if len(candidates) != 1 or not _valid_path(candidates[0].get("path")):
                self._diag.append("VGN V4 FF60:0061 collection missing or ambiguous: nothing sent")
                continue
            info = candidates[0]
            physical = info["physical_id"]
            report_bytes = expected_report_bytes(info)
            rid = proven_report_id(info)
            if rid is None:
                self._diag.append(
                    f"VGN V4 {report_bytes}-byte Output/Input report ID unproven"
                    + report_proof_summary(info, "input", include_declared=True)
                    + report_proof_summary(info, "output", include_declared=True)
                    + ": nothing sent"
                )
                continue
            reading = self._read(info["path"], rid, pid, vid, report_bytes)
            if reading is None:
                continue
            level, charging = reading
            result.append(DeviceStatus(
                f"{self.name}:{physical}",
                ALL_DEVICES[(vid, pid)],
                level=level,
                charging=charging,
                online=True,
                source=self.name,
                kind="keyboard",
                physical_id=physical,
                connection_known=True,
                charging_known=False,
                verification_level="C",
            ))
        return result

    def _drain(self, dev, report_bytes: int = REPORT_BYTES) -> None:
        for _ in range(MAX_DRAIN_READS):
            if not dev.read(report_bytes, DRAIN_TIMEOUT_MS):
                break

    def _read_wired(self, dev, report_id: int) -> Optional[Tuple[int, bool]]:
        req = make_request(report_id)
        wrote = dev.write(req)
        if type(wrote) is not int or wrote <= 0 or wrote < REPORT_BYTES:
            self._diag.append("VGN V4 short/failed battery query write")
            return None
        start = time.monotonic()
        if not math.isfinite(start):
            self._diag.append("VGN V4 non-finite monotonic clock")
            return None
        deadline = start + READ_TIMEOUT_MS / 1000.0
        for _ in range(MAX_READS):
            now = time.monotonic()
            if not math.isfinite(now):
                break
            remaining = deadline - now
            if remaining <= 0:
                break
            raw = dev.read(REPORT_BYTES, clamp_timeout_ms(remaining, READ_TIMEOUT_MS))
            if not raw:
                break
            if isinstance(raw, (bytes, bytearray, list, tuple)) and len(raw) == REPORT_BYTES:
                env = _validated_battery_envelope(raw, report_id)
                if env is not None and env[0] == 0:
                    self._diag.append("VGN V4 keyboard asleep/offline; no new reading")
                    return None
            parsed = parse_reply(raw, report_id)
            if parsed is not None:
                return parsed
        self._diag.append("VGN V4 no valid battery reply within deadline")
        return None

    def _read_direct(self, dev, report_id: int) -> Tuple[str, Optional[Tuple[int, bool]]]:
        """Probe one 64-byte `getBatteryStatus` reply before 0x66 framing.

        Real `391D:2A03` (V98Pro V4 8K) receivers have been observed answering
        the inner `un` packet directly (#1333). Fail closed on short/failed
        writes or explicit `level == 0` asleep replies, and fall back briskly
        when the receiver stays silent or emits a 0x66 frame.
        """
        req = make_request(report_id)
        wrote = dev.write(req)
        if type(wrote) is not int or wrote <= 0 or wrote < REPORT_BYTES:
            self._diag.append("VGN V4 short/failed battery query write")
            return "write_error", None
        start = time.monotonic()
        if not math.isfinite(start):
            self._diag.append("VGN V4 non-finite monotonic clock")
            return "write_error", None
        deadline = start + DIRECT_PROBE_TIMEOUT_MS / 1000.0
        for _ in range(MAX_READS):
            now = time.monotonic()
            if not math.isfinite(now):
                break
            remaining = deadline - now
            if remaining <= 0:
                break
            raw = dev.read(REPORT_BYTES, clamp_timeout_ms(remaining, DIRECT_PROBE_TIMEOUT_MS))
            if not raw:
                break
            env = _validated_battery_envelope(raw, report_id)
            if env is not None:
                if env[0] == 0:
                    self._diag.append("VGN V4 keyboard asleep/offline; no new reading")
                    return "asleep", None
                return "ok", env
            if w8k_parse_frame(raw, report_id) is not None:
                return "fallback_0x66", None
        return "no_direct_reply", None

    def _read_wireless_8k(self, dev, path, report_id: int, report_bytes: int = REPORT_BYTES) -> Optional[Tuple[int, bool]]:
        inner = make_request(report_id)
        frames, _ = w8k_split_frames(inner, report_id, start_sync=self._tx_sync.get(path, 0), report_bytes=report_bytes)
        start = time.monotonic()
        if not math.isfinite(start):
            self._diag.append("VGN V4 non-finite monotonic clock")
            return None
        overall_deadline = start + W8K_TOTAL_DEADLINE_S

        rx_chunks: List[bytes] = []
        last_rx_sync: Optional[int] = None
        early_result: Optional[Tuple[int, bool]] = None

        def accept_data_frame(parsed_frame) -> Optional[Tuple[int, bool]]:
            nonlocal last_rx_sync
            rx_sync, rx_total, rx_cur, rx_len, chunk, header4 = parsed_frame
            if rx_len <= 0 or not 1 <= rx_cur <= rx_total or rx_total > W8K_MAX_CHUNKS:
                return None
            if last_rx_sync == rx_sync:
                if rx_cur != 1:
                    ack_wrote = dev.write(w8k_make_ack(report_id, header4, report_bytes))
                    if type(ack_wrote) is not int or ack_wrote <= 0 or ack_wrote < report_bytes:
                        raise OSError("Wireless8K ACK write failed")
                    return None
                rx_chunks.clear()
            if rx_cur == 1 and rx_chunks:
                rx_chunks.clear()
            if rx_cur != len(rx_chunks) + 1:
                # Out-of-order gap: withhold ACK so the dongle retransmits the missing frame.
                return None
            ack_wrote = dev.write(w8k_make_ack(report_id, header4, report_bytes))
            if type(ack_wrote) is not int or ack_wrote <= 0 or ack_wrote < report_bytes:
                raise OSError("Wireless8K ACK write failed")
            last_rx_sync = rx_sync
            rx_chunks.append(chunk)
            if rx_cur == rx_total and len(rx_chunks) == rx_total:
                combined = b"".join(rx_chunks)
                rx_chunks.clear()
                return parse_reply_body(combined, report_id)
            return None

        for tx_sync, tx_total, tx_cur, pkt in frames:
            acked = False
            for _attempt in range(W8K_MAX_FRAME_ATTEMPTS):
                now = time.monotonic()
                if not math.isfinite(now) or now >= overall_deadline:
                    break
                pkt_wrote = dev.write(pkt)
                if type(pkt_wrote) is not int or pkt_wrote <= 0 or pkt_wrote < report_bytes:
                    self._diag.append("VGN V4 short/failed battery query write")
                    return None
                self._tx_sync[path] = tx_sync
                ack_start = time.monotonic()
                if not math.isfinite(ack_start):
                    break
                ack_deadline = min(overall_deadline, ack_start + W8K_ACK_TIMEOUT_MS / 1000.0)
                for _ in range(W8K_MAX_RX_READS):
                    now_rx = time.monotonic()
                    if not math.isfinite(now_rx):
                        break
                    remaining = ack_deadline - now_rx
                    if remaining <= 0:
                        break
                    raw = dev.read(report_bytes, clamp_timeout_ms(remaining, W8K_ACK_TIMEOUT_MS))
                    if not raw:
                        break
                    parsed_frame = w8k_parse_frame(raw, report_id, report_bytes)
                    if parsed_frame is None:
                        continue
                    rx_sync, rx_total, rx_cur, rx_len, _chunk, _h4 = parsed_frame
                    if rx_len == 0:
                        if (rx_sync, rx_total, rx_cur) == (tx_sync, tx_total, tx_cur):
                            acked = True
                            break
                        continue
                    maybe = accept_data_frame(parsed_frame)
                    if maybe is not None:
                        if tx_cur == tx_total:
                            return maybe
                        early_result = maybe
                if acked:
                    break
            if not acked:
                self._diag.append("VGN V4 8K frame ACK timeout")
                return None

        if early_result is not None:
            return early_result

        total_ms = int(round(W8K_TOTAL_DEADLINE_S * 1000))
        for _ in range(W8K_MAX_RX_READS):
            now_tail = time.monotonic()
            if not math.isfinite(now_tail):
                break
            remaining = overall_deadline - now_tail
            if remaining <= 0:
                break
            raw = dev.read(report_bytes, clamp_timeout_ms(remaining, total_ms))
            if not raw:
                continue
            parsed_frame = w8k_parse_frame(raw, report_id, report_bytes)
            if parsed_frame is None or parsed_frame[3] == 0:
                continue
            maybe = accept_data_frame(parsed_frame)
            if maybe is not None:
                return maybe

        self._diag.append("VGN V4 no valid battery reply within deadline")
        return None

    def _read(
        self,
        path,
        report_id: int,
        pid: int = 0x2A03,
        vid: int = VID,
        report_bytes: int = REPORT_BYTES,
    ) -> Optional[Tuple[int, bool]]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            self._drain(dev, report_bytes)
            if (vid, pid) in W8K_20B_DEVICES or report_bytes == W8K_20B_REPORT_BYTES:
                framed = self._read_wireless_8k(dev, path, report_id, report_bytes=report_bytes)
                if framed is not None:
                    return framed
                return None
            if vid == VID and pid in WIRELESS_8K_PIDS:
                outcome, direct = self._read_direct(dev, report_id)
                if outcome == "ok":
                    return direct
                if outcome in ("write_error", "asleep"):
                    return None
                self._drain(dev, report_bytes)
                framed = self._read_wireless_8k(dev, path, report_id, report_bytes=report_bytes)
                if framed is not None:
                    return framed
                self._diag.append("VGN V4 direct 64B probe also returned no reply")
                return None
            return self._read_wired(dev, report_id)
        except (OSError, ValueError, hid_guard.HidWriteBlockedError):
            self._diag.append("VGN V4 battery I/O failed; connection unknown")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("HID handle close failed")

    def diagnostics(self) -> List[str]:
        return list(self._diag)

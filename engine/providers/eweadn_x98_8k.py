"""EWEADN / 前行者 X98 Pro / ES98 (372E:106C / 10B0 / 10D5) 2.4G 8K keyboard battery reader (Grade C).

Protocol decoded from official E-HUB WebHID (`hub.eweadn.cn/by/kb/x98/8k/light/`,
`vendor-bytech-*.js`: `getBatteryStatus` -> `protocol.encode(135)`) and
hardware-verified by the community on 2026-12-03 on 372E:106C (45 / 51 / 64 / 99%,
within 1% of official E-HUB):

  * Collection FF60:0061 (MI_02), Report ID 0x09, exact 20-byte Output & Input
    reports (descriptor-proven; 64-byte wired interfaces are never opened).
  * Request body (64 bytes): `09 87 00 00 01 00 00 ... crc`,
    `crc = (255 - (sum(body[:63]) & 0xFF)) & 0xFF`, split into 5 Wireless8K 0x66
    frames (14+14+14+14+8, 8 ms inter-frame gap):
    `[0x09, 0x66, total|(sync&4)<<5, cur|(sync&2)<<6, len|(sync&1)<<7, data, sum]`.
  * Every received 0x66 frame is ACKed with the length bits cleared and the sync
    bit kept (`[0x09, 0x66, total, cur, b3 & 0x80, sum]`); ACKs that preserve the
    length bits leave the receiver retransmitting the same frame forever.
  * Reply body (reassembled 63B or single-report direct 0x09 0x87):
    `87 00 00 01 00 02 <level 1..100> <flags>`, charging = `bool((flags & 0xF0) >> 4)`.
    Level 0 means the keyboard radio is asleep, never a 0% reading.
  * Re-verified 2026-12-07 against the IPI web driver (`qbz.ipigame.cn`) on
    372E:106C "IPI 极光65 Pro" (user hardware test, PR #2200; stays Grade C):
    request prefix 09, 64B body, cleared-length ACK rule above.
  * Resident handle: the receiver only answers inside a live open session, so the
    guarded handle stays open per physical receiver across polls (reopened only on
    identity change or I/O error) and closes cleanly on unplug/shutdown.
"""
from __future__ import annotations

from dataclasses import replace
import re
import time
from typing import Dict, List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

import hid_guard
from battery_hid import report_proof_summary
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x372E
PIDS = {
    0x106C: "EWEADN X98 Pro / IPI 极光65 Pro",
    0x10B0: "EWEADN X98 Pro",
    0x10D5: "EWEADN ES98",  # #2473 Beiying Tech MI_02 FF60:0061 i/o:09=20B; C / 待实机验证
}
COLLECTION = (0xFF60, 0x0061)
REPORT_ID = 0x09
REPORT_BYTES = 20
BODY_BYTES = 64
FRAME_DATA = 14
CMD_BATTERY = 0x87
CMD_PUSH = 0xFE
PUSH_SUB_BATTERY = 0x05
W8K_HEADER = 0x66

FRAME_GAP_S = 0.008
HARVEST_BUDGET_S = 1.8
DRAIN_MAX_READS = 64
HARVEST_MAX_READS = 512


def _valid_parent(physical: object, pid: int) -> bool:
    if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    return re.fullmatch(
        rf"pnp:usb\\vid_372e&pid_{pid:04x}(?:&rev_[0-9a-f]{{4}})?(?:&mi_[0-9a-f]{{2}})?\\[^\\\s]+",
        physical,
        re.I | re.ASCII,
    ) is not None


def matches_collection(info: dict) -> bool:
    return (
        info.get("vendor_id") == VID
        and info.get("product_id") in PIDS
        and (info.get("usage_page"), info.get("usage")) == COLLECTION
    )


def reports_proven(info: dict) -> bool:
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    key = str(REPORT_ID)
    return (
        info.get("input_report_length") == REPORT_BYTES
        and info.get("output_report_length") == REPORT_BYTES
        and isinstance(in_sizes, dict) and in_sizes.get(key) == REPORT_BYTES
        and isinstance(out_sizes, dict) and out_sizes.get(key) == REPORT_BYTES
    )


def calculate_crc(body: bytes) -> int:
    if len(body) != BODY_BYTES:
        raise ValueError("invalid X98 body length")
    return (255 - (sum(body[:BODY_BYTES - 1]) & 0xFF)) & 0xFF


def make_body() -> bytes:
    body = bytearray(BODY_BYTES)
    body[0] = REPORT_ID
    body[1] = CMD_BATTERY
    body[4] = 0x01
    body[BODY_BYTES - 1] = calculate_crc(bytes(body))
    return bytes(body)


def w8k_split(body: bytes, start_sync: int = 0) -> List[Tuple[int, int, bytes]]:
    if not 1 <= len(body) <= BODY_BYTES:
        raise ValueError("invalid X98 body length")
    chunks = [bytes(body[i:i + FRAME_DATA]) for i in range(0, len(body), FRAME_DATA)]
    sync = start_sync & 0x07
    frames: List[Tuple[int, int, bytes]] = []
    for index, chunk in enumerate(chunks, 1):
        sync = (sync + 1) & 0x07
        b1 = (len(chunks) & 0x7F) | ((sync & 0x04) << 5)
        b2 = (index & 0x7F) | ((sync & 0x02) << 6)
        b3 = (len(chunk) & 0x7F) | ((sync & 0x01) << 7)
        raw = bytes((W8K_HEADER, b1, b2, b3)) + chunk
        raw += bytes((sum(raw) & 0xFF,))
        frames.append((sync, index, bytes((REPORT_ID,)) + raw + bytes(REPORT_BYTES - 1 - len(raw))))
    return frames


def w8k_parse(raw: object) -> Optional[Tuple[int, int, bytes, bytes]]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != REPORT_BYTES:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    frame = bytes(raw)
    if frame[0] != REPORT_ID or frame[1] != W8K_HEADER:
        return None
    total, cur, length = frame[2] & 0x7F, frame[3] & 0x7F, frame[4] & 0x7F
    if length > FRAME_DATA or 5 + length >= REPORT_BYTES:
        return None
    if frame[5 + length] != (sum(frame[1:5 + length]) & 0xFF):
        return None
    return cur, total, frame[5:5 + length], frame[1:5]


def w8k_ack(header4: bytes) -> bytes:
    if len(header4) != 4 or header4[0] != W8K_HEADER:
        raise ValueError("invalid X98 Wireless8K frame header")
    head = bytes((header4[0], header4[1], header4[2], header4[3] & 0x80))
    ack = head + bytes((sum(head) & 0xFF,))
    return bytes((REPORT_ID,)) + ack + bytes(REPORT_BYTES - 1 - len(ack))


def parse_body(body: object) -> Optional[Tuple[int, bool]]:
    if not isinstance(body, (bytes, bytearray)) or len(body) < 4:
        return None
    # Passive Wireless8K battery push (FE 05 <level 1..100> <flags>) observed on 372E:106C
    # (Clean-Room reference: BatteryHub v2.6 aula_hero.rs).
    if body[0] == CMD_PUSH and body[1] == PUSH_SUB_BATTERY:
        level, flags = body[2], body[3]
        if not 1 <= level <= 100:
            return None
        return level, bool((flags & 0xF0) >> 4)
    if len(body) not in (BODY_BYTES - 1, BODY_BYTES):
        return None
    if body[0] != CMD_BATTERY or body[1] != 0x00 or body[3] != 0x01 or body[4] != 0x00:
        return None
    if body[5] < 2:
        return None
    level, flags = body[6], body[7]
    if not 1 <= level <= 100:
        return None
    return level, bool((flags & 0xF0) >> 4)


def parse_direct(raw: object) -> Optional[Tuple[int, bool]]:
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 9:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw[:9]):
            return None
    frame = bytes(raw)
    if frame[0] != REPORT_ID or frame[1] != CMD_BATTERY:
        return None
    if frame[3] != 0x00 or frame[4] != 0x01 or frame[6] < 0x02:
        return None
    level, flags = frame[7], frame[8]
    if not 1 <= level <= 100:
        return None
    return level, bool((flags & 0xF0) >> 4)


def _collection_identity(info: dict) -> Tuple[object, ...]:
    return tuple(info.get(k) for k in ("path", "vendor_id", "product_id", "physical_id", "usage_page", "usage"))


def _device_name(pid: int, info: dict) -> str:
    if pid == 0x106C and str((info or {}).get("product_string") or "").strip().casefold() == "x98":
        return "EWEADN X98 Pro"
    return PIDS[pid]


class EweadnX98Provider(Provider):
    name = "eweadn_x98_8k"
    kind = "keyboard"

    def __init__(self):
        self._diag: List[str] = []
        self._handles: Dict[str, Tuple[Tuple[object, ...], object]] = {}
        self._sync: Dict[str, int] = {}
        self._last: Dict[str, DeviceStatus] = {}

    def _release(self, physical: str) -> None:
        entry = self._handles.pop(physical, None)
        if entry is not None:
            _, dev = entry
            try:
                dev.close()
            except OSError:
                self._diag.append("HID handle close failed")

    def close(self) -> None:
        for physical in list(self._handles):
            self._release(physical)

    def __del__(self):
        try:
            self.close()
        except OSError:
            self._diag.append("HID handle close failed")

    def _drain(self, dev) -> None:
        for _ in range(DRAIN_MAX_READS):
            raw = dev.read(REPORT_BYTES, 1)
            if not raw:
                return
            parsed = w8k_parse(raw)
            if parsed is not None:
                dev.write(w8k_ack(parsed[3]))

    def _query_session(self, physical: str, dev) -> Optional[Tuple[int, bool]]:
        self._drain(dev)
        sync = self._sync.get(physical, 0)
        for next_sync, _cur, packet in w8k_split(make_body(), sync):
            written = dev.write(packet)
            if type(written) is not int or written <= 0 or written < len(packet):
                raise OSError("short X98 frame write")
            sync = next_sync
            self._sync[physical] = sync
            time.sleep(FRAME_GAP_S)
        chunks: List[bytes] = []
        deadline = time.monotonic() + HARVEST_BUDGET_S
        for _ in range(HARVEST_MAX_READS):
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                break
            raw = dev.read(REPORT_BYTES, max(1, int(min(remaining, 0.1) * 1000)))
            if not raw:
                continue
            direct = parse_direct(raw)
            if direct is not None:
                return direct
            parsed = w8k_parse(raw)
            if parsed is None:
                continue
            cur, total, data, header4 = parsed
            if 1 <= cur <= 8:
                dev.write(w8k_ack(header4))
            if not data or not 1 <= cur <= total or total > 8:
                continue
            if cur == 1 and data[0] not in (CMD_BATTERY, CMD_PUSH):
                continue
            if cur == 1:
                chunks = []
            if cur != len(chunks) + 1:
                continue
            chunks.append(data)
            if cur == total:
                reading = parse_body(b"".join(chunks))
                chunks = []
                if reading is not None:
                    return reading
        self._diag.append("X98 no battery reply; keyboard likely asleep")
        return None

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            inventory = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("X98 enumeration failed: nothing sent")
            return []

        groups: Dict[Tuple[str, int], List[dict]] = {}
        present_physicals = set()
        for info in inventory:
            if not matches_collection(info):
                continue
            pid = info["product_id"]
            physical = info.get("physical_id")
            if not _valid_parent(physical, pid):
                self._diag.append("X98 USB parent unresolved: nothing sent")
                continue
            present_physicals.add(physical)
            groups.setdefault((physical, pid), []).append(info)

        result: List[DeviceStatus] = []
        for (physical, pid), candidates in sorted(groups.items()):
            if pid == 0x10B0 and all(
                    item.get("input_report_length") == item.get("output_report_length") == 64
                    for item in candidates):
                self._diag.append("跳过有线 64B 接口（仅支持 2.4G 20B Report 09）")
                self._release(physical)
                continue
            if len(candidates) != 1 or not candidates[0].get("path"):
                self._diag.append("X98 FF60:0061 collection missing or ambiguous: nothing sent")
                self._release(physical)
                continue
            info = candidates[0]
            if not reports_proven(info):
                self._diag.append(
                    "X98 report 09/20 unproven"
                    + report_proof_summary(info, "input", include_declared=True)
                    + report_proof_summary(info, "output", include_declared=True)
                    + ": nothing sent"
                )
                self._release(physical)
                continue
            identity = _collection_identity(info)
            entry = self._handles.get(physical)
            if entry is not None and entry[0] != identity:
                self._release(physical)
                entry = None
            if entry is None:
                try:
                    dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
                    try:
                        dev.open_path(info["path"])
                    except (OSError, ValueError):
                        try:
                            dev.close()
                        except OSError:
                            self._diag.append("HID handle close failed")
                        raise
                    self._handles[physical] = (identity, dev)
                except (OSError, ValueError):
                    self._diag.append("X98 receiver handle open failed")
                    if physical in self._last:
                        result.append(replace(
                            self._last[physical], online=False, cached=True,
                            connection_known=False, charging_known=False,
                        ))
                    continue
            dev = self._handles[physical][1]
            try:
                reading = self._query_session(physical, dev)
            except (OSError, ValueError):
                self._diag.append("X98 battery I/O failed; reopening next poll")
                self._release(physical)
                reading = None
            if reading is not None:
                level, charging = reading
                status = DeviceStatus(
                    f"{self.name}:{physical}", _device_name(pid, info), level, charging, True, self.name,
                    kind="keyboard", physical_id=physical,
                    connection_known=True, charging_known=True,
                    wake_on_input=True, verification_level="C",
                )
                self._last[physical] = status
                result.append(status)
            elif physical in self._last:
                result.append(replace(
                    self._last[physical], online=False, cached=True,
                    connection_known=False, charging_known=False,
                ))

        for physical in [p for p in self._handles if p not in present_physicals]:
            self._release(physical)
            self._last.pop(physical, None)
            self._sync.pop(physical, None)
        return result

    def diagnostics(self) -> List[str]:
        return list(self._diag)

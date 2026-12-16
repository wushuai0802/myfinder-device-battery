"""LEOBOG GM3 / AULA SC380 Pro / EWEADN A5 Ultra / RK M30 (258A:0138 SINOWEALTH) reader (Grade C).

Protocol facts restated cleanly from:
- #1476 / #1477 / #963 user hardware captures on LEOBOG GM3 (258A:0138, product
  "Gaming MS ", manufacturer "SINOWEALTH", MI_01 Col07 FF02:0002, Feature report
  0x09 = 520B [ID + 519B payload], 65% verified) and #2925 EWEADN A5 Ultra
  (258A:0138 "Gaming MS", verified signature 04 00 00 00 00 1D on Feature 0x09).
- OpenMouse mouse-protocol sinowealth-520/hid.ts (MIT; AULA SC380 Pro 0x2E,
  LEOBOG GM3 0x22, Royal Kludge M30 0x26 on 258A:0138 FF02:0002 Feature 0x09).

Strict safety gates:
- Exact VID:PID 258A:0138, USB parent pnp:usb\\vid_258a&pid_0138\\*, matching HID path.
- Exact product_string.strip() == "Gaming MS" (never touches MCHOSE G3 "Wireless Mouse"
  or other brands sharing 258A:0138).
- Exact interface 1 (MI_01) and unique collection FF02:0002 with runtime descriptor
  proof of Feature report 0x09 == 520 bytes.
- Read-only 3-command sequence only (never sends 0x04 settings write or 0x44 settings):
  1. 05 01 (len 6) -> verify exact 6-byte model signature in MODEL_SIGNATURES;
     unknown signature stops immediately with zero further commands.
  2. 07 00 (len 1) -> link state (01=online; 00=asleep, stop without battery query).
  3. 09 01 (len 1) -> battery percent (1..100; 0/out-of-range rejected).
- Initial open settle wait (180 ms) avoids empty first replies on hardware.
- Charging state is not exposed by this protocol -> charging_known=False.
"""
from __future__ import annotations

import re
import time
from typing import Dict, List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x258A
PIDS: Dict[int, str] = {
    0x0138: "LEOBOG GM3 / AULA SC380 Pro / EWEADN A5 Ultra / RK M30",
}
COLLECTION = (0xFF02, 0x0002)
INTERFACE = 1
REPORT_ID = 0x09
REPORT_LEN = 520
HEADER_LEN = 8
PRODUCT_NAMES = frozenset({"Gaming MS"})

CMD_IDENTITY = 0x05
CMD_LINK = 0x07
CMD_BATTERY = 0x09

MODEL_SIGNATURES: Dict[Tuple[int, ...], str] = {
    (0x04, 0x00, 0x00, 0x00, 0x00, 0x1D): "EWEADN A5 Ultra",
    (0x04, 0x00, 0x00, 0x00, 0x00, 0x22): "LEOBOG GM3",
    (0x04, 0x00, 0x00, 0x00, 0x00, 0x26): "Royal Kludge M30",
    (0x04, 0x00, 0x00, 0x00, 0x00, 0x2E): "AULA SC380 Pro",
}

OPEN_SETTLE_S = 0.18
CMD_SETTLE_S = 0.03


def _valid_identity(info: dict) -> bool:
    physical = info.get("physical_id")
    path = info.get("path")
    if not isinstance(physical, str) or not physical or physical.casefold().startswith("collection:"):
        return False
    if re.fullmatch(
        r"pnp:usb\\vid_258a&pid_0138(?:&rev_[0-9a-f]{4})?\\[^\\\s]+",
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
    return re.search(r"(?:^|[#\\&])vid_258a&pid_0138(?:$|[#\\&])", path_text, re.I | re.ASCII) is not None


def _product_allowed(info: dict) -> bool:
    product = info.get("product_string")
    return isinstance(product, str) and product.strip() in PRODUCT_NAMES


def _feature_proven(info: dict) -> bool:
    feat_len = info.get("feature_report_length")
    sizes = info.get("feature_report_sizes")
    return (
        type(feat_len) is int
        and feat_len == REPORT_LEN
        and isinstance(sizes, dict)
        and type(sizes.get(str(REPORT_ID))) is int
        and sizes.get(str(REPORT_ID)) == REPORT_LEN
    )


def make_request(command: int, argument: int, length: int) -> List[int]:
    """Build a 520-byte Feature Report 0x09 read-only command frame."""
    if command not in (CMD_IDENTITY, CMD_LINK, CMD_BATTERY):
        raise ValueError("only read-only commands 0x05/0x07/0x09 are permitted")
    if not (0 <= argument <= 0xFF and 1 <= length <= REPORT_LEN - HEADER_LEN):
        raise ValueError("invalid command argument or length")
    header_tail = [command, argument, 0x01, 0x00, length & 0xFF, (length >> 8) & 0xFF]
    checksum = sum(header_tail) & 0xFF
    frame = [REPORT_ID, checksum] + header_tail
    return frame + [0] * (REPORT_LEN - len(frame))


def parse_reply_payload(
    raw: object,
    command: int,
    allowed_arguments: Tuple[int, ...],
    length: int,
) -> Optional[Tuple[int, ...]]:
    """Validate a Feature Report 0x09 reply (exact 520B or actual-length short frame, #2167)."""
    if (not isinstance(raw, (bytes, bytearray, list, tuple))
            or not (HEADER_LEN + length <= len(raw) <= REPORT_LEN)
            or any(type(b) is not int or not 0 <= b <= 255 for b in raw)):
        return None
    if raw[0] != REPORT_ID:
        return None
    if (raw[2] != command
            or raw[3] not in allowed_arguments
            or raw[4] != 0x01
            or raw[5] != 0x00
            or raw[6] != (length & 0xFF)
            or raw[7] != ((length >> 8) & 0xFF)):
        return None
    return tuple(raw[HEADER_LEN:HEADER_LEN + length])


def parse_identity(raw: object) -> Optional[str]:
    payload = parse_reply_payload(raw, CMD_IDENTITY, (0x01,), 6)
    if payload is None:
        return None
    return MODEL_SIGNATURES.get(payload)


def parse_link_online(raw: object) -> Optional[bool]:
    # Hardware capture (#1477) recorded argument byte 0x01 while OpenMouse
    # expects 0x00; accept only those two for CMD_LINK with exact 1-byte payload.
    payload = parse_reply_payload(raw, CMD_LINK, (0x00, 0x01), 1)
    if payload is None or payload[0] not in (0x00, 0x01):
        return None
    return payload[0] == 0x01


def parse_battery(raw: object) -> Optional[int]:
    payload = parse_reply_payload(raw, CMD_BATTERY, (0x01,), 1)
    if payload is None or not 1 <= payload[0] <= 100:
        return None
    return payload[0]


class LeobogGm3Provider(Provider):
    name = "leobog_gm3"

    def __init__(self):
        self._diag: List[str] = []

    def _pick(self, mine: List[dict]) -> Optional[dict]:
        candidates = [
            info for info in mine
            if isinstance(info, dict)
            and (info.get("usage_page"), info.get("usage")) == COLLECTION
            and info.get("interface_number") == INTERFACE
        ]
        if not candidates:
            return None
        if len(candidates) != 1:
            self._diag.append("258A:0138 FF02:0002 collection ambiguous: nothing sent")
            return None
        info = candidates[0]
        if not _product_allowed(info):
            self._diag.append("258A:0138 product string not Gaming MS: nothing sent")
            return None
        if not _valid_identity(info):
            self._diag.append("258A:0138 USB parent or HID path unproven: nothing sent")
            return None
        if not _feature_proven(info):
            self._diag.append("258A:0138 Feature 0x09 (520B) unproven: nothing sent")
            return None
        return info

    def _exchange(self, dev, command: int, argument: int, length: int):
        req = make_request(command, argument, length)
        sent = dev.send_feature_report(req)
        if type(sent) is not int or sent <= 0 or sent < REPORT_LEN:
            self._diag.append(f"258A:0138 cmd {command:02X} short/failed send; no retry")
            return None
        time.sleep(CMD_SETTLE_S)
        raw = dev.get_feature_report(REPORT_ID, REPORT_LEN)
        if not raw:
            return None
        return raw

    def _query(self, info: dict) -> Optional[Tuple[str, int]]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
            dev.open_path(info["path"])
            time.sleep(OPEN_SETTLE_S)
            id_raw = self._exchange(dev, CMD_IDENTITY, 0x01, 6)
            model_name = parse_identity(id_raw)
            if model_name is None:
                sig = parse_reply_payload(id_raw, CMD_IDENTITY, (0x01,), 6)
                if sig is not None:
                    sig_hex = "".join(f"{b:02X}" for b in sig)
                    self._diag.append(f"258A:0138 unverified signature {sig_hex}")
                elif isinstance(id_raw, (bytes, bytearray, list, tuple)) and len(id_raw) >= 4:
                    b0, b2 = id_raw[0], id_raw[2]
                    rid_ok = int(type(b0) is int and (b0 & 0xFF) == REPORT_ID)
                    cmd_ok = int(type(b2) is int and (b2 & 0xFF) == CMD_IDENTITY)
                    self._diag.append(
                        f"258A:0138 id_reply mismatch len={len(id_raw)} rid_ok={rid_ok} cmd_ok={cmd_ok}"
                    )
                else:
                    self._diag.append("258A:0138 id_reply empty/short: stopped")
                return None
            link_raw = self._exchange(dev, CMD_LINK, 0x00, 1)
            linked = parse_link_online(link_raw)
            if linked is False:
                self._diag.append(f"{model_name} asleep/unlinked")
                return None
            if linked is not True:
                self._diag.append(f"{model_name} link state unreadable")
                return None
            batt_raw = self._exchange(dev, CMD_BATTERY, 0x01, 1)
            level = parse_battery(batt_raw)
            if level is None:
                self._diag.append(f"{model_name} battery reply invalid/out of range")
                return None
            return model_name, level
        except (OSError, ValueError):
            self._diag.append("258A:0138 HID I/O failed")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except OSError:
                    self._diag.append("258A:0138 HID handle close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            infos = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("258A:0138 enumeration failed")
            return []
        matching = [
            info for info in infos
            if isinstance(info, dict)
            and info.get("vendor_id") == VID and info.get("product_id") in PIDS
        ]
        if not matching:
            return []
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
            result = self._query(picked)
            if result is None:
                continue
            model_name, level = result
            statuses.append(
                DeviceStatus(
                    f"{self.name}:{physical}",
                    model_name,
                    level,
                    False,
                    True,
                    self.name,
                    kind="mouse",
                    physical_id=physical,
                    connection_known=True,
                    charging_known=False,
                    verification_level="C",
                    model_source=self.name,
                )
            )
        return statuses

    def diagnostics(self) -> List[str]:
        return list(self._diag)

    def reader_diagnostics(self) -> List[str]:
        return list(self._diag)

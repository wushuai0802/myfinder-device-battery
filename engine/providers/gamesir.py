"""GameSir wireless/wired gamepad battery reader (Grade C).

Protocol facts referenced cleanly from BrimDeck (Apache-2.0, GameSir.cs),
ferloom/Wireless-Device-Battery-Monitor (GPL-3.0, src/drivers/gamesir.rs &
gamesir_sapjoy.rs), and cyclone2-linux (no upstream code copied), corroborated
by user diagnostics (#335, #786, #1026, #1503, #1633, #1909):
1. Nova 2 / Nova 2 Lite (3537:1098): FF7A:0001 unnumbered 65-byte reports,
   request `[0x00, 0x01, 0x01, 0x00...]`, reply byte 18 (after stripping leading
   0x00 report ID) = percent 1..100 or 0xFF (charging, percent unknown).
2. Super Nova / NovaPro / Tarantula Pro (3537:103E, 3537:1050, 3537:100E):
   FFA0:0001 with Output report 0x07 (32B) `[0x07, 0x03, 0x0A, 0x01, ...]` and
   Input report 0x06 (64B) `[0x06, len, 0x0A, 0x01, ..., level@13]`.
3. Cyclone 2 / G7 Pro / G7 Pro 8K (3537:0575 requires "cyclone" product string;
   3537:100B, 1035, 10C5, 10C6, 10B7, 10B9, 10C7..10CE, 10FD, 10FE):
   FFF0:0040 with Output report 0x0F (64B) `[0x0F, cmd, ...]` and Input report
   0x12 (64B) `r[35] & 1` charging, `r[36]` percent 0..100.
Only read-only battery status queries are sent; no rumble/profile/mode writes.
"""
from __future__ import annotations

import math
import time
from typing import Dict, List, Optional, Tuple

try:
    import hid
except ImportError:  # pragma: no cover
    hid = None

from hid_guard import open_device as open_hid_device
from topology import physical_groups
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x3537
STATUS_PAD_PID = 0x1098
UNLINKED_NOVA_VISION_PID = 0x2106  # Standby Nova Vision dongle; switches to 0x10BD once paired.
STATUS_PAD_PIDS = {
    0x1098: "GameSir Nova 2",
    0x10BD: "GameSir Nova 2 Lite / Nova Vision",
}
SAPJOY_PIDS = {
    0x100E: "GameSir NovaPro",
    0x103E: "GameSir Super Nova",
    0x1050: "GameSir Tarantula Pro",
}
REPORT12_PIDS: Dict[int, Tuple[str, int]] = {
    0x0575: ("GameSir Cyclone 2", 0x03),
    0x100B: ("GameSir Cyclone 2", 0x03),
    0x1035: ("GameSir G7 Pro 8K", 0xF2),
    0x10C5: ("GameSir G7 Pro 8K", 0xF2),
    0x10C6: ("GameSir G7 Pro 8K", 0xF2),
    0x10B7: ("GameSir G7 Pro", 0x0B),
    0x10B9: ("GameSir G7 Pro", 0x0B),
    0x10C7: ("GameSir G7 Pro", 0x0B),
    0x10C8: ("GameSir G7 Pro", 0x0B),
    0x10C9: ("GameSir G7 Pro", 0x0B),
    0x10CA: ("GameSir G7 Pro", 0x0B),
    0x10CB: ("GameSir G7 Pro", 0x0B),
    0x10CC: ("GameSir G7 Pro", 0x0B),
    0x10CD: ("GameSir G7 Pro", 0x0B),
    0x10CE: ("GameSir G7 Pro", 0x0B),
    0x10FD: ("GameSir G7 Pro", 0x0B),
    0x10FE: ("GameSir G7 Pro", 0x0B),
}
PIDS: Dict[int, str] = {
    0x1098: "GameSir Nova 2",
    0x10BD: "GameSir Nova 2 Lite / Nova Vision",
    0x100E: "GameSir NovaPro",
    0x103E: "GameSir Super Nova",
    0x1050: "GameSir Tarantula Pro",
    0x0575: "GameSir Cyclone 2",
    0x100B: "GameSir Cyclone 2",
    0x1035: "GameSir G7 Pro 8K",
    0x10C5: "GameSir G7 Pro 8K",
    0x10C6: "GameSir G7 Pro 8K",
    0x10B7: "GameSir G7 Pro",
    0x10B9: "GameSir G7 Pro",
    0x10C7: "GameSir G7 Pro",
    0x10C8: "GameSir G7 Pro",
    0x10C9: "GameSir G7 Pro",
    0x10CA: "GameSir G7 Pro",
    0x10CB: "GameSir G7 Pro",
    0x10CC: "GameSir G7 Pro",
    0x10CD: "GameSir G7 Pro",
    0x10CE: "GameSir G7 Pro",
    0x10FD: "GameSir G7 Pro",
    0x10FE: "GameSir G7 Pro",
}

READ_TIMEOUT_MS = 600
MAX_READS = 1000
MAX_DRAIN_READS = 32
CYCLONE2_FALLBACK_CMDS = (0xF2, 0x0B)


def is_cyclone_product(product: object) -> bool:
    return isinstance(product, str) and "cyclone" in product.casefold()


def make_status_pad_request() -> bytes:
    return bytes((0x00, 0x01, 0x01)) + bytes(62)


def parse_status_pad_reply(raw: object) -> Optional[Tuple[Optional[int], bool]]:
    """Parse 3537:1098 status reply into (percent_or_None, charging)."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 19:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    buf = bytes(raw)
    if buf[0] == 0x00 and len(buf) >= 20 and buf[1] == 0x01:
        buf = buf[1:]
    if len(buf) < 19 or buf[0] != 0x01 or not any(buf[2:7]):
        return None
    val = buf[18]
    if val == 0xFF:
        return None, True
    if 1 <= val <= 100:
        return val, False
    return None


def make_sapjoy_request() -> bytes:
    return bytes((0x07, 0x03, 0x0A, 0x01)) + bytes(28)


def parse_sapjoy_reply(raw: object) -> Optional[Tuple[Optional[int], bool]]:
    """Parse 3537:103E/1050/100E Input 0x06 reply into (percent_or_None, charging)."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) < 15:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    buf = bytes(raw)
    if buf[0] != 0x06 or buf[2] != 0x0A or buf[3] != 0x01:
        return None
    val = buf[13]
    if val == 0xFF:
        return None, True
    if val == 0:
        return None
    return min(val, 100), False


def make_report12_request(command: int) -> bytes:
    if command not in (0x03, 0x0B, 0xF2):
        raise ValueError("unexpected GameSir report 0x0F command")
    return bytes((0x0F, command)) + bytes(62)


def parse_report12_reply(raw: object) -> Optional[Tuple[int, bool]]:
    """Parse 64-byte Input 0x12 reply into (percent, charging)."""
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != 64:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    buf = bytes(raw)
    if buf[0] != 0x12 or buf[36] > 100 or not any(buf[1:]):
        return None
    charging = bool(buf[35] & 1)
    # Sleeping/disconnected dongles (e.g. Cyclone 2 switched to DS4 mode, #2210)
    # can return 0% while not charging; reject false 0% unless charging.
    if buf[36] == 0 and not charging:
        return None
    return buf[36], charging


def _proven_status_pad(info: dict) -> bool:
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    return (
        (info.get("usage_page"), info.get("usage")) == (0xFF7A, 0x0001)
        and info.get("input_report_length") == 65
        and info.get("output_report_length") == 65
        and isinstance(in_sizes, dict) and in_sizes.get("0") == 65
        and isinstance(out_sizes, dict) and out_sizes.get("0") == 65
    )


def _proven_sapjoy(info: dict) -> bool:
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    return (
        info.get("usage_page") == 0xFFA0
        and info.get("input_report_length") == 64
        and info.get("output_report_length") == 32
        and isinstance(in_sizes, dict) and in_sizes.get("6") == 64
        and isinstance(out_sizes, dict) and out_sizes.get("7") == 32
    )


def _proven_report12(info: dict) -> bool:
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    return (
        (info.get("usage_page"), info.get("usage")) == (0xFFF0, 0x0040)
        and type(info.get("input_report_length")) is int and info["input_report_length"] >= 64
        and type(info.get("output_report_length")) is int and info["output_report_length"] >= 64
        and isinstance(in_sizes, dict) and in_sizes.get("18") == 64
        and isinstance(out_sizes, dict) and out_sizes.get("15") == 64
    )


class GameSirProvider(Provider):
    name = "gamesir"

    def __init__(self):
        self._diag: List[str] = []

    def _exchange(self, path, request: bytes, read_len: int, parser):
        dev = open_hid_device(self.name, allowed_paths=(path,))
        try:
            dev.open_path(path)
            for _ in range(MAX_DRAIN_READS):
                if not dev.read(read_len, 1):
                    break
            written = dev.write(request)
            if written is not None and (type(written) is not int or written <= 0 or written < len(request)):
                self._diag.append(f"short write ({written}/{len(request)})")
                return None
            deadline = time.monotonic() + READ_TIMEOUT_MS / 1000
            for _ in range(MAX_READS):
                rem = deadline - time.monotonic()
                if rem <= 0:
                    break
                raw = dev.read(read_len, max(1, min(READ_TIMEOUT_MS, math.ceil(rem * 1000))))
                if not raw:
                    break
                parsed = parser(raw)
                if parsed is not None:
                    return parsed
        except (OSError, ValueError) as error:
            self._diag.append(f"hid error: {error}")
        finally:
            try:
                dev.close()
            except OSError:
                self._diag.append("close failed")
        return None

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            all_devices = list(hidlist.enumerate(VID))
        except OSError as error:  # pragma: no cover
            self._diag.append(f"enumerate failed: {error}")
            return []
        infos = [d for d in all_devices if d.get("product_id") in PIDS]
        if any(d.get("product_id") == UNLINKED_NOVA_VISION_PID for d in all_devices) and not any(
            d.get("product_id") == 0x10BD for d in infos
        ):
            self._diag.append("3537:2106 空载接收器未联机（手柄开机联机后将切为 3537:10BD 读取电量）")
        if not infos:
            return []
        out: List[DeviceStatus] = []
        for physical, group in physical_groups(infos).items():
            pid = group[0].get("product_id")
            if pid in STATUS_PAD_PIDS:
                proven = [d for d in group if _proven_status_pad(d) and d.get("path")]
                if len(proven) != 1:
                    self._diag.append(f"3537:{pid:04X} FF7A:0001 65B unproven; skipped")
                    continue
                res = self._exchange(proven[0]["path"], make_status_pad_request(), 65, parse_status_pad_reply)
                if res is None:
                    continue
                level, charging = res
                out.append(DeviceStatus(
                    f"gamesir:{physical}", PIDS[pid], level, charging, True, self.name,
                    kind="gamepad", connection_known=True, charging_known=True,
                    physical_id=physical, verification_level="C",
                    level_unavailable=(level is None),
                ))
            elif pid in SAPJOY_PIDS:
                proven = [d for d in group if _proven_sapjoy(d) and d.get("path")]
                if len(proven) != 1:
                    self._diag.append(f"3537:{pid:04X} FFA0 07/06 unproven; skipped")
                    continue
                res = self._exchange(proven[0]["path"], make_sapjoy_request(), 64, parse_sapjoy_reply)
                if res is None:
                    continue
                level, charging = res
                out.append(DeviceStatus(
                    f"gamesir:{physical}", SAPJOY_PIDS[pid], level, charging, True, self.name,
                    kind="gamepad", connection_known=True, charging_known=True,
                    physical_id=physical, verification_level="C",
                    level_unavailable=(level is None),
                ))
            elif pid in REPORT12_PIDS:
                name, cmd = REPORT12_PIDS[pid]
                if pid == 0x0575 and not any(is_cyclone_product(d.get("product_string")) for d in group):
                    self._diag.append("3537:0575 without Cyclone product name; skipped")
                    continue
                proven = [d for d in group if _proven_report12(d) and d.get("path")]
                if len(proven) != 1:
                    self._diag.append(f"3537:{pid:04X} FFF0:0040 0F/12 unproven; skipped")
                    continue
                res = self._exchange(proven[0]["path"], make_report12_request(cmd), 64, parse_report12_reply)
                if res is None and pid in (0x0575, 0x100B):
                    for alt_cmd in CYCLONE2_FALLBACK_CMDS:
                        if alt_cmd == cmd:
                            continue
                        res = self._exchange(proven[0]["path"], make_report12_request(alt_cmd), 64, parse_report12_reply)
                        if res is not None:
                            break
                if res is None:
                    continue
                level, charging = res
                out.append(DeviceStatus(
                    f"gamesir:{physical}", name, level, charging, True, self.name,
                    kind="gamepad", connection_known=True, charging_known=True,
                    physical_id=physical, verification_level="C",
                ))
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

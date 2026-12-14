"""HyperX Cloud II Wireless over USB/HID, without NGENUITY.

Protocol (Sapd/HeadsetControl's hyperx_cloud_2_wireless device, which lists the
same two product ids):

  * the dongle's vendor collection, usage page 0xFF90 / usage 0x0303. It has to be
    picked by usage: HeadsetControl gives interface 0 for it while a dongle here
    reports it on interface 3, and the same dongle carries four collections on
    that interface (000c, ff00, ff90, ffc0), so taking the first one would talk to
    the wrong endpoint.
  * request: 52 bytes, 06 ff bb <cmd> 00 ...   (0x06 is the report id)
  * reply:   20 bytes, its first four bytes echo the request: 06 ff bb <cmd>
      cmd 02, battery:  reply[7] = percent, reply[5..6] = millivolts
      cmd 03, charging: reply[4] == 1 means charging

A reply that does not echo the command is ignored, and a level above 100 is
refused rather than shown as a made-up number.
"""
from __future__ import annotations

import time
from typing import List, Optional

try:
    import hid
except ImportError:              # pragma: no cover
    hid = None

import hid_guard
from rate_gate import ReceiverRateGate
from . import hidlist
from .base import DeviceStatus, Provider, hexdump, log

HYPERX_VID = 0x03F0
USAGE_PAGE = 0xFF90
USAGE = 0x0303

CMD_LEVEL = 0x02
CMD_CHARGING = 0x03
LEVEL_INDEX = 0x07
CHARGING_INDEX = 0x04

WRITE_TIMEOUT = 0.1          # HeadsetControl waits 100 ms between request and read
READ_TIMEOUT_MS = 1000
REPLY_LEN = 20

# Cloud II Wireless (0x0696 older / 0x018B newer) and Cloud Stinger 2 Wireless (0x0D93, #2016).
# Protocol corroborated across HeadsetControl (GPL-3.0), HyperBatteryMonitor (MIT,
# Devices/CloudStinger2WirelessDevice.cs), and BatteryHub (GPL-3.0, hyperx_legacy.rs).
PIDS = {
    0x0696: "HyperX Cloud II Wireless",
    0x018B: "HyperX Cloud II Wireless",
    0x0C8C: "HyperX Cloud Flight (PlayStation)",
    0x0D93: "HyperX Cloud Stinger 2 Wireless",
}
RATE_GATED_PIDS = frozenset({0x0C8C, 0x0D93})
SHORT_REQUEST_PIDS = frozenset({0x0C8C, 0x0D93})
SHORT_REQUEST_LEN = 20
DEFAULT_REQUEST_LEN = 52


def make_request(cmd: int, length: int = DEFAULT_REQUEST_LEN) -> List[int]:
    if type(length) is not int or length < 5 or length > 64:
        length = DEFAULT_REQUEST_LEN
    return [0x06, 0xFF, 0xBB, cmd] + [0x00] * (length - 4)


def parse_level(r) -> Optional[int]:
    if not r or len(r) <= LEVEL_INDEX:
        return None
    if list(r[:4]) != [0x06, 0xFF, 0xBB, CMD_LEVEL]:
        return None
    level = r[LEVEL_INDEX]
    return level if 0 <= level <= 100 else None


def parse_charging(r) -> Optional[bool]:
    if not r or len(r) <= CHARGING_INDEX:
        return None
    if list(r[:4]) != [0x06, 0xFF, 0xBB, CMD_CHARGING]:
        return None
    return r[CHARGING_INDEX] == 1


def _valid_path(path) -> Optional[bytes]:
    if not isinstance(path, (bytes, bytearray)) or not path:
        return None
    raw = bytes(path)
    if b"\x00" in raw:
        return None
    return raw


def _fmt_u16(val) -> str:
    return f"{val:04x}" if type(val) is int else str(val)


class HyperXProvider(Provider):
    name = "hyperx"

    def __init__(self):
        self._diag: List[str] = []
        self._rate_gate = ReceiverRateGate()

    def _pick(self, infos: List[dict]) -> Optional[dict]:
        """The battery collection by usage page/usage. Without it nothing is written:
        the other collections on that interface are not the battery endpoint, so the
        probe only lists what the dongle offers."""
        valid = [d for d in infos if isinstance(d, dict)]
        for d in valid:
            up = d.get("usage_page")
            u = d.get("usage")
            if type(up) is int and type(u) is int and (up, u) == (USAGE_PAGE, USAGE):
                return d
        offered = ", ".join(f"{_fmt_u16(d.get('usage_page'))}:{_fmt_u16(d.get('usage'))}" for d in valid)
        self._diag.append(f"  no usage {USAGE_PAGE:04x}:{USAGE:04x} collection (found: {offered})")
        return None

    def _request_length(self, pid: int, info: dict) -> int:
        out_len = info.get("output_report_length")
        if type(out_len) is int and 5 <= out_len <= 64:
            return out_len
        return SHORT_REQUEST_LEN if pid in SHORT_REQUEST_PIDS else DEFAULT_REQUEST_LEN

    def _query(self, path: bytes, cmd: int, request_len: int = DEFAULT_REQUEST_LEN) -> Optional[List[int]]:
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
        except (OSError, IOError, ValueError, hid_guard.HidWriteBlockedError) as e:
            self._diag.append(f"  open: {e}")
            return None
        try:
            dev.open_path(path)
        except (OSError, IOError, ValueError) as e:
            self._diag.append(f"  open: {e}")
            return None
        try:
            req = make_request(cmd, request_len)
            written = dev.write(req)
            if type(written) is not int or written < len(req) - 1:
                self._diag.append(f"  cmd {cmd:02x}: short write ({written!r}/{len(req)})")
                return None
            time.sleep(WRITE_TIMEOUT)
            r = dev.read(REPLY_LEN, READ_TIMEOUT_MS)
            if not r:
                self._diag.append(f"  cmd {cmd:02x}: no reply")
                return None
            self._diag.append(f"  cmd {cmd:02x} reply: {hexdump(r)}")
            return list(r)
        except (OSError, IOError, ValueError, hid_guard.HidWriteBlockedError) as e:
            self._diag.append(f"  cmd {cmd:02x} error: {e}")
            return None
        finally:
            try:
                dev.close()
            except (OSError, ValueError) as e:
                self._diag.append(f"  close: {e}")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            infos = hidlist.enumerate(HYPERX_VID)
        except Exception as e:  # pragma: no cover
            log.warning("hid.enumerate(hyperx): %s", e)
            return []
        if not infos:
            return []
        out = []
        seen = set()
        for pid in PIDS:
            mine = []
            for d in infos:
                if not isinstance(d, dict):
                    continue
                if type(d.get("product_id")) is not int or d["product_id"] != pid:
                    continue
                path = _valid_path(d.get("path"))
                if path is None or path in seen:
                    continue
                mine.append(d)
            if not mine:
                continue
            d = self._pick(mine)
            if d is None:
                continue
            path = _valid_path(d.get("path"))
            if path is None:
                continue
            seen.add(path)
            name = PIDS[pid]
            req_len = self._request_length(pid, d)
            self._diag.append(f"[HyperX] pid={pid:04x} '{name}' "
                              f"iface={d.get('interface_number')} "
                              f"{_fmt_u16(d.get('usage_page'))}:{_fmt_u16(d.get('usage'))}")
            if pid in RATE_GATED_PIDS:
                slot_id = f"hyperx:{pid:04x}:{d.get('physical_id') or path}"
                def _query_gated(p_path=path, rlen=req_len, p=pid, n=name):
                    lv = parse_level(self._query(p_path, CMD_LEVEL, rlen))
                    if lv is None:
                        return None
                    chg = parse_charging(self._query(p_path, CMD_CHARGING, rlen))
                    return DeviceStatus(
                        f"hyperx:{p:04x}", n, lv, bool(chg), True,
                        "hyperx", kind="headset", charging_known=chg is not None,
                    )
                status = self._rate_gate.run(slot_id, _query_gated)
                if status is not None:
                    out.append(status)
                continue
            level = parse_level(self._query(path, CMD_LEVEL, req_len))
            if level is None:
                continue
            charging = parse_charging(self._query(path, CMD_CHARGING, req_len))
            out.append(DeviceStatus(f"hyperx:{pid:04x}", name, level, bool(charging), True,
                                    "hyperx", kind="headset", charging_known=charging is not None))
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

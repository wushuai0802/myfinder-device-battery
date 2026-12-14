"""HyperX Cloud III Wireless over USB/HID, without NGENUITY.

Protocol (LennardKittner/HyperHeadset's cloud_iii_wireless device, which lists these two
product ids and was written from the vendor's own traffic):

  * the dongle's vendor collection, usage page 0xFF13 / usage 0x0001. It has to be picked
    by usage: the same interface also carries the consumer-control (000c) and telephony
    (000b) collections, which are not the battery endpoint.
  * request: 62 bytes, 66 <cmd> 00 ...   (0x66 is the report id)
      cmd 0x89, battery
      cmd 0x8A, charging
  * reply: 62 bytes starting with 0x66, whose second byte is either the command echo or
    the matching response id:
      0x89 / 0x0D  battery:  reply[4] is the percent, but only when reply[2] or reply[3]
                   is non-zero - the reference treats an all-zero state as no reading yet
      0x8A / 0x0C  charging: reply[2] = 0 not charging, 1 charging, 2 fully charged,
                   anything else an error; the two non-zero cases mean on the cable
  * on Windows some HyperX dongles accept these packets as feature reports only: write()
    fails with "Incorrect function" (ERROR_INVALID_FUNCTION) and the reference falls back
    to send_feature_report, so this does too. The diagnostics say which path was used,
    because that is the difference between a reading and none at all.

The Cloud II Core Wireless (03F0:0995 its dongle, 03F0:0795 the second mode the same
reporter's diagnostics show) speaks the same exchange, decoded from his own USBPcap
capture of NGENUITY in #155: NGENUITY wrote `66 89` to interface 3 as a 62-byte output
report and the dongle answered `66 89 0e d7 30 ...` (48 %), and `66 8a` was answered
`66 8a 00 00` (off the cable) - same report id, same commands, same vendor collection as
the Cloud III Wireless. The plain output report is what NGENUITY itself uses here, so
write() is the path in use; the feature fallback stays for the dongles that need it.
Both of its ids can answer in the same poll - the reporter's test-build diagnostics show
the same level and charging state on 0995 and 0795 at once while charging - so each
model's readings are merged into one icon and the charging one wins, the same rule the
ASUS provider uses for a mouse answering on its cable and receiver.

A reply that does not carry the expected command or response id is ignored, and a level
above 100 is refused rather than shown as a made-up number.
"""
from __future__ import annotations

import time
from typing import Dict, List, Optional, Tuple

try:
    import hid
except ImportError:              # pragma: no cover
    hid = None

import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider, hexdump, log

HP_VID = 0x03F0
USAGE_PAGE = 0xFF13
USAGE = 0x0001

REPORT_ID = 0x66
CMD_BATTERY = 0x89
RESP_BATTERY = 0x0D
CMD_CHARGING = 0x8A
RESP_CHARGING = 0x0C

PACKET_LEN = 62
READ_LEN = 64
READ_ATTEMPTS = 16
MAX_EMPTY_READS = 4
DRAIN_MAX_READS = 16
BATTERY_RETRY_ATTEMPTS = 2
TRANSIENT_MISS_GRACE = 2
_MISS_SEVERITY = {
    "no_reply": 0,
    "open_failed": 1,
    "write_failed": 2,
    "invalid_reply": 3,
    "explicit_offline": 4,
}
READ_TIMEOUT_MS = 200
WRITE_PAUSE = 0.1                  # the reference waits between request and read

# Cloud III Wireless. 0x05B7 is the dongle here, 0x0C9D the other id the reference lists.
# 0x0FCC uses the same exchange, user-verified in #186 (90%, not charging).
# Cloud II Core Wireless (#155): 0x0995 is its dongle (the one in the capture), 0x0795 the
# second mode the reporter's diagnostics show - same vendor collection, same exchange.
PIDS = {
    0x05B7: "HyperX Cloud III Wireless",
    0x0C9D: "HyperX Cloud III Wireless",
    0x0FCC: "HyperX Cloud III Wireless",
    0x069F: "HyperX Cloud II Core Wireless",
    0x0795: "HyperX Cloud II Core Wireless",
    0x0995: "HyperX Cloud II Core Wireless",
}

# One headset, two connection ids, one icon. The value keeps the icon's key stable:
# the wireless id is what almost every user runs, and a changed key would throw away
# the icon settings a user already made. Both ids of one model can answer in the same
# poll (#155's diagnostics show the Cloud II Core on 0995 and 0795 at once while
# charging), so per model the readings merge and the charging one wins - the same rule
# the ASUS provider uses for a mouse answering on its cable and receiver.
CANONICAL = {
    0x05B7: 0x05B7, 0x0C9D: 0x05B7,     # Cloud III Wireless (0C9D is its alternate id)
    0x0FCC: 0x05B7,                     # #186: same headset and icon
    0x069F: 0x0995,                     # Cloud II Core Wireless alternate dongle (ferloom/hyperx_legacy)
    0x0995: 0x0995, 0x0795: 0x0995,     # Cloud II Core Wireless and its charging mode
}

# The two error spellings Windows gives when the dongle wants a feature report.
_FEATURE_ONLY = ("incorrect function", "0x00000001")


def make_request(cmd: int) -> List[int]:
    return [REPORT_ID, cmd] + [0x00] * (PACKET_LEN - 2)


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path
    if isinstance(path, str):
        return bool(path.strip()) and "\x00" not in path
    return False


def parse_battery(r) -> Optional[int]:
    if not isinstance(r, (bytes, bytearray, list, tuple)) or len(r) <= 4:
        return None
    if not isinstance(r, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in r[:5]):
            return None
    if r[0] != REPORT_ID or r[1] not in (CMD_BATTERY, RESP_BATTERY):
        return None
    if r[2] == 0 and r[3] == 0:
        return None                       # the reference's "no reading yet" case
    level = r[4]
    return int(level) if 0 <= level <= 100 else None


def parse_charging(r) -> Optional[bool]:
    if not isinstance(r, (bytes, bytearray, list, tuple)) or len(r) <= 2:
        return None
    if not isinstance(r, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in r[:3]):
            return None
    if r[0] != REPORT_ID or r[1] not in (CMD_CHARGING, RESP_CHARGING):
        return None
    state = r[2]
    if state == 0:
        return False
    if state in (1, 2):                   # charging, fully charged
        return True
    return None                           # the reference's error value: no claim either way


def _cache_id(info: dict) -> str:
    phys = info.get("physical_id")
    if isinstance(phys, str) and phys.strip():
        return phys.strip().casefold()
    path = info.get("path")
    if isinstance(path, (bytes, bytearray)):
        return bytes(path).hex()
    return str(path or "")


class HyperXCloud3Provider(Provider):
    name = "hyperx_cloud3"

    def __init__(self):
        self._diag: List[str] = []
        self._last: Dict[Tuple[int, str], Tuple[int, bool, Optional[bool], str, str]] = {}
        self._misses: Dict[Tuple[int, str], int] = {}

    def _pick(self, infos: List[dict]) -> Optional[dict]:
        """The battery collection by usage page/usage. Without it nothing is written: the
        other collections on that interface are consumer control and telephony."""
        for d in infos:
            if not isinstance(d, dict):
                continue
            up = d.get("usage_page")
            us = d.get("usage")
            if (type(up) is int and type(us) is int
                    and (up, us) == (USAGE_PAGE, USAGE)
                    and _valid_path(d.get("path"))):
                return d
        offered = ", ".join(
            f"{(d.get('usage_page') if type(d.get('usage_page')) is int else 0):04x}:"
            f"{(d.get('usage') if type(d.get('usage')) is int else 0):04x}"
            for d in infos
            if isinstance(d, dict)
        )
        self._diag.append(f"  no usage {USAGE_PAGE:04x}:{USAGE:04x} collection (found: {offered})")
        return None

    @staticmethod
    def _error(dev) -> str:
        """hidapi's text for the last failure (on Windows, the system error message)."""
        try:
            return str(dev.error() or "")
        except Exception:
            return ""

    def _write(self, dev, packet: List[int]) -> bool:
        """write() first, then the feature-report fallback some dongles need on Windows.
        cython-hidapi returns -1 from write() and send_feature_report() on failure rather
        than raising, so a negative result counts as a failure, with dev.error() as its
        text. Some builds raise instead; both paths end up in the same check."""
        try:
            n = dev.write(packet)
            if type(n) is int and n >= len(packet):
                return True
            err = f"-> {n} {self._error(dev)}".rstrip()
        except (OSError, IOError, ValueError, hid_guard.HidWriteBlockedError) as e:
            err = str(e)
        if not any(s in err.lower() for s in _FEATURE_ONLY):
            self._diag.append(f"  write: {err}")
            return False
        self._diag.append(f"  write: {err} -> retrying as a feature report")
        try:
            n = dev.send_feature_report(packet)
            if type(n) is not int or n < len(packet):
                self._diag.append(f"  feature report -> {n} {self._error(dev)}".rstrip())
                return False
            self._diag.append("  feature report accepted")
            return True
        except (OSError, IOError, ValueError, hid_guard.HidWriteBlockedError) as e2:
            self._diag.append(f"  feature report: {e2}")
            return False

    def _drain(self, dev) -> bool:
        if not hasattr(getattr(dev, "_inner", dev), "set_nonblocking"):
            return True
        restore_ok = True
        try:
            enabled = dev.set_nonblocking(True)
            if type(enabled) is int and enabled < 0:
                self._diag.append(f"  drain skipped: set_nonblocking failed ({enabled})")
                return True
            for _ in range(DRAIN_MAX_READS):
                if not dev.read(READ_LEN):
                    break
        except (OSError, ValueError) as e:
            self._diag.append(f"  drain skipped: {e}")
        finally:
            try:
                restored = dev.set_nonblocking(False)
                if type(restored) is int and restored < 0:
                    self._diag.append(f"  restore blocking skipped: {restored}")
                    restore_ok = False
            except (OSError, ValueError) as e:
                self._diag.append(f"  restore blocking skipped: {e}")
                restore_ok = False
        return restore_ok

    def _query_ex(self, path: bytes, cmd: int, expected: tuple) -> Tuple[Optional[List[int]], str]:
        """Send one command and return `(reply, outcome)`."""
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
        except (OSError, IOError, ValueError, hid_guard.HidWriteBlockedError) as e:
            self._diag.append(f"  open: {e}")
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("  close failed")
            return None, "open_failed"
        try:
            if not self._drain(dev):
                return None, "write_failed"
            if not self._write(dev, make_request(cmd)):
                return None, "write_failed"
            time.sleep(WRITE_PAUSE)
            empty_reads = 0
            saw_explicit_offline = None
            saw_invalid_reply = None
            for _ in range(READ_ATTEMPTS):
                raw = dev.read(READ_LEN, READ_TIMEOUT_MS)
                if not isinstance(raw, (bytes, bytearray, list, tuple)):
                    empty_reads += 1
                    if empty_reads >= MAX_EMPTY_READS:
                        break
                    continue
                r = list(raw)
                if not r:
                    empty_reads += 1
                    if empty_reads >= MAX_EMPTY_READS:
                        break
                    continue
                if len(r) > 1 and type(r[0]) is int and type(r[1]) is int and r[0] == REPORT_ID and r[1] in expected:
                    self._diag.append(f"  cmd {cmd:02x} reply: {hexdump(r, 8)}")
                    if cmd == CMD_BATTERY:
                        if (len(r) > 3 and type(r[2]) is int and type(r[3]) is int
                                and r[2] == 0 and r[3] == 0):
                            # Dongles may echo `66 89 00 00` before the RF battery frame arrives;
                            # keep reading this window before treating it as powered off.
                            saw_explicit_offline = r
                            continue
                        if parse_battery(r) is None:
                            # Keep reading the window in case a valid RF frame follows a bad echo.
                            saw_invalid_reply = r
                            continue
                    return r, "ok"
                self._diag.append(f"  cmd {cmd:02x} ignored: {hexdump(r, 8)}")
            if saw_explicit_offline is not None:
                return saw_explicit_offline, "explicit_offline"
            if saw_invalid_reply is not None:
                return saw_invalid_reply, "invalid_reply"
            self._diag.append(f"  cmd {cmd:02x}: no reply carrying "
                              f"{'/'.join(f'{e:02x}' for e in expected)}")
            return None, "no_reply"
        except (OSError, IOError, ValueError, hid_guard.HidWriteBlockedError) as e:
            self._diag.append(f"  cmd {cmd:02x} error: {e}")
            return None, "write_failed"
        finally:
            try:
                dev.close()
            except (OSError, ValueError):
                self._diag.append("  close failed")

    def _query(self, path: bytes, cmd: int, expected: tuple) -> Optional[List[int]]:
        """Send one command and return the first reply carrying the echo or response id."""
        reply, _ = self._query_ex(path, cmd, expected)
        return reply

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        try:
            infos = hidlist.enumerate(HP_VID) or []
        except Exception as e:  # pragma: no cover
            log.warning("hid.enumerate(hyperx cloud iii): %s", e)
            return []
        found: Dict[int, Tuple[int, bool, Optional[bool], str, str, str]] = {}
        present_keys = set()
        miss_by_canon: Dict[int, List[Tuple[str, str, str, str]]] = {}
        seen = set()
        for pid in PIDS:
            mine = [
                d for d in infos
                if isinstance(d, dict)
                and (d.get("vendor_id") is None or (type(d.get("vendor_id")) is int and d["vendor_id"] == HP_VID))
                and type(d.get("product_id")) is int and d["product_id"] == pid
                and _valid_path(d.get("path"))
                and d["path"] not in seen
            ]
            if not mine:
                continue
            d = self._pick(mine)
            if d is None:
                continue
            seen.add(d["path"])
            name = PIDS[pid]
            canon = CANONICAL.get(pid, pid)
            phys = d.get("physical_id") or ""
            cid = _cache_id(d)
            present_keys.add((canon, cid))
            up = d.get("usage_page") if type(d.get("usage_page")) is int else 0
            us = d.get("usage") if type(d.get("usage")) is int else 0
            self._diag.append(f"[HyperX] pid={pid:04x} '{name}' "
                              f"iface={d.get('interface_number')} "
                              f"{up:04x}:{us:04x}")
            raw_battery = None
            outcome = "no_reply"
            seen_explicit_offline = None
            was_online = any(k[0] == canon for k in self._last)
            for attempt in range(BATTERY_RETRY_ATTEMPTS):
                raw_battery, outcome = self._query_ex(
                    d["path"], CMD_BATTERY, (CMD_BATTERY, RESP_BATTERY)
                )
                if outcome == "ok":
                    seen_explicit_offline = None
                    break
                if outcome == "explicit_offline":
                    seen_explicit_offline = raw_battery
                # Re-verify an online -> explicit_offline transition once in case a sleepy
                # receiver echoed `66 89 00 00` on the first request without waking RF yet.
                should_retry = outcome == "no_reply" or (outcome == "explicit_offline" and was_online)
                if not should_retry or attempt + 1 >= BATTERY_RETRY_ATTEMPTS:
                    break
            if outcome in ("no_reply", "invalid_reply") and seen_explicit_offline is not None:
                # Never overwrite verified explicit_offline evidence with a silent/invalid retry miss.
                raw_battery, outcome = seen_explicit_offline, "explicit_offline"
            level = parse_battery(raw_battery)
            if level is None:
                final_outcome = outcome if outcome != "ok" else "invalid_reply"
                miss_by_canon.setdefault(canon, []).append((final_outcome, name, phys, cid))
                continue
            raw_charging, _ = self._query_ex(
                d["path"], CMD_CHARGING, (CMD_CHARGING, RESP_CHARGING)
            )
            charging = parse_charging(raw_charging)
            chg_known = charging is not None
            prev = found.get(canon)
            if prev is None:
                found[canon] = (level, bool(charging), chg_known, name, phys, cid)
            else:
                if charging and not prev[1]:
                    found[canon] = (level, bool(charging), chg_known, name, phys, cid)
                self._diag.append("  two connection ids answered; one icon")
        for key in list(self._last):
            if key not in present_keys:
                self._last.pop(key, None)
                self._misses.pop(key, None)
        out = []
        for canon, (level, charging, chg_known, name, phys, cid) in found.items():
            key = (canon, cid)
            for stale_key in [k for k in self._last if k[0] == canon and k != key]:
                self._last.pop(stale_key, None)
                self._misses.pop(stale_key, None)
            self._last[key] = (level, charging, chg_known, name, phys)
            self._misses.pop(key, None)
            out.append(DeviceStatus(
                f"hyperx:{canon:04x}", name, level, charging, True,
                "hyperx", kind="headset", physical_id=phys,
                connection_known=True, charging_known=chg_known,
            ))
        for canon, entries in miss_by_canon.items():
            if canon in found:
                for _outcome, _name, _phys, cid in entries:
                    self._misses.pop((canon, cid), None)
                continue
            worst = max(_MISS_SEVERITY.get(o, 0) for o, _n, _p, _c in entries)
            kept = False
            if worst == 0:
                for _outcome, name, phys, cid in entries:
                    key = (canon, cid)
                    if key in self._last and self._misses.get(key, 0) < TRANSIENT_MISS_GRACE:
                        misses = self._misses.get(key, 0) + 1
                        self._misses[key] = misses
                        last_level, last_chg, last_chg_known, last_name, last_phys = self._last[key]
                        self._diag.append(
                            f"  transient no reply ({misses}/{TRANSIENT_MISS_GRACE}); "
                            f"keeping {last_level}% cached online"
                        )
                        out.append(DeviceStatus(
                            f"hyperx:{canon:04x}", last_name or name, last_level, last_chg, True,
                            "hyperx", kind="headset", cached=True, physical_id=phys or last_phys,
                            connection_known=False, charging_known=last_chg_known,
                        ))
                        kept = True
                        break
            if not kept:
                if worst == _MISS_SEVERITY["explicit_offline"]:
                    for outcome, name, phys, cid in entries:
                        if outcome == "explicit_offline":
                            last_entry = self._last.get((canon, cid))
                            out.append(DeviceStatus(
                                f"hyperx:{canon:04x}",
                                (last_entry[3] if last_entry else "") or name,
                                None,
                                False,
                                False,
                                "hyperx",
                                kind="headset",
                                physical_id=phys or (last_entry[4] if last_entry else ""),
                                connection_known=True,
                                charging_known=False,
                            ))
                            break
                for _outcome, _name, _phys, cid in entries:
                    self._last.pop((canon, cid), None)
                    self._misses.pop((canon, cid), None)
        return out

    def diagnostics(self) -> List[str]:
        return list(self._diag)

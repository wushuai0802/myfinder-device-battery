"""LAMZU mice on their CompX/Aurora 64B Feature 0 transport (0x373E & 0x37B0).

Source: Sheroune/lamzu-battery-monitory (MIT), Quitsoon/gnome-shell-extension-lamzu-battery
(MIT), anany1702/lamzu-ctl (MIT), and OpenMouse-Project/mouse-protocol (`src/lamzu/index.ts`,
`docs/lamzu-inca-testing.md`; MIT, protocol facts & product IDs restated cleanly, no code copied).
Both 0x373E (Maya X / Maya X V2) and Lamzu's own 0x37B0 (Aurora line: Inca, Maya, Thorn, Paro,
Tachi, Atlantis OG Champion / Mini, Orcus, LX11, Aurora receivers) share the identical vendor
collection (interface 2, usage page 0xFFFF, 64B/65B Feature report 0):

    request   feature report 0, 64 bytes: 00 00 02 02 00 83 00 ...
    reply     feature report 0:           a1 00 02 02 00 83 <charging> <battery %>

Nothing else is ever written to the mouse during battery polling. DFU bootloaders
(`0x0002`, `0x0004`, `0x0008`, `0x000A` under `0x37B0`) are intentionally excluded.
DPI write eligibility remains scoped strictly to 0x373E (Maya X) until 0x37B0 DPI flash
layouts are separately hardware-verified.
"""
from __future__ import annotations

import math
import re
import time
from typing import Dict, FrozenSet, List, Optional, Tuple

try:
    import hid
except ImportError:              # pragma: no cover
    hid = None

import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider, hexdump, log
from .wlmouse import (
    QUERY,
    _dpi_token,
    compx_dpi_state,
    compx_set_device_dpi,
    parse_feature,
)

LAMZU_VID = 0x373E
LAMZU_AURORA_VID = 0x37B0
LAMZU_VIDS = (LAMZU_VID, LAMZU_AURORA_VID)
DONGLE = 0x001E
WIRED = 0x001C
PIDS = {DONGLE: "dongle", WIRED: "cable"}
NAME = "LAMZU Maya X"

# Clean-room runtime ID map from OpenMouse `src/lamzu/index.ts` and #2898 (`37B0:0015`).
# DFU bootloader IDs (0x0002, 0x0004, 0x0008, 0x000A under 0x37B0) are deliberately omitted.
IDENTITIES: Dict[Tuple[int, int], str] = {
    (LAMZU_VID, 0x0016): "LAMZU Maya X V2",
    (LAMZU_VID, 0x001C): NAME,
    (LAMZU_VID, 0x001D): NAME,
    (LAMZU_VID, 0x001E): NAME,
    (LAMZU_AURORA_VID, 0x0001): "LAMZU Aurora 8K Receiver",
    (LAMZU_AURORA_VID, 0x0003): "LAMZU Aurora 1K Receiver",
    (LAMZU_AURORA_VID, 0x0005): "LAMZU Tachi",
    (LAMZU_AURORA_VID, 0x0007): "LAMZU Paro Aurora",
    (LAMZU_AURORA_VID, 0x0009): "LAMZU Inca 8K",
    (LAMZU_AURORA_VID, 0x000B): "LAMZU Tachi",
    (LAMZU_AURORA_VID, 0x000C): "LAMZU Tachi",
    (LAMZU_AURORA_VID, 0x000D): "LAMZU Paro Aurora",
    (LAMZU_AURORA_VID, 0x000E): "LAMZU Paro Aurora",
    (LAMZU_AURORA_VID, 0x000F): "LAMZU Inca 8K",
    (LAMZU_AURORA_VID, 0x0010): "LAMZU Inca 8K",
    (LAMZU_AURORA_VID, 0x0011): "LAMZU Maya",
    (LAMZU_AURORA_VID, 0x0013): "LAMZU Maya",
    (LAMZU_AURORA_VID, 0x0015): "LAMZU Maya",
    (LAMZU_AURORA_VID, 0x0017): "LAMZU Thorn",
    (LAMZU_AURORA_VID, 0x0019): "LAMZU Thorn",
    (LAMZU_AURORA_VID, 0x001B): "LAMZU Thorn",
    (LAMZU_AURORA_VID, 0x001C): "LAMZU Tachi Lite",
    (LAMZU_AURORA_VID, 0x001E): "LAMZU Tachi Lite",
    (LAMZU_AURORA_VID, 0x001F): "LAMZU Maya X V2",
    (LAMZU_AURORA_VID, 0x0021): "LAMZU Thorn V2",
    (LAMZU_AURORA_VID, 0x0023): "LAMZU Thorn V2",
    (LAMZU_AURORA_VID, 0x0025): "LAMZU Atlantis OG Champion",
    (LAMZU_AURORA_VID, 0x0027): "LAMZU Atlantis OG Champion",
    (LAMZU_AURORA_VID, 0x0028): "LAMZU Atlantis Mini",
    (LAMZU_AURORA_VID, 0x002A): "LAMZU Atlantis Mini",
    (LAMZU_AURORA_VID, 0x002B): "LAMZU Atlantis Mini",
    (LAMZU_AURORA_VID, 0x002C): "LAMZU Maya M",
    (LAMZU_AURORA_VID, 0x002E): "LAMZU Maya M / Thorn V2",
    (LAMZU_AURORA_VID, 0x0030): "LAMZU Thorn V2",
    (LAMZU_AURORA_VID, 0x0032): "LAMZU Thorn V2",
    (LAMZU_AURORA_VID, 0x0034): "LAMZU DM198",
    (LAMZU_AURORA_VID, 0x0036): "LAMZU Aurora 8K Receiver",
    (LAMZU_AURORA_VID, 0x0038): "LAMZU DM198_OP",
    (LAMZU_AURORA_VID, 0x003A): "LAMZU Maya X",
    (LAMZU_AURORA_VID, 0x003B): "LAMZU Maya X",
    (LAMZU_AURORA_VID, 0x003C): "LAMZU Maya",
    (LAMZU_AURORA_VID, 0x003E): "LAMZU Atlantis Mini",
    (LAMZU_AURORA_VID, 0x003F): "LAMZU Atlantis Mini",
    (LAMZU_AURORA_VID, 0x0040): "LAMZU Thorn V2",
    (LAMZU_AURORA_VID, 0x0042): "LAMZU Orcus",
    (LAMZU_AURORA_VID, 0x0044): "LAMZU Maya X",
    (LAMZU_AURORA_VID, 0x0046): "LAMZU Mini",
    (LAMZU_AURORA_VID, 0x0048): "LAMZU Aurora 8K Receiver",
    (LAMZU_AURORA_VID, 0x0050): "LAMZU Maya",
    (LAMZU_AURORA_VID, 0x0052): "LAMZU Maya M",
    (LAMZU_AURORA_VID, 0x0054): "LAMZU Mini",
    (LAMZU_AURORA_VID, 0x0056): "LAMZU Orcus V2",
    (LAMZU_AURORA_VID, 0x0058): "LAMZU LX11",
    (LAMZU_AURORA_VID, 0x005A): "LAMZU Inca V2",
}

WIRED_IDENTITIES: FrozenSet[Tuple[int, int]] = frozenset({
    (LAMZU_VID, WIRED),
    (LAMZU_AURORA_VID, 0x0005),
    (LAMZU_AURORA_VID, 0x0007),
    (LAMZU_AURORA_VID, 0x0009),
    (LAMZU_AURORA_VID, 0x0011),
    (LAMZU_AURORA_VID, 0x0017),
    (LAMZU_AURORA_VID, 0x001C),
    (LAMZU_AURORA_VID, 0x001F),
    (LAMZU_AURORA_VID, 0x0021),
    (LAMZU_AURORA_VID, 0x0025),
    (LAMZU_AURORA_VID, 0x0028),
    (LAMZU_AURORA_VID, 0x002C),
    (LAMZU_AURORA_VID, 0x0030),
    (LAMZU_AURORA_VID, 0x0034),
    (LAMZU_AURORA_VID, 0x0038),
    (LAMZU_AURORA_VID, 0x003A),
    (LAMZU_AURORA_VID, 0x003C),
    (LAMZU_AURORA_VID, 0x003E),
    (LAMZU_AURORA_VID, 0x0040),
    (LAMZU_AURORA_VID, 0x0042),
    (LAMZU_AURORA_VID, 0x0044),
    (LAMZU_AURORA_VID, 0x0046),
    (LAMZU_AURORA_VID, 0x0050),
    (LAMZU_AURORA_VID, 0x0052),
    (LAMZU_AURORA_VID, 0x0056),
    (LAMZU_AURORA_VID, 0x0058),
    (LAMZU_AURORA_VID, 0x005A),
})

_SHARED_RECEIVER_IDENTITIES: FrozenSet[Tuple[int, int]] = frozenset({
    (LAMZU_AURORA_VID, 0x0001),
    (LAMZU_AURORA_VID, 0x0003),
    (LAMZU_AURORA_VID, 0x0036),
    (LAMZU_AURORA_VID, 0x0048),
})

INTERFACE = 2                    # the vendor collection is on interface 2 ...
USAGE_PAGE = 0xFFFF              # ... with usage page 0xFFFF

REPLY_TRIES = 10                 # get the reply up to 10 times, 50 ms apart
ASLEEP_KEEP = 300                # s, as in the WLmouse and G-Wolves providers

Reading = Tuple[int, bool]


def _logical_key(vid: int, pid: int, model_name: str) -> str:
    if vid == LAMZU_VID and pid in PIDS:
        return "lamzu"
    if (vid, pid) in _SHARED_RECEIVER_IDENTITIES:
        return f"lamzu:aurora_{vid:04x}_{pid:04x}"
    slug = re.sub(r"[^a-z0-9]+", "_", model_name.casefold()).strip("_")
    return f"lamzu:{slug or f'{vid:04x}_{pid:04x}'}"


def _monotonic_now() -> float:
    fn = getattr(time, "monotonic", None)
    return fn() if fn is not None else time.time()


def _valid_path(path: object) -> bool:
    if isinstance(path, bytes):
        return bool(path) and b"\x00" not in path
    if isinstance(path, str):
        return bool(path.strip()) and "\x00" not in path
    return False


def _fmt_u16(value: object) -> str:
    return f"{value:04x}" if type(value) is int and 0 <= value <= 0xFFFF else "????"


def vendor_collection(ifaces: List[dict]) -> Optional[dict]:
    """The one collection the request may go to: interface 2, usage page 0xFFFF."""
    for d in ifaces:
        if not isinstance(d, dict):
            continue
        iface = d.get("interface_number")
        up = d.get("usage_page")
        flen = d.get("feature_report_length")
        if (type(iface) is int and iface == INTERFACE
                and type(up) is int and up == USAGE_PAGE
                and (flen is None or (type(flen) is int and flen == 65))
                and _valid_path(d.get("path"))):
            return d
    return None


def _dpi_eligible(info: dict) -> bool:
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    iface = info.get("interface_number")
    up = info.get("usage_page")
    flen = info.get("feature_report_length")
    return (
        type(vid) is int and vid == LAMZU_VID
        and type(pid) is int and pid in PIDS
        and type(iface) is int and iface == INTERFACE
        and type(up) is int and up == USAGE_PAGE
        and isinstance(info.get("physical_id"), str)
        and bool(info["physical_id"])
        and info.get("modelSource", info.get("model_source")) != "pack"
        and (flen is None or (type(flen) is int and flen == 65))
        and _valid_path(info.get("path"))
    )


def _capture_dpi(info: Optional[dict]) -> Tuple[Optional[dict], Optional[dict]]:
    if not info or not _dpi_eligible(info) or hid is None:
        return None, None
    dev = None
    try:
        dev = hid_guard.open_device("lamzu", allowed_paths=(info["path"],))
        dev.open_path(info["path"])
        view, target, _ = compx_dpi_state(dev, info, "lamzu")
        return view, target if view["canSet"] else None
    except (OSError, ValueError, RuntimeError, TypeError, KeyError, IndexError, hid_guard.HidWriteBlockedError):
        return None, None
    finally:
        if dev is not None:
            try:
                dev.close()
            except (OSError, ValueError):
                pass


def set_device_dpi(inventory, target, value, expected_dpi, target_token):
    return compx_set_device_dpi(
        inventory, target, value, expected_dpi, target_token,
        provider_name="lamzu", eligible_fn=_dpi_eligible,
    )


class LamzuProvider(Provider):
    name = "lamzu"

    def set_device_dpi(self, inventory, target, value, expected_dpi, target_token):
        return set_device_dpi(inventory, target, value, expected_dpi, target_token)

    def __init__(self):
        self._diag: List[str] = []
        self._last: Optional[Tuple[int, bool, float]] = None
        self._last_by_key: Dict[str, Tuple[int, bool, float]] = {}

    def _read(self, path: bytes) -> Optional[Reading]:
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
        except (OSError, ValueError, hid_guard.HidWriteBlockedError) as e:
            self._diag.append(f"    open: {e}")
            return None
        try:
            frame = [0x00] + QUERY + [0x00] * (64 - len(QUERY))
            try:
                written = dev.send_feature_report(frame)
            except (OSError, ValueError, hid_guard.HidWriteBlockedError) as e:
                self._diag.append(f"    send: {e}")
                return None
            if type(written) is not int or written <= 0 or written < 64:
                self._diag.append(f"    send short/failed: {written}")
                return None
            for _ in range(REPLY_TRIES):
                time.sleep(0.05)
                try:
                    resp = dev.get_feature_report(0, 65)
                except (OSError, ValueError, hid_guard.HidWriteBlockedError):
                    resp = None
                batt, chg = parse_feature(resp)
                if batt is not None:
                    self._diag.append(f"    reply: {hexdump(resp, 12)}")
                    return batt, bool(chg)
            self._diag.append("    no a1 reply to request 0x83 (mouse asleep or off)")
            return None
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    self._diag.append("    close failed")

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        if hid is None:
            return []
        infos: List[dict] = []
        seen_entries = set()
        for vid in LAMZU_VIDS:
            try:
                rows = hidlist.enumerate(vid)
            except Exception as e:  # pragma: no cover
                log.warning("hid.enumerate(lamzu %04x): %s", vid, e)
                continue
            if not rows:
                continue
            for entry in rows:
                if not isinstance(entry, dict):
                    continue
                epath = entry.get("path")
                if epath is not None and not isinstance(epath, (bytes, str)):
                    continue
                evid = entry.get("vendor_id")
                epid = entry.get("product_id")
                eiface = entry.get("interface_number")
                eup = entry.get("usage_page")
                eusage = entry.get("usage")
                if any(v is not None and type(v) is not int for v in (evid, epid, eiface, eup, eusage)):
                    continue
                marker = (epath, evid, epid, eiface, eup, eusage)
                if marker not in seen_entries:
                    seen_entries.add(marker)
                    infos.append(entry)

        by_key: Dict[str, Dict[Tuple[int, int], List[dict]]] = {}
        key_names: Dict[str, str] = {}
        for d in infos:
            vid = d.get("vendor_id")
            if vid is None:
                vid = LAMZU_VID
            if type(vid) is not int or vid not in LAMZU_VIDS:
                continue
            pid = d.get("product_id")
            if type(pid) is not int:
                continue
            identity = (vid, pid)
            model_name = IDENTITIES.get(identity)
            if model_name is None:
                continue
            key = _logical_key(vid, pid, model_name)
            key_names[key] = model_name
            by_key.setdefault(key, {}).setdefault(identity, []).append(d)
        if not by_key:
            return []

        statuses: List[DeviceStatus] = []
        for key, groups in by_key.items():
            model_name = key_names[key]
            winning_reading: Optional[Reading] = None
            winning_info: Optional[dict] = None
            winning_identity: Optional[Tuple[int, int]] = None
            # The cable first: it charges, and the dongle has nothing to add then.
            for identity in sorted(groups, key=lambda vp: vp not in WIRED_IDENTITIES):
                vid, pid = identity
                transport = "cable" if identity in WIRED_IDENTITIES else PIDS.get(pid, "dongle")
                prod = groups[identity][0].get("product_string")
                prod_str = prod.strip() if isinstance(prod, str) else ""
                self._diag.append(
                    f"[Lamzu] {vid:04x}:{pid:04x} ({transport}) '{prod_str}'"
                )
                d = vendor_collection(groups[identity])
                if d is None:
                    self._diag.append(
                        f"  no interface {INTERFACE} collection with usage page "
                        f"{USAGE_PAGE:04x} (Feature 65B): nothing sent"
                    )
                    continue
                self._diag.append(
                    f"  iface={d.get('interface_number')} usage="
                    f"{_fmt_u16(d.get('usage_page'))}:{_fmt_u16(d.get('usage'))}"
                )
                res = self._read(d["path"])
                if res is not None:
                    winning_reading = res
                    winning_info = d
                    winning_identity = identity
                    break

            is_legacy_maya_x = winning_identity in ((LAMZU_VID, DONGLE), (LAMZU_VID, WIRED))
            if winning_reading is not None:
                batt, chg = winning_reading
                now = _monotonic_now()
                if math.isfinite(now):
                    self._last_by_key[key] = (batt, chg, now)
                    if key == "lamzu":
                        self._last = (batt, chg, now)
                dpi, dpi_target = (
                    _capture_dpi(winning_info)
                    if getattr(self, "_read_dpi_enabled", True)
                    else (None, None)
                )
                statuses.append(
                    DeviceStatus(
                        key,
                        model_name,
                        batt,
                        chg,
                        True,
                        "lamzu",
                        kind="mouse",
                        dpi=dpi,
                        dpi_target=dpi_target,
                        verification_level="" if is_legacy_maya_x else "C",
                    )
                )
                continue

            cached = self._last if key == "lamzu" else self._last_by_key.get(key)
            now = _monotonic_now()
            if cached and math.isfinite(now) and math.isfinite(cached[2]) and 0 <= now - cached[2] < ASLEEP_KEEP:
                only_legacy = all(id_ in ((LAMZU_VID, DONGLE), (LAMZU_VID, WIRED)) for id_ in groups)
                statuses.append(
                    DeviceStatus(
                        key,
                        model_name,
                        cached[0],
                        cached[1],
                        False,
                        "lamzu",
                        kind="mouse",
                        verification_level="" if only_legacy else "C",
                    )
                )
        return statuses

    def diagnostics(self) -> List[str]:
        return list(self._diag)

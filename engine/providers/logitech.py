"""Logitech wireless mice, keyboards and headsets over HID++ 2.0. Works alongside G HUB.

HID++ is Logitech's own protocol. Logitech documents it and Solaar implements it.

Where the app finds a device:
  * Receivers (Lightspeed, Unifying, Bolt, Nano): the vendor collections ff00:0001
    ("short" reports, 7 bytes) and ff00:0002 ("long" reports, 20 bytes). The devices
    paired to the receiver are in slots 1..6.
  * A mouse or keyboard on its USB cable: the same two collections, slot 0xFF.
  * Headsets: only a long collection, slot 0xFF. It is ff43:0202 for most models;
    the G535 puts it on its consumer collection 000c:0001 (HeadsetControl).

How the app talks to a device:
  * request:  11 <slot> <feature index> <function << 4 | swid> <params...>
  * the root feature (index 0): function 0 finds the index of a feature,
    function 1 is a "ping" (is a device in this slot?)
  * error reply:  10 <slot> 8f <feature index> <function|swid> <error code> ...
                  11 <slot> ff <feature index> <function|swid> <error code> ...
    error code 0x08: the slot is empty
    error code 0x09 / 0x04: a device is paired, but it is off or out of range
    error code 0x01: the device speaks the older HID++ 1.0 (read through registers, below)
  * a paired device that is asleep does not answer at all

Features the app reads (the first battery feature that the device has):
  * 0x1004 unified battery, fn 1: <percent> <level flags> <chargingStatus> <externalPower> ...
      0 discharging, 1 charging, 2 slow charging, 3 complete (FULL), 4 charging error
  * 0x1000 battery status,  fn 0: <percent> <next level> <status>
      0 discharging, 1 charging, 2 almost full, 3 full, 4 slow charging (Solaar)
  * 0x1001 battery voltage, fn 0: <mV hi> <mV lo> <flags>, flags bit 7 = charging
  * 0x1F20 ADC measurement (headsets), fn 0: <mV hi> <mV lo> <flags>,
      flags bit 0 = headset connected, bit 1 = charging. An error reply means the
      headset is connected but inactive.
  * 0x0005 device name (fn 0 length, fn 1 characters, fn 2 device type)
  * 0x0003 device information, fn 0: <entities> <unit id: 4 bytes> ...

Devices without a feature table are read through the old HID++ 1.0 registers
instead, with a short report 10 <slot> 81 <register>:
  * 0x0D charge:  <percent> .. <status: 30 discharging, 50 recharging, 90 full>
  * 0x07 status:  <level 7 full / 5 good / 3 low / 1 critical> <charging byte>
    (the byte's 0x21 flag = recharging, the 0x22 flag = full on the charger)
Registers are only ever read, and only when no 2.0 feature answered.

Device controls (`DeviceStatus.controls`, changed only through `set_control`):
  * 0x8060 report rate, fn 0: <bitmap: bit i = i + 1 ms>, fn 1: <current ms>, fn 2 sets <ms>
  * 0x8061 extended report rate, fn 1 <link>: <mask hi> <mask lo>, fn 2 <link>: <rate index>,
      fn 3 sets <rate index>; index 0..6 = 125..8000 Hz, link 0 = cable, 1 = radio
  * 0x8100 onboard profiles, see PROFILE_FN_* below
A poll only reads these. Protocol facts: OpenMouse mouse-protocol @ da38edb5 (AGPL-3.0:
src/drivers/logitech/onboard-profiles.ts, hidpp.ts, docs/logitech-onboard-profiles.md),
0x8060/0x8061 function numbers also in Solaar settings_templates.py. Written independently.
"""
from __future__ import annotations

import hashlib
import json
import re
import time
from datetime import datetime, timezone
from typing import Dict, List, Optional, Set, Tuple

import hid

import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider, hexdump, log

LOGITECH_VID = 0x046D
# our "software id" marks the replies to our own requests. It changes with each
# request (0x0A..0x0F), so a late reply to an earlier request never matches.
SWIDS = (0x0A, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F)
TIMEOUT = 0.6
PING_TIMEOUT = 2.0       # a dozing radio takes up to ~0.5 s to answer the first request
ASLEEP_KEEP = 300        # how long a silent device keeps its (greyed-out) icon, s

F_ROOT, F_INFO, F_NAME = 0x0000, 0x0003, 0x0005
F_UNIFIED, F_STATUS, F_VOLTAGE, F_ADC = 0x1004, 0x1000, 0x1001, 0x1F20
BATTERY_FEATURES = (F_UNIFIED, F_STATUS, F_VOLTAGE, F_ADC)
F_DPI = 0x2201
# 0x2202 is *Extended* Adjustable DPI (X/Y + lift-off; OpenMouse FEATURE.extendedDpi,
# Solaar EXTENDED_ADJUSTABLE_DPI), not pointer speed (0x2205). It is deliberately not
# read or written here: only 0x2201 and the read-only 0x8100 profile sector are used.
F_EXTENDED_DPI = 0x2202
F_PROFILES = 0x8100
F_REPORT_RATE, F_EXTENDED_REPORT_RATE = 0x8060, 0x8061
RATE_HZ = (125, 250, 500, 1000, 2000, 4000, 8000)     # 0x8061 rate index -> Hz
RATE_MS = {1: 1000, 2: 500, 4: 250, 8: 125}           # 0x8060 interval, ms -> Hz
RATE_SETTLE = 2.0        # a radio link can take a moment to run at the new rate, s
WEB_DRIVER_URL, WEB_DRIVER_LABEL = "https://control.openmouse.app/", "OpenMouse"
# Historic model list, kept for reference only. Since the beta it is no longer a gate:
# any mouse with a live unit id and a readable 0x2201 gets the volatile DPI control.
GPW_DPI_MODELS = {(0xC547, "PRO X Wireless")} | {
    (pid, "G Pro Wireless Gaming Mouse")
    for pid in (0xC539, 0xC53A, 0xC53D, 0xC53F, 0xC541, 0xC545, 0xC547, 0xC54D)
}
QUICK_DPI = (400, 800, 1600, 3200)
DPI_MIN, DPI_MAX = 50, 65535

# 0x8100 ONBOARD PROFILES. Function numbers (OpenMouse PROFILE_FN @ 93c4cc6,
# libratbag src/hidpp20.c): 0 getInfo, 1 setMode, 2 getMode, 3 setCurrentProfile,
# 4 getCurrentProfile, 5 memoryRead, 6 memoryAddrWrite, 7 memoryWrite,
# 8 memoryWriteEnd, 11 getCurrentDPIIndex, 12 setCurrentDPIIndex.
# Function 1 is sent only by set_control("set_onboard_mode"); directory sector 0 is read,
# NEVER written.
PROFILE_FN_INFO, PROFILE_FN_SET_MODE, PROFILE_FN_GET_MODE, PROFILE_FN_SET_CURRENT = 0, 1, 2, 3
PROFILE_FN_GET_CURRENT, PROFILE_FN_MEMORY_READ = 4, 5
PROFILE_FN_MEMORY_ADDR_WRITE, PROFILE_FN_MEMORY_WRITE, PROFILE_FN_MEMORY_WRITE_END = 6, 7, 8
PROFILE_FN_GET_DPI_INDEX, PROFILE_FN_SET_DPI_INDEX = 11, 12
PROFILE_MODE_ONBOARD, PROFILE_MODE_HOST = 1, 2
# profile formats whose layout was confirmed on a real, CRC-valid sector (OpenMouse
# VERIFIED_FORMATS): the v1 scalar DPI table, and the v6 X/Y/lift-off table. Format 6 comes
# from a G309 dump, 5 and 10 from two G502 X PLUS dumps.
PROFILE_FORMATS_V1, PROFILE_FORMATS_V6 = (2, 3, 4, 5, 10), (6, 7, 8)
# Known from one or two dumps only: also need a getInfo reply with a believable geometry.
PROFILE_FORMATS_FEW_DUMPS = (5, 6, 10)
# Format 10 keeps X in the v1 table and Y in a table of its own (5 x LE16)
PROFILE_Y_TABLE = {10: 0x56}
PROFILE_SLOTS = 5              # DPI stages in one profile
PROFILE_MAX_SECTOR = 5         # writable profile sectors are 1..5; sector n is profile slot n
ONBOARD_TTL = 60         # how long a decoded profile sector is reused, s

# HID++ 1.0 battery registers, for devices without a feature table (Solaar's
# hidpp10): read with a short report, tried in this order when nothing else
# answered. Never written.
REG_BATTERY_CHARGE, REG_BATTERY_STATUS = 0x0D, 0x07
# register 0x07's level byte -> (approximate percent, word); Solaar's table
STATUS_LEVELS = {7: (90, "full"), 5: (50, "good"), 3: (20, "low"), 1: (5, "critical")}

# HID++ error codes (Solaar: lib/logitech_receiver/hidpp10_constants.py, class ErrorCode)
ERR_OLD_PROTOCOL = 0x01      # "invalid sub id": a HID++ 1.0 device answered
ERR_CONNECT_FAIL = 0x04
ERR_EMPTY_SLOT = 0x08        # "unknown device"
ERR_UNREACHABLE = 0x09       # "resource error": paired, but switched off

# receiver product ids, from Solaar (base_usb.py): Bolt, Unifying, Nano, Lightspeed.
# A product string with "receiver" in it also counts, for receivers not in this list.
RECEIVERS = {
    0xC548,                                                  # Bolt
    0xC52B, 0xC532,                                          # Unifying
    0xC52F, 0xC518, 0xC51A, 0xC51B, 0xC521, 0xC525, 0xC526,  # Nano
    0xC52E, 0xC531, 0xC534, 0xC535, 0xC537,
    0xC539, 0xC53A, 0xC53D, 0xC53F, 0xC541, 0xC545, 0xC547,  # Lightspeed
    0xC54D, 0xC54F,
}

# HID++ 2.0-only passthrough Lightspeed dongles (Solaar PR #3352 @ cbeaca92) and
# matching wired USB direct mode (#256, 046D:C0A9 "X3 SUPERSTRIKE"):
# expose FF43:0301 (short 0x10 / 7B) and FF43:0302 (long 0x11 / 20B) rather
# than FF00:0001/0002, and reject HID++ 1.0 registers. The dongle (0xC54F)
# addresses its paired mouse on index 1; the wired mouse (0xC0A9) answers on 0xFF.
PASSTHROUGH_RECEIVERS = {0xC54F}
PASSTHROUGH_WIRED = {0xC0A9}
PASSTHROUGH_PIDS = PASSTHROUGH_RECEIVERS | PASSTHROUGH_WIRED
PASSTHROUGH_COLLECTIONS = {(0xFF43, 0x0301): 1, (0xFF43, 0x0302): 2}
PASSTHROUGH_REPORTS = {1: ("16", 7), 2: ("17", 20)}
# Logitech Bluetooth HID++ 2.0 devices (0xB000..0xBFFF, e.g. G603 0xB01C #1380,
# 0xB015 #1474, K251 0xB397 #1470) expose HID++ 2.0 Long Report (0x11 / 20B)
# on FF43:0202 and answer directly on device index 0xFF (no HID++ 1.0 registers).
BT_HIDPP_COLLECTION = (0xFF43, 0x0202)


def _is_bt_hidpp_pid(pid: int) -> bool:
    return type(pid) is int and 0xB000 <= pid <= 0xBFFF

# headsets with HID++ battery (feature 0x1F20), from HeadsetControl's device list.
# The value is the name to show when the headset does not report one.
HEADSETS = {
    0x0A66: "Logitech G533",
    0x0AC4: "Logitech G535",
    0x0A5C: "Logitech G633",
    0x0A89: "Logitech G635",
    0x0A5B: "Logitech G933",
    0x0A87: "Logitech G935",
    0x0AB5: "Logitech G733",
    0x0AFE: "Logitech G733",
    0x0B1F: "Logitech G733",
    0x0AA7: "Logitech G PRO",
    0x0AAA: "Logitech G PRO X",
    0x0ABA: "Logitech G PRO X",
    0x0AFB: "Logitech G PRO X 2",
    0x0AFC: "Logitech G PRO X 2",
}
# headsets whose long collection is not ff43:0202 (usage page, usage)
HEADSET_COLLECTION = {0x0AC4: (0x000C, 0x0001)}

# 0x0005 device type -> DeviceStatus.kind
KINDS = {0: "keyboard", 2: "keyboard", 3: "mouse", 4: "mouse", 5: "mouse"}

# Li-ion discharge curve used by Solaar, mV -> %
VOLTAGE_CURVE = ((4186, 100), (4067, 90), (3989, 80), (3922, 70), (3859, 60), (3811, 50),
                 (3778, 40), (3751, 30), (3717, 20), (3671, 10), (3646, 5), (3579, 2), (3500, 0))

# Per-headset Li-ion discharge curves independently restated from HeadsetControl
# (lib/devices/protocols/logitech_calibrations.hpp, #4679).
HEADSET_CURVE_G633 = ((4100, 100), (3950, 80), (3850, 60), (3750, 40),
                      (3650, 20), (3500, 10), (3300, 5), (3150, 0))
HEADSET_CURVE_G533 = ((4200, 100), (3850, 50), (3790, 30), (3750, 20), (3680, 5), (3330, 0))
HEADSET_CURVE_G535 = ((4175, 100), (3817, 50), (3766, 30), (3730, 20), (3664, 5), (3310, 0))
HEADSET_CURVE_GPRO = ((4150, 100), (3830, 50), (3780, 30), (3740, 20), (3670, 5), (3320, 0))
HEADSET_CURVE_DEFAULT = ((4100, 100), (3850, 50), (3780, 30), (3730, 20), (3650, 5), (3300, 0))
HEADSET_VOLTAGE_CURVES = {
    0x0A5C: HEADSET_CURVE_G633,  # G633
    0x0A89: HEADSET_CURVE_G633,  # G635
    0x0A5B: HEADSET_CURVE_G633,  # G933
    0x0A87: HEADSET_CURVE_G633,  # G935 / G933s
    0x0AB5: HEADSET_CURVE_G633,  # G733
    0x0AFE: HEADSET_CURVE_G633,  # G733
    0x0B1F: HEADSET_CURVE_G633,  # G733
    0x0A66: HEADSET_CURVE_G533,  # G533
    0x0AC4: HEADSET_CURVE_G535,  # G535
    0x0AA7: HEADSET_CURVE_GPRO,  # G PRO
    0x0AAA: HEADSET_CURVE_GPRO,  # G PRO X
    0x0ABA: HEADSET_CURVE_GPRO,  # G PRO X
    0x0AFB: HEADSET_CURVE_GPRO,  # G PRO X 2
    0x0AFC: HEADSET_CURVE_GPRO,  # G PRO X 2
}
ADC_CHARGE_HOLD_JUMP = 15
ADC_CHARGE_HOLD_MAX_AGE_S = 600.0
ADC_CHARGE_RATE_S_PER_PCT = 75.0

# battery status values that mean "on the charger" for 0x1000 BATTERY_STATUS
ON_CHARGER = (1, 2, 3, 4)
# 0x1004 UNIFIED_BATTERY chargingStatus: 0 discharging, 1 charging, 2 slow charging,
# 3 complete/full (counts as charging only while externalPower byte p[3]==1 and at full level),
# 4 charging error (not charging).
UNIFIED_ACTIVE_CHARGING = (1, 2)
UNIFIED_CHARGING_COMPLETE = 3

# 0x1004 without a percentage: the level flags give an approximate level (Solaar)
APPROX_LEVELS = {8: (90, "full"), 4: (50, "good"), 2: (20, "low"), 1: (5, "critical")}


def _monotonic_now() -> float:
    fn = getattr(time, "monotonic", None)
    return fn() if fn is not None else time.time()


def voltage_to_percent(mv: int, curve=VOLTAGE_CURVE) -> int:
    if mv >= curve[0][0]:
        return 100
    for (hi_mv, hi_p), (lo_mv, lo_p) in zip(curve, curve[1:]):
        if mv >= lo_mv:
            return round(lo_p + (mv - lo_mv) * (hi_p - lo_p) / (hi_mv - lo_mv))
    return 0


def parse_battery(feature: int, p, pid: Optional[int] = None) -> Tuple[Optional[int], bool, str]:
    """(level, on the charger, approximate text) from the params of a battery reply.
    A full battery that is still on the charger counts as charging.
    Level None: no valid reading (for 0x1F20 also: the headset is off).
    The text is set only when the device gives an approximate level, not a percentage."""
    if not isinstance(p, (bytes, bytearray, list, tuple)) or len(p) < 3:
        return None, False, ""
    if feature == F_UNIFIED:
        status = p[2]
        # HID++ 0x1004 external power: 0 none, 1 wired, 2 wireless (POWERPLAY). A full mouse
        # on either charger stays "charging" so the UI shows 已充满 and the full reminder fires;
        # unplugged (0) never sticks on charging (#2924/#2926).
        ext_power = len(p) >= 4 and p[3] in (1, 2)
        if status in UNIFIED_ACTIVE_CHARGING:
            charging = True
        elif status == UNIFIED_CHARGING_COMPLETE:
            charging = ext_power and p[0] in (0, 100)
        else:
            charging = False
        if 0 < p[0] <= 100:
            return p[0], charging, ""
        if p[0] == 0 and p[1] in APPROX_LEVELS:
            level, word = APPROX_LEVELS[p[1]]
            return level, charging, f"about {level}% ({word})"
        return None, False, ""
    if feature == F_STATUS:
        return (p[0] if 0 < p[0] <= 100 else None), p[2] in ON_CHARGER, ""
    if feature in (F_VOLTAGE, F_ADC):
        mv = (p[0] << 8) | p[1]
        if feature == F_ADC and not p[2] & 0x01:      # headset not connected
            return None, False, ""
        if mv < 2500:                                 # not a real battery voltage
            return None, False, ""
        if feature == F_VOLTAGE:
            if p[2] & 0x80:
                status_code = p[2] & 0x07
                if status_code == 1:                  # HID++ 0x1001 ChargeStatus FULL
                    return 100, True, "estimated from voltage"
                if status_code == 2:                  # HID++ 0x1001 ChargeStatus NOT_CHARGING
                    return voltage_to_percent(mv), False, "estimated from voltage"
                # Active/slow/unknown external power: terminal voltage reaches ~4.2V
                # long before 100% SoC; do not report 100% until firmware sets FULL (1).
                return min(voltage_to_percent(mv), 99), True, "estimated from voltage"
            return voltage_to_percent(mv), False, "estimated from voltage"
        charging = bool(p[2] & 0x02)
        curve = HEADSET_VOLTAGE_CURVES.get(pid, HEADSET_CURVE_DEFAULT) if pid is not None else VOLTAGE_CURVE
        level = voltage_to_percent(mv, curve)
        return (min(level, 99) if charging else level), charging, "estimated from voltage"
    return None, False, ""


def parse_register_battery(reg: int, p) -> Tuple[Optional[int], bool, str]:
    """(level, charging, approximate text) from a HID++ 1.0 battery register.

    Mirrored from Solaar (hidpp10.parse_battery_status). Register 0x07 carries
    a discrete level (7 full ... 1 critical) beside a charging byte; register
    0x0D a percentage and a status whose top nibble is 30 discharging, 50
    recharging, 90 full. Nothing is claimed when the bytes do not fit.
    """
    if not isinstance(p, (bytes, bytearray, list, tuple)):
        return None, False, ""
    if reg == REG_BATTERY_CHARGE:
        if len(p) < 3:
            return None, False, ""
        charge = p[0]
        if not 0 < charge <= 100:
            return None, False, ""
        return charge, p[2] & 0xF0 in (0x50, 0x90), ""
    if reg == REG_BATTERY_STATUS:
        if len(p) < 2:
            return None, False, ""
        status_byte, charging_byte = p[0], p[1]
        charging = charging_byte & 0x21 == 0x21 or charging_byte & 0x22 == 0x22
        if status_byte in STATUS_LEVELS:
            level, word = STATUS_LEVELS[status_byte]
            return level, charging, f"about {level}% ({word})"
        return None, charging, ""     # a charging notification without a level
    return None, False, ""


class _Channel:
    """The HID++ collections of one receiver, cabled device or headset dongle."""

    def __init__(self, short_path: Optional[bytes], long_path: bytes):
        self.devs = []
        self.error = False       # the last request got an error reply (not a timeout)
        self.error_code = 0      # the error code of that reply
        self._swid = 0
        self.last_reply_length = 0
        self._feat_cache = {}
        self.long = hid_guard.open_device("logitech", allowed_paths=(long_path,))
        long_opened = False
        try:
            self.long.open_path(long_path)
            long_opened = True
            nb = self.long.set_nonblocking(True)
            if type(nb) is int and nb < 0:
                raise OSError(f"set_nonblocking failed: {nb}")
        except Exception:
            if long_opened:
                try:
                    self.long.close()
                except (OSError, ValueError):
                    pass
            raise
        self.devs.append(self.long)
        if short_path:           # a receiver sends its error replies as short reports
            s = None
            short_opened = False
            try:
                s = hid_guard.open_device("logitech", allowed_paths=(short_path,))
                s.open_path(short_path)
                short_opened = True
                nb = s.set_nonblocking(True)
                if type(nb) is int and nb < 0:
                    raise OSError(f"set_nonblocking failed: {nb}")
                self.devs.append(s)
            except (OSError, IOError, ValueError):
                if short_opened and s is not None:
                    try:
                        s.close()
                    except (OSError, ValueError):
                        pass

    def close(self):
        for d in self.devs:
            try:
                d.close()
            except (OSError, ValueError):
                pass

    def request(self, idx: int, feat: int, func: int, params=(),
                timeout: float = TIMEOUT) -> Optional[List[int]]:
        """Params of the reply, or None on an error reply (self.error set) or timeout."""
        self.error, self.error_code = False, 0
        self.last_reply_length = 0
        self._swid = (self._swid + 1) % len(SWIDS)
        fn = (func << 4) | SWIDS[self._swid]
        req = [0x11, idx, feat, fn] + list(params)
        frame = req + [0] * (20 - len(req))
        written = self.long.write(frame)
        if written is not None and (type(written) is not int or written <= 0 or written < len(frame)):
            return None
        start = _monotonic_now()
        end = start + timeout
        while True:
            now = _monotonic_now()
            if now < start or now >= end:
                break
            for d in self.devs:
                r = d.read(64)
                if not r or len(r) < 4 or r[1] != idx:
                    continue
                # an error reply names the feature and the function it answers;
                # G HUB uses the same receiver, so both must match our request
                if r[2] in (0x8F, 0xFF) and len(r) >= 6 and r[3] == feat and r[4] == fn:
                    self.error, self.error_code = True, r[5]
                    return None
                if r[2] == feat and r[3] == fn:
                    self.last_reply_length = len(r) - 4
                    return list(r[4:]) + [0] * 16
            time.sleep(0.005)
        return None

    def read_register(self, idx: int, reg: int, timeout: float = TIMEOUT) -> Optional[List[int]]:
        """The data of a HID++ 1.0 register read, or None when none arrives.

        The request is a short report, 10 <idx> 81 <reg>, on the short
        collection - the shape Solaar sends to protocol 1.0 devices; the reply
        may be short or long. An error reply (10 <idx> 8f 81 <reg> <code>, or
        its HID++ 2.0 form with FF in place of 8F) leaves self.error set and is
        recognised at once (review by @ahmedkhursheed23: a 2.0 device without a
        battery feature answers every register read with the 2.0 error, and
        without this it cost the full timeout per register). Registers are only
        ever read.
        """
        if len(self.devs) < 2:        # register reads go on the short collection
            return None
        self.error, self.error_code = False, 0
        self.last_reply_length = 0
        frame = [0x10, idx, 0x81, reg, 0, 0, 0]
        written = self.devs[1].write(frame)
        if written is not None and (type(written) is not int or written <= 0 or written < len(frame)):
            return None
        start = _monotonic_now()
        end = start + timeout
        while True:
            now = _monotonic_now()
            if now < start or now >= end:
                break
            for d in self.devs:
                r = d.read(64)
                if not r or len(r) < 4 or r[1] != idx:
                    continue
                if r[2] in (0x8F, 0xFF) and len(r) >= 6 and r[3] == 0x81 and r[4] == reg:
                    self.error, self.error_code = True, r[5]
                    return None
                if r[2] == 0x81 and r[3] == reg:
                    self.last_reply_length = len(r) - 4
                    return list(r[4:]) + [0] * 16
            time.sleep(0.005)
        return None

    def feature_index(self, idx: int, feature_id: int) -> int:
        """Index of a feature on the device; 0 if the device does not have it."""
        cache = getattr(self, "_feat_cache", None)
        key = (idx, feature_id)
        if cache is not None and key in cache:
            return cache[key]
        r = self.request(idx, 0, 0, [feature_id >> 8, feature_id & 0xFF])
        if r is None:
            return 0
        val = r[0]
        if cache is not None:
            cache[key] = val
        return val

    def identity(self, idx: int) -> Tuple[str, str, str]:
        """(name, kind, unit id) of the device at idx; parts it cannot read are empty."""
        name = kind = unit = ""
        fi = self.feature_index(idx, F_NAME)
        if fi:
            r = self.request(idx, fi, 0)
            length = r[0] if r else 0
            raw = b""
            while len(raw) < length:
                r = self.request(idx, fi, 1, [len(raw)])
                if not r:
                    break
                raw += bytes(r[:16])
            name = raw[:length].decode("utf-8", "replace").strip()
            r = self.request(idx, fi, 2)
            kind = KINDS.get(r[0], "") if r else ""
        fi = self.feature_index(idx, F_INFO)
        if fi:
            r = self.request(idx, fi, 0)
            if r and any(r[1:5]):
                unit = bytes(r[1:5]).hex().upper()
        return name, kind, unit


def _instance(d) -> str:
    r"""The receiver's device instance, taken from the HID path.

    Two receivers can share a product id - every Unifying receiver is 0xC52B - so the
    product id alone cannot tell them apart. The instance segment of the path can:
    `\\?\HID#VID_046D&PID_C52B&MI_02#7&1234abcd&0&0000#{...}`. Not the serial number:
    hidapi reports an empty one for the collections Windows re-parents, which would make
    two receivers look identical again.

    The last `&`-separated part of that segment is the *collection* number, and it has to
    go. One interface hands out `...&0&0000` for its first collection and `...&0&0001` for
    the next, which is exactly how a receiver's two HID++ collections differ (`Col01` ends
    in `&0000`, `Col02` in `&0001`). Keeping it split one receiver into two groups: the
    group holding only the long collection was polled without the short one, so the empty
    slots' error replies could not be read, every slot burnt its full timeout, and each was
    then pinged with the short timeout for the rest of the session. What remains after
    dropping the collection number comes from the interface itself, so two receivers still
    get different keys.
    """
    p = d.get("path") or b""
    s = p.decode("ascii", "ignore") if isinstance(p, (bytes, bytearray)) else str(p)
    parts = s.split("#")
    inst = parts[2].lower() if len(parts) > 2 else ""
    return inst.rsplit("&", 1)[0]


def _dpi_now():
    return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")


def _dpi_slot_allowed(pid, slot):
    # receiver slots 1..6 (any receiver family, incl. 0xC54F passthrough on slot 1) or a
    # mouse on its own cable (0xFF, a pid that is neither a receiver nor a headset)
    if type(pid) is not int or not 0 < pid <= 65535 or type(slot) is not int or pid in HEADSETS:
        return False
    return slot in range(1, 7) or slot == 0xFF and pid not in RECEIVERS


def _dpi_identity(pid, name, kind, unit, slot=1, require_identity=True):
    # One gate for discovery and writes. Every target still needs the live HID++ unit ID
    # and the exact writable collections; no model name list is involved.
    if not _dpi_slot_allowed(pid, slot):
        return False
    return (not require_identity or kind == "mouse" and isinstance(name, str) and bool(name.strip())
            and isinstance(unit, str) and re.fullmatch(r"[0-9A-Fa-f]{8}", unit) is not None
            and int(unit, 16) != 0)


_gpw_identity = _dpi_identity    # old name


class _OnboardCache:
    """A one-slot window onto the provider's decoded-profile cache, keyed by receiver slot."""

    def __init__(self, store, key):
        self.store, self.key = store, key

    def get(self, _slot):
        return self.store.get(self.key)

    def __setitem__(self, _slot, value):
        self.store[self.key] = value

    def pop(self, _slot, default=None):
        return self.store.pop(self.key, default)


def _target_token(target):
    identity = {key: target.get(key) for key in ("pid", "instance", "slot", "unit", "name", "sensor")}
    if "profile" in target:
        identity["profile"] = target["profile"]
    for key in ("long_path", "short_path"):
        path = target.get(key)
        identity[key] = (bytes(path).hex() if isinstance(path, (bytes, bytearray)) else path)
    return hashlib.sha256(json.dumps(identity, sort_keys=True, separators=(",", ":")).encode("utf-8")).hexdigest()


def _dpi_bounds(supported):
    valid = sorted(v for v in supported if type(v) is int and 100 <= v <= 20000)
    if not valid:
        valid = sorted(v for v in supported if type(v) is int and DPI_MIN <= v <= DPI_MAX)
    if not valid:
        return 100, 20000, 50
    min_dpi, max_dpi = valid[0], valid[-1]
    if len(valid) >= 2:
        diffs = [b - a for a, b in zip(valid, valid[1:]) if b > a]
        step = min(diffs) if diffs else 50
        step = max(1, min(1000, step))
    else:
        step = 50
    return min_dpi, max_dpi, step


def _visible_slots(slots):
    """Physical slot of each value, in the exact order shown by _dpi_view."""
    return [index for index, value in enumerate(slots)
            if type(value) is int and DPI_MIN <= value <= DPI_MAX][:8]


def _dpi_view(target=None, current=None, supported=(), error=None, can_set=False,
              stages=None, source="quick", current_source=None, can_edit_value=None):
    if stages is None:
        choices = sorted({value for value in QUICK_DPI if value in supported}
                         | ({current} if current in supported else set()))
    else:
        choices = [stages[index] for index in _visible_slots(stages)]
    choices = [value for value in choices if type(value) is int and DPI_MIN <= value <= DPI_MAX][:8]
    writable = bool(can_set and target and current in supported)
    edit_ok = writable if can_edit_value is None else bool(can_edit_value and writable)
    min_dpi, max_dpi, step_dpi = _dpi_bounds(supported)
    active_idx = choices.index(current) if current in choices else None
    view = {
        "supported": bool(supported),
        "canSet": writable,
        "canEditValue": edit_ok,
        "current": current,
        "stages": choices,
        "activeStageIndex": active_idx,
        "minDpi": min_dpi,
        "maxDpi": max_dpi,
        "stepDpi": step_dpi,
        "stageSource": source,
        "checkedAtUtc": _dpi_now(),
        "targetToken": _target_token(target or {}),
        "error": error,
    }
    if current_source:
        view["currentSource"] = current_source
    return view


def _dpi_reply(ch, slot, feature, function, params=(), minimum=1):
    reply = ch.request(slot, feature, function, params)
    if reply is None:
        raise ValueError("dpi_read_failed")
    actual = getattr(ch, "last_reply_length", len(reply))
    if actual < minimum:
        raise ValueError("dpi_invalid_reply")
    return reply[:actual]


def parse_dpi_list(reply):
    """Decode 0x2201 supported values, not stored profile presets.

    Accepts both discrete lists and `[min, 0xE000|step, max]` ranges (also mixed).

    Protocol facts independently checked against Solaar settings_templates.py
    at e7304c4c451cc9bb4f206a914844525e67856a28: fn 0x10, sensor prefix,
    0xE000|step range descriptors; fn 0x20 current/default; fn 0x30 volatile set.
    Only the bounded, terminated first-page format observed on this GPW is used.
    """
    if not reply or reply[0] != 0:
        raise ValueError("dpi_invalid_supported_list")
    values, offset = [], 1
    while offset + 1 < len(reply):
        word = (reply[offset] << 8) | reply[offset + 1]
        offset += 2
        if word == 0:
            if values:
                return tuple(values)
            raise ValueError("dpi_invalid_supported_list")
        if word & 0xE000 == 0xE000:
            if not values or offset + 1 >= len(reply):
                raise ValueError("dpi_invalid_supported_list")
            step = word & 0x1FFF
            last = (reply[offset] << 8) | reply[offset + 1]
            offset += 2
            if not step or last <= values[-1]:
                raise ValueError("dpi_invalid_supported_list")
            count = (last - values[-1]) // step
            if count < 1 or len(values) + count > 65536:
                raise ValueError("dpi_invalid_supported_list")
            first = values[-1]
            values.extend(first + step * index for index in range(1, count + 1))
        elif values and word < values[-1]:
            raise ValueError("dpi_invalid_supported_list")
        elif values and word == values[-1]:
            continue
        else:
            values.append(word)
    # a full reply page of discrete values may end without the 0 terminator (Solaar reads
    # the first page only); a dangling range word was already rejected above
    if values and len(reply) >= 16 and offset + 1 >= len(reply):
        return tuple(values)
    raise ValueError("dpi_invalid_supported_list")


def _dpi_current(ch, slot, feature, feature_id=F_DPI, *, has_y=False, has_lod=False, strict=False):
    if feature_id == F_EXTENDED_DPI:
        # Solaar ExtendedAdjustableDpi (0x2202): fn 5 (0x50) getSensorDpiParameters
        # reply: [sensor, x_hi, x_lo, def_x_hi, def_x_lo, y_hi, y_lo, def_y_hi, def_y_lo, lod]
        min_len = 10 if has_lod else (9 if has_y else 5)
        reply = _dpi_reply(ch, slot, feature, 5, [0], minimum=min_len)
        if reply[0] != 0:
            raise ValueError("dpi_invalid_reply")
        cur_x = (reply[1] << 8) | reply[2]
        x = cur_x if strict else (cur_x or ((reply[3] << 8) | reply[4]))
        if x <= 0:
            raise ValueError("dpi_current_unknown")
        if has_y:
            cur_y = (reply[5] << 8) | reply[6]
            y = cur_y if strict else (cur_y or ((reply[7] << 8) | reply[8]))
            if y <= 0 or x != y:
                raise ValueError("dpi_current_unknown")
        lod = reply[9] if has_lod else 0
        return x, lod
    reply = _dpi_reply(ch, slot, feature, 2, [0], minimum=5)
    if reply[0] != 0:
        raise ValueError("dpi_invalid_reply")
    current = (reply[1] << 8) | reply[2]
    default = (reply[3] << 8) | reply[4]
    value = current if strict else (current or default)
    if value <= 0:
        raise ValueError("dpi_current_unknown")
    return value, 0


def _read_extended_dpi_list(ch, slot, feature, direction=0):
    """Read multi-page 0x2202 getSensorDpiList (Solaar / OpenMouse fn 2, 3B prefix)."""
    raw_bytes = []
    terminated = False
    for page in range(16):
        reply = _dpi_reply(ch, slot, feature, 2, [0, direction, page], minimum=5)
        if reply[0] != 0 or reply[1] != direction:
            raise ValueError("dpi_invalid_supported_list")
        raw_bytes.extend(reply[3:])
        # Stop as soon as a 16-bit 0x0000 terminator appears on an even word boundary.
        for idx in range(0, len(raw_bytes) - 1, 2):
            if raw_bytes[idx] == 0 and raw_bytes[idx + 1] == 0:
                terminated = True
                break
        if terminated:
            break
    if not terminated:
        raise ValueError("dpi_invalid_supported_list")
    return parse_dpi_list([0] + raw_bytes)


def _dpi_state(ch, slot, target):
    feature_id = F_DPI
    feature = ch.feature_index(slot, F_DPI)
    has_y = False
    has_lod = False
    legacy_error = None
    if feature:
        try:
            sensors = _dpi_reply(ch, slot, feature, 0)
            if sensors[0] < 1:      # sensor 0 is always the one used
                raise ValueError("dpi_sensor_not_supported")
            supported = parse_dpi_list(_dpi_reply(ch, slot, feature, 1, [0], minimum=3))
            current, lod = _dpi_current(ch, slot, feature, feature_id=F_DPI)
        except (ValueError, TypeError, IndexError) as err:
            legacy_error = err
            feature = 0
    if not feature:
        feature_id = F_EXTENDED_DPI
        feature = ch.feature_index(slot, F_EXTENDED_DPI)
        if not feature:
            if legacy_error is not None:
                raise legacy_error
            raise ValueError("dpi_not_supported")
        # Solaar / OpenMouse ExtendedAdjustableDpi (0x2202): fn 1 caps, fn 2 paged dpi list (3B prefix), fn 5 read
        caps = _dpi_reply(ch, slot, feature, 1, [0], minimum=3)
        has_y = bool(caps[2] & 0x01)
        has_lod = bool(caps[2] & 0x02)
        supported = _read_extended_dpi_list(ch, slot, feature, direction=0)
        current, lod = _dpi_current(ch, slot, feature, feature_id=F_EXTENDED_DPI, has_y=has_y, has_lod=has_lod)
    if current not in supported:
        raise ValueError("dpi_current_unsupported")
    if isinstance(target, dict) and feature_id == F_EXTENDED_DPI:
        target["feature_id"] = F_EXTENDED_DPI
    return _dpi_view(target, current, supported, can_set=True), feature, supported, feature_id, has_y, has_lod, lod


def _fresh_unit(ch, slot):
    feature = ch.feature_index(slot, F_INFO)
    if not feature:
        return ""
    reply = _dpi_reply(ch, slot, feature, 0, minimum=5)
    return bytes(reply[1:5]).hex().upper() if any(reply[1:5]) else ""


def _profile_crc(data):
    """CRC-16/CCITT-FALSE over all but the last two bytes (stored big-endian there)."""
    crc = 0xFFFF
    for byte in data[:-2]:
        crc ^= byte << 8
        for _ in range(8):
            crc = ((crc << 1) ^ 0x1021) & 0xFFFF if crc & 0x8000 else (crc << 1) & 0xFFFF
    return crc


def _crc_ok(data):
    return len(data) > 2 and _profile_crc(data) == (data[-2] << 8 | data[-1])


def _onboard_layout(profile_format):
    """(default_offset, slot_stride) for validated 0x8100 onboard profile formats."""
    if profile_format in PROFILE_FORMATS_V1:
        return 1, 2
    if profile_format in PROFILE_FORMATS_V6:
        return 2, 5
    raise ValueError("dpi_onboard_format_unverified")


def _stage_axes(data, base, stride, y_table, index):
    """Stored (x, y) of one DPI stage; y is x where the format or the stage has none."""
    at = base + 2 + index * stride
    x = data[at] | data[at + 1] << 8
    if stride == 5:
        return x, data[at + 2] | data[at + 3] << 8
    if y_table is None:
        return x, x
    y = data[y_table + 2 * index] | data[y_table + 2 * index + 1] << 8
    return x, x if y in (0, 0xFFFF) else y


def onboard_preflight(sector, profile_format, button_count=0):
    """Why this stored profile must not take over the mouse, or None when it may.

    A mouse in onboard mode runs whatever the sector holds. An erased or half-written
    one would leave it without a DPI or, worse, without working buttons.
    """
    try:
        base, stride = _onboard_layout(profile_format)
    except ValueError:
        return "onboard_format_unverified"
    data = bytes(sector)
    # button_functions: v1 0x20 (16 records, 13 in format 10, where the Y table follows),
    # v6 0x30 (12 records); 4 bytes each
    start, records = (0x30, 12) if stride == 5 else (0x20, 13 if profile_format in PROFILE_Y_TABLE else 16)
    y_table = PROFILE_Y_TABLE.get(profile_format)
    if len(data) < 0x60 + 2 or not _crc_ok(data):
        return "onboard_crc_invalid"
    stages = [_stage_axes(data, base, stride, y_table, index) for index in range(PROFILE_SLOTS)]
    # 0xFFFF is erased flash, not a DPI
    if not any(all(DPI_MIN <= axis < 0xFFFF for axis in stage) for stage in stages):
        return "onboard_dpi_empty"
    if 0 < button_count < records:
        records = button_count                 # what follows belongs to no button
    bindings = [data[start + 4 * index:start + 4 * index + 4] for index in range(records)]
    if all(binding in (bytes(4), b"\xff" * 4) for binding in bindings):
        return "onboard_buttons_blank"
    return None


def parse_onboard_dpi(sector, profile_format):
    """(slot DPIs in order, default slot index or None) from a CRC-valid profile sector.

    Layouts from OpenMouse onboard-profiles.ts @ da38edb5 (hardware-verified formats only):
    v1 (formats 2-5, 10): block at 0x01 = default index, 1 byte, 5 x LE16 DPI;
    v6 (formats 6-8): block at 0x02 = default index, 1 byte, 5 x (LE16 x, LE16 y, lod).
    Format 10 adds 5 x LE16 Y values at 0x56; an unwritten Y follows X.
    """
    base, stride = _onboard_layout(profile_format)
    data = bytes(sector)
    y_table = PROFILE_Y_TABLE.get(profile_format)
    end = max(base + 2 + stride * PROFILE_SLOTS, (y_table or 0) + 2 * PROFILE_SLOTS)
    if len(data) < end + 2 or not _crc_ok(data):
        raise ValueError("dpi_onboard_profile_invalid")
    slots = []
    for index in range(PROFILE_SLOTS):
        x, y = _stage_axes(data, base, stride, y_table, index)
        if x not in (0, 0xFFFF) and x != y:
            raise ValueError("dpi_onboard_stage_unsupported")      # separate X/Y: not shown
        if x in (0, 0xFFFF):
            slots.append(0)                                         # unused / erased slot
        elif DPI_MIN <= x <= DPI_MAX:
            slots.append(x)
        else:
            raise ValueError("dpi_onboard_stage_unsupported")
    if not any(slots):
        raise ValueError("dpi_onboard_profile_invalid")
    default = data[base]
    return tuple(slots), default if default < PROFILE_SLOTS and slots[default] else None


def _patch_onboard_sector_dpi(sector, profile_format, slot_index, target_value):
    """Return `(patched_sector_bytes, updated_slots)` modifying only `slot_index` DPI + CRC-16."""
    base, stride = _onboard_layout(profile_format)
    if not 0 <= slot_index < PROFILE_SLOTS:
        raise ValueError("dpi_onboard_profile_invalid")
    if not DPI_MIN <= target_value <= DPI_MAX:
        raise ValueError("dpi_out_of_range")
    data = bytearray(sector)
    parse_onboard_dpi(data, profile_format)
    at = base + 2 + slot_index * stride
    lo, hi = target_value & 0xFF, (target_value >> 8) & 0xFF
    data[at], data[at + 1] = lo, hi
    if stride == 5:
        data[at + 2], data[at + 3] = lo, hi       # the lift-off byte (at + 4) stays as it is
    y_table = PROFILE_Y_TABLE.get(profile_format)
    if y_table is not None:
        data[y_table + 2 * slot_index], data[y_table + 2 * slot_index + 1] = lo, hi
    crc = _profile_crc(data)
    data[-2], data[-1] = (crc >> 8) & 0xFF, crc & 0xFF
    patched = bytes(data)
    new_slots, _ = parse_onboard_dpi(patched, profile_format)
    if new_slots[slot_index] != target_value:
        raise ValueError("dpi_onboard_profile_invalid")
    return patched, new_slots


def _read_profile_sector(ch, slot, feature, sector, size):
    """memoryRead (fn 5) in 16-byte chunks; the tail is a 16-byte read ending at `size`."""
    buffer = bytearray(size)
    offsets = list(range(0, size - 15, 16))
    if offsets[-1] + 16 < size:
        offsets.append(size - 16)
    for offset in offsets:
        reply = _dpi_reply(ch, slot, feature, PROFILE_FN_MEMORY_READ,
                           [sector >> 8, sector & 0xFF, offset >> 8, offset & 0xFF], minimum=16)
        buffer[offset:offset + 16] = bytes(reply[:16])
    return bytes(buffer)


def _write_profile_sector(ch, slot, feature, sector, data):
    """memoryAddrWrite, memoryWrite x n, memoryWriteEnd. Never sector 0.

    "refused": the address was not accepted, nothing was written. Otherwise flash may have
    changed: "ok", "rejected" (error reply) or "lost" (no reply) - always read it back.
    """
    if not 1 <= sector <= PROFILE_MAX_SECTOR:
        raise ValueError("dpi_onboard_profile_invalid")
    if ch.request(slot, feature, PROFILE_FN_MEMORY_ADDR_WRITE,
                  [sector >> 8, sector & 0xFF, 0, 0, len(data) >> 8, len(data) & 0xFF]) is None:
        return "refused"
    for offset in range(0, len(data), 16):
        if ch.request(slot, feature, PROFILE_FN_MEMORY_WRITE, list(data[offset:offset + 16])) is None:
            return "rejected" if ch.error else "lost"
    if ch.request(slot, feature, PROFILE_FN_MEMORY_WRITE_END) is None:
        return "rejected" if ch.error else "lost"
    return "ok"


def _read_profile_record(ch, slot, feature, sector):
    """A profile sector as stored, with its format and button count. The CRC is not judged here."""
    if sector in (0, 0xFFFF):
        raise ValueError("dpi_onboard_profile_invalid")
    info = _dpi_reply(ch, slot, feature, PROFILE_FN_INFO, minimum=9)
    profile_format = info[1]
    _onboard_layout(profile_format)
    if profile_format in PROFILE_FORMATS_FEW_DUMPS and not (info[3] and info[5]):
        raise ValueError("dpi_onboard_format_unverified")     # claims no profiles or no buttons
    size = info[7] << 8 | info[8]
    if not 0x40 <= size <= 1024:
        size = 255                         # OpenMouse's fallback for an unreported size
    return {"sector": sector, "format": profile_format, "profiles": info[3], "buttons": info[5],
            "raw": _read_profile_sector(ch, slot, feature, sector, size)}


def _current_profile_sector(ch, slot, feature):
    current = _dpi_reply(ch, slot, feature, PROFILE_FN_GET_CURRENT, minimum=2)
    return current[0] << 8 | current[1]


def _fetch_profile_record(ch, slot, feature, unit, cache, sector, now=None, *, valid_only=False):
    """_read_profile_record, reused for ONBOARD_TTL. `valid_only` never reuses a bad CRC."""
    now = _monotonic_now() if now is None else now
    key = (unit, sector)
    hit = cache.get(slot) if (cache is not None and unit) else None
    if (hit and hit[0] == key and 0 <= now - hit[1] < ONBOARD_TTL
            and not (valid_only and not _crc_ok(hit[2]["raw"]))):
        return hit[2]
    record = _read_profile_record(ch, slot, feature, sector)
    if cache is not None and unit:
        cache[slot] = (key, now, record)
    return record


def _read_onboard_sector_info(ch, slot, feature):
    """Read active 0x8100 sector (`sector >= 1`) uncached and validate format + CRC-16."""
    record = _read_profile_record(ch, slot, feature, _current_profile_sector(ch, slot, feature))
    slots, default = parse_onboard_dpi(record["raw"], record["format"])
    return dict(record, slots=slots, default=default, prof_feat=feature)


def _fetch_onboard_sector(ch, slot, feature, unit, cache, now=None):
    """Read and cache (slots, default) for the active 0x8100 profile sector without writes."""
    record = _fetch_profile_record(ch, slot, feature, unit, cache,
                                   _current_profile_sector(ch, slot, feature), now, valid_only=True)
    return parse_onboard_dpi(record["raw"], record["format"])


def _read_onboard_mode(ch, slot):
    """Read `(mode, prof_feat)` for 0x8100 without failing on transport errors."""
    try:
        prof_feat = ch.feature_index(slot, F_PROFILES)
        if not prof_feat:
            return None, 0
        mode_reply = ch.request(slot, prof_feat, PROFILE_FN_GET_MODE)
        if not mode_reply:
            return None, prof_feat
        return mode_reply[0], prof_feat
    except (OSError, IOError, ValueError, TypeError, IndexError):
        return None, 0


def _read_onboard_context(ch, slot):
    """Uncached read of 0x8100 mode, decoded slots, feature index, and writable sector context."""
    mode, prof_feat = _read_onboard_mode(ch, slot)
    if mode != PROFILE_MODE_ONBOARD:
        return mode, None, prof_feat, None
    try:
        ctx = _read_onboard_sector_info(ch, slot, prof_feat)
        return mode, ctx["slots"], prof_feat, ctx
    except (OSError, IOError, ValueError, TypeError, IndexError):
        return mode, None, prof_feat, None


def _read_onboard_active_slots(ch, slot, unit="", cache=None, now=None, target=None):
    """Read active 0x8100 mode and decoded 5 DPI slots without failing on transport/format errors."""
    mode, prof_feat = _read_onboard_mode(ch, slot)
    if mode != PROFILE_MODE_ONBOARD:
        return mode, None, prof_feat
    try:
        sector = _current_profile_sector(ch, slot, prof_feat)
        record = _fetch_profile_record(ch, slot, prof_feat, unit, cache, sector, now, valid_only=True)
        slots, _default = parse_onboard_dpi(record["raw"], record["format"])
        if target is not None:
            target["profile"] = [sector, record["format"], *slots]
        return mode, slots, prof_feat
    except (OSError, IOError, ValueError, TypeError, IndexError):
        return mode, None, prof_feat


def _onboard_state(ch, slot, unit, cache, now=None):
    """Read-only 0x8100 view: the active profile's DPI slots, never a write.

    `current` is the active profile's default slot: the live stage a DPI button cycles to
    is not exposed by any function used here (0x8100 fn 6/7 are memory writes), so it is
    labelled `currentSource: profileDefault`. In host mode the profile is not what runs,
    so no current is claimed. The view is never writable.
    """
    feature = ch.feature_index(slot, F_PROFILES)
    if not feature:
        raise ValueError("dpi_not_supported")
    mode = _dpi_reply(ch, slot, feature, PROFILE_FN_GET_MODE)[0]
    if mode not in (PROFILE_MODE_ONBOARD, PROFILE_MODE_HOST):
        raise ValueError("dpi_onboard_mode_unknown")
    slots, default = _fetch_onboard_sector(ch, slot, feature, unit, cache, now=now)
    stages = [value for value in slots if value]
    host = mode == PROFILE_MODE_HOST
    value = None if host or default is None else slots[default]
    return _dpi_view(None, value, stages, error="dpi_onboard_host_mode" if host else None,
                     stages=stages, source="onboard",
                     current_source=None if value is None else "profileDefault")


def _capture_dpi(ch, pid, slot, instance, paths, name, kind, unit, identity_live, onboard_cache=None):
    if not identity_live or not _dpi_identity(pid, name, kind, unit, slot) or not instance or not paths or 2 not in paths:
        return _dpi_view(error="dpi_identity_unconfirmed"), None
    target = {"provider": "logitech", "pid": pid, "instance": instance, "slot": slot,
              "unit": unit, "name": name, "sensor": 0,
              "long_path": paths[2], "short_path": paths.get(1)}
    try:
        view, _feature, supported, feature_id, _hy, _hl, _lod = _dpi_state(ch, slot, target)
        if feature_id == F_EXTENDED_DPI:
            mode, slots, _prof = _read_onboard_active_slots(ch, slot, unit=unit, cache=onboard_cache, target=target)
            if mode == PROFILE_MODE_ONBOARD:
                target["onboard_mode"] = True
                if slots and onboard_cache is not None and view["current"] not in slots:
                    onboard_cache.pop(slot, None)
                    mode, slots, _prof = _read_onboard_active_slots(ch, slot, unit=unit, cache=onboard_cache, target=target)
                if slots:
                    onboard_stages = [value for value in slots if value]
                    if len(onboard_stages) >= 2:
                        view = _dpi_view(
                            target, view["current"], supported, can_set=True,
                            stages=onboard_stages, source="onboard", can_edit_value=True,
                        )
        return view, target
    except (OSError, IOError, ValueError, TypeError, IndexError) as error:
        code = str(error) if isinstance(error, ValueError) and str(error).startswith("dpi_") else "dpi_read_failed"
        if code == "dpi_not_supported":
            # no volatile 0x2201: a read-only view of the onboard profile, if there is one
            try:
                return _onboard_state(ch, slot, unit, onboard_cache), None
            except (OSError, IOError, ValueError, TypeError, IndexError) as onboard_error:
                code = str(onboard_error) if isinstance(onboard_error, ValueError) \
                    and str(onboard_error).startswith("dpi_") else "dpi_read_failed"
            if code == "dpi_not_supported":
                return None, None              # a mouse without any DPI feature: nothing to show
        return _dpi_view(target, error=code), None


_capture_gpw_dpi = _capture_dpi    # old name


def _nearest_supported(value, supported, min_dpi, max_dpi):
    eligible = [v for v in supported if min_dpi <= v <= max_dpi]
    if not eligible:
        return None
    return min(eligible, key=lambda v: (abs(v - value), v))


def _send_onboard_dpi_index(channel, slot, target_value, *, pre_read=None, target_slot=None):
    """Send volatile 0x8100 fn 12 when onboard slots contain target_value.

    Returns `(sent, acknowledged, rejected)` without mode/profile/flash writes.
    """
    mode, slots, prof_feat = pre_read if pre_read is not None else _read_onboard_active_slots(channel, slot)
    if not prof_feat or mode != PROFILE_MODE_ONBOARD or not slots:
        return False, False, False
    if target_slot is not None:
        if not 0 <= target_slot < PROFILE_SLOTS or target_slot >= len(slots) or slots[target_slot] != target_value:
            return False, False, False
        stage_idx = target_slot
    else:
        try:
            stage_idx = slots.index(target_value)
        except ValueError:
            return False, False, False
    if not 0 <= stage_idx < PROFILE_SLOTS:
        return False, False, False
    reply = channel.request(slot, prof_feat, PROFILE_FN_SET_DPI_INDEX, [stage_idx])
    return True, reply is not None, (reply is None and bool(channel.error))


def _try_onboard_dpi_stage_switch(channel, slot, target_value, *, pre_read=None):
    """Volatile 0x8100 fn 12 (setCurrentDPIIndex) fallback when onboard mode blocks 0x2201/0x2202 (#2228).

    Never switches onboard/host mode (fn 1) and never writes flash (fn 6/7/8).
    Only switches RAM stage index 0..4 when the active onboard profile is verified
    in PROFILE_MODE_ONBOARD and already contains `target_value` in one of its 5 slots.
    """
    return _send_onboard_dpi_index(channel, slot, target_value, pre_read=pre_read)[1]


def set_device_dpi(inventory, target, value, expected_dpi, target_token,
                   *, mode="stage", stage_index=None):
    """Write DPI via volatile 0x2201/0x2202 or validated 0x8100 onboard profile sector patch.

    Supports stage switch (`mode="stage"`) and custom DPI editing (`mode="value"`,
    snapping to the sensor's nearest supported step within safe bounds 100..20000).
    In Onboard Memory Mode, switches existing slots via volatile `fn 12` when present
    or patches only the active DPI slot + CRC-16 in a validated `sector >= 1`.
    """
    view = _dpi_view(error="dpi_invalid_target")
    def result(error, success=False, unknown=False, confirmed=None):
        answer = dict(view)
        answer["error"] = error
        if error and error != "dpi_step_adjusted":
            answer["canSet"] = False
            answer["canEditValue"] = False
        if unknown:
            answer.update(current=None, canSet=False, canEditValue=False)
        return {"dpi": answer, "success": success, "outcomeUnknown": unknown,
                "error": error, "confirmedDpi": None if unknown else confirmed}
    if (not isinstance(target, dict) or type(target.get("pid")) is not int or type(target.get("slot")) is not int
            or type(target.get("sensor")) is not int or target["sensor"] != 0
            or not isinstance(target.get("instance"), str) or not target["instance"]
            or not isinstance(target.get("long_path"), (bytes, str)) or not target["long_path"]
            or target.get("short_path") is not None and not isinstance(target["short_path"], (bytes, str))
            or not _dpi_identity(target["pid"], target.get("name"), "mouse", target.get("unit"), target["slot"])):
        return result("dpi_invalid_target")
    if not isinstance(target_token, str) or target_token != _target_token(target):
        return result("dpi_stale_target")
    if mode not in ("stage", "value"):
        return result("dpi_invalid_value")
    if stage_index is not None and (type(stage_index) is not int or not 0 <= stage_index < 8):
        return result("dpi_invalid_value")
    if type(value) is not int or type(expected_dpi) is not int or not 0 < expected_dpi <= 65535:
        return result("dpi_invalid_value")
    if mode == "stage" and not 0 < value <= 65535:
        return result("dpi_invalid_value")
    if mode == "value" and not 100 <= value <= 20000:
        return result("dpi_out_of_range")
    if not isinstance(inventory, (list, tuple)):
        return result("dpi_invalid_target")
    filtered = [entry for entry in inventory if isinstance(entry, dict) and "product_id" in entry
                and "path" in entry and entry.get("vendor_id", LOGITECH_VID) == LOGITECH_VID]
    paths = LogitechProvider._collections(filtered).get((target["pid"], target["instance"]))
    if not paths or paths.get(2) != target.get("long_path") or paths.get(1) != target.get("short_path"):
        return result("dpi_receiver_changed")
    channel, attempted = None, False
    try:
        channel = _Channel(paths.get(1), paths[2])
        slot = target["slot"]
        if channel.request(slot, F_ROOT, 1, timeout=PING_TIMEOUT) is None:
            return result("dpi_device_unavailable")
        name, kind, unit = channel.identity(slot)
        if not _dpi_identity(target["pid"], name, kind, unit, slot) or name != target["name"] or unit != target["unit"]:
            return result("dpi_target_changed")
        view, feature, supported, feature_id, has_y, has_lod, _lod = _dpi_state(channel, slot, target)
        step_adjusted = False
        target_value = value
        if mode == "value":
            min_dpi, max_dpi, _step = _dpi_bounds(supported)
            if not min_dpi <= value <= max_dpi:
                return result("dpi_out_of_range", confirmed=view["current"])
            nearest = _nearest_supported(value, supported, min_dpi, max_dpi)
            if nearest is None:
                return result("dpi_out_of_range", confirmed=view["current"])
            step_adjusted = nearest != value
            target_value = nearest
        elif value not in supported:
            return result("dpi_unsupported_value", confirmed=view["current"])
        if view["current"] != expected_dpi:
            return result("dpi_current_changed", confirmed=view["current"])
        # The unit and current value are checked again immediately before the
        # write, after capability queries which may have taken time.
        if _fresh_unit(channel, slot) != target["unit"]:
            return result("dpi_target_changed")
        current, live_lod = _dpi_current(
            channel, slot, feature, feature_id=feature_id, has_y=has_y, has_lod=has_lod
        )
        if current != expected_dpi:
            view = _dpi_view(target, current, supported, can_set=current in supported)
            return result("dpi_current_changed", confirmed=current)
        if target_value == current and not target.get("onboard_mode") and stage_index is None:
            return result("dpi_step_adjusted" if step_adjusted else None, success=True, confirmed=current)
        def make_view(dpi_val, onboard_stages=None, can_edit_value=True):
            if onboard_stages:
                return _dpi_view(
                    target, dpi_val, supported, can_set=dpi_val in supported,
                    stages=onboard_stages, source="onboard", can_edit_value=can_edit_value,
                )
            return _dpi_view(target, dpi_val, supported, can_set=dpi_val in supported, can_edit_value=can_edit_value)

        def readback():
            confirmed, after_lod = _dpi_current(
                channel, slot, feature, feature_id=feature_id, has_y=has_y, has_lod=has_lod, strict=True
            )
            if _fresh_unit(channel, slot) != target["unit"]:
                return None, False, result("dpi_target_changed", unknown=True)
            return confirmed, (not has_lod) or (after_lod == live_lod), None

        def execute_onboard_switch(pre_read, stages_view, target_slot):
            nonlocal view, attempted
            if _fresh_unit(channel, slot) != target["unit"]:
                return result("dpi_target_changed")
            attempted = True
            _sent, fn12_ack, fn12_rejected = _send_onboard_dpi_index(
                channel, slot, target_value, pre_read=pre_read, target_slot=target_slot
            )
            try:
                confirmed, lod_ok, unit_err = readback()
            except (OSError, IOError, ValueError):
                return result("dpi_readback_unconfirmed", unknown=True)
            if unit_err is not None:
                return unit_err
            view = make_view(confirmed, stages_view)
            if confirmed == target_value and lod_ok:
                if stage_index is not None or pre_read[1].count(target_value) > 1:
                    actual = _dpi_reply(channel, slot, pre_read[2], PROFILE_FN_GET_DPI_INDEX)[0]
                    if actual != target_slot:
                        return result("dpi_readback_mismatch", unknown=True)
                    view["activeStageIndex"] = _visible_slots(pre_read[1]).index(actual)
                return result("dpi_step_adjusted" if step_adjusted else None, success=True, confirmed=confirmed)
            if not lod_ok or confirmed != expected_dpi:
                return result("dpi_readback_mismatch", unknown=True, confirmed=confirmed)
            if not fn12_ack:
                if fn12_rejected:
                    return result("dpi_device_readonly", unknown=False, confirmed=confirmed)
                return result("dpi_readback_mismatch", unknown=True, confirmed=confirmed)
            return result("dpi_readback_mismatch", unknown=False, confirmed=confirmed)

        def execute_onboard_patch(ob_ctx, stages_view, explicit_slot=None):
            nonlocal view, attempted
            prof_feat = ob_ctx["prof_feat"]
            sector_id = ob_ctx["sector"]
            slots_ctx = ob_ctx["slots"]
            if mode != "value" or not 1 <= sector_id <= PROFILE_MAX_SECTOR:
                return result("dpi_device_readonly", unknown=False, confirmed=current)
            if explicit_slot is not None:
                target_slot = explicit_slot
            else:
                reply = channel.request(slot, prof_feat, PROFILE_FN_GET_DPI_INDEX)
                if reply and reply[0] < PROFILE_SLOTS and slots_ctx[reply[0]] == expected_dpi:
                    target_slot = reply[0]
                elif slots_ctx.count(expected_dpi) == 1:
                    target_slot = slots_ctx.index(expected_dpi)
                else:
                    return result("dpi_target_changed", confirmed=current)
            try:
                patched, new_slots = _patch_onboard_sector_dpi(
                    ob_ctx["raw"], ob_ctx["format"], target_slot, target_value
                )
            except ValueError:
                view = make_view(current, stages_view, can_edit_value=False)
                return result("dpi_device_readonly", unknown=False, confirmed=current)
            # Two complete passes plus address/end, sector and unit checks,
            # reload, selection, live DPI and index. Never start a partial transaction.
            remaining = getattr(getattr(channel, "long", None), "remaining_writes", lambda: None)()
            if remaining is None or remaining < 2 * ((len(patched) + 15) // 16) + 14:
                return result("control_budget_exceeded", confirmed=current)
            if (_current_profile_sector(channel, slot, prof_feat) != sector_id
                    or _fresh_unit(channel, slot) != target["unit"]):
                return result("dpi_target_changed")
            attempted = True
            written = _write_profile_sector(channel, slot, prof_feat, sector_id, patched)
            stored = _read_profile_sector(channel, slot, prof_feat, sector_id, len(patched))
            if _fresh_unit(channel, slot) != target["unit"]:
                return result("dpi_target_changed", unknown=True)
            if stored != patched:
                if stored == ob_ctx["raw"] and written == "rejected":
                    return result("dpi_device_readonly", confirmed=current)
                return result("dpi_readback_mismatch", unknown=True)
            if _current_profile_sector(channel, slot, prof_feat) != sector_id:
                return result("dpi_target_changed", unknown=True)
            channel.request(slot, prof_feat, PROFILE_FN_SET_CURRENT, [0, sector_id])
            channel.request(slot, prof_feat, PROFILE_FN_SET_DPI_INDEX, [target_slot])
            actual = _dpi_reply(channel, slot, prof_feat, PROFILE_FN_GET_DPI_INDEX)[0]
            confirmed, lod_ok, unit_err = readback()
            if unit_err is not None:
                return unit_err
            if actual != target_slot or confirmed != target_value or not lod_ok:
                return result("dpi_readback_mismatch", unknown=True)
            updated = dict(target, profile=[sector_id, ob_ctx["format"], *new_slots])
            view = _dpi_view(updated, confirmed, supported, can_set=True, stages=new_slots, source="onboard")
            view["activeStageIndex"] = _visible_slots(new_slots).index(actual)
            return dict(result("dpi_step_adjusted" if step_adjusted else None,
                               success=True, confirmed=confirmed), target=updated)

        def dispatch_onboard(ob_mode, ob_slots, ob_feat, ob_ctx, *, dpi_for_view):
            nonlocal ob_stages_for_view, view
            if ob_mode != PROFILE_MODE_ONBOARD or not ob_slots:
                return None
            if target.get("profile") and target["profile"] != [ob_ctx["sector"], ob_ctx["format"], *ob_slots]:
                return result("dpi_target_changed", confirmed=dpi_for_view)
            active_indices = _visible_slots(ob_slots)
            ob_stages_for_view = [ob_slots[i] for i in active_indices]
            view = make_view(dpi_for_view, ob_stages_for_view)
            if stage_index is not None:
                if stage_index >= len(active_indices):
                    return result("dpi_invalid_value", confirmed=dpi_for_view)
                mapped_slot = active_indices[stage_index]
            else:
                mapped_slot = ob_slots.index(target_value) if target_value in ob_slots else None
            if mapped_slot is not None and ob_slots[mapped_slot] == target_value:
                return execute_onboard_switch((ob_mode, ob_slots, ob_feat), ob_stages_for_view, mapped_slot)
            if mode == "stage":
                return result("dpi_target_changed", confirmed=dpi_for_view)
            if ob_ctx is None or not target.get("onboard_mode"):
                return result("dpi_device_readonly", confirmed=dpi_for_view)
            return execute_onboard_patch(ob_ctx, ob_stages_for_view, mapped_slot)

        ob_stages_for_view = None
        onboard_checked = False
        if target.get("onboard_mode"):
            ob_mode, ob_slots, ob_feat, ob_ctx = _read_onboard_context(channel, slot)
            if ob_mode is None:
                return result("dpi_read_failed", confirmed=current)
            if ob_mode == PROFILE_MODE_ONBOARD:
                handled = dispatch_onboard(ob_mode, ob_slots, ob_feat, ob_ctx, dpi_for_view=current)
                if handled is not None:
                    return handled
                onboard_checked = True
            if not ob_slots and not target.get("profile"):
                return result("dpi_device_readonly", confirmed=current)
            if target.get("profile") or stage_index is not None or mode == "stage":
                return result("dpi_target_changed", confirmed=current)
            if _fresh_unit(channel, slot) != target["unit"]:
                return result("dpi_target_changed")

        if stage_index is not None:
            return result("dpi_target_changed", confirmed=current)
        attempted = True
        if feature_id == F_EXTENDED_DPI:
            # Solaar ExtendedAdjustableDpi (0x2202): fn 6 (0x60), preserve existing LOD byte verbatim.
            write_fn = 6
            y_hi, y_lo = ((target_value >> 8) & 0xFF, target_value & 0xFF) if has_y else (0, 0)
            lod_byte = live_lod if has_lod else 0
            params = [0, (target_value >> 8) & 0xFF, target_value & 0xFF, y_hi, y_lo, lod_byte]
        else:
            write_fn = 3
            params = [0, (target_value >> 8) & 0xFF, target_value & 0xFF]
        write_reply = channel.request(slot, feature, write_fn, params)
        acknowledged = write_reply is not None
        write_rejected = (write_reply is None) and bool(channel.error)
        try:
            confirmed, lod_ok, unit_err = readback()
        except (OSError, IOError, ValueError):
            return result("dpi_readback_unconfirmed", unknown=True)
        if unit_err is not None:
            return unit_err
        view = make_view(confirmed, ob_stages_for_view)
        if confirmed == target_value and lod_ok:
            return result("dpi_step_adjusted" if step_adjusted else None, success=True, confirmed=confirmed)
        if not lod_ok:
            return result("dpi_readback_mismatch", unknown=True, confirmed=confirmed)
        if confirmed == expected_dpi and (acknowledged or write_rejected) and not onboard_checked:
            ob_fb_mode, ob_fb_slots, ob_fb_feat, ob_fb_ctx = _read_onboard_context(channel, slot)
            handled = dispatch_onboard(ob_fb_mode, ob_fb_slots, ob_fb_feat, ob_fb_ctx, dpi_for_view=confirmed)
            if handled is not None:
                return handled
        if not acknowledged and confirmed == expected_dpi:
            if write_rejected:
                return result("dpi_device_readonly", unknown=False, confirmed=confirmed)
            return result("dpi_device_readonly" if mode == "value" else "dpi_readback_mismatch",
                          unknown=(mode == "stage"), confirmed=confirmed)
        return result("dpi_readback_mismatch", unknown=not acknowledged, confirmed=confirmed)
    except (OSError, IOError, ValueError, TypeError, KeyError):
        return result("dpi_readback_unconfirmed" if attempted else "dpi_read_failed", unknown=attempted)
    finally:
        if channel is not None:
            channel.close()


# ---- device controls: report rate, onboard mode, profile slot, stored DPI ---------------------

def _control_now():
    return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")


def _wired(pid, slot):
    return slot == 0xFF and not _is_bt_hidpp_pid(pid)


def parse_rate_mask(reply):
    """0x8061 rates: a big-endian mask, bit i = RATE_HZ[i]."""
    mask = reply[0] << 8 | reply[1]
    return tuple(hz for index, hz in enumerate(RATE_HZ) if mask >> index & 1)


def parse_rate_bitmap(reply):
    """0x8060 rates: bit i = an interval of i + 1 ms. Only the standard USB rates are offered."""
    return tuple(sorted(hz for ms, hz in RATE_MS.items() if reply[0] >> (ms - 1) & 1))


def _current_rate(ch, slot, feature, feature_id, link):
    if feature_id == F_EXTENDED_REPORT_RATE:
        index = _dpi_reply(ch, slot, feature, 2, [link])[0]
        return RATE_HZ[index] if index < len(RATE_HZ) else None
    return RATE_MS.get(_dpi_reply(ch, slot, feature, 1)[0])


def _read_rates(ch, pid, slot):
    """{feature, feature_id, link, rates, current}, or None without a report-rate feature."""
    link = 0 if _wired(pid, slot) else 1
    feature_id, feature = F_EXTENDED_REPORT_RATE, ch.feature_index(slot, F_EXTENDED_REPORT_RATE)
    if feature:
        rates = parse_rate_mask(_dpi_reply(ch, slot, feature, 1, [link], minimum=2))
        if link and not any(hz > 1000 for hz in rates):
            # Some firmware answers fn 1 with the cable's list and has the radio's in fn 0
            reply = ch.request(slot, feature, 0, [link])
            if reply is not None and getattr(ch, "last_reply_length", 2) >= 2:
                wider = parse_rate_mask(reply)
                rates = wider if any(hz > 1000 for hz in wider) else rates
    else:
        feature_id, feature = F_REPORT_RATE, ch.feature_index(slot, F_REPORT_RATE)
        if not feature:
            return None
        rates = parse_rate_bitmap(_dpi_reply(ch, slot, feature, 0))
    return {"feature": feature, "feature_id": feature_id, "link": link, "rates": rates,
            "current": _current_rate(ch, slot, feature, feature_id, link)}


def parse_profile_directory(data):
    """Enabled flag of each profile slot from the head of directory sector 0, () if unusable.

    Entries are <sector, big-endian> <enabled> <reserved>, up to an erased one. Only the plain
    1, 2, 3 ... order is accepted, so that slot n is sector n beyond doubt.
    """
    flags = []
    for at in range(0, len(data) - 3, 4):
        sector = data[at] << 8 | data[at + 1]
        if sector in (0, 0xFFFF):
            return tuple(flags)
        if sector != len(flags) + 1 or sector > PROFILE_MAX_SECTOR or data[at + 2] not in (0, 1):
            return ()
        flags.append(data[at + 2] == 1)
    return ()


def _profile_directory(ch, slot, feature, record):
    if "directory" not in record:
        head = b""
        for offset in (0, 16):             # 8 entries, a mouse has at most 5
            head += bytes(_dpi_reply(ch, slot, feature, PROFILE_FN_MEMORY_READ,
                                     [0, 0, 0, offset], minimum=16)[:16])
        record["directory"] = parse_profile_directory(head)
    return record["directory"]


def _read_onboard_control(ch, slot, unit, cache):
    """{feature, mode, sector, record, directory, reason}, or None without 0x8100. Reads only."""
    feature = ch.feature_index(slot, F_PROFILES)
    if not feature:
        return None
    mode = {PROFILE_MODE_ONBOARD: "onboard", PROFILE_MODE_HOST: "host"}.get(
        _dpi_reply(ch, slot, feature, PROFILE_FN_GET_MODE)[0])
    state = {"feature": feature, "mode": mode, "sector": None, "record": None, "directory": (),
             "reason": "onboard_profile_unknown"}
    try:
        sector = _current_profile_sector(ch, slot, feature)
        if sector in (0, 0xFFFF):
            return state
        state["sector"] = sector
        state["reason"] = "onboard_read_failed"
        record = state["record"] = _fetch_profile_record(ch, slot, feature, unit, cache, sector)
        state["reason"] = onboard_preflight(record["raw"], record["format"], record["buttons"])
        state["directory"] = _profile_directory(ch, slot, feature, record)
    except ValueError as error:
        if str(error) == "dpi_onboard_format_unverified":
            state["reason"] = "onboard_format_unverified"
    return state


def _enabled_slots(state):
    """Slots the mouse may be switched to; the running one always counts."""
    return [index for index, enabled in enumerate(state["directory"], 1)
            if enabled or index == state["sector"]]


def _can_persist(state, dpi):
    if not state or not state["record"] or not 1 <= state["sector"] <= PROFILE_MAX_SECTOR:
        return False
    try:
        parse_onboard_dpi(state["record"]["raw"], state["record"]["format"])
    except ValueError:
        return False
    return bool(isinstance(dpi, dict) and dpi.get("canSet"))


def _controls_view(rates=None, onboard=None, dpi=None, error=None):
    hz = list(rates["rates"]) if rates else []
    current = rates["current"] if rates else None
    directory = onboard["directory"] if onboard else ()
    enabled = _enabled_slots(onboard) if onboard else []
    sector = onboard["sector"] if onboard else None
    mode = onboard["mode"] if onboard else None
    return {
        "supported": True,
        "pollingRatesHz": hz or None,
        "currentPollingHz": current,
        "canSetPollingRate": len(hz) > 1 and current in hz,
        "onboardMode": mode,
        "canSwitchOnboardMode": mode is not None,
        "onboardPreflightOk": onboard["reason"] is None if onboard else None,
        "onboardPreflightReason": onboard["reason"] if onboard else None,
        "activeProfileSlot": sector if directory and sector in enabled else None,
        "profileSlotCount": len(directory) or None,
        "enabledProfileSlots": enabled or None,
        # a mouse in host mode refuses to change the stored profile
        "canSwitchProfileSlot": mode == "onboard" and len(enabled) > 1 and sector in enabled,
        "canPersistOnboardDpi": mode is not None and _can_persist(onboard, dpi),
        "keyLayoutMode": None,
        "canSwitchKeyLayout": False,
        "backlightLevel": None,
        "maxBacklightLevel": None,
        "canSetBacklight": False,
        "webDriverUrl": WEB_DRIVER_URL,
        "webDriverLabel": WEB_DRIVER_LABEL,
        "checkedAtUtc": _control_now(),
        "error": error,
    }


def _control_identity(pid, name, kind, unit, slot):
    return kind in ("mouse", "keyboard") and _dpi_identity(pid, name, "mouse", unit, slot)


def _capture_controls(ch, pid, slot, instance, paths, name, kind, unit, identity_live, cache=None, dpi=None):
    """(public controls, internal target or None). Sends read requests only."""
    if (not identity_live or not instance or not paths or 2 not in paths
            or not _control_identity(pid, name, kind, unit, slot)):
        return _controls_view(error="control_identity_unconfirmed"), None
    target = {"provider": "logitech", "pid": pid, "instance": instance, "slot": slot, "unit": unit,
              "name": name, "kind": kind, "long_path": paths[2], "short_path": paths.get(1)}
    try:
        rates = _read_rates(ch, pid, slot)
        # the known profile layouts are mouse layouts; a keyboard's 0x8100 is left alone
        onboard = _read_onboard_control(ch, slot, unit, cache) if kind == "mouse" else None
    except (OSError, IOError, ValueError, TypeError, IndexError):
        return _controls_view(error="control_read_failed"), None
    return _controls_view(rates, onboard, dpi), target


class ControlRefused(ValueError):
    """A control that did not take effect; `code` is the public error."""

    def __init__(self, code, *, unknown=False, confirmed=None):
        super().__init__(code)
        self.code, self.unknown, self.confirmed = code, unknown, confirmed


class _ControlSession:
    """One set_control operation on one open, re-identified device: one write, then a read-back."""

    def __init__(self, ch, target, paths):
        self.ch, self.target, self.paths = ch, target, paths
        self.pid, self.slot, self.unit = target["pid"], target["slot"], target["unit"]
        self.cache = _OnboardCache({}, self.slot)
        self.attempted = False
        self.started_at = _monotonic_now()

    def identify(self):
        if self.ch.request(self.slot, F_ROOT, 1, timeout=PING_TIMEOUT) is None:
            raise ControlRefused("control_device_unavailable")
        if self.ch.identity(self.slot) != tuple(self.target[key] for key in ("name", "kind", "unit")):
            raise ControlRefused("control_target_changed")

    def onboard(self):
        state = _read_onboard_control(self.ch, self.slot, self.unit, self.cache) \
            if self.target["kind"] == "mouse" else None
        if state is None or state["mode"] is None:
            raise ControlRefused("control_unsupported")
        return state

    def send(self, feature, function, params):
        """The one write. "ok", "rejected" (error reply) or "lost" (no reply)."""
        if _fresh_unit(self.ch, self.slot) != self.unit:
            raise ControlRefused("control_target_changed")
        self.attempted = True
        if self.ch.request(self.slot, feature, function, params) is not None:
            return "ok"
        return "rejected" if self.ch.error else "lost"

    def confirm(self, sent, wanted, read, rejected="control_rejected"):
        """`wanted` once the device itself reports it; an acknowledgement alone proves nothing."""
        try:
            confirmed = read()
            same_unit = _fresh_unit(self.ch, self.slot) == self.unit
        except (OSError, IOError, ValueError):
            raise ControlRefused("control_readback_unconfirmed", unknown=True) from None
        if not same_unit:
            raise ControlRefused("control_target_changed", unknown=True)
        if confirmed == wanted:
            return confirmed
        if sent == "rejected":
            raise ControlRefused(rejected, confirmed=confirmed)
        raise ControlRefused("control_readback_mismatch", unknown=sent == "lost", confirmed=confirmed)

    def set_polling_rate(self, hz):
        rates = _read_rates(self.ch, self.pid, self.slot)
        if rates is None:
            raise ControlRefused("control_unsupported")
        if type(hz) is not int or hz not in rates["rates"]:
            raise ControlRefused("control_invalid_value", confirmed=rates["current"])
        expected = self.target.get("expectedLiveValue")
        if expected is not None and rates["current"] != expected:
            raise ControlRefused("control_current_changed", confirmed=rates["current"])
        if rates["current"] == hz:
            return hz
        extended = rates["feature_id"] == F_EXTENDED_REPORT_RATE
        # A stored profile brings its own rate; the mode is never changed behind the user's back.
        mode, _feature = _read_onboard_mode(self.ch, self.slot)
        if expected is not None:
            live = _current_rate(self.ch, self.slot, rates["feature"], rates["feature_id"], rates["link"])
            if live != expected:
                raise ControlRefused("control_current_changed", confirmed=live)
        sent = self.send(rates["feature"], 3 if extended else 2,
                         [RATE_HZ.index(hz) if extended else 1000 // hz])

        def read():
            end = _monotonic_now() + (0 if sent == "rejected" else RATE_SETTLE)
            while True:
                try:
                    current = _current_rate(self.ch, self.slot, rates["feature"], rates["feature_id"], rates["link"])
                except ValueError:
                    current = None
                if current == hz or _monotonic_now() >= end:
                    if current is None:
                        raise ValueError("control_readback_unconfirmed")
                    return current
                time.sleep(0.25)

        return self.confirm(sent, hz, read, "control_requires_host_mode" if mode == PROFILE_MODE_ONBOARD
                            else "control_rejected")

    def set_profile_slot(self, number):
        state = self.onboard()
        if type(number) is not int or not 1 <= number <= len(state["directory"]):
            raise ControlRefused("control_invalid_value", confirmed=state["sector"])
        if state["mode"] != "onboard":
            raise ControlRefused("control_requires_onboard_mode", confirmed=state["sector"])
        if number == state["sector"]:
            return number
        if number not in _enabled_slots(state):
            raise ControlRefused("control_profile_slot_disabled", confirmed=state["sector"])
        # The mouse runs the new profile at once, so it has to pass the same check.
        record = _fetch_profile_record(self.ch, self.slot, state["feature"], self.unit, self.cache, number)
        reason = onboard_preflight(record["raw"], record["format"], record["buttons"])
        if reason:
            raise ControlRefused(reason, confirmed=state["sector"])
        sent = self.send(state["feature"], PROFILE_FN_SET_CURRENT, [0, number])
        return self.confirm(sent, number, lambda: _current_profile_sector(self.ch, self.slot, state["feature"]))

    def set_onboard_mode(self, wanted):
        if wanted not in ("onboard", "host"):
            raise ControlRefused("control_invalid_value")
        state = self.onboard()
        if state["mode"] == wanted:
            return wanted
        if wanted == "onboard" and state["reason"]:
            raise ControlRefused(state["reason"], confirmed=state["mode"])
        feature = state["feature"]

        def read():
            mode = _dpi_reply(self.ch, self.slot, feature, PROFILE_FN_GET_MODE)[0]
            return {PROFILE_MODE_ONBOARD: "onboard", PROFILE_MODE_HOST: "host"}.get(mode)

        sent = self.send(feature, PROFILE_FN_SET_MODE,
                         [PROFILE_MODE_ONBOARD if wanted == "onboard" else PROFILE_MODE_HOST])
        self.confirm(sent, wanted, read)
        if wanted == "onboard":
            try:
                after = self.onboard()
                reason = None if after["sector"] == state["sector"] else after["reason"]
            except (OSError, IOError, ValueError):
                reason = "onboard_profile_unknown"
            if reason:
                # It started another profile than the one checked, and that one is not usable.
                sent = self.send(feature, PROFILE_FN_SET_MODE, [PROFILE_MODE_HOST])
                self.confirm(sent, "host", read)
                raise ControlRefused(reason, confirmed="host")
        return wanted

    def persist_onboard_dpi(self, value):
        state = self.onboard()
        sector, record = state["sector"], state["record"]
        if record is None or not 1 <= sector <= PROFILE_MAX_SECTOR:
            raise ControlRefused(state["reason"] or "control_unsupported")
        try:
            slots, default = parse_onboard_dpi(record["raw"], record["format"])
            view, _feature, supported, *_rest = _dpi_state(self.ch, self.slot, None)
        except ValueError as error:
            raise ControlRefused(str(error) if str(error).startswith("dpi_") else "control_read_failed") from None
        value = view["current"] if value is None else value
        if type(value) is not int or value not in supported or not DPI_MIN <= value <= DPI_MAX:
            raise ControlRefused("control_invalid_value")
        feature, index = state["feature"], None
        if state["mode"] == "onboard":         # in host mode no stored stage is running
            reply = self.ch.request(self.slot, feature, PROFILE_FN_GET_DPI_INDEX)
            if reply and reply[0] < PROFILE_SLOTS and slots[reply[0]]:
                index = reply[0]
        if index is None:
            index = default if default is not None else next(i for i, dpi in enumerate(slots) if dpi)
        if slots[index] == value:
            return value                       # already stored: spare the flash
        patched, _slots = _patch_onboard_sector_dpi(record["raw"], record["format"], index, value)
        # Running out of requests half way would leave a torn sector: address, data, end,
        # read-back, reload and the two identity checks have to fit first.
        remaining = getattr(self.ch.long, "remaining_writes", lambda: None)()
        if remaining is not None and remaining < 2 * ((len(patched) + 15) // 16) + 8:
            raise ControlRefused("control_budget_exceeded")
        if _monotonic_now() - self.started_at > 4.0:
            raise ControlRefused("control_budget_exceeded")
        if _fresh_unit(self.ch, self.slot) != self.unit:
            raise ControlRefused("control_target_changed")
        self.attempted = True
        written = _write_profile_sector(self.ch, self.slot, feature, sector, patched)
        if written == "refused":
            written = "rejected" if self.ch.error else "lost"
        self.cache.pop(self.slot)
        stored = {}

        def read():
            stored["raw"] = _read_profile_sector(self.ch, self.slot, feature, sector, len(patched))
            if stored["raw"] == patched:
                return value
            # Untouched is a clean refusal. Anything else is a damaged profile: say so.
            if stored["raw"] != record["raw"]:
                raise ValueError("control_readback_unconfirmed")
            return slots[index]

        self.confirm(written, value, read)
        self.cache[self.slot] = ((self.unit, sector), _monotonic_now(), dict(record, raw=patched))
        if state["mode"] == "onboard":
            # Volatile: have the mouse load the profile again and stay on the same stage.
            self.ch.request(self.slot, feature, PROFILE_FN_SET_CURRENT, [0, sector])
            self.ch.request(self.slot, feature, PROFILE_FN_SET_DPI_INDEX, [index])
        return value

    def refresh(self):
        """Fresh public evidence after the operation; {} when the device stopped answering."""
        target = self.target
        identity = (self.paths, target["name"], target["kind"], self.unit, True)
        try:
            dpi, dpi_target = (_capture_dpi(self.ch, self.pid, self.slot, target["instance"], *identity, self.cache)
                               if target["kind"] == "mouse" else (None, None))
            controls, live = _capture_controls(self.ch, self.pid, self.slot, target["instance"], *identity,
                                               self.cache, dpi)
        except (OSError, IOError, ValueError, TypeError, IndexError):
            return {}
        return {"dpi": dpi, "dpi_target": dpi_target, "controls": controls if live else None}


CONTROL_OPS = ("set_polling_rate", "set_profile_slot", "set_onboard_mode", "persist_onboard_dpi")


def set_device_control(inventory, target, op, value):
    """Run one user-requested control on the exact device of `target` and read it back."""
    def result(error=None, *, unknown=False, confirmed=None, **evidence):
        return {"success": error is None, "outcomeUnknown": unknown, "error": error,
                "confirmedValue": None if unknown else confirmed, **evidence}

    if op not in CONTROL_OPS:
        return result("control_unsupported")
    if (not isinstance(target, dict) or type(target.get("pid")) is not int or type(target.get("slot")) is not int
            or not isinstance(target.get("instance"), str) or not target["instance"]
            or not isinstance(target.get("long_path"), (bytes, str)) or not target["long_path"]
            or target.get("short_path") is not None and not isinstance(target["short_path"], (bytes, str))
            or not _control_identity(target["pid"], target.get("name"), target.get("kind"),
                                     target.get("unit"), target["slot"])):
        return result("control_invalid_target")
    filtered = [entry for entry in inventory or () if isinstance(entry, dict)
                and entry.get("vendor_id", LOGITECH_VID) == LOGITECH_VID]
    paths = LogitechProvider._collections(filtered).get((target["pid"], target["instance"]))
    if not paths or paths.get(2) != target["long_path"] or paths.get(1) != target.get("short_path"):
        return result("control_receiver_changed")
    session = None
    channel = None
    try:
        channel = _Channel(paths.get(1), paths[2])
        session = _ControlSession(channel, target, paths)
        session.identify()
        try:
            confirmed = getattr(session, op)(value)
        except ControlRefused as refused:
            evidence = session.refresh() if session.attempted and not refused.unknown else {}
            return result(refused.code, unknown=refused.unknown, confirmed=refused.confirmed, **evidence)
        return result(confirmed=confirmed, **session.refresh())
    except ControlRefused as refused:
        return result(refused.code, unknown=refused.unknown, confirmed=refused.confirmed)
    except (OSError, IOError, ValueError, TypeError, KeyError, IndexError):
        attempted = session is not None and session.attempted
        return result("control_readback_unconfirmed" if attempted else "control_read_failed", unknown=attempted)
    finally:
        if channel is not None:
            channel.close()


class LogitechProvider(Provider):
    name = "logitech"

    def __init__(self):
        self._diag: List[str] = []
        # a slot is (product id, receiver instance, device index)
        self._ids: Dict[Tuple[int, str, int], Tuple[str, str, str]] = {}   # slot -> identity
        self._asleep: Set[Tuple[int, str, int]] = set()   # paired slots that stopped answering
        self._last: Dict[str, Tuple[DeviceStatus, float]] = {}
        self._slot_key: Dict[Tuple[int, str, int], str] = {}   # slot -> last icon key
        self._onboard: Dict[Tuple[int, str, int], tuple] = {}  # slot -> decoded 0x8100 profile
        self._adc_charge_hold: Dict[str, Tuple[int, float]] = {}  # headset key -> (ocv %, start mono s)

    def _ping(self, ch: _Channel, slot: Tuple[int, str, int]) -> bool:
        """True if a device in this slot answers. Also records why a slot did not answer."""
        idx = slot[2]
        # A paired device that is asleep does not answer at all. That costs the full
        # ping timeout. Thus a slot that went silent gets the short timeout until it
        # answers again.
        timeout = TIMEOUT if slot in self._asleep else PING_TIMEOUT
        if ch.request(idx, F_ROOT, 1, timeout=timeout) is not None:
            self._asleep.discard(slot)
            return True
        name = self._ids.get(slot, ("",))[0] or "paired device"
        if not ch.error:
            self._asleep.add(slot)
            self._diag.append(f"  idx={idx} '{name}': no answer (asleep)")
            return False
        self._asleep.discard(slot)
        if ch.error_code == ERR_EMPTY_SLOT:
            # nothing paired here: forget the old name, a new device can take the slot
            self._ids.pop(slot, None)
        elif ch.error_code in (ERR_UNREACHABLE, ERR_CONNECT_FAIL):
            self._diag.append(f"  idx={idx} '{name}': switched off or out of range")
        elif ch.error_code == ERR_OLD_PROTOCOL:
            self._diag.append(f"  idx={idx}: HID++ 1.0 device")
        else:
            self._diag.append(f"  idx={idx}: error {ch.error_code:02x}")
        return False

    def _read(self, ch: _Channel, pid: int, idx: int,
              instance: str = "", multi: bool = False, paths=None) -> Optional[DeviceStatus]:
        slot = (pid, instance, idx)
        if not self._ping(ch, slot):
            if (ch.error and ch.error_code == ERR_OLD_PROTOCOL
                    and pid not in PASSTHROUGH_PIDS and not _is_bt_hidpp_pid(pid)):
                # HID++ 1.0: no feature table, but the old battery registers
                st = self._register_battery(ch, slot, pid, idx, instance, multi)
                if st is None:
                    self._diag.append(f"  idx={idx}: no battery register answered")
                return st
            return None
        identity_live = slot not in self._ids
        if slot in self._ids:
            name, kind, unit = self._ids[slot]
            live_kinds = ("mouse", "", "keyboard") if getattr(self, "_read_dpi_enabled", True) else ("mouse", "")
            if kind in live_kinds and _dpi_slot_allowed(pid, idx):
                # Device controls never rely on the battery reader's cached unit.
                try:
                    fresh = ch.identity(idx)
                    if all(fresh):
                        name, kind, unit = fresh
                        self._ids[slot] = fresh
                        identity_live = True
                except (OSError, IOError, ValueError):
                    pass
        else:
            name, kind, unit = ch.identity(idx)
            # keep it only when the read worked; a device that just woke up can miss
            # a request, and a half-read identity would stick until the app restarts
            if name or unit:
                self._ids[slot] = (name, kind, unit)
        if pid in HEADSETS:
            name, kind = name or HEADSETS[pid], "headset"
        name = name or "Logitech device"
        for feature in BATTERY_FEATURES:
            fi = ch.feature_index(idx, feature)
            if not fi:
                continue
            r = ch.request(idx, fi, 1 if feature == F_UNIFIED else 0)
            if r is None:
                if feature == F_ADC and ch.error:
                    self._diag.append(f"  idx={idx} '{name}': headset connected but inactive")
                continue
            actual = getattr(ch, "last_reply_length", len(r))
            if actual < 3:
                self._diag.append(f"  idx={idx} '{name}' feature {feature:04x}: short reply ({actual}B)")
                continue
            level, chg, approx = parse_battery(feature, r[:actual], pid=pid)
            self._diag.append(f"  idx={idx} '{name}' unit={unit or '?'} feature {feature:04x}: "
                              f"{hexdump(r, 4)} -> {approx or f'{level}%'}{' (charging)' if chg else ''}")
            if level is not None:
                battery_time = _dpi_now()
                # The unit id is stable across receiver and cable and tells identical
                # devices apart; without one, fall back to the receiver slot. Two
                # receivers of the same kind hand out the same unit ids, so the
                # receiver's instance joins the key only when there is more than one - a
                # single receiver keeps the plain key, and its devices keep their icons
                # between the receiver and the cable.
                prefix = instance + ":" if multi else ""
                key = f"logitech:{prefix}{unit}" if unit else f"logitech:{prefix}{pid:04x}:{idx}"
                # the key of a slot can change (the unit id was read later, or another
                # device took the slot): drop the old icon now, not after ASLEEP_KEEP
                old = self._slot_key.get(slot)
                if old and old != key:
                    self._last.pop(old, None)
                    self._adc_charge_hold.pop(old, None)
                self._slot_key[slot] = key
                if feature == F_ADC:
                    # Headset terminal voltage jumps immediately on USB plug-in (#4679);
                    # anchor to the recent discharging OCV reading and ramp smoothly (~2h full).
                    if not chg:
                        self._adc_charge_hold.pop(key, None)
                    else:
                        now_m = _monotonic_now()
                        if key not in self._adc_charge_hold:
                            prev = self._last.get(key)
                            if (prev is not None and not prev[0].charging
                                    and 0 <= now_m - prev[1] <= ADC_CHARGE_HOLD_MAX_AGE_S
                                    and level - prev[0].level >= ADC_CHARGE_HOLD_JUMP):
                                self._adc_charge_hold[key] = (prev[0].level, now_m)
                        if key in self._adc_charge_hold:
                            base_level, started = self._adc_charge_hold[key]
                            if level < base_level:
                                self._adc_charge_hold.pop(key, None)
                            else:
                                elapsed = max(0.0, now_m - started)
                                level = min(level, 99, base_level + int(elapsed // ADC_CHARGE_RATE_S_PER_PCT))
                                approx = "estimated from voltage (charging)"
                dpi, target = None, None
                if getattr(self, "_read_dpi_enabled", True) and kind == "mouse" and _dpi_slot_allowed(pid, idx):
                    dpi, target = _capture_dpi(ch, pid, idx, instance, paths, name, kind, unit, identity_live,
                                               _OnboardCache(self._onboard, slot))
                    if isinstance(dpi, dict) and dpi.get("error"):
                        self._diag.append(f"  idx={idx} '{name}': dpi={dpi['error']}")
                controls, control_target = None, None
                if (getattr(self, "_read_dpi_enabled", True) and kind in ("mouse", "keyboard")
                        and _dpi_slot_allowed(pid, idx)):
                    controls, control_target = _capture_controls(
                        ch, pid, idx, instance, paths, name, kind, unit, identity_live,
                        _OnboardCache(self._onboard, slot), dpi)
                    if controls["error"]:
                        self._diag.append(f"  idx={idx} '{name}': controls={controls['error']}")
                return DeviceStatus(key, name, level, chg, True, "logitech", approx=approx,
                                    kind=kind, via="bluetooth" if _is_bt_hidpp_pid(pid) else "",
                                    dpi=dpi, dpi_target=target,
                                    controls=controls, control_target=control_target,
                                    measured_at_utc=battery_time if dpi is not None else None,
                                    queried_at_utc=battery_time if dpi is not None else None)
        # nothing from the 2.0 features: an older device may answer its
        # registers instead (it has no feature table at all)
        if pid not in PASSTHROUGH_PIDS and not _is_bt_hidpp_pid(pid):
            st = self._register_battery(ch, slot, pid, idx, instance, multi)
            if st is not None:
                return st
        self._diag.append(f"  idx={idx} '{name}': no battery reading")
        return None

    def _register_battery(self, ch: _Channel, slot, pid: int, idx: int,
                          instance: str, multi: bool) -> Optional[DeviceStatus]:
        """Battery of a HID++ 1.0 device, from the old registers (Solaar's way).

        A device without a feature table reports through registers instead; the
        charge register (0x0D) is tried first, then the status one (0x07) - the
        order Solaar uses for a register the device's descriptor does not name.
        Registers are only ever read.
        """
        for reg in (REG_BATTERY_CHARGE, REG_BATTERY_STATUS):
            r = ch.read_register(idx, reg)
            if r is None:
                continue
            min_len = 2 if reg == REG_BATTERY_STATUS else 3
            actual = getattr(ch, "last_reply_length", len(r))
            if actual < min_len:
                continue
            level, chg, approx = parse_register_battery(reg, r[:actual])
            if level is None:
                continue
            name = self._ids.get(slot, ("",))[0] or "Logitech device"
            self._diag.append(f"  idx={idx} '{name}': register {reg:02x}: "
                              f"{approx or f'{level}%'}{' (charging)' if chg else ''}")
            prefix = instance + ":" if multi else ""
            key = f"logitech:{prefix}{pid:04x}:{idx}"
            old = self._slot_key.get(slot)
            if old and old != key:
                self._last.pop(old, None)
            self._slot_key[slot] = key
            return DeviceStatus(key, name, level, chg, True, "logitech",
                                approx=approx, kind="")
        return None

    @staticmethod
    def _passthrough_proven(d: dict, slot_kind: int) -> bool:
        report_id, length = PASSTHROUGH_REPORTS[slot_kind]
        in_sizes, out_sizes = d.get("input_report_sizes"), d.get("output_report_sizes")
        pid = d.get("product_id")
        allowed_pid = pid in PASSTHROUGH_PIDS or (slot_kind == 2 and _is_bt_hidpp_pid(pid))
        return (d.get("vendor_id") == LOGITECH_VID
                and allowed_pid
                and bool(d.get("path"))
                and bool(_instance(d))
                and type(d.get("input_report_length")) is int
                and type(d.get("output_report_length")) is int
                and d["input_report_length"] == length
                and d["output_report_length"] == length
                and isinstance(in_sizes, dict) and in_sizes.get(report_id) == length
                and isinstance(out_sizes, dict) and out_sizes.get(report_id) == length)

    @staticmethod
    def _collections(infos: List[dict]) -> Dict[Tuple[int, str], Dict[int, bytes]]:
        """The HID++ collections of each device: (pid, instance) -> {1: short, 2: long path}.
        Keyed by the receiver's instance too: the product id alone merges two receivers of
        the same kind (any two Unifying receivers are 0xC52B). A headset has only a long path."""
        groups: Dict[Tuple[int, str], Dict[int, bytes]] = {}
        headset: Dict[Tuple[int, str], bytes] = {}
        passthrough: Dict[Tuple[int, str], Dict[int, List[dict]]] = {}
        for d in infos:
            if not isinstance(d, dict):
                continue
            vid = d.get("vendor_id", LOGITECH_VID)
            if vid != LOGITECH_VID:
                continue
            pid = d.get("product_id")
            path = d.get("path")
            if type(pid) is not int or not isinstance(path, (bytes, str)) or not path:
                continue
            page, usage = d.get("usage_page"), d.get("usage")
            inst = _instance(d)
            key = (pid, inst)
            if page == 0xFF00 and usage in (1, 2):
                groups.setdefault(key, {})[usage] = path
            elif pid in PASSTHROUGH_PIDS and (page, usage) in PASSTHROUGH_COLLECTIONS:
                if not inst:
                    continue
                slot_kind = PASSTHROUGH_COLLECTIONS[(page, usage)]
                passthrough.setdefault(key, {}).setdefault(slot_kind, []).append(d)
            elif _is_bt_hidpp_pid(pid) and (page, usage) == BT_HIDPP_COLLECTION:
                if not inst:
                    continue
                passthrough.setdefault(key, {}).setdefault(2, []).append(d)
            elif pid in HEADSETS and (page, usage) == HEADSET_COLLECTION.get(pid, (0xFF43, 0x0202)):
                # only the headsets in the list: other devices never got a request on
                # these collections, and must not get one now
                headset[key] = path
        # the ff00 collections win; passthrough FF43:0301/0302 requires unique proven reports
        for key, by_slot in passthrough.items():
            if 2 in groups.get(key, {}):
                continue
            long_rows = by_slot.get(2, [])
            short_rows = by_slot.get(1, [])
            if len(long_rows) != 1 or len(short_rows) > 1:
                continue
            if not LogitechProvider._passthrough_proven(long_rows[0], 2):
                continue
            entry = {2: long_rows[0]["path"]}
            if len(short_rows) == 1:
                if not LogitechProvider._passthrough_proven(short_rows[0], 1):
                    continue
                entry[1] = short_rows[0]["path"]
            groups.setdefault(key, {}).update(entry)
        # the ff00 collections win; the headset collection is used only without them
        for key, path in headset.items():
            if 2 not in groups.get(key, {}):
                groups.setdefault(key, {})[2] = path
        return groups

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        try:
            infos = hidlist.enumerate(LOGITECH_VID)
        except Exception as e:  # pragma: no cover
            log.warning("hid.enumerate(logitech): %s", e)
            infos = []

        groups = self._collections(infos)
        repeats = {pid for pid, _i in groups
                   if sum(1 for p, _j in groups if p == pid) > 1}   # more than one receiver
        found: Dict[str, DeviceStatus] = {}
        for (pid, inst), paths in groups.items():
            if 2 not in paths:
                continue
            product = next(
                (d.get("product_string") or "" for d in infos if isinstance(d, dict) and d.get("product_id") == pid),
                "",
            )
            receiver = (pid not in PASSTHROUGH_WIRED and not _is_bt_hidpp_pid(pid)
                        and (pid in RECEIVERS or "receiver" in product.lower()))
            tag = f" instance {inst}" if pid in repeats else ""
            self._diag.append(f"[Logitech] pid={pid:04x} '{product}'{tag}"
                              f"{' (headset)' if pid in HEADSETS else ''}")
            try:
                ch = _Channel(paths.get(1), paths[2])
            except (OSError, IOError) as e:
                self._diag.append(f"  open: {e}")
                continue
            try:
                slots = ((1,) if pid in PASSTHROUGH_RECEIVERS
                         else range(1, 7) if receiver else (0xFF,))
                for idx in slots:
                    st = self._read(ch, pid, idx, inst, pid in repeats, paths)
                    # the same device on the cable and through the receiver: charging wins
                    if st and (st.key not in found or st.charging):
                        found[st.key] = st
            except (OSError, IOError, ValueError) as e:
                self._diag.append(f"  error: {e}")
            finally:
                ch.close()

        now = _monotonic_now()
        out = list(found.values())
        for st in out:
            self._last[st.key] = (st, now)
        # asleep or switched off: keep the last value greyed out for a while
        for key, (st, t) in list(self._last.items()):
            if key in found:
                continue
            if 0 <= now - t < ASLEEP_KEEP and groups:
                out.append(DeviceStatus(key, st.name, st.level, False, False, "logitech",
                                        approx=st.approx, kind=st.kind, via=st.via,
                                        charging_known=False))
            else:
                del self._last[key]
                self._adc_charge_hold.pop(key, None)
        return out

    def set_control(self, target, op, value) -> dict:
        """Tier-2 user control; server.py scopes hidlist and the HID guard to one device first."""
        answer = set_device_control(hidlist.enumerate(LOGITECH_VID), target, op, value)
        if isinstance(target, dict):           # whatever happened, read the profile anew next time
            self._onboard.pop((target.get("pid"), target.get("instance"), target.get("slot")), None)
        return answer

    def diagnostics(self) -> List[str]:
        return list(self._diag)

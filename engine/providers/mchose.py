"""MCHOSE wireless mice on the 2.4 GHz receiver (M7 Ultra 5253:1020 confirmed on hardware).

Protocol from MCHOSE's own driver, recovered and documented by @alexfrih in
github.com/alexfrih/mchose-linux (PROTOCOL.md, from the M HUB web bundle), which covers
the 0x5253 family: L7/L7 Pro/L7 Ultra, M7, A7, K7. What this mouse forced on top of that
document, all of it measured on the M7 Ultra with firmware 5.2.7.0:

  * the configuration collection is usage page 0xFF01. The sibling collection on the same
    interface (0xFF0B, usage 0x104) never answers anything, on any report id or length.
  * two report ids: 0x11 (20 bytes) and 0x12 (64 bytes), both *feature* reports. Reads are
    written as feature reports too; output reports are not used.
  * every payload byte is inverted (^ 0xFF), padding included, so a zero tail goes on the
    wire as FF FF FF.
  * a reply echoes cmd ^ 0xFF in byte 1 and inverts its payload from byte 2.
  * 0x06 returns: vid:u16, model:u16, firmware:u32, flags:u8, level:u8, charging:u8 and
    then a second level/charging pair with the same values. Charging is 1 while the mouse
    is on the cable, 0 otherwise. The flags byte reads as the radio link state (0x09 on
    the dongle, 0x00 while wired).
  * **it must be re-asked for every attempt.** One request followed by repeated reads only
    ever returns the request itself (raw, then decoded, alternating) - the reference
    driver's "retry the read" advice is what makes this work here, and about one exchange
    in two carries a real answer anyway.
  * **the receiver only answers while the mouse itself is awake.** Asleep, it still answers
    the frame, but with an all-zero payload: measured here as eight seconds of zeros
    followed by the real 100% the moment the mouse was moved. It is the mouse's idle timer
    that decides, so a silent mouse is a normal state - keep the last value on a greyed-out
    icon, exactly like a Razer mouse that has gone idle, rather than calling it a fault.
  * the receiver also pushes a device-info notice on input report 0x13 (01 01 00 <level>
    02 03 06 <..> "M7 Ultra"), which independently reported the same level.

Also measured on the cable: the mouse answers on its own wired PID (5253:0031 - the same
number it reports as the model id) with the same collection and the same command, while
the receiver goes quiet, so the charging source wins and the icon stays single.

The G7 is a different chip on a different vendor id (A8A5:2255, 'YJX-CHIP', while the
0x5253 receivers are RealTek) and speaks a different protocol, worked out by @kek353 from
their own monitor and the HID dump in issue #8: a 65-byte output report starting
``00 55 30 A5 0B 2E 01 01 01``, answered by an input report starting ``AA 30`` whose byte 8
is the level and byte 9 the charging flag. Its vendor collections are 0xFFA5:0x88,
0xFF05:0x88 and 0xFF01:0x10; only the last one is written to, as in @kek353's monitor.
**Confirmed on @kek353's own G7** (issue #8): the probe answers
``aa 30 a5 0b 0a 01 01 01 2e 00 00 00``, so byte 8 = 0x2E = 46% and byte 9 = 0 while the
mouse sits on its dongle, and that level is the one their tool shows. On its cable the same
read answers ``aa 30 a5 3c 0a 01 01 01 2e 01 00 00`` (byte 9 = 1 while charging) with the
PID unchanged, so a G7 keeps a single icon the way the M7 Ultra does.

The 0x3837 family is the same protocol on MCHOSE's newer vendor id: the reference driver
"treats both identically" and matches on the vendor id plus the vendor collection rather
than by model list, which is what this provider does as well. The diagnostics in issue #4
(a MCHOSE A7 V2 Ultra, 3837:100b, RealTek strings, collections 0xFF0B:0x104 and
0xFF01:0x01 on interface 2) have exactly that shape, and the reference documents the status
read on the *short* 0x11 report, so both report ids are tried before a poll gives up.
Exception: A7 V3's 3837:1018 and 3837:1014 receivers share the collection but use
output report 0x4D and a different command set (OpenMouse's V3 codec). Its separate
read-only path below prefers FF01:0001 with confirmed 64-byte Windows buffers
for input/output report 4D, including the model-specific Windows descriptor check below.
Only 1018 may use a uniquely proven FF0B:00C4 on the same USB parent when FF01 is
absent or definitively excludes 4D/64. It never falls back to a legacy exchange.
See the V3 source/license notes in upstream-protocols.md.
3837:600A is the V9 Turbo+ headset (mchose_headset); 3837:6008 is its lighting
device. Both are excluded before any mouse I/O (用户实机抓包，#61).

The first-generation A5 / AX5 series (0x2023 - the 1K receiver F013, the 4K receiver F015,
the AX5 2.4G receiver F024 [#2576, Grade C battery-only], and the wired mouse F019; issue #149)
speaks a third exchange, taken from the community web driver
z750sasr/mchose-a5-pro-max-web-driver (MIT, whose transport the independent Klegus/mchose-macos
table agrees with for the same ids): 64-byte *feature* reports on the vendor collection, usage
page 0xFFFF preferred, report id 0. The request carries route 2 (mouse) at byte 2, its own
length 2 at byte 3, page 0 at byte 4 and command 0x83 at byte 5; the reply is the report read
back, starting with the 0xA1 marker and echoing page and command at its bytes 4 and 5, with
charging in byte 6 (non-zero) and the level in byte 7 - clamped to 100, exactly as the
reference clamps it. The reference writes once, waits its 34 ms, then reads back up to eight
times with one re-send in the middle; silent means the mouse is asleep. **Confirmed on the
reporter's hardware** (@Pekish992, #149): his run showed 22 % and then 25 % while charging,
matching the MCHOSE software and its charging animation. His diagnostics pinned the receiver
(2023:f013, product string 'MCHOSE A5 2.4G', vendor collections ffa0:0001 and ffff:0001 on
interface 1, ffff:0000 on interface 2); the 4K receiver and the wired ids are still untried.

Not verified: the 0x3837 family (the device in issue #4 is not here), other models, and the
meaning of the second level/charging pair in the 0x5253 reply (it has matched the first pair
in every reading so far).
"""
from __future__ import annotations

from datetime import datetime, timezone
import hashlib
import json
import re
import time
from typing import Dict, List, Optional, Tuple

import hid

import hid_guard
import vendor_coexist
from battery_hid import report_proof_summary
from families import processes
from . import hidlist
from .base import DeviceStatus, Provider, hexdump, log

MCHOSE_STAND_ASIDE_PROCESSES = ("m hub.exe", "mhub.exe", "mchose hub.exe")

# 0x5253 is the family measured here and keeps the plain icon key; 0x3837 is the newer
# MCHOSE vendor id the reference driver treats identically (issue #4's A7 V2 Ultra).
MEASURED_VID = 0x5253
MCHOSE_VIDS = (MEASURED_VID, 0x3837)

# OpenMouse mouse-protocol, 30d6ad37d0ecc9fff53f86d5058d67a88e07150d, src/mchose/index.ts.
LEGACY_3837_PIDS = frozenset({
    0x100A,  # OpenMouse MCHOSE_LINK_PRODUCT_IDS: Bluetooth.
    0x100B,  # OpenMouse MCHOSE_LINK_PRODUCT_IDS: 2.4 GHz receiver.
    0x1020,  # OpenMouse MCHOSE_LINK_PRODUCT_IDS: 8K receiver.
    0x4015,  # OpenMouse MCHOSE_PRODUCTS: L7 Pro+.
    0x4018,  # OpenMouse MCHOSE_PRODUCTS: A7 V2 Pro.
    0x4019,  # OpenMouse MCHOSE_PRODUCTS: A7 V2 Ultra.
    0x4021,  # OpenMouse MCHOSE_PRODUCTS: A7 V2 Ultra+.
    0x4022,  # #537 旧路径电量读数。仅一条用户记录，待复审。
    0x4023,  # OpenMouse MCHOSE_PRODUCTS: A7 V2 Pro+.
})

# Exact C-grade candidate. Source: M HUB's 100C -> 11/06 chain and
# OpenMouse 30d6ad37 V2 codec/transport, not a 100C hardware capture.
A5V2_VID, A5V2_PID = 0x3837, 0x100C
A5V2_NAME = "MCHOSE A5 V2 Ultra"
A5V2_PRODUCT_DISPLAY = {
    "mchose a5 v2 ultra": "MCHOSE A5 V2 Ultra",
    "a5 ultra": "MCHOSE A5 Ultra",
}
A5V2_PRODUCT_NAMES = frozenset(A5V2_PRODUCT_DISPLAY)
# Aligned with #1186 RealTek A5 hardware capture (pay[0:2]=0x0001) and 41E4:1102 (#1693).
# Also accepts 0x0BDA (RealTek A5 ultra wired/reply VID, #4472).
A5V2_REPLY_HEADERS = (A5V2_VID, 0x5253, 0x41E4, 0x0001, 0x0BDA)
A5V2_ATTEMPTS, A5V2_TIMEOUT, A5V2_GAP = 20, 2.0, 0.09
# Official M HUB also maps 41E4:1102 ("MCHOSE A5 V2 Ultra", #1693) to the same
# FF01:0001 V2 Feature 0x11/0x06 protocol (pids: ["4353", "4354", "4108"]).
A5V2_41E4_VID, A5V2_41E4_PID = 0x41E4, 0x1102
A5V2_41E4_REPLY_HEADERS = (0x41E4, 0x3837, 0x5253, 0x0001)
LEGACY_5253_PIDS = frozenset({0x1020, 0x1021, 0x100B, 0x100A, 0x0031})
# Official M HUB maps 3837:1001 ("MCHOSE K7 Ultra") to V2 Feature 0x11/0x06.
K7_ULTRA_VID, K7_ULTRA_PID = 0x3837, 0x1001
K7_ULTRA_NAME = "MCHOSE K7 Ultra"
# Official M HUB maps 0BDA:4762 ("A5 ultra"/"A5 Ultra" & "G3 Mouse 8K"/"G3 Mouse 4K"
# for MCHOSE G3 Ultra 8K/4K, #1726) to V2 Feature 0x11/0x06;
# #1186 hardware capture confirms pay[0:2]=0x0001 and pay[2:4]=0x4762 (PID self-check).
# Exclude exact "G3 Mouse" (M HUB isG3Mouse() explicitly blocks readCommandEntrance for it).
A5_ULTRA_VID, A5_ULTRA_PID = 0x0BDA, 0x4762
A5_ULTRA_NAME = "MCHOSE A5 Ultra"
A5_ULTRA_PRODUCT_DISPLAY = {
    "a5 ultra": "MCHOSE A5 Ultra",
    "mchose a5 ultra": "MCHOSE A5 Ultra",
    "g3 mouse 8k": "MCHOSE G3 Ultra 8K",
    "g3 mouse 4k": "MCHOSE G3 Ultra 4K",
    "mchose g3 ultra 8k": "MCHOSE G3 Ultra 8K",
    "mchose g3 ultra 4k": "MCHOSE G3 Ultra 4K",
}
A5_ULTRA_PRODUCT_NAMES = frozenset(A5_ULTRA_PRODUCT_DISPLAY)
A5_ULTRA_REPLY_HEADERS = (0x0001, A5_ULTRA_VID)

# Read-only V3 subset, adapted 2026-11-04 from OpenMouse mouse-protocol
# 30d6ad37d0ecc9fff53f86d5058d67a88e07150d, src/mchose/v3.ts and
# src/drivers/mchose/v3-hid.ts (AGPL-3.0; see upstream-protocols.md).
# The upstream hardware capture is an Ultra+ sibling, not this Pro: level C.
V3_VID, V3_PID = 0x3837, 0x1018
V7_VID, V7_PID = 0x3837, 0x101D
V7_NAME = "MCHOSE V7 Pro"
# M HUB newMouseFilters (Report 0x4D 64B readDeviceInfo 0x0900):
# A5 V3 / A7 V3 / K5 Ultra (#1587/#1588) / K7 V2 / R7 Ultra / V7 Pro / G3 V3.
V3_PIDS = {
    0x1018: "MCHOSE A7 V3 Pro (V3 8K 接收器)",
    0x1014: "MCHOSE A7 V3 Ultra+",  # Fallback; #276 verified this model, not every 1014.
    0x1016: "MCHOSE V3 1K 接收器",
    0x101C: "MCHOSE V3 鼠标接收器",
    0x101D: "MCHOSE V7 Pro",
    0x4026: "MCHOSE V3 鼠标",
    0x4027: "MCHOSE V3 鼠标",
    0x4028: "MCHOSE V3 鼠标",
    0x4029: "MCHOSE V3 鼠标",
    0x402A: "MCHOSE V3 鼠标",
    0x4030: "MCHOSE V3 鼠标",
    0x4031: "MCHOSE V3 鼠标",
    0x4032: "MCHOSE V3 鼠标",
    0x4033: "MCHOSE V3 鼠标",
    0x4034: "MCHOSE V3 鼠标",
    0x4035: "MCHOSE V3 鼠标",
    0x4037: "MCHOSE V3 鼠标",
    0x4038: "MCHOSE K5 Ultra",
    0x403A: "MCHOSE V3 鼠标",
    0x403B: "MCHOSE V3 鼠标",
    0x403D: "MCHOSE V3 鼠标",
    0x403E: "MCHOSE V3 鼠标",
    0x4041: "MCHOSE V3 鼠标",
}
# The Ultra+ may enumerate with the 1014 receiver PID instead of the 1018 one and
# then reconstructs the same 4D/64 Windows descriptor as its 1018 sibling: two
# 63-byte Input items (127 with the report id) while HidP reports 64. Reported on
# hardware 2026-11-22: a 3837:1014 "MCHOSE A7 V3 Ultra+" with that descriptor shape
# answered the read-only 4D power query (40 %, not charging). Only this exact model
# name and declaration may use the Windows report confirmation.
V3_WINDOWS_REPORT_PIDS = (V3_PID, 0x1014)
V3_WINDOWS_REPORT_PRODUCTS = frozenset({
    "MCHOSE A5 V3 Ultra+(3955)",
    "MCHOSE A7 V3",
    "MCHOSE A7 V3 Pro",
    "MCHOSE A7 V3 Pro+",
    "MCHOSE A7 V3 Ultra",
    "MCHOSE A7 V3 Ultra+",
    "MCHOSE A7 V3-X",
    "MCHOSE A7 V3 Magnetic",
    "MCHOSE K7 V2 Pro",
    "MCHOSE K7 V2 Pro+",
    "MCHOSE K7 V2 Ultra",
    "MCHOSE K7 V2 Ultra+",
    "MCHOSE K5 Pro",
    "MCHOSE K5 Ultra",
    "MCHOSE R7 Ultra",
})
V3_USAGE = (0xFF01, 0x0001)
V3_ALTERNATE_USAGE = (0xFF0B, 0x00C4)  # 1018 only; actual #493 placement unknown.
V3_REPORT_ID, V3_REPORT_LEN = 0x4D, 64  # includes the report ID; body is 63 bytes
V3_CMD_POWER = 0x0900
V3_TIMEOUT_MS = 1500                  # upstream observed deferred replies at ~1 s
V3_MAX_READS = 32
V3_BUSY_RETRIES = 2                   # M HUB mcReadWithRetry: bounded retry only on explicit 0xFF busy
V3_BUSY_RETRY_DELAY_S = 0.03          # M HUB sleep(30) between busy retries

# model ids seen in the 0x06 reply (the receiver's own PID does not identify the mouse:
# 0x1020 is used by the M7 Ultra and by the L7 Pro)
MODEL_NAMES = {
    0x0031: "MCHOSE M7 Ultra",
}

# The G7: another chip (0xA8A5, 'YJX-CHIP') and another protocol, from @kek353's monitor
# and the HID dump in issue #8 - see the module docstring. Unverified: no device here.
# Official EWEADN WebHID (sdk-mouse-freq) also uses A8A5:2255 FF01:0010 with
# freqLinkHint:"c" (64-byte Report ID 0xF0: [0xF0, 0x30, 0xA5, 0x0B, 0x2E, 0x01, 0x01, 0x01]).
G7_VID = 0xA8A5
G7_PID = 0x2255
G7_REQUEST = bytes([0x00, 0x55, 0x30, 0xA5, 0x0B, 0x2E, 0x01, 0x01, 0x01]).ljust(65, b"\x00")
G7_FREQ_C_REPORT_ID = 0xF0
# YJX Protocol C (Report 0xF0, 64B) read-only mouse battery query (#4246/#4018/#4060).
# EWEADN freq-c models stay strictly blocked before open; this frame is only sent to
# non-EWEADN, non-MCHOSE-G7 A8A5:2255 mice proving FF01:0010 Report 0xF0 64B.
YJX_PROTOCOL_C_REQUEST = bytes([G7_FREQ_C_REPORT_ID, 0x30, 0x01]).ljust(64, b"\x00")
G7_FREQ_C_REQUEST = YJX_PROTOCOL_C_REQUEST
# Official EWEADN Hub (main.cad5a43275d2ac4192ca.js + main.sdk-mouse-freq) splits some
# A8A5:2255 models into scheme "a" (unnumbered Report 0/65B, battery query enabled) vs
# scheme "c" (Report 0xF0/64B, skipped due to static 100%). #3781 X23SE exposes 0x00/65B.
EWEADN_FREQ_A_REQUEST = bytes([0x00, 0x55, 0x30, 0x01, 0x0B, 0x2E, 0x01, 0x01, 0x01]).ljust(65, b"\x00")
EWEADN_FREQ_A_PRODUCTS = frozenset({
    "eweadn x23se", "eweadn x23", "eweadn x23max",
    "eweadn x23 carbon", "eweadn x23l carbon",
})
G7_HEADER = b"\xaa\x30"
G7_FREQ_C_HEADER = b"\xf0\x30"
G7_LEVEL_BYTE = 8
G7_CHARGE_BYTE = 9
G7_READS = 25                 # a non-blocking read loop, ~0.5 s at G7_READ_GAP
G7_READ_GAP = 0.02
EWEADN_FREQ_C_PRODUCTS = frozenset({
    "eweadn x23 pro", "eweadn x23pro", "eweadn x23se", "eweadn x23 carbon",
    "eweadn e9", "e9carbon", "e9procarbon",
    "eweadn a6", "eweadn e11", "eweadn e11 pro",
    "eweadn e7", "eweadn e7 pro", "eweadn g2se a",
    "eweadn s2", "eweadn s9se", "s7 plus",
    "v3pro 2.4g",
})
# Exact (casefolded) A8A5:2255 product names whose unnumbered 00 55 30 reply is a
# confirmed static 100% (official software shows no level either). Only these names
# are skipped; the generic "2.4G Wireless Receiver" and MCHOSE G7 stay on their path.
G7_STATIC_FULL_PRODUCTS = frozenset({
    "ml mx301_2.4g",   # #4030: 名龙星球 MX301, always 100%, official driver reads nothing
})

# The first-generation A5 Pro Max: a third exchange on vendor id 0x2023 (see the module
# docstring). One icon for the mouse whether it sits on a dongle or on its cable.
A5_VID = 0x2023
A5_PIDS = {
    0xF013: "MCHOSE A5 Pro Max (1K receiver)",
    0xF015: "MCHOSE A5 Pro Max (4K receiver)",
    0xF017: "MCHOSE A5 Pro (wired)",
    0xF018: "MCHOSE A5 Pro Max (receiver)",
    0xF019: "MCHOSE A5 Pro Max (wired)",
    0xF024: "MCHOSE AX5 (2.4G receiver)",
}
A5_USAGE_PAGE = 0xFFFF        # the page the reference prefers
A5_REPORT_ID = 0x00           # what both references report on Windows
A5_PAGE = 0x00
A5_CMD_BATTERY = 0x83
A5_ROUTE = 0x02               # 2 = mouse-level commands (1 = pairing, 0 = receiver-local)
A5_LEN = 2                    # the request's own length announcement
A5_READS = 8                  # the reference's bounded response loop
A5_RESEND_AT = 3              # it re-sends once per loop
A5_WRITE_PAUSE = 0.034        # ... and waits its own 34 ms after a write
A5_READ_GAP = 0.03

CONFIG_PAGE = 0xFF01          # the only collection that answers
SHORT_REPORT = 0x11
LONG_REPORT = 0x12
SHORT_LEN = 20                # payload bytes on 0x11, 64 on 0x12 (the frame adds the id)
LONG_LEN = 64
CMD_STATUS = 0x06
CMD_BOND = 0x03

# Official M HUB (mouseDeviceReadOrder) and mchose-linux only send command 0x06 on
# the 20-byte short feature report 0x11. Never fall back to undocumented 0x12 0x06.
CHANNELS = ((SHORT_REPORT, SHORT_LEN),)

# Re-ask rather than re-read (see the module docstring): the real answer normally arrives
# on the second exchange. An awake mouse answers within a couple of exchanges; a sleeping
# one answers nothing at all, so a long budget would only slow the poll down.
ATTEMPTS = 4
ATTEMPT_GAP = 0.12

# how long a silent mouse keeps its (greyed-out) icon before it is hidden, s
ASLEEP_KEEP = 300


def _invert(data: bytes) -> bytes:
    return bytes(b ^ 0xFF for b in data)


def make_request(cmd: int, report: int = LONG_REPORT, length: int = 64) -> bytes:
    """A request frame: report id, then cmd and a zero tail, all payload bytes inverted."""
    body = bytes([cmd]).ljust(length, b"\x00")[:length]
    return bytes([report]) + _invert(body)


def make_short_status_request(buffer_len: int = SHORT_LEN + 1) -> bytes:
    """Report 0x11 status query (20 inverted payload bytes + zero buffer padding).

    On Windows collections that also declare 65-byte report 0x12, HidP exposes
    FeatureReportByteLength == 65 and HidD_SetFeature/HidD_GetFeature require a
    65-byte buffer even when addressing 21-byte report 0x11 (#1453/#1449).
    """
    if buffer_len not in (SHORT_LEN + 1, LONG_LEN + 1):
        raise ValueError("unsupported MCHOSE V2 feature buffer length")
    return make_request(CMD_STATUS, report=SHORT_REPORT, length=SHORT_LEN) + b"\x00" * (
        buffer_len - (SHORT_LEN + 1)
    )


def parse_status(resp) -> Optional[Tuple[int, int, int, int]]:
    """(level, charging, model, flags) from a status reply, or None if it is not one.

    The same buffer answers with all zeros, or with the request echoed back, between real
    answers, so a reply counts only when it echoes cmd ^ 0xFF *and* its payload carries a
    MCHOSE vid *and* the level is in range.
    """
    if not resp or len(resp) < 13:
        return None
    r = list(resp)
    if r[0] not in (SHORT_REPORT, LONG_REPORT) or r[1] != (CMD_STATUS ^ 0xFF):
        return None
    pay = _invert(bytes(r[2:]))
    if len(pay) < 11:
        return None
    vid = int.from_bytes(pay[0:2], "little")
    if vid not in MCHOSE_VIDS:
        return None
    model = int.from_bytes(pay[2:4], "little")
    flags, level, charge = pay[8], pay[9], pay[10]
    if level > 100:
        return None
    return level, charge, model, flags


def parse_g7(resp, *, allow_f0: bool = False, allow_freq_a: bool = False) -> Optional[Tuple[int, bool]]:
    """(level, charging) from a G7 or EWEADN freq-a/freq-c reply, or None if it is not one.

    Layout from @kek353's monitor and the HID dump in issue #8: the frame starts AA 30,
    the level is byte 8 and the charging flag byte 9. Confirmed on @kek353's G7, on the
    dongle and on its cable: `aa 30 a5 0b 0a 01 01 01 2e 00 00 00` (46%, not charging) and
    `aa 30 a5 3c 0a 01 01 01 2e 01 00 00` (46%, charging). Only the two-byte AA 30 header is
    relied on - byte 3 differs between those two (0x0b against 0x3c) - and the same PID
    (A8A5:2255) on the same 0xFF01 collection answers either way, which is what keeps one
    icon for a G7 on its dongle and on its cable. When allow_f0 is True (EWEADN freqLinkHint
    "c" devices with proven 64-byte Report ID 0xF0), only F0 30 replies are accepted and
    echoes of the outgoing `F0 30 A5 0B 2E 01 01 01` request are strictly rejected.
    When allow_freq_a is True (EWEADN scheme "a" with proven unnumbered 65-byte Report 0),
    match (0xAA|0xF0, 0x30) at offset 0 or 1 per sdk-mouse-freq u(i, 48) and reject echoes.
    """
    if not resp or len(resp) <= G7_CHARGE_BYTE:
        return None
    r = bytes(resp)
    off = 0
    if allow_freq_a:
        if r[0] in (0xAA, 0xF0) and r[1] == 0x30:
            off = 0
        elif len(r) > 1 + G7_CHARGE_BYTE and r[1] in (0xAA, 0xF0) and r[2] == 0x30:
            off = 1
        else:
            return None
        if r[off + 1:off + 8] == EWEADN_FREQ_A_REQUEST[2:9]:
            return None
    elif allow_f0:
        if not r.startswith(G7_FREQ_C_HEADER):
            return None
        # YJX Protocol C mouse target must be 0x00 or 0x01 (reject keyboard target 0x02 et al.).
        if r[2] not in (0x00, 0x01):
            return None
        # Reject an echo of our own outgoing F0 30 01 00... request frame.
        if r[2] == 0x01 and not any(r[3:]):
            return None
        # YJX Protocol C charging flag at byte 9 must be explicit 0 or 1.
        if r[G7_CHARGE_BYTE] not in (0, 1):
            return None
    elif not r.startswith(G7_HEADER):
        return None
    level = r[off + G7_LEVEL_BYTE]
    if level > 100:
        return None
    # Documented G7 capture (#8) uses 0x00=not charging and 0x01=charging; avoid
    # treating arbitrary non-1 status flags as charging (#1753).
    charging = r[off + G7_CHARGE_BYTE] == 1
    # Receiver replies with level=0 when the mouse enters power-save sleep (#2453);
    # YJX Protocol C also treats 0% as asleep/no-reading regardless of charging flag.
    if level == 0 and (allow_f0 or not charging):
        return None
    return level, charging


def _is_eweadn_freq_a_proven(info: dict) -> bool:
    """True only for EWEADN A8A5:2255 models with an official scheme-'a' variant and Report 0/65."""
    product = (info.get("product_string") or "").strip().casefold()
    if product not in EWEADN_FREQ_A_PRODUCTS:
        return False
    if (info.get("usage_page"), info.get("usage")) != (CONFIG_PAGE, 0x0010):
        return False
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    return (
        info.get("input_report_length") == 65
        and info.get("output_report_length") == 65
        and isinstance(in_sizes, dict) and in_sizes == {"0": 65}
        and isinstance(out_sizes, dict) and out_sizes == {"0": 65}
    )


def _is_eweadn_freq_c_proven(info: dict) -> bool:
    """True only for official EWEADN freq-c A8A5:2255 products with proven Report 0xF0/64."""
    product = (info.get("product_string") or "").strip().casefold()
    if product not in EWEADN_FREQ_C_PRODUCTS:
        return False
    if (info.get("usage_page"), info.get("usage")) != (CONFIG_PAGE, 0x0010):
        return False
    key = str(G7_FREQ_C_REPORT_ID)
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    return (
        info.get("input_report_length") == 64
        and info.get("output_report_length") == 64
        and isinstance(in_sizes, dict) and in_sizes.get(key) == 64
        and isinstance(out_sizes, dict) and out_sizes.get(key) == 64
    )


def _is_yjx_f0_proven(info: dict) -> bool:
    """True for non-EWEADN, non-MCHOSE-G7 A8A5:2255 mice proving FF01:0010 Report 0xF0/64."""
    product = (info.get("product_string") or "").strip().casefold()
    if (
        product in EWEADN_FREQ_C_PRODUCTS
        or product in G7_STATIC_FULL_PRODUCTS
        or product == "mchose g7"
        or product.startswith("mchose g7 ")
    ):
        return False
    if (info.get("usage_page"), info.get("usage")) != (CONFIG_PAGE, 0x0010):
        return False
    key = str(G7_FREQ_C_REPORT_ID)
    in_sizes = info.get("input_report_sizes")
    out_sizes = info.get("output_report_sizes")
    return (
        info.get("input_report_length") == 64
        and info.get("output_report_length") == 64
        and isinstance(in_sizes, dict) and in_sizes.get(key) == 64
        and isinstance(out_sizes, dict) and out_sizes.get(key) == 64
    )


def make_a5_request() -> List[int]:
    """The reference's frame: its report id 0, then route 2 / length 2 / page 0 / 0x83.

    hidapi wants the report id as the first byte, so the reference's own payload - route
    at its byte 2, length at 3, page at 4, command at 5 - sits one byte in.
    """
    frame = [0x00, 0x00, 0x00, A5_ROUTE, A5_LEN, A5_PAGE, A5_CMD_BATTERY]
    return frame + [0x00] * 58


def parse_a5(resp) -> Optional[Tuple[int, bool]]:
    """(level, charging) from the A5's reply, or None.

    The reply starts with the 0xA1 marker (hidapi may keep the report id in front of it)
    and echoes page and command; charging is byte 6, the level byte 7, clamped to 100 the
    way the reference clamps it.
    """
    if not resp or len(resp) < 9:
        return None
    r = bytes(resp)
    at = 0 if r[0] == 0xA1 else (1 if r[1] == 0xA1 else None)
    if at is None or len(r) < at + 8:
        return None
    if r[at + 4] != A5_PAGE or r[at + 5] != A5_CMD_BATTERY:
        return None
    return min(100, r[at + 7]), r[at + 6] > 0


def device_key(vid: int, pid: int) -> str:
    """One icon per device: the dongle and the cable of the same mouse share a key.

    Only the family measured here (0x5253) keeps the plain "mchose" key it has always
    used, so an existing icon does not move. Anything else gets a key of its own - the
    G7's 0xA8A5, and the newer 0x3837 receivers (the A7 V2 Ultra in issue #4) - which is
    what keeps two MCHOSE devices on one machine off a single shared icon.
    """
    if ((vid, pid) in ((A5V2_VID, A5V2_PID), (K7_ULTRA_VID, K7_ULTRA_PID),
                       (A5_ULTRA_VID, A5_ULTRA_PID), (V7_VID, V7_PID),
                       (A5_VID, 0xF024))
            or vid == V3_VID and pid in V3_PIDS):
        return f"mchose:{vid:04x}:{pid:04x}"
    return "mchose" if vid == MEASURED_VID else f"mchose:{vid:04x}"


def make_v3_request() -> bytes:
    """Only readDeviceInfo: version/flags/length/cmd LE/biz/sequence/XOR."""
    return bytes([V3_REPORT_ID, 1, 1, 0, 0, 9, 0, 0, 8]).ljust(V3_REPORT_LEN, b"\x00")


def v3_ultra_windows_report_candidate(info):
    """Match supported A7 V3 family receivers whose reconstructed descriptor repeats Input 4D."""
    if ((info.get("vendor_id"), info.get("product_id"))
            not in tuple((V3_VID, pid) for pid in V3_WINDOWS_REPORT_PIDS)
            or (info.get("usage_page"), info.get("usage")) != V3_USAGE
            or info.get("interface_number") != 2
            or (info.get("product_string") or "").strip() not in V3_WINDOWS_REPORT_PRODUCTS
            or (info.get("input_report_length"), info.get("output_report_length"))
            != (V3_REPORT_LEN, V3_REPORT_LEN)
            or info.get("report_descriptor_error") != "collection maximum mismatch"):
        return False
    # Windows hidapi reconstructs two 63-byte Input items for the same 4D
    # array. Their sum is 127 bytes with the report ID, while HidP reports 64.
    report_id = str(V3_REPORT_ID)
    declared = info.get("declared_report_sizes")
    if not isinstance(declared, dict):
        return False
    input_declaration = declared.get("input")
    output_declaration = declared.get("output")
    output_sizes = info.get("output_report_sizes")
    return (info.get("input_report_sizes") is None
            and isinstance(input_declaration, dict)
            and input_declaration.get(report_id) == 2 * V3_REPORT_LEN - 1
            and isinstance(output_declaration, dict)
            and output_declaration.get(report_id) == V3_REPORT_LEN
            and (output_sizes is None or isinstance(output_sizes, dict)
                 and output_sizes.get(report_id) == V3_REPORT_LEN))


def parse_v3(resp) -> Optional[Tuple[int, bool]]:
    """Validate a full hidapi input frame, then return current power only.

    Flags 1 carries XOR over frame[2:8+length]; flags 0 is checksum-free in
    the upstream codec. Unknown flags are refused here. The payload's PID is
    not a reliable model ID and is deliberately not used to name the mouse.
    Link-down, busy, refusal and malformed replies cannot refresh a reading.
    """
    if not resp or len(resp) != V3_REPORT_LEN:
        return None
    r = bytes(resp)
    if r[:2] != bytes([V3_REPORT_ID, 1]) or r[2] not in (0, 1):
        return None
    if int.from_bytes(r[4:6], "little") != V3_CMD_POWER:
        return None
    size = r[3]
    end = 8 + size
    if size < 14 or end + (r[2] == 1) > len(r):
        return None
    if r[2] == 1:
        checksum = 0
        for value in r[2:end]:
            checksum ^= value
        if r[end] != checksum:
            return None
    data = r[8:end]
    if int.from_bytes(data[:2], "little") != V3_VID or data[10] == 0 or data[12] > 100:
        return None
    # Only data[11] == 1 means actively charging (ferloom mchose_modern.rs / M HUB);
    # non-1 values such as 2 (full/idle) must not trigger false charging (#2307).
    return data[12], data[11] == 1


def parse_v7(resp) -> Optional[Tuple[int, bool]]:
    """M HUB treats a zero wireless percentage as disconnected."""
    power = parse_v3(resp)
    if power is None or not power[0]:
        return None
    if resp[19] not in (0, 1) and not _v7_full(bytes(resp)):
        return None
    return power


def _v7_full(r: bytes) -> bool:
    # #2963 / Voltide #64. Called only after framing, VID and XOR checks.
    # 02 is established only for the 403E mouse on its online 2.4G link.
    return (r[2:4] == b"\x01\x10" and r[6:8] == b"\0\0"
            and r[10:12] == b"\x3e\x40" and r[18:21] == b"\x01\x02\x64"
            and not any(r[25:]))


def _classify_v3_rejection(resp, *, require_v7: bool = False) -> str:
    """Return a fixed non-private reason why a frame was not accepted as a V3/V7 power reply."""
    if not resp or len(resp) != V3_REPORT_LEN:
        return "unrelated"
    r = bytes(resp)
    if r[:2] != bytes([V3_REPORT_ID, 1]) or int.from_bytes(r[4:6], "little") != V3_CMD_POWER:
        return "unrelated"
    if r[2] not in (0, 1):
        return "flags"
    size = r[3]
    end = 8 + size
    if end + (r[2] == 1) > len(r):
        return "short payload"
    if r[2] == 1:
        checksum = 0
        for value in r[2:end]:
            checksum ^= value
        if r[end] != checksum:
            return "checksum"
    if size >= 1 and r[8] == 0xFF:
        return "busy"
    if size < 14:
        return "short payload"
    data = r[8:end]
    if int.from_bytes(data[:2], "little") != V3_VID:
        return "vid mismatch"
    if data[10] == 0:
        return "disconnected"
    if data[12] > 100:
        return "level range"
    if require_v7 and data[12] == 0:
        return "zero level"
    if require_v7 and r[19] not in (0, 1) and not _v7_full(r):
        return "charge status"
    return "rejected"


def _a5v2_path(path):
    if isinstance(path, bytes):
        try:
            path = path.decode("ascii")
        except UnicodeDecodeError:
            return None
    if (not isinstance(path, str)
            or re.fullmatch(
                r"\\\\\?\\hid#vid_3837&pid_100c(?:&[a-z0-9_]+)*#[^\\\s\x00]+(?:\\[a-z0-9_]+)?",
                path, re.I | re.ASCII) is None):
        return None
    return path.lower()


def _k7_ultra_path(path):
    if isinstance(path, bytes):
        try:
            path = path.decode("ascii")
        except UnicodeDecodeError:
            return None
    if (not isinstance(path, str) or "\0" in path
            or re.search(r"(?:^|[#\\&])vid_3837&pid_1001(?:$|[#\\&])", path, re.I) is None):
        return None
    return path.lower()


def _a5_ultra_path(path):
    if isinstance(path, bytes):
        try:
            path = path.decode("ascii")
        except UnicodeDecodeError:
            return None
    if (not isinstance(path, str) or "\0" in path
            or re.search(r"(?:^|[#\\&])vid_0bda&pid_4762(?:$|[#\\&])", path, re.I) is None):
        return None
    return path.lower()


def _a5v2_41e4_path(path):
    if isinstance(path, bytes):
        try:
            path = path.decode("ascii")
        except UnicodeDecodeError:
            return None
    if (not isinstance(path, str) or "\0" in path
            or re.search(r"(?:^|[#\\&])vid_41e4&pid_1102(?:$|[#\\&])", path, re.I) is None):
        return None
    return path.lower()


def make_a5v2_request(length):
    """20 inverted logical body bytes, then untouched zero padding, plus ID."""
    if type(length) is not int or length not in (21, 65):
        raise ValueError("A5V2 length unproven")
    return b"\x11\xf9" + b"\xff" * 19 + b"\x00" * (length - 21)


def parse_a5v2(resp, length, *, valid_vids=(A5V2_VID,), expected_pid=None, allowed_lengths=None):
    """Only the 11 meaningful bytes, retaining firmware/flags for stability.

    The PID is the mouse's own, not necessarily the receiver's. flags=09 is
    valid in the upstream A7 41% fixture despite its decoded connected bit.
    Charge nonzero -> bool is upstream design, unverified on the target.
    """
    if valid_vids is None and expected_pid is None:
        return None
    lengths = (length,) if allowed_lengths is None else tuple(allowed_lengths)
    if not isinstance(resp, (bytes, bytearray, list, tuple)) or len(resp) not in lengths:
        return None
    try:
        raw = bytes(resp)
    except (TypeError, ValueError):
        return None
    if raw[:2] != b"\x11\xf9":
        return None
    payload = _invert(raw[2:13])
    if len(payload) != 11 or not any(payload) or payload[9] > 100:
        return None
    if valid_vids is not None and int.from_bytes(payload[:2], "little") not in valid_vids:
        return None
    reply_pid = int.from_bytes(payload[2:4], "little")
    if expected_pid is not None:
        if reply_pid != expected_pid:
            return None
    elif reply_pid == 0:
        return None
    return payload


# OpenMouse mouse-protocol 93c4cc601d448ea481eb59d7b785eec75ae16ec2,
# src/mchose/index.ts, src/drivers/mchose/hid.ts (V2 Feature 0x12 cmd 0x67 / 0x57)
# and src/mchose/a5-gen1.ts, src/drivers/mchose/a5-gen1-hid.ts (A5 Gen1 Feature 0x00).
V2_CMD_CONFIG = 0x67
V2_CMD_WRITE_CONFIG = 0x57
V2_CONFIG_REPORT_LEN = 65
V2_MAX_STAGES = 6
V2_MIN_DPI = 50
V2_MAX_DPI = 42000
V2_DPI_STEP = 50
V2_POLL_DELAY_S = 0.09
V2_WRITE_SETTLE_S = 0.4
V2_WIRED_PIDS = frozenset({
    0x0020, 0x0030, 0x0031, 0x00B0, 0x1011, 0x4015, 0x4018, 0x4019, 0x4021, 0x4022, 0x4023,
})

A5_CMD_ACTIVE_PROFILE = 0x85
A5_PAGE_DPI = 0x01
A5_CMD_READ_STAGES = 0x81
A5_CMD_READ_ACTIVE_STAGE = 0x82
A5_CMD_SET_ACTIVE_STAGE = 0x02
A5_MAX_STAGES = 6
A5_MIN_DPI = 50
A5_MAX_DPI = 26000
A5_DPI_STEP = 50

IDENTITY_KEYS = ("vendor_id", "product_id", "physical_id", "path", "serial_number")


def _dpi_token(target: dict) -> str:
    identity = dict(target)
    path = identity.get("path")
    if isinstance(path, bytes):
        identity["path"] = path.hex()
    return hashlib.sha256(
        json.dumps(identity, sort_keys=True, separators=(",", ":")).encode()
    ).hexdigest()


def _dpi_view(target: dict, active: int, error: Optional[str] = None) -> dict:
    axes = target["stages"]
    stages = [pair[0] for pair in axes]
    writable = (
        not error
        and 1 <= len(stages) <= 8
        and len(set(stages)) == len(stages)
        and all(x == y for x, y in axes)
        and 0 <= active < len(stages)
    )
    return {
        "supported": True,
        "canSet": writable,
        "canEditValue": False,
        "current": stages[active],
        "stages": stages,
        "activeStageIndex": active if 0 <= active < len(stages) else None,
        "minDpi": 100,
        "maxDpi": 20000,
        "stepDpi": 50,
        "stageSource": "onboard",
        "checkedAtUtc": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "targetToken": _dpi_token(target) if writable else None,
        "error": error or (None if writable else "dpi_ambiguous_stages"),
    }


def _v2_dpi_eligible(info: dict) -> bool:
    # Disabled for safety: MCHOSE V2 (0x5253 / 0x3837 RealTek) uses a single shared
    # 0xFF01 feature buffer where 0x12 0x67 full-config polling collides with M HUB
    # (which auto-fires 0x11 0x0B factory reset on a torn left-button read) and
    # 0x12 0x57 rewrites the entire 63-byte config blob (buttons/macros/rate/LOD).
    # Keep MCHOSE V2 strictly battery-only (0x11 0x06 on FF01:0001).
    return False


def _a5_dpi_eligible(info: dict) -> bool:
    if not isinstance(info, dict):
        return False
    pid = info.get("product_id")
    if info.get("vendor_id") != A5_VID or pid not in A5_PIDS or pid == 0xF024:
        return False
    if info.get("usage_page") != A5_USAGE_PAGE:
        return False
    if not (isinstance(info.get("physical_id"), str) and bool(info["physical_id"])):
        return False
    if info.get("modelSource", info.get("model_source")) == "pack":
        return False
    feat_len = info.get("feature_report_length")
    if feat_len not in (None, 65):
        return False
    return bool(info.get("path"))


def _dpi_eligible(info: dict) -> bool:
    return _v2_dpi_eligible(info) or _a5_dpi_eligible(info)


def parse_v2_config(resp, pid: int) -> Optional[Tuple[List[List[int]], int, bytes]]:
    """Decode a 65-byte report 0x12 reply to command 0x67 -> (axes, active_index, payload63)."""
    if not resp or len(resp) < V2_CONFIG_REPORT_LEN:
        return None
    raw = bytes(resp[:V2_CONFIG_REPORT_LEN])
    if raw[0] != LONG_REPORT or raw[1] != (V2_CMD_CONFIG ^ 0xFF):
        return None
    payload = _invert(raw[2:V2_CONFIG_REPORT_LEN])
    if len(payload) != 63 or not any(payload[:20]):
        return None
    count = payload[16]
    if not 1 <= count <= V2_MAX_STAGES:
        return None
    axes: List[List[int]] = []
    for i in range(count):
        val = int.from_bytes(payload[4 + i * 2:6 + i * 2], "little")
        if not (V2_MIN_DPI <= val <= V2_MAX_DPI and val % V2_DPI_STEP == 0):
            return None
        axes.append([val, val])
    idx_byte = 1 if pid in V2_WIRED_PIDS else 2
    active = payload[idx_byte] & 0x0F
    if not 0 <= active < count:
        return None
    return axes, active, payload


def make_v2_config_write(payload63: bytes, pid: int, active_index: int) -> bytes:
    if len(payload63) != 63 or not 0 <= active_index < V2_MAX_STAGES:
        raise ValueError("v2_invalid_config_write")
    idx_byte = 1 if pid in V2_WIRED_PIDS else 2
    mutated = bytearray(payload63)
    mutated[idx_byte] = (mutated[idx_byte] & 0xF0) | (active_index & 0x0F)
    return bytes([LONG_REPORT]) + _invert(bytes([V2_CMD_WRITE_CONFIG]) + bytes(mutated))


def _v2_read_config(dev, pid: int) -> Tuple[List[List[int]], int, bytes]:
    req = make_request(V2_CMD_CONFIG, report=LONG_REPORT, length=LONG_LEN)
    for _ in range(ATTEMPTS):
        written = dev.send_feature_report(req)
        if written is not None and (type(written) is not int or written <= 0 or written < V2_CONFIG_REPORT_LEN):
            raise ValueError("dpi_write_failed")
        time.sleep(V2_POLL_DELAY_S)
        resp = dev.get_feature_report(LONG_REPORT, V2_CONFIG_REPORT_LEN)
        parsed = parse_v2_config(resp, pid)
        if parsed is not None:
            return parsed
    raise ValueError("dpi_read_failed")


def make_a5_dpi_request(length: int, page: int, command: int, data: Tuple[int, ...] = ()) -> List[int]:
    head = [A5_REPORT_ID, 0x00, 0x00, A5_ROUTE, length & 0xFF, page & 0xFF, command & 0xFF, *(b & 0xFF for b in data)]
    return head + [0x00] * (65 - len(head))


# Byte-exact poll frames. Neither malformed reads nor a stage write can match.
POLL_FEATURE_FRAMES = frozenset([
    make_short_status_request(21), make_short_status_request(65),
    make_request(V2_CMD_CONFIG, LONG_REPORT, LONG_LEN), bytes(make_a5_request()),
    bytes(make_a5_dpi_request(1, A5_PAGE, A5_CMD_ACTIVE_PROFILE)),
] + [bytes(make_a5_dpi_request(length, A5_PAGE_DPI, cmd, data))
     for profile in range(1, 4)
     for length, cmd, data in ((10, A5_CMD_READ_STAGES, (profile, A5_MAX_STAGES)),
                               (2, A5_CMD_READ_ACTIVE_STAGE, (profile,)))])


def parse_a5_dpi_reply(resp, page: int, command: int) -> Optional[bytes]:
    if not resp or len(resp) < 8:
        return None
    r = bytes(resp)
    at = 0 if r[0] == 0xA1 else (1 if len(r) > 1 and r[1] == 0xA1 else None)
    if at is None or len(r) < at + 8:
        return None
    if r[at + 4] != page or r[at + 5] != command:
        return None
    return r[at:min(len(r), at + 64)]


def _a5_exchange(dev, length: int, page: int, command: int, data: Tuple[int, ...] = ()) -> bytes:
    req = make_a5_dpi_request(length, page, command, data)
    written = dev.send_feature_report(req)
    if written is not None and (type(written) is not int or written <= 0 or written < 64):
        raise ValueError("dpi_write_failed")
    time.sleep(A5_WRITE_PAUSE)
    for _ in range(A5_READS):
        resp = dev.get_feature_report(A5_REPORT_ID, 65)
        parsed = parse_a5_dpi_reply(resp, page, command)
        if parsed is not None:
            return parsed
        if parse_a5(resp) is not None:
            # Battery reply echoed instead of DPI frame (or unmocked fixture).
            break
        time.sleep(A5_READ_GAP)
    raise ValueError("dpi_read_failed")


def _dpi_state(dev, info: dict) -> Tuple[dict, dict, int, Optional[bytes]]:
    if _v2_dpi_eligible(info):
        axes, active, payload63 = _v2_read_config(dev, info["product_id"])
        target = {key: info.get(key) for key in IDENTITY_KEYS}
        target.update(provider="mchose", protocol="v2", stages=axes)
        return _dpi_view(target, active), target, active, payload63
    if _a5_dpi_eligible(info):
        prof_frame = _a5_exchange(dev, 1, A5_PAGE, A5_CMD_ACTIVE_PROFILE)
        profile = prof_frame[6] if 1 <= prof_frame[6] <= 3 else 1
        stg_frame = _a5_exchange(dev, 10, A5_PAGE_DPI, A5_CMD_READ_STAGES, (profile, A5_MAX_STAGES))
        if len(stg_frame) < 8 or stg_frame[6] != profile:
            raise ValueError("dpi_invalid_stages")
        count = stg_frame[7]
        if not 1 <= count <= A5_MAX_STAGES or len(stg_frame) < 8 + count * 4:
            raise ValueError("dpi_invalid_stages")
        axes = []
        for i in range(count):
            off = 8 + i * 4
            x = (stg_frame[off] << 8) | stg_frame[off + 1]
            y = (stg_frame[off + 2] << 8) | stg_frame[off + 3]
            if y == 0:
                y = x
            if not (A5_MIN_DPI <= x <= A5_MAX_DPI and x % A5_DPI_STEP == 0
                    and A5_MIN_DPI <= y <= A5_MAX_DPI and y % A5_DPI_STEP == 0):
                raise ValueError("dpi_invalid_stage")
            axes.append([x, y])
        act_frame = _a5_exchange(dev, 2, A5_PAGE_DPI, A5_CMD_READ_ACTIVE_STAGE, (profile,))
        if len(act_frame) < 8 or act_frame[6] != profile or not 1 <= act_frame[7] <= count:
            raise ValueError("dpi_invalid_active_stage")
        active = act_frame[7] - 1
        target = {key: info.get(key) for key in IDENTITY_KEYS}
        target.update(provider="mchose", protocol="a5_gen1", profile=profile, stages=axes)
        return _dpi_view(target, active), target, active, None
    raise ValueError("dpi_unsupported_device")


def _valid_path(info: dict) -> bool:
    path = info.get("path")
    return isinstance(path, (bytes, bytearray)) and bool(path)


def _valid_write_count(written, expected_len: int) -> bool:
    return type(written) is int and written >= expected_len - 1


def _capture_dpi(info: Optional[dict]) -> Tuple[Optional[dict], Optional[dict]]:
    if not info or not _dpi_eligible(info):
        return None, None
    dev = None
    try:
        dev = hid_guard.open_device("mchose", allowed_paths=(info["path"],))
        dev.open_path(info["path"])
        view, target, _, _ = _dpi_state(dev, info)
        return view, target if view["canSet"] else None
    except (OSError, ValueError, RuntimeError, TypeError, KeyError, IndexError):
        return None, None
    finally:
        if dev is not None:
            try:
                dev.close()
            except (OSError, ValueError):
                pass


def set_device_dpi(inventory, target, value, expected_dpi, target_token):
    """Switch one existing onboard stage on MCHOSE V2 (0x12/0x57) or A5 Gen1 (0x00/0x02); never retry."""
    view, dev, attempted = None, None, False

    def result(error=None, success=False, unknown=False):
        answer = dict(view) if view else None
        if answer and error:
            answer.update(canSet=False, targetToken=None, error=error)
        if answer and unknown:
            answer.update(current=None, checkedAtUtc=None)
        return {
            "dpi": answer,
            "success": success,
            "outcomeUnknown": unknown,
            "error": error,
            "confirmedDpi": answer["current"] if answer and not unknown else None,
        }

    try:
        if (not isinstance(target, dict)
                or target.get("provider") != "mchose"
                or not isinstance(inventory, (list, tuple))
                or not isinstance(target.get("stages"), list)):
            return result("dpi_invalid_target")
        if not isinstance(target_token, str) or _dpi_token(target) != target_token:
            return result("dpi_stale_target")
        if type(value) is not int or type(expected_dpi) is not int:
            return result("dpi_invalid_value")
        offered = [pair[0] for pair in target["stages"] if isinstance(pair, (list, tuple)) and len(pair) == 2]
        if value not in offered or expected_dpi not in offered:
            return result("dpi_unsupported_value")
        matches = [
            info for info in inventory
            if isinstance(info, dict)
            and _dpi_eligible(info)
            and all(info.get(key) == target.get(key) for key in IDENTITY_KEYS)
        ]
        if len(matches) != 1:
            return result("dpi_target_changed")
        info = matches[0]
        dev = hid_guard.open_device("mchose", allowed_paths=(info["path"],), allow_dpi_write=True)
        dev.open_path(info["path"])
        view, fresh, _, payload63 = _dpi_state(dev, info)
        if not view["canSet"] or view["targetToken"] != target_token:
            return result("dpi_target_changed")
        if view["current"] != expected_dpi:
            return result("dpi_current_changed")
        index = offered.index(value)
        if value == expected_dpi:
            return result(success=True)
        if fresh.get("protocol") == "v2":
            if payload63 is None:
                return result("dpi_read_failed")
            frame = make_v2_config_write(payload63, info["product_id"], index)
            attempted = True
            written = dev.send_feature_report(frame)
            if written is not None and (type(written) is not int or written <= 0 or written < V2_CONFIG_REPORT_LEN):
                return result("dpi_readback_unconfirmed", unknown=True)
            time.sleep(V2_WRITE_SETTLE_S)
        elif fresh.get("protocol") == "a5_gen1":
            profile = fresh["profile"]
            req = make_a5_dpi_request(2, A5_PAGE_DPI, A5_CMD_SET_ACTIVE_STAGE, (profile, index + 1))
            attempted = True
            written = dev.send_feature_report(req)
            if written is not None and (type(written) is not int or written <= 0 or written < 64):
                return result("dpi_readback_unconfirmed", unknown=True)
            time.sleep(A5_WRITE_PAUSE)
            ack = None
            for _ in range(A5_READS):
                resp = dev.get_feature_report(A5_REPORT_ID, 65)
                ack = parse_a5_dpi_reply(resp, A5_PAGE_DPI, A5_CMD_SET_ACTIVE_STAGE)
                if ack is not None:
                    break
                time.sleep(A5_READ_GAP)
            if ack is None:
                return result("dpi_readback_unconfirmed", unknown=True)
        else:
            return result("dpi_invalid_target")
        after_view, after_target, after_active, after_payload63 = _dpi_state(dev, info)
        if (after_target["stages"] != fresh["stages"]
                or after_target.get("profile") != fresh.get("profile")
                or after_active != index):
            view = after_view
            return result("dpi_readback_mismatch", unknown=True)
        if fresh.get("protocol") == "v2" and after_payload63 is not None and payload63 is not None:
            idx_byte = 1 if info["product_id"] in V2_WIRED_PIDS else 2
            expected_pay = bytearray(payload63)
            expected_pay[idx_byte] = (expected_pay[idx_byte] & 0xF0) | (index & 0x0F)
            if after_payload63[:20] != bytes(expected_pay[:20]):
                view = after_view
                return result("dpi_readback_mismatch", unknown=True)
        view = after_view
        return result(success=True)
    except Exception:
        return result("dpi_readback_unconfirmed" if attempted else "dpi_read_failed", unknown=attempted)
    finally:
        if dev is not None:
            try:
                dev.close()
            except (OSError, ValueError):
                pass


class MchoseProvider(Provider):
    name = "mchose"

    def set_device_dpi(self, inventory, target, value, expected_dpi, target_token):
        return set_device_dpi(inventory, target, value, expected_dpi, target_token)

    def __init__(self, running=processes.running):
        self._diag: List[str] = []
        self._v3_diag: List[str] = []
        self._a5v2_diag: List[str] = []
        self._legacy_diag: List[str] = []
        self._last: Dict[str, Tuple[int, bool, float]] = {}
        self._names: Dict[str, str] = {}
        self._models: Dict[str, int] = {}
        self._running = running
        self._read_dpi_enabled = True
        self._active_feature_len: Optional[int] = None

    def _read_collection(self, path: bytes) -> Optional[Tuple[int, int, int, int]]:
        dev = hid_guard.open_device(self.name, allowed_paths=(path,))
        try:
            dev.open_path(path)
        except (OSError, IOError) as e:
            self._diag.append(f"    open: {e}")
            self._legacy_diag.append("open failed on report 0x11")
            return None
        try:
            feat_len = self._active_feature_len
            if type(feat_len) is int and feat_len in (SHORT_LEN + 1, LONG_LEN + 1):
                other_len = LONG_LEN + 1 if feat_len == SHORT_LEN + 1 else SHORT_LEN + 1
                buffer_lengths = (feat_len, other_len)
            else:
                buffer_lengths = (SHORT_LEN + 1, LONG_LEN + 1)
            for buf_len in buffer_lengths:
                # Official M HUB and mchose-linux only send command 0x06 on short
                # report 0x11. When the collection also declares 65B report 0x12,
                # Windows HidD_SetFeature/HidD_GetFeature may require either 65B or
                # 21B depending on receiver firmware; try the other valid length if
                # the first yields no valid reply (#1453/#1449/#1742/#1682/#1730).
                req = make_short_status_request(buf_len)
                for attempt in range(ATTEMPTS):
                    try:
                        written = dev.send_feature_report(req)
                    except (OSError, ValueError) as e:
                        self._diag.append(f"    send on report {SHORT_REPORT:#04x} ({buf_len}B): {e}")
                        break
                    if not _valid_write_count(written, len(req)):
                        self._diag.append(f"    send on report {SHORT_REPORT:#04x} ({buf_len}B): returned {written}")
                        break
                    time.sleep(ATTEMPT_GAP)
                    try:
                        resp = dev.get_feature_report(SHORT_REPORT, buf_len)
                    except (OSError, ValueError):
                        continue                  # the receiver answers with "read error"
                    if not resp:
                        continue
                    got = parse_status(resp)      # until it has the value from the mouse
                    if got:
                        self._diag.append(f"    answered on report {SHORT_REPORT:#04x} ({buf_len}B), attempt "
                                          f"{attempt + 1}: {hexdump(resp, 16)}")
                        return got
                no_reply_msg = f"no fresh reply to 0x06 on report {SHORT_REPORT:#04x} ({buf_len}B)"
                self._diag.append("    " + no_reply_msg)
                self._legacy_diag.append(no_reply_msg)
            return None
        finally:
            try:
                dev.close()
            except (OSError, ValueError) as e:
                self._diag.append(f"    close: {e}")

    def _read_g7(self, path: bytes, *, freq_c: bool = False, freq_a: bool = False) -> Optional[Tuple[int, bool]]:
        """The G7 / EWEADN freq-a / freq-c protocol: one output report, then wait for an AA/F0 30 reply.

        @kek353's monitor writes the request once and reads until the answer turns up
        (non-blocking, in a loop), so that is what this does - with a bounded budget and
        a sleep between reads instead of a spin. Unverified against the hardware.
        """
        dev = hid_guard.open_device(self.name, allowed_paths=(path,))
        try:
            dev.open_path(path)
        except (OSError, IOError) as e:
            self._diag.append(f"    open: {e}")
            return None
        try:
            try:
                dev.set_nonblocking(True)
            except Exception:                       # pragma: no cover
                pass
            req = EWEADN_FREQ_A_REQUEST if freq_a else (G7_FREQ_C_REQUEST if freq_c else G7_REQUEST)
            try:
                written = dev.write(req)
            except (OSError, ValueError) as e:
                self._diag.append(f"    write: {e}")
                return None
            if not _valid_write_count(written, len(req)):
                # Main ignored the write result and still polled: keep polling (as before #2996).
                self._diag.append(f"    write: short/failed ({written}); reading anyway")
            for _ in range(G7_READS):
                time.sleep(G7_READ_GAP)
                try:
                    resp = dev.read(64)
                except (OSError, ValueError):
                    continue
                got = parse_g7(resp, allow_f0=freq_c, allow_freq_a=freq_a)
                if got:
                    self._diag.append(f"    AA/F0 30 answer: {hexdump(resp, 12)}")
                    return got
            self._diag.append("    no AA/F0 30 answer" if (freq_c or freq_a) else "    no AA 30 answer")
            return None
        finally:
            try:
                dev.close()
            except (OSError, ValueError) as e:
                self._diag.append(f"    close: {e}")

    def _read_a5(self, path: bytes) -> Optional[Tuple[int, bool]]:
        """The A5 Pro Max's feature-report exchange, run as the reference runs it: write
        once, wait, then read back up to eight times with one re-send in the middle. The
        mouse only answers while awake, so a silent run reads as no level.
        """
        dev = hid_guard.open_device(self.name, allowed_paths=(path,))
        try:
            dev.open_path(path)
        except (OSError, IOError) as e:
            self._diag.append(f"    open: {e}")
            return None
        try:
            req = make_a5_request()
            try:
                written = dev.send_feature_report(req)
            except (OSError, ValueError) as e:
                self._diag.append(f"    send: {e}")
                return None
            if not _valid_write_count(written, len(req)):
                # Main ignored the send result and still read: keep reading (as before #2996).
                self._diag.append(f"    send: short/failed ({written}); reading anyway")
            time.sleep(A5_WRITE_PAUSE)
            for attempt in range(A5_READS):
                if attempt == A5_RESEND_AT:
                    try:
                        written = dev.send_feature_report(req)
                    except (OSError, ValueError) as e:
                        self._diag.append(f"    send: {e}")
                        return None
                    if not _valid_write_count(written, len(req)):
                        # The remaining reads can still carry the answer to the first send.
                        self._diag.append(f"    send: short/failed ({written}); reading anyway")
                    time.sleep(A5_WRITE_PAUSE)
                try:
                    resp = dev.get_feature_report(A5_REPORT_ID, 65)
                except (OSError, ValueError):
                    resp = None
                got = parse_a5(resp) if resp else None
                if got:
                    self._diag.append(f"    answer (attempt {attempt + 1}): "
                                      f"{hexdump(resp, 12)}")
                    return got
                time.sleep(A5_READ_GAP)
            self._diag.append("    no A1 answer (mouse asleep?)")
            return None
        finally:
            try:
                dev.close()
            except (OSError, ValueError) as e:
                self._diag.append(f"    close: {e}")

    def _note_v3(self, message):
        # Public reader health gets only these protocol-owned messages, never
        # the legacy logs' paths, product strings, payloads or exception text.
        self._v3_diag.append(message)
        self._diag.append(message)

    def reader_diagnostics(self):
        return list(self._v3_diag) + list(self._a5v2_diag) + list(self._legacy_diag)

    def _note_a5v2(self, code):
        # Protocol-owned fixed codes only; no paths, names, frames or errors.
        message = "A5V2 " + code
        self._a5v2_diag.append(message)
        self._diag.append(message)

    @staticmethod
    def _feature17_length(info):
        maximum, sizes = info.get("feature_report_length"), info.get("feature_report_sizes")
        if (type(maximum) is not int or maximum not in (21, 65)
                or info.get("feature_report_proof") == "failed"
                or info.get("report_descriptor_error")):
            return None
        if sizes is None:
            return maximum
        if (not isinstance(sizes, dict) or not sizes
                or any(not isinstance(k, str) or not k.isascii() or not k.isdecimal()
                       or len(k) > 3 or str(int(k)) != k or not 0 <= int(k) <= 255
                       or type(n) is not int or not 2 <= n <= maximum for k, n in sizes.items())
                or sizes.get("17") not in (21, 65) or max(sizes.values()) != maximum
                or info.get("feature_report_proof") not in ("caps", "descriptor", None)):
            return None
        return sizes["17"]

    def _pick_a5v2(self, ifaces):
        if not ifaces:
            self._note_a5v2("topology_unproven")
            return None
        parents = {d.get("physical_id") for d in ifaces}
        if len(parents) != 1:
            self._note_a5v2("topology_unproven")
            return None
        parent = next(iter(parents))
        paths = [_a5v2_path(d.get("path")) for d in ifaces]
        if (not isinstance(parent, str)
                or re.fullmatch(r"pnp:usb\\vid_3837&pid_100c(?:&rev_[0-9a-f]{4})?\\[^\\\s]+", parent, re.I) is None
                or any(p is None for p in paths) or len(paths) != len(set(paths))
                or any(type(d.get("vendor_id")) is not int or type(d.get("product_id")) is not int
                       or (d["vendor_id"], d["product_id"]) != (A5V2_VID, A5V2_PID)
                       or any(type(d.get(f)) is not int or d[f] <= 0 for f in ("usage_page", "usage"))
                       for d in ifaces)):
            self._note_a5v2("topology_unproven")
            return None
        cols = [d for d in ifaces if (d["usage_page"], d["usage"]) == (0xFF01, 1)]
        if len(cols) != 1:
            self._note_a5v2("collection_ambiguous")
            return None
        info = cols[0]
        product = info.get("product_string")
        if not isinstance(product, str) or product.strip().casefold() not in A5V2_PRODUCT_NAMES:
            self._note_a5v2("topology_unproven")
            return None
        if self._feature17_length(info) is None:
            self._note_a5v2("feature_unproven")
            return None
        return info

    def _note_k7_ultra(self, code):
        message = "K7ULTRA " + code
        self._a5v2_diag.append(message)
        self._diag.append(message)

    def _pick_k7_ultra(self, ifaces):
        if not ifaces:
            self._note_k7_ultra("topology_unproven")
            return None
        parents = {d.get("physical_id") for d in ifaces}
        if len(parents) != 1:
            self._note_k7_ultra("topology_unproven")
            return None
        parent = next(iter(parents))
        paths = [_k7_ultra_path(d.get("path")) for d in ifaces]
        if (not isinstance(parent, str)
                or re.fullmatch(r"pnp:usb\\vid_3837&pid_1001(?:&rev_[0-9a-f]{4})?\\[^\\\s]+", parent, re.I) is None
                or any(p is None for p in paths) or len(paths) != len(set(paths))
                or any(type(d.get("vendor_id")) is not int or type(d.get("product_id")) is not int
                       or (d["vendor_id"], d["product_id"]) != (K7_ULTRA_VID, K7_ULTRA_PID)
                       for d in ifaces)):
            self._note_k7_ultra("topology_unproven")
            return None
        cols = [d for d in ifaces if (d.get("usage_page"), d.get("usage")) == V3_USAGE]
        if len(cols) != 1:
            self._note_k7_ultra("collection_ambiguous")
            return None
        info = cols[0]
        product = info.get("product_string")
        if not isinstance(product, str) or product.strip() != K7_ULTRA_NAME:
            self._note_k7_ultra("topology_unproven")
            return None
        report_len = self._feature17_length(info)
        if report_len is None:
            self._note_k7_ultra("feature_unproven")
            return None
        return info, report_len

    def _note_a5_ultra(self, code):
        message = "A5ULTRA " + code
        self._a5v2_diag.append(message)
        self._diag.append(message)

    def _pick_a5_ultra(self, ifaces):
        if not ifaces:
            self._note_a5_ultra("topology_unproven")
            return None
        parents = {d.get("physical_id") for d in ifaces}
        if len(parents) != 1:
            self._note_a5_ultra("topology_unproven")
            return None
        parent = next(iter(parents))
        paths = [_a5_ultra_path(d.get("path")) for d in ifaces]
        if (not isinstance(parent, str)
                or re.fullmatch(r"pnp:usb\\vid_0bda&pid_4762(?:&rev_[0-9a-f]{4})?\\[^\\\s]+", parent, re.I) is None
                or any(p is None for p in paths) or len(paths) != len(set(paths))
                or any(type(d.get("vendor_id")) is not int or type(d.get("product_id")) is not int
                       or (d["vendor_id"], d["product_id"]) != (A5_ULTRA_VID, A5_ULTRA_PID)
                       for d in ifaces)):
            self._note_a5_ultra("topology_unproven")
            return None
        cols = [d for d in ifaces if (d.get("usage_page"), d.get("usage")) == V3_USAGE]
        if len(cols) != 1:
            self._note_a5_ultra("collection_ambiguous")
            return None
        info = cols[0]
        product = info.get("product_string")
        if not isinstance(product, str) or product.strip().casefold() not in A5_ULTRA_PRODUCT_NAMES:
            self._note_a5_ultra("topology_unproven")
            return None
        report_len = self._feature17_length(info)
        if report_len is None:
            self._note_a5_ultra("feature_unproven")
            return None
        return info, report_len

    def _read_v2_feature(self, info, *, length, valid_vids, note_fn, expected_pid=None, allowed_reply_lengths=None, fallback_lengths=()):
        # A soft deadline cannot cancel a blocking native call. The existing
        # isolated worker's 7 s budget remains the hard containment boundary.
        deadline = time.monotonic() + A5V2_TIMEOUT
        dev = None
        candidates = tuple(dict.fromkeys((length,) + tuple(fallback_lengths)))
        saw_no_reply = False
        saw_set_failed = False
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
            dev.open_path(info["path"])
            for idx, req_len in enumerate(candidates):
                remaining_total = deadline - time.monotonic()
                if remaining_total <= 0:
                    break
                is_last = idx == len(candidates) - 1
                phase_deadline = deadline if is_last else min(deadline, time.monotonic() + remaining_total / 2.0)
                phase_attempts = A5V2_ATTEMPTS if len(candidates) == 1 else max(2, A5V2_ATTEMPTS // len(candidates))
                request = make_a5v2_request(req_len)
                previous = None
                req_failed_set = False
                for _ in range(phase_attempts):
                    if time.monotonic() >= phase_deadline:
                        break
                    written = dev.send_feature_report(request)
                    if type(written) is not int or written <= 0 or written < req_len:
                        saw_set_failed = True
                        req_failed_set = True
                        break
                    # Do not shorten the sourced 90 ms wait to fit another GET.
                    if phase_deadline - time.monotonic() < A5V2_GAP:
                        break
                    time.sleep(A5V2_GAP)
                    if time.monotonic() >= phase_deadline:
                        break
                    try:
                        response = dev.get_feature_report(0x11, req_len)
                    except Exception:
                        previous = None
                        continue
                    if time.monotonic() >= phase_deadline:
                        break
                    payload = parse_a5v2(
                        response, req_len, valid_vids=valid_vids,
                        expected_pid=expected_pid, allowed_lengths=allowed_reply_lengths)
                    if payload is None:
                        previous = None
                        continue
                    if payload == previous:
                        note_fn("stable_reply_C_pending_hardware")
                        return payload[9], bool(payload[10])
                    previous = payload
                if not req_failed_set:
                    saw_no_reply = True
            if saw_no_reply or not saw_set_failed:
                note_fn("no_stable_reply")
            else:
                note_fn("set_failed")
        except Exception:
            note_fn("io_failed")
        finally:
            if dev is not None:
                try:
                    dev.close()
                except (OSError, ValueError):
                    pass
        return None

    def _read_a5v2(self, info):
        report_len = self._feature17_length(info)
        if report_len is None:
            self._note_a5v2("feature_unproven")
            return None
        max_len = info["feature_report_length"]
        allowed = tuple(dict.fromkeys((max_len, report_len)))
        fallbacks = (report_len,) if report_len != max_len else ()
        return self._read_v2_feature(
            info, length=max_len, valid_vids=A5V2_REPLY_HEADERS,
            note_fn=self._note_a5v2, allowed_reply_lengths=allowed,
            fallback_lengths=fallbacks)

    def _read_k7_ultra(self, info, report_len):
        return self._read_v2_feature(
            info, length=report_len,
            valid_vids=MCHOSE_VIDS, note_fn=self._note_k7_ultra)

    def _pick_a5v2_41e4(self, ifaces):
        if not ifaces:
            self._note_a5v2("topology_unproven")
            return None
        parents = {d.get("physical_id") for d in ifaces}
        if len(parents) != 1:
            self._note_a5v2("topology_unproven")
            return None
        parent = next(iter(parents))
        paths = [_a5v2_41e4_path(d.get("path")) for d in ifaces]
        if (not isinstance(parent, str)
                or re.fullmatch(r"pnp:usb\\vid_41e4&pid_1102(?:&rev_[0-9a-f]{4})?\\[^\\\s]+", parent, re.I) is None
                or any(p is None for p in paths) or len(paths) != len(set(paths))
                or any(type(d.get("vendor_id")) is not int or type(d.get("product_id")) is not int
                       or (d["vendor_id"], d["product_id"]) != (A5V2_41E4_VID, A5V2_41E4_PID)
                       for d in ifaces)):
            self._note_a5v2("topology_unproven")
            return None
        cols = [d for d in ifaces if (d.get("usage_page"), d.get("usage")) == V3_USAGE]
        if len(cols) != 1:
            self._note_a5v2("collection_ambiguous")
            return None
        info = cols[0]
        product = info.get("product_string")
        if not isinstance(product, str) or product.strip().casefold() not in A5V2_PRODUCT_NAMES:
            self._note_a5v2("topology_unproven")
            return None
        report_len = self._feature17_length(info)
        if report_len is None:
            self._note_a5v2("feature_unproven")
            return None
        return info, report_len

    def _read_a5v2_41e4(self, info, report_len):
        return self._read_v2_feature(
            info, length=report_len,
            valid_vids=A5V2_41E4_REPLY_HEADERS, note_fn=self._note_a5v2)

    def _read_a5_ultra(self, info, report_len):
        return self._read_v2_feature(
            info, length=report_len,
            valid_vids=A5_ULTRA_REPLY_HEADERS, expected_pid=A5_ULTRA_PID, note_fn=self._note_a5_ultra)

    @staticmethod
    def _v3_report_proven(info, direction, *, alternate=False):
        maximum = info.get(direction + "_report_length")
        sizes = info.get(direction + "_report_sizes")
        if (type(maximum) is not int or maximum != V3_REPORT_LEN
                or not isinstance(sizes, dict) or not sizes
                or any(type(n) is not int or not 2 <= n <= maximum for n in sizes.values())
                or sizes.get(str(V3_REPORT_ID)) != V3_REPORT_LEN):
            return False
        if alternate:
            declared = info.get("declared_report_sizes")
            return (all(isinstance(key, str) and key.isascii() and key.isdecimal()
                        and len(key) <= 3 and str(int(key)) == key and 0 <= int(key) <= 255
                        for key in sizes)
                    and info.get(direction + "_report_proof") in ("caps", "descriptor")
                    and not info.get("report_descriptor_error")
                    and (declared is None or isinstance(declared, dict)
                         and declared.get(direction) == sizes))
        return True

    @staticmethod
    def _v3_primary_excludes_4d(info):
        # Maxima below 64 exclude the transport even when byte-array discovery
        # failed. Otherwise only a complete, consistent per-ID map can exclude
        # it. Missing maps at max 64, partial maps and contradictions are unknown.
        if info.get("report_descriptor_error") in (
                "collection maximum mismatch", "caps/descriptor disagreement"):
            return False
        excluded = False
        for direction in ("input", "output"):
            maximum = info.get(direction + "_report_length")
            sizes = info.get(direction + "_report_sizes")
            if type(maximum) is not int or not 2 <= maximum <= 4096:
                return False
            if sizes is not None:
                if (not isinstance(sizes, dict) or not sizes
                        or any(not isinstance(key, str) or not key.isascii() or not key.isdecimal()
                               or len(key) > 3 or str(int(key)) != key or not 0 <= int(key) <= 255
                               or type(n) is not int or not 2 <= n <= maximum
                               for key, n in sizes.items())
                        or max(sizes.values()) != maximum):
                    return False
                declared = info.get("declared_report_sizes")
                if declared is not None and (not isinstance(declared, dict)
                                             or declared.get(direction) != sizes):
                    return False
                excluded |= sizes.get(str(V3_REPORT_ID)) != V3_REPORT_LEN
            excluded |= maximum < V3_REPORT_LEN
        return excluded

    def _check_v3(self, info, *, alternate=False):
        collection = "; collection=" + ("FF0B:00C4" if alternate else "FF01:0001")
        if not info.get("path"):
            self._note_v3("V3 collection path unresolved" + collection + "; not opened; nothing sent")
            return None
        if (not alternate and info.get("v3_windows_report_confirmed") is True
                and v3_ultra_windows_report_candidate(info)):
            self._note_v3("V3 Windows input/output report 4D/64 confirmed" + collection)
            return info
        for direction in ("input", "output"):
            if not self._v3_report_proven(info, direction, alternate=alternate):
                self._note_v3("V3 " + direction + " report 4D/64 length unproven"
                              + collection
                              + report_proof_summary(
                                  info, direction,
                                  include_declared=isinstance(info.get("declared_report_sizes"), dict))
                              + "; not opened; nothing sent")
                return None
        for direction in ("input", "output"):
            self._note_v3("V3 " + direction + " report 4D/64 proven"
                          + collection
                          + report_proof_summary(info, direction))
        return info

    def _pick_v3(self, ifaces):
        cols = [d for d in ifaces if (d.get("usage_page"), d.get("usage")) == V3_USAGE]
        exact_1018 = bool(ifaces) and all(
            type(d.get("vendor_id")) is int and type(d.get("product_id")) is int
            and (d["vendor_id"], d["product_id"]) == (V3_VID, V3_PID) for d in ifaces)
        if len(cols) > 1 or not cols and not exact_1018:
            self._note_v3("V3 missing or ambiguous FF01:0001 collection; not opened; nothing sent")
            return None
        primary = cols[0] if cols else None
        if primary is not None:
            if (not primary.get("path")
                    or all(self._v3_report_proven(primary, d) for d in ("input", "output"))
                    or not exact_1018 or not self._v3_primary_excludes_4d(primary)):
                return self._check_v3(primary)

        # WebHID selects the device by its collection list, then sends by report
        # ID. Windows needs a single, independently proven collection binding.
        alternates = [d for d in ifaces
                      if (d.get("usage_page"), d.get("usage")) == V3_ALTERNATE_USAGE]
        if len(alternates) != 1:
            self._note_v3("V3 FF0B:00C4 missing or ambiguous; not opened; nothing sent")
            if primary is not None:
                self._check_v3(primary)
            else:
                self._note_v3("V3 missing or ambiguous FF01:0001 collection; not opened; nothing sent")
            return None
        info = alternates[0]
        parent = info.get("physical_id")
        path = info.get("path")
        if isinstance(path, bytes):
            try:
                path = path.decode("ascii")
            except UnicodeDecodeError:
                path = None
        if (not isinstance(parent, str)
                or re.fullmatch(r"pnp:usb\\vid_3837&pid_1018(?:&rev_[0-9a-f]{4})?\\[^\\\s]+",
                                parent, re.I) is None
                or any(d.get("physical_id") != parent for d in ifaces)
                or not isinstance(path, str)
                or re.fullmatch(r"\\\\\?\\hid#vid_3837&pid_1018(?:&[a-z0-9_]+)*#[^\\\s]+",
                                path, re.I) is None
                or any(type(info.get(field)) is not int for field in ("usage_page", "usage"))):
            self._note_v3("V3 FF0B:00C4 USB parent/path unproven or inconsistent; not opened; nothing sent")
            if primary is None:
                self._note_v3("V3 missing or ambiguous FF01:0001 collection; not opened; nothing sent")
            else:
                self._check_v3(primary)
            return None
        self._note_v3("V3 FF01:0001 " + ("excludes 4D/64" if primary is not None else "absent")
                      + "; considering FF0B:00C4")
        return self._check_v3(info, alternate=True)

    def _pick_v7(self, ifaces):
        # hidlist can group multiple receivers of the same PID. Refuse an
        # ambiguous parent, never select an arbitrary collection by order.
        parents = {d.get("physical_id") for d in ifaces}
        if len(parents) != 1:
            return None
        parent = next(iter(parents))
        if not isinstance(parent, str) or not re.fullmatch(
                r"pnp:usb\\vid_3837&pid_101d(?:&rev_[0-9a-f]{4})?\\[^\\\s]+", parent, re.I):
            return None
        cols = [d for d in ifaces if (d.get("usage_page"), d.get("usage")) == V3_USAGE]
        if len(cols) != 1 or cols[0].get("product_string") != V7_NAME:
            return None
        info = cols[0]
        if info.get("report_descriptor_error") or not all(
                self._v3_report_proven(info, direction, alternate=True) for direction in ("input", "output")):
            return None
        return info if info.get("path") else None

    def _read_v3(self, path: bytes, parse_power=parse_v3, *, retry_busy: bool = False) -> Optional[Tuple[int, bool]]:
        """Read power once per poll; V7 Pro may retry boundedly only on explicit M HUB 0xFF busy frames."""
        dev = hid_guard.open_device(self.name, allowed_paths=(path,))
        try:
            dev.open_path(path)
            written = dev.write(make_v3_request())
            if type(written) is not int or written <= 0 or written < V3_REPORT_LEN:
                self._note_v3("V3 power query write failed or short; no retry")
                return None
            deadline = time.monotonic() + V3_TIMEOUT_MS / 1000
            frames_seen = 0
            last_0900_reason = None
            busy_retries = 0
            require_v7 = parse_power is parse_v7
            for _ in range(V3_MAX_READS):
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                resp = dev.read(V3_REPORT_LEN, max(1, int(remaining * 1000)))
                if not resp:
                    break
                frames_seen += 1
                got = parse_power(resp)
                if got is not None:
                    self._note_v3("V3 valid power reply")
                    return got
                reason = _classify_v3_rejection(resp, require_v7=require_v7)
                if reason != "unrelated":
                    last_0900_reason = reason
                if (retry_busy and reason == "busy" and busy_retries < V3_BUSY_RETRIES):
                    if deadline - time.monotonic() <= V3_BUSY_RETRY_DELAY_S:
                        break
                    busy_retries += 1
                    time.sleep(V3_BUSY_RETRY_DELAY_S)
                    if time.monotonic() >= deadline:
                        break
                    written_retry = dev.write(make_v3_request())
                    if type(written_retry) is not int or written_retry <= 0 or written_retry < V3_REPORT_LEN:
                        self._note_v3("V3 power query write failed or short; no retry")
                        return None
            detail = (last_0900_reason if last_0900_reason is not None
                      else ("silent" if frames_seen == 0 else "unrelated frames"))
            self._note_v3(f"no valid V3 power reply; reason={detail}; no legacy fallback")
        except (OSError, ValueError):
            self._note_v3("V3 power I/O failed; no legacy fallback")
        finally:
            try:
                dev.close()
            except (OSError, ValueError) as e:
                self._diag.append(f"    close: {e}")
        return None


    def poll(self) -> List[DeviceStatus]:
        """One icon per device, whether it is on the dongle, on the cable or on radio."""
        self._diag = []
        self._v3_diag = []
        self._a5v2_diag = []
        self._legacy_diag = []
        # Candidate failures/absence never publish an old candidate value.
        # Other MCHOSE models retain their original sleep/cache policy.
        self._last.pop(device_key(A5V2_VID, A5V2_PID), None)
        self._last.pop(device_key(A5V2_41E4_VID, A5V2_41E4_PID), None)
        self._last.pop(device_key(K7_ULTRA_VID, K7_ULTRA_PID), None)
        self._last.pop(device_key(A5_ULTRA_VID, A5_ULTRA_PID), None)
        infos: List[dict] = []
        for vid in MCHOSE_VIDS + (G7_VID, A5_VID, A5_ULTRA_VID, A5V2_41E4_VID):
            try:
                infos += hidlist.enumerate(vid)
            except Exception as e:  # pragma: no cover
                log.warning("hid.enumerate(mchose): %s", e)
        if not infos:
            return []

        # group the collections of one receiver (or one mouse) together, per vendor id:
        # a G7 and an M7 Ultra on one machine are two devices and get two icons
        groups: Dict[Tuple[int, int], List[dict]] = {}
        for d in infos:
            if not isinstance(d, dict):
                continue
            vid_raw = d.get("vendor_id")
            pid_raw = d.get("product_id")
            if type(vid_raw) is not int or type(pid_raw) is not int:
                continue
            identity = (vid_raw, pid_raw)
            # A path advertising 100C / 1102 / 1001 / 4762 with inconsistent attrs is quarantined
            # here too; it must not accidentally reach another legacy group.
            if _a5v2_path(d.get("path")) is not None:
                identity = (A5V2_VID, A5V2_PID)
            elif _a5v2_41e4_path(d.get("path")) is not None:
                identity = (A5V2_41E4_VID, A5V2_41E4_PID)
            elif _k7_ultra_path(d.get("path")) is not None:
                identity = (K7_ULTRA_VID, K7_ULTRA_PID)
            elif _a5_ultra_path(d.get("path")) is not None:
                identity = (A5_ULTRA_VID, A5_ULTRA_PID)
            groups.setdefault(identity, []).append(d)

        vendor_running = bool(self._running(MCHOSE_STAND_ASIDE_PROCESSES))
        found: Dict[str, List[Tuple[int, bool, int, int, Optional[dict]]]] = {}   # key -> readings
        contended: Dict[str, Tuple[str, object]] = {}   # key -> (physical, decision) read next to M HUB

        def stands_aside(key: str, ifaces: List[dict]) -> bool:
            # #3416: the documented read-only battery query runs next to M HUB with
            # per-unit conflict backoff/quarantine and the per-device user override.
            physical = next((d.get("physical_id") for d in ifaces if isinstance(d.get("physical_id"), str)), "")
            decision = vendor_coexist.decide("mchose", physical, vendor_running, device_keys=(key,))
            if decision.stand_aside:
                return True
            if decision.contended:
                contended[key] = (physical, decision)
                self._diag.append(f"[MCHOSE] {decision.reason}")
            return False

        for (vid, pid), ifaces in groups.items():
            if (vid, pid) == (A5V2_VID, A5V2_PID):
                key = device_key(A5V2_VID, A5V2_PID)
                self._names[key] = A5V2_NAME
                if stands_aside(key, ifaces):
                    message = "M HUB running; stepping aside"
                    self._diag.append(message)
                    self._a5v2_diag.append(message)
                    continue
                info = self._pick_a5v2(ifaces)
                if info is not None:
                    self._names[key] = A5V2_PRODUCT_DISPLAY.get(
                        str(info.get("product_string") or "").strip().casefold(),
                        A5V2_NAME,
                    )
                got = self._read_a5v2(info) if info is not None else None
                if got is not None:
                    found.setdefault(key, []).append((got[0], got[1], A5V2_PID, 0, None))
                continue  # Exclusive, including failure: no legacy/CFU/12.
            if (vid, pid) == (A5V2_41E4_VID, A5V2_41E4_PID):
                key = device_key(A5V2_41E4_VID, A5V2_41E4_PID)
                self._names[key] = A5V2_NAME
                if stands_aside(key, ifaces):
                    message = "M HUB running; stepping aside"
                    self._diag.append(message)
                    self._a5v2_diag.append(message)
                    continue
                picked = self._pick_a5v2_41e4(ifaces)
                got = self._read_a5v2_41e4(*picked) if picked is not None else None
                if got is not None:
                    found.setdefault(key, []).append((got[0], got[1], A5V2_41E4_PID, 0, None))
                continue  # Exclusive 41E4:1102 A5 V2 Ultra V2 Feature 0x11 read-only candidate.
            if vid == A5V2_41E4_VID:
                # 0x41E4 is also used by MCHOSE keyboards (mchose_by_keyboard); never touch other PIDs.
                continue
            if (vid, pid) == (K7_ULTRA_VID, K7_ULTRA_PID):
                key = device_key(K7_ULTRA_VID, K7_ULTRA_PID)
                self._names[key] = K7_ULTRA_NAME
                if stands_aside(key, ifaces):
                    message = "M HUB running; stepping aside"
                    self._diag.append(message)
                    self._a5v2_diag.append(message)
                    continue
                picked = self._pick_k7_ultra(ifaces)
                got = self._read_k7_ultra(*picked) if picked is not None else None
                if got is not None:
                    found.setdefault(key, []).append((got[0], got[1], K7_ULTRA_PID, 0, None))
                continue  # Exclusive V2 Feature 0x11 read-only candidate.
            if (vid, pid) == (A5_ULTRA_VID, A5_ULTRA_PID):
                key = device_key(A5_ULTRA_VID, A5_ULTRA_PID)
                display = next((A5_ULTRA_PRODUCT_DISPLAY[(d.get("product_string") or "").strip().casefold()]
                                for d in ifaces
                                if (d.get("product_string") or "").strip().casefold() in A5_ULTRA_PRODUCT_DISPLAY),
                               A5_ULTRA_NAME)
                self._names[key] = display
                if stands_aside(key, ifaces):
                    message = "M HUB running; stepping aside"
                    self._diag.append(message)
                    self._a5v2_diag.append(message)
                    continue
                picked = self._pick_a5_ultra(ifaces)
                got = self._read_a5_ultra(*picked) if picked is not None else None
                if got is not None:
                    found.setdefault(key, []).append((got[0], got[1], A5_ULTRA_PID, 0, None))
                continue  # Exclusive RealTek 0BDA:4762 V2 Feature 0x11 read-only candidate.
            if vid == A5_ULTRA_VID:
                # 0x0BDA is RealTek's vendor ID; never touch any non-4762 device.
                continue
            if (vid, pid) == (0x3837, 0x4245):
                # The G-series receiver has its own reader, including when its report proof fails.
                continue
            if (vid, pid) == (0x3837, 0x1012):
                # MCHOSE MagDock charging dock has no independent battery report (#3459/#3468).
                self._diag.append("[MCHOSE] 3837:1012 MagDock charging dock; no battery reader")
                continue
            if vid == 0x3837 and pid in (0x600A, 0x6008):
                reason = ("V9 Turbo+ headset reserved for mchose_headset" if pid == 0x600A
                          else "V9 Turbo lighting device; no battery reader")
                self._diag.append(f"[MCHOSE] {vid:04x}:{pid:04x} {reason}; no mouse commands sent")
                continue
            if vid == 0x3837 and pid in (0x1015, 0x3033):
                # Keyboard/shared keyboard PIDs never receive mouse probes,
                # including when the strict keyboard reader rejects their caps.
                self._diag.append("[MCHOSE] keyboard identity reserved; no mouse commands sent")
                continue
            key = device_key(vid, pid)
            if (vid, pid) == (V7_VID, V7_PID):
                self._note_v3("[MCHOSE] 3837:101d MCHOSE V7 Pro power reader")
                self._names[key] = V7_NAME
                info = self._pick_v7(ifaces)
                if info is None:
                    self._last.pop(key, None)
                    continue
                got_v7 = self._read_v3(info["path"], parse_v7, retry_busy=True)
                if got_v7 is not None:
                    found.setdefault(key, []).append((got_v7[0], got_v7[1], pid, 0, None))
                continue
            if vid == V3_VID and pid in V3_PIDS:
                if stands_aside(key, ifaces):
                    self._note_v3("M HUB running; stepping aside（本轮跳过 V3 电量查询）")
                    continue
                self._note_v3(f"[MCHOSE] 3837:{pid:04x} V3 power reader (C / 待实机验证)")
                self._names[key] = next(((d.get("product_string") or "").strip()
                                         for d in ifaces if (d.get("product_string") or "").strip()),
                                        "MCHOSE V3 8K 接收器" if pid == V3_PID else V3_PIDS.get(pid, "MCHOSE V3 8K 接收器"))
                info = self._pick_v3(ifaces)
                if info is None:
                    self._last.pop(key, None)
                    continue
                got_v3 = self._read_v3(info["path"])
                if got_v3 is not None:
                    found.setdefault(key, []).append((got_v3[0], got_v3[1], pid, 0, None))
                continue  # V3 never scans siblings or calls any legacy protocol.
            if vid == 0x3837 and pid not in LEGACY_3837_PIDS:
                message = f"[MCHOSE] 3837:{pid:04x} 未列入旧协议白名单，未发送任何命令"
                self._diag.append(message)
                self._legacy_diag.append(message)
                continue
            product = (ifaces[0].get("product_string") or "").strip()
            if product:
                self._names[key] = product
            if vid == G7_VID and pid != G7_PID:
                # 0xA8A5 is a chip maker's vendor id ("YJX-CHIP"), not a model, so other
                # devices can sit behind it. The G7 request was captured from the G7 only,
                # and nothing is written to a device that is not it - not even the
                # collection scan, because that is what produced the capture's traffic.
                self._diag.append(f"[MCHOSE] vid={vid:04x} pid={pid:04x} product='{product}': "
                                  f"not the G7 ({G7_PID:04x}), leaving it alone")
                continue
            if vid == A5_VID and pid not in A5_PIDS:
                # only the three A5 Pro Max identities are claimed; another 0x2023 model
                # does not get this request written to it
                self._diag.append(f"[MCHOSE] vid={vid:04x} pid={pid:04x} product='{product}': "
                                  f"not an A5 Pro Max identity, leaving it alone")
                continue
            cols = [d for d in ifaces if (d.get("usage_page") or 0) >= 0xFF00]
            if vid == G7_VID:
                has_freq_c = any(_is_eweadn_freq_c_proven(c) for c in cols)
                freq_a_cols = [c for c in cols if _is_eweadn_freq_a_proven(c)]
                if freq_a_cols and not has_freq_c:
                    # #3781: EWEADN X23SE (3311 scheme "a", unnumbered Report 0/65B) supports
                    # battery polling in official EWEADN Hub, unlike x23se2 (0xF0/64B freq-c).
                    cols = freq_a_cols
                elif product.casefold() in G7_STATIC_FULL_PRODUCTS:
                    self._diag.append(
                        f"[MCHOSE] A8A5:2255 product='{product}' disabled: "
                        "firmware answers a static 100% (#4030)"
                    )
                    continue
                elif (product.casefold() in EWEADN_FREQ_C_PRODUCTS or has_freq_c):
                    # Official EWEADN Hub (main.sdk-mouse-freq: `if ("c" !== e.freqLinkScheme)`)
                    # skips battery polling for all freqLinkHint:"c" devices because firmware
                    # returns a static 100% (#2863, #3523). Never open or send 0xF0 / 0x00 0x55.
                    self._diag.append(
                        f"[MCHOSE] A8A5:2255 EWEADN freq-c product='{product}' disabled: "
                        "official EWEADN Hub skips battery (static 100%)"
                    )
                    continue
                else:
                    yjx_f0_cols = [c for c in cols if _is_yjx_f0_proven(c)]
                    if yjx_f0_cols:
                        # #4246/#4018/#4060: non-EWEADN A8A5:2255 YJX Protocol C mice proving
                        # FF01:0010 Report 0xF0 64B use read-only F0 30 01 on that collection only.
                        cols = yjx_f0_cols
                    else:
                        # the G7 answers on 0xFF01 only; the other vendor collections are left
                        # alone (nothing off the documented path is written to)
                        cols = [d for d in cols if (d.get("usage_page") or 0) == CONFIG_PAGE]
            elif vid == A5_VID:
                # The A5 reference opens its 0xFFFF page only; 0xFFA0 next to it is
                # never where the answer comes from, so it is not written to at all
                # (the G7's rule; review by @ahmedkhursheed23).
                cols = [d for d in cols if (d.get("usage_page") or 0) == A5_USAGE_PAGE]
            else:
                if stands_aside(key, ifaces):
                    message = "M HUB running; stepping aside"
                    self._diag.append(message)
                    self._legacy_diag.append(message)
                    continue
                # Strict FF01:0001 config collection only; never fall through to
                # 0xFF0B:0x0104 (Microsoft CFU firmware update interface).
                cols = [d for d in cols if (d.get("usage_page"), d.get("usage")) == (CONFIG_PAGE, 1)]
            if not cols:
                self._diag.append(f"[MCHOSE] vid={vid:04x} pid={pid:04x} product='{product}': "
                                  "no vendor collection")
                continue
            for d in cols:
                if not _valid_path(d):
                    continue
                self._diag.append(f"[MCHOSE] vid={vid:04x} pid={pid:04x} product='{product}' "
                                  f"iface={d.get('interface_number')} "
                                  f"usage={(d.get('usage_page') or 0):04x}:"
                                  f"{(d.get('usage') or 0):04x}")
                if vid == G7_VID:
                    got_g7 = self._read_g7(
                        d["path"],
                        freq_c=_is_yjx_f0_proven(d),
                        freq_a=_is_eweadn_freq_a_proven(d),
                    )
                    if got_g7:
                        found.setdefault(key, []).append((got_g7[0], got_g7[1], pid, 0, None))
                elif vid == A5_VID:
                    got_a5 = self._read_a5(d["path"])
                    if got_a5:
                        found.setdefault(key, []).append((got_a5[0], got_a5[1], pid, 0, d))
                else:
                    self._active_feature_len = d.get("feature_report_length")
                    try:
                        got = self._read_collection(d["path"])
                    finally:
                        self._active_feature_len = None
                    if got:
                        self._models[key] = got[2]
                        found.setdefault(key, []).append((got[0], bool(got[1]), pid, got[2], d))
                if found.get(key):
                    break

        for key, (physical, decision) in contended.items():
            vendor_coexist.record("mchose", physical, decision, bool(found.get(key)))
        out: List[DeviceStatus] = []
        now = time.time() if (found or self._last) else 0.0
        for key, readings in found.items():
            # a wired mouse may be silent on the radio: prefer whichever source reports
            # charging, and one icon either way
            readings.sort(key=lambda r: (not r[1],))
            level, charge, pid, model, winning_info = readings[0]
            if key not in (device_key(A5V2_VID, A5V2_PID),
                           device_key(A5V2_41E4_VID, A5V2_41E4_PID),
                           device_key(K7_ULTRA_VID, K7_ULTRA_PID),
                           device_key(A5_ULTRA_VID, A5_ULTRA_PID)):
                self._diag.append(f"  -> {key} pid={pid:04x}"
                                  + (f" model=0x{model:04x}" if model else "")
                                  + f": {level}%{' (charging)' if charge else ''}")
            self._last[key] = (level, charge, now)
            dpi, dpi_target = (_capture_dpi(winning_info) if getattr(self, "_read_dpi_enabled", True)
                               else (None, None))
            out.append(DeviceStatus(key, self._display_name(key), level, charge, True,
                                    "mchose", kind="mouse", dpi=dpi, dpi_target=dpi_target))

        # silent: a receiver cannot tell a switched-off mouse from one that went to sleep
        # a few seconds ago, so keep the last value greyed out for a while
        for key, last in self._last.items():
            if key in found or not (0.0 <= now - last[2] < ASLEEP_KEEP):
                continue
            out.append(DeviceStatus(key, self._display_name(key), last[0], last[1],
                                    False, "mchose", kind="mouse"))
        return out

    def _display_name(self, key: str) -> str:
        """A measured model id first, then the device's own product string.

        The id in the reply names the model on the family measured here (0x0031 is the M7
        Ultra, the same number it uses as its wired PID), but it is a per-model number
        that is not listed per device anywhere, so a model this table does not know is
        named from the receiver's product string: for the A7 V2 Ultra in issue #4 that
        reads "MCHOSE A7 V2 Ultra", the name on the box.
        """
        model = self._models.get(key)
        if model and model in MODEL_NAMES:
            return MODEL_NAMES[model]
        name = (self._names.get(key) or "").strip()
        if name:
            return name
        if model:
            return f"MCHOSE mouse (0x{model:04x})"
        return "MCHOSE mouse"

    def diagnostics(self) -> List[str]:
        return list(self._diag)

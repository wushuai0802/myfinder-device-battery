"""Exact AULA F87ProV2 2.4 GHz receiver battery query, keyboard only.

Protocol from the vendor app's USB traffic (USBPcap) and this project's own
hardware. Collection FF60:0061, 32-byte reports without a report id, so the
Windows buffer is 33 bytes and hidapi returns 32.

    request  00 AA 10 18 00 ...   mark, command group, sub-command, page
    reply    55 10 18 00 <status page ... percentage in [25]>

The reply echoes [2..4] of the request into [1..3]. The vendor app also polls
page 18 with the same group and sub-command, and that reply differs only in
the echoed byte; a stale one would otherwise be read as this page's level, so
all three echoed bytes are compared.

0C45 and FEFE both appear on other brands' receivers, so the exact product
string, interface number and report sizes are required before any write.
Battery only: no configuration, RGB or key-mapping command, and no charging
field is claimed.
"""
from battery_hid import BatteryHidProvider, MAX_READS, READ_TIMEOUT_MS, clamp_timeout_ms, hidlist
from providers.aula_f99max import AulaF99MaxProvider
import hid_guard
import math
import time

VID = 0x0C45
PIDS = {0xFEFE: "AULA F87ProV2"}
# Static offline ID index data for the isolated F99 MAX branch below.
F99_VID = 0x05AC
F99_PIDS = {0x024F: "AULA F99 MAX"}
PRODUCT = "AULA F87ProV2D Dongle"
MINI60_PRODUCT = "MINI 60 HE PRO Dongle"
# LANGTU T87 (#4000): the makers' app lists this receiver in the same AA/55 family as the two
# products above (OpenKey maker-app.json, MIT); descriptor MI_03 FF60:0061 33/33B. Grade C.
LANGTU_T87_PRODUCT = "Langtu T87-2.4G"
PRODUCTS = {
    PRODUCT: "AULA F87ProV2",
    MINI60_PRODUCT: "AULA MINI 60 HE PRO",
    LANGTU_T87_PRODUCT: "狼途 T87",
}
PRODUCTS_FOLDED = {k.casefold(): v for k, v in PRODUCTS.items()}
SINGLE_QUERY_PRODUCTS_FOLDED = frozenset({MINI60_PRODUCT.casefold(), LANGTU_T87_PRODUCT.casefold()})
INTERFACE = 3
F108_VID = 0x05AC
F108_PID = 0x024F
F108_PRODUCT = "F108Pro Dongle"
F108_GENERIC = "2.4G Dongle"
# Official GANSS GS3104T-PRO Driver 1.0.0.3 (DeviceDriver.exe 0x43581d + 0x44f4ef,
# DSM318_108K_RGB_HFD64KC200, #1270/#1776) uses identical MI_03 FF60:0061 33B 20 01 query.
GANSS_PRODUCTS = {
    "GS3104T-PRO 2.4G": "GANSS GS3104T-PRO",
    "GS3108T-PRO 2.4G": "GANSS GS3108T-PRO",
    "GS3075T 2.4G": "GANSS GS3075T",
}
# VALKYRIE VK99 / VK99 Pro (05AC:024F). Same Sonix/HFD 33-byte 20 01 query and
# 20 01 00 <pct> reply as the F108 family; hardware-verified 2026-12-05 by @unmmx
# (PR #1994, reply 20 01 00 57 ... 78, percent at reply[3] = 87%).
VK99_PRODUCT = "VK99Pro Wireless Receiver"
VK99_NAME = "瓦尔基里 VK99 Pro"
# VALKYRIE VK 75 (05AC:024F, #2136): identical MI_03 FF60:0061 33/33B + MI_04 65/65B Sonix layout.
VK75_PRODUCT = "VK 75 Wireless Receiver"
VK75_NAME = "瓦尔基里 VK75"
# VALKYRIE VK-87 / VK-87 Loki (05AC:024F, #2717): identical MI_03 FF60:0061 33/33B + MI_04 65/65B Sonix layout.
VK87_PRODUCT = "VK-87 Wireless Receiver"
VK87_NAME = "瓦尔基里 VK-87"
# LANGTU LT95 Pro (05AC:024F, #2026): identical MI_03 FF60:0061 33/33B + MI_04 65/65B Sonix layout.
LT95PRO_PRODUCT = "LT95PRO-2.4G"
LT95PRO_NAME = "狼途 LT95 Pro"
# LANGTU LT75 Pro (05AC:024F, #2156), PD100M 2.4G (#2199) & LANGTU T88 (#2269):
# identical MI_03 FF60:0061 33/33B + MI_04 FF60:0061 65/65B Sonix layout.
LT75PRO_PRODUCT = "LT75PRO-2.4G"
LT75PRO_NAME = "狼途 LT75 Pro"
PD100M_PRODUCT = "PD100M 2.4G"
PD100M_NAME = "PD100M 2.4G"
T88_PRODUCT = "T88-2.4G"
T88_NAME = "狼途 T88"
# AULA F-NB98 (05AC:024F, #2322 / #4518): identical MI_03 FF60:0061 33/33B + MI_04 65/65B Sonix layout.
FNB98_PRODUCT = "KB98 Dongle"
FNB98_ALT_PRODUCT = "F-NB98 Dongle"
FNB98_NAME = "狼蛛 F-NB98"
# INFI100 (#2895, 05AC:024F "2.4G Wireless Keyboard"): shares MI_03 FF60:0061 33/33B + MI_04 65/65B Sonix
# layout; requires BOTH collections on the same physical parent to exclude single-interface QMK/VIA & INFI75.
INFI100_GENERIC = "2.4G Wireless Keyboard"
INFI100_GENERIC_NAME = "2.4G 无线键盘（05AC:024F）"
SONIX_AA1018_FALLBACK_PRODUCTS = frozenset({
    *GANSS_PRODUCTS, LT95PRO_PRODUCT, LT75PRO_PRODUCT, PD100M_PRODUCT, VK75_PRODUCT, VK87_PRODUCT,
    T88_PRODUCT, FNB98_PRODUCT, FNB98_ALT_PRODUCT, INFI100_GENERIC,
})
F108_PRODUCTS = (
    F108_PRODUCT, F108_GENERIC, VK99_PRODUCT, VK75_PRODUCT, VK87_PRODUCT,
    LT95PRO_PRODUCT, LT75PRO_PRODUCT, PD100M_PRODUCT, T88_PRODUCT, FNB98_PRODUCT, FNB98_ALT_PRODUCT,
    INFI100_GENERIC, *GANSS_PRODUCTS,
)
F108_GENERIC_NAME = "2.4G 无线键盘（05AC:024F）"
F108_REQUEST = [0x00, 0x20, 0x01] + [0] * 29 + [0x21]
RK_SONIX_VID = 0x342D
RK_SONIX_PID = 0xE487
RK_SONIX_INTERFACE = 1
RK_SONIX_INTERFACES = frozenset({1, 2})
RK_SONIX_PRODUCT = "RK2.4G Dongle"
RK_SONIX_NAME = "Royal Kludge R87 (2.4G)"


def _is_valid_physical(physical):
    if not isinstance(physical, str):
        return False
    cleaned = physical.strip()
    return bool(cleaned) and not cleaned.casefold().startswith("collection:")


def _is_report_33(sizes):
    return isinstance(sizes, dict) and len(sizes) == 1 and type(sizes.get("0")) is int and sizes["0"] == 33


def _sonix_report_65(info, direction):
    if not isinstance(info, dict):
        return False
    length = info.get(f"{direction}_report_length")
    sizes = info.get(f"{direction}_report_sizes")
    rep = sizes.get("0") if isinstance(sizes, dict) else None
    if type(length) is int:
        if length != 65:
            return False
        return sizes is None or (isinstance(sizes, dict) and type(rep) is int and rep == 65)
    return isinstance(sizes, dict) and type(rep) is int and rep == 65


def _has_sonix_mi4_sibling(physical, vendor_cols):
    if not _is_valid_physical(physical):
        return False
    target = physical.strip().casefold()
    return any(
        isinstance(c, dict)
        and isinstance(c.get("physical_id"), str)
        and c["physical_id"].strip().casefold() == target
        and type(c.get("interface_number")) is int
        and c["interface_number"] == 4
        and _sonix_report_65(c, "input")
        and _sonix_report_65(c, "output")
        for c in vendor_cols
    )


def is_candidate_info(info):
    if not isinstance(info, dict):
        return False
    vid, pid = info.get("vendor_id"), info.get("product_id")
    if type(vid) is not int or type(pid) is not int:
        return False
    product = info.get("product_string")
    if not isinstance(product, str):
        return False
    if vid == VID and pid in PIDS:
        return product.casefold() in PRODUCTS_FOLDED
    if vid == F108_VID and pid == F108_PID:
        return product in F108_PRODUCTS or product == "F99 MAX Dongle"
    if vid == RK_SONIX_VID and pid == RK_SONIX_PID:
        return product == RK_SONIX_PRODUCT
    return False


def make_request():
    return [0x00, 0xAA, 0x10, 0x18, 0x00] + [0] * 28


def parse_reply(reply):
    # Do not coerce integers, strings, floats or bools into synthetic bytes.
    if (not isinstance(reply, (bytes, bytearray, list, tuple)) or len(reply) != 32
            or any(type(n) is not int or not 0 <= n <= 255 for n in reply)
            or list(reply[:4]) != [0x55, 0x10, 0x18, 0x00]
            or not 0 <= reply[25] <= 100):
        return None
    return reply[25], False, ""


def make_f108_request():
    return list(F108_REQUEST)


def parse_f108_reply(reply):
    if (not isinstance(reply, (bytes, bytearray, list, tuple))
            or len(reply) != 32
            or any(type(n) is not int or not 0 <= n <= 255 for n in reply)
            or list(reply[:3]) != [0x20, 0x01, 0x00]
            or not 1 <= reply[3] <= 100
            or reply[31] != (sum(reply[:31]) & 0xFF)):
        return None
    return reply[3], False, ""


class AulaF108ProProvider(BatteryHidProvider):
    """Isolated AULA F108 Pro / generic Sonix 2.4 GHz receiver battery reader."""
    name = "aula_keyboard"
    vid, pids = F108_VID, {F108_PID: "AULA F108 Pro"}
    collection = (0xFF60, 0x0061)
    input_id = output_id = 0
    input_bounds = (33, 33)
    output_bytes = 33
    kind = "keyboard"
    charging_known = False
    make_request = staticmethod(make_f108_request)
    parse_reply = staticmethod(parse_f108_reply)

    def device_name(self, info):
        product = info.get("product_string")
        if product in GANSS_PRODUCTS:
            return GANSS_PRODUCTS[product]
        if product == F108_GENERIC:
            return F108_GENERIC_NAME
        if product == INFI100_GENERIC:
            return INFI100_GENERIC_NAME
        if product == VK99_PRODUCT:
            return VK99_NAME
        if product == VK75_PRODUCT:
            return VK75_NAME
        if product == VK87_PRODUCT:
            return VK87_NAME
        if product == LT95PRO_PRODUCT:
            return LT95PRO_NAME
        if product == LT75PRO_PRODUCT:
            return LT75PRO_NAME
        if product == PD100M_PRODUCT:
            return PD100M_NAME
        if product == T88_PRODUCT:
            return T88_NAME
        if product in (FNB98_PRODUCT, FNB98_ALT_PRODUCT):
            return FNB98_NAME
        return self.pids[info["product_id"]]

    def _pick(self, infos):
        self._allow_generic_aa1018 = False
        dict_infos = [i for i in infos if isinstance(i, dict)]
        vendor_cols = [
            i for i in dict_infos
            if type(i.get("vendor_id")) is int and i["vendor_id"] == F108_VID
            and type(i.get("product_id")) is int and i["product_id"] == F108_PID
            and type(i.get("usage_page")) is int and type(i.get("usage")) is int
            and (i["usage_page"], i["usage"]) == self.collection
        ]
        raw_vendor_cols = list(vendor_cols)
        allowed_mi3 = (
            F108_GENERIC, VK99_PRODUCT, VK75_PRODUCT, VK87_PRODUCT,
            LT95PRO_PRODUCT, LT75PRO_PRODUCT, PD100M_PRODUCT, T88_PRODUCT, FNB98_PRODUCT, FNB98_ALT_PRODUCT,
            INFI100_GENERIC, *GANSS_PRODUCTS,
        )
        if any(isinstance(i.get("product_string"), str) and i["product_string"] in allowed_mi3 for i in vendor_cols):
            if any(not isinstance(i.get("product_string"), str) or i["product_string"] not in allowed_mi3 for i in vendor_cols):
                self._diag.append("unverified AULA F108 product: nothing sent")
                return None
            # Narrow MI_03 Sonix/HFD candidates strictly to MI_03 before
            # candidate uniqueness check so MI_04 (65B) is excluded while
            # duplicate MI_03 collections (including unproven ones) still fail.
            dict_infos = [
                i for i in dict_infos
                if not (type(i.get("vendor_id")) is int and i["vendor_id"] == F108_VID
                        and type(i.get("product_id")) is int and i["product_id"] == F108_PID
                        and type(i.get("usage_page")) is int and type(i.get("usage")) is int
                        and (i["usage_page"], i["usage"]) == self.collection)
                or (type(i.get("interface_number")) is int and i["interface_number"] == INTERFACE)
            ]
        elif (len(vendor_cols) > 1
              and all(i.get("product_string") == F108_PRODUCT for i in vendor_cols)
              and any(type(i.get("interface_number")) is int and i["interface_number"] == INTERFACE for i in vendor_cols)):
            # #2076: F108Pro Dongle can expose both MI_03 (33B) and MI_04 (65B) FF60:0061;
            # narrow strictly to MI_03 while preserving duplicate-MI_03 fail-closed checks.
            dict_infos = [
                i for i in dict_infos
                if not (type(i.get("vendor_id")) is int and i["vendor_id"] == F108_VID
                        and type(i.get("product_id")) is int and i["product_id"] == F108_PID
                        and type(i.get("usage_page")) is int and type(i.get("usage")) is int
                        and (i["usage_page"], i["usage"]) == self.collection)
                or (type(i.get("interface_number")) is int and i["interface_number"] == INTERFACE)
            ]
        info = super()._pick(dict_infos)
        if info is None:
            return None
        physical = info.get("physical_id")
        if not _is_valid_physical(physical):
            self._diag.append("physical parent unresolved; uniqueness unknown: nothing sent")
            return None
        product = info.get("product_string")
        if not isinstance(product, str):
            self._diag.append("unverified AULA F108 product: nothing sent")
            return None
        if product == F108_PRODUCT:
            return info
        if product in allowed_mi3:
            if type(info.get("interface_number")) is not int or info["interface_number"] != INTERFACE:
                self._diag.append("unverified AULA F108 product: nothing sent")
                return None
            if product == INFI100_GENERIC and not _has_sonix_mi4_sibling(physical, raw_vendor_cols):
                self._diag.append("unproven generic 05AC:024F dual-interface layout: nothing sent")
                return None
            # #3774: ZORNHER ZH980 (05AC:024F "2.4G Dongle", zuohe.driveall.cn) uses
            # MI_03 FF60:0061 33B + MI_04 65B with GET_DEVICE_INFO (AA 10 18 00 -> reply[25]).
            if product == F108_GENERIC and _has_sonix_mi4_sibling(physical, raw_vendor_cols):
                self._allow_generic_aa1018 = True
            return info
        self._diag.append("unverified AULA F108 product: nothing sent")
        return None

    def _query_aa1018(self, dev):
        """Stateless read-only AA 10 18 00 fallback on an already-opened 33B MI_03 handle."""
        request = make_request()
        written = dev.write(request)
        if type(written) is not int or written <= 0 or written < len(request):
            self._diag.append("short/failed battery query write; no retry")
            return None
        timeout_ms = (self.read_timeout_ms
                      if type(self.read_timeout_ms) is int and self.read_timeout_ms > 0
                      else READ_TIMEOUT_MS)
        start = time.monotonic()
        if not math.isfinite(start):
            return None
        deadline = start + timeout_ms / 1000.0
        for _ in range(MAX_READS):
            now = time.monotonic()
            if not math.isfinite(now) or now < start:
                return None
            remaining = deadline - now
            if remaining <= 0:
                return None
            reply = dev.read(32, clamp_timeout_ms(remaining, timeout_ms))
            if not reply:
                return None
            parsed = parse_reply(reply)
            if parsed is not None and parsed[0] >= 1:
                return parsed
        return None

    def _query(self, dev, info):
        before = len(self._diag)
        request = self.make_request()
        written = dev.write(request)
        if type(written) is not int or written <= 0 or written < len(request):
            # Skip the 20 01 reply, but keep the independent Sonix fallback (as before #2978).
            self._diag.append("short/failed battery query write; no retry")
        else:
            parsed = self._read_query_reply(dev, info)
            if parsed is not None:
                return parsed
        if (type(info.get("vendor_id")) is not int or info["vendor_id"] != F108_VID
                or type(info.get("product_id")) is not int or info["product_id"] != F108_PID
                or type(info.get("interface_number")) is not int or info["interface_number"] != INTERFACE
                or not isinstance(info.get("product_string"), str)
                or (info["product_string"] not in SONIX_AA1018_FALLBACK_PRODUCTS
                    and not (info["product_string"] == F108_GENERIC
                             and getattr(self, "_allow_generic_aa1018", False)))):
            return None
        # Real-hardware captures (ferloom/sonix.rs #968 + MyFinder #2013) show
        # GANSS GS3104T-PRO / Sonix 05AC:024F variants answering the read-only
        # AA 10 18 00 device-info query (55 10 18 00 ... reply[25]=pct) on the
        # exact same MI_03 FF60:0061 33-byte endpoint when 20 01 is rejected.
        fallback = self._query_aa1018(dev)
        if fallback is not None:
            del self._diag[before:]
        return fallback


class RkSonix33Provider(BatteryHidProvider):
    """Isolated 342D:E487 (RK R87 / RK2.4G Dongle) MI_01/MI_02 FF60:0061 33-byte Sonix reader (Grade C)."""
    name = "aula_keyboard"
    vid, pids = RK_SONIX_VID, {RK_SONIX_PID: RK_SONIX_NAME}
    collection = (0xFF60, 0x0061)
    input_id = output_id = 0
    input_bounds = (33, 33)
    output_bytes = 33
    kind = "keyboard"
    charging_known = False
    make_request = staticmethod(make_f108_request)
    parse_reply = staticmethod(parse_f108_reply)

    def _pick(self, infos):
        self._allow_generic_aa1018 = False
        dict_infos = [i for i in infos if isinstance(i, dict)]
        vendor_cols = [
            i for i in dict_infos
            if type(i.get("vendor_id")) is int and i["vendor_id"] == RK_SONIX_VID
            and type(i.get("product_id")) is int and i["product_id"] == RK_SONIX_PID
            and type(i.get("usage_page")) is int and type(i.get("usage")) is int
            and (i["usage_page"], i["usage"]) == self.collection
        ]
        if any(i.get("product_string") == RK_SONIX_PRODUCT for i in vendor_cols):
            dict_infos = [
                i for i in dict_infos
                if not (type(i.get("vendor_id")) is int and i["vendor_id"] == RK_SONIX_VID
                        and type(i.get("product_id")) is int and i["product_id"] == RK_SONIX_PID
                        and type(i.get("usage_page")) is int and type(i.get("usage")) is int
                        and (i["usage_page"], i["usage"]) == self.collection)
                or (type(i.get("interface_number")) is int and i["interface_number"] in RK_SONIX_INTERFACES)
            ]
        info = super()._pick(dict_infos)
        if info is None:
            return None
        physical = info.get("physical_id")
        if not _is_valid_physical(physical):
            self._diag.append("physical parent unresolved; uniqueness unknown: nothing sent")
            return None
        if (type(info.get("interface_number")) is not int
                or info["interface_number"] not in RK_SONIX_INTERFACES
                or info.get("product_string") != RK_SONIX_PRODUCT):
            self._diag.append("unverified AULA keyboard interface/product: nothing sent")
            return None
        if not _is_report_33(info.get("input_report_sizes")) or not _is_report_33(info.get("output_report_sizes")):
            self._diag.append("single unnumbered report 0/33 not proven: nothing sent")
            return None
        return info


# ---- MINI60HE MAX: Win/Mac layout and backlight, explicit user action only --------------------
# Facts: OpenMouse keyboard-protocol 93160d97 (src/aula/transport.ts, src/aula/index.ts,
# docs/aula-hfd-support.md), checked there on a physical MINI60HE MAX (firmware 1.53) through
# this 0C45:FEFC receiver.
#   request  AA cmd len addrLo addrHi 00 last 00 data(24)    reply  55 cmd len addrLo addrHi ...
#   layout   read 11 / write 21, 56-byte block, byte 6: 0 = Windows, 1 = macOS
#   light    read 13 / write 23, 16-byte block, byte 9: brightness 0..5
# Each change reads the whole block, alters one setting, writes it once and reads it back.
# The battery card belongs to ``aula_f87v2c``; its poll may call ``read_hfd_controls`` (read-only),
# never ``set_hfd_control`` or any write frame below.
HFD_PROVIDER = "aula_f87v2c"
HFD_PRODUCT = "mini60he max dongle"
HFD_IDENTITY = (VID, 0xFEFC, 0xFF80, 0x0001)
HFD_CHUNK = 24
HFD_CHUNK_TIMEOUT_MS = 1200
HFD_CHUNK_GAP = 0.025
HFD_SETTLE = 0.18
HFD_MAX_BRIGHTNESS = 5
HFD_LAYOUTS = {"win": 0, "mac": 1}
# op -> (read command, write command, block bytes, byte that carries the setting, highest value)
HFD_OPS = {"set_key_layout": (0x11, 0x21, 56, 6, 1),
           "set_backlight": (0x13, 0x23, 16, 9, HFD_MAX_BRIGHTNESS)}


def _hfd_frames(cmd, size, data=None):
    """-> [(address, data bytes in this chunk, 33-byte output frame)] for one block."""
    frames = []
    for addr in range(0, size, HFD_CHUNK):
        count = min(HFD_CHUNK, size - addr)
        payload = bytes(data[addr:addr + count]) if data is not None else b""
        head = bytes((0x00, 0xAA, cmd, count, addr & 0xFF, addr >> 8, 0x00, int(addr + count >= size), 0x00))
        frames.append((addr, count, (head + payload).ljust(33, b"\0")))
    return frames


def _hfd_transfer(dev, cmd, size, data=None):
    """Send one block transfer, never retried. -> the block read (b"" for a write), or None."""
    block = b""
    for index, (addr, count, frame) in enumerate(_hfd_frames(cmd, size, data)):
        if index:
            time.sleep(HFD_CHUNK_GAP)
        written = dev.write(list(frame))
        if type(written) is not int or written < len(frame):
            return None
        deadline = time.monotonic() + HFD_CHUNK_TIMEOUT_MS / 1000.0
        for _ in range(MAX_READS):
            remaining = deadline - time.monotonic()
            raw = dev.read(32, clamp_timeout_ms(remaining, HFD_CHUNK_TIMEOUT_MS)) if remaining > 0 else None
            if not raw:
                return None
            if (len(raw) == 32 and raw[0] == 0x55 and raw[1] == cmd and raw[3] | raw[4] << 8 == addr
                    and (data is not None or raw[2] >= count)):
                break
        else:
            return None
        if data is None:
            block += bytes(raw[8:8 + count])
    return block


def _hfd_read(dev, op):
    """-> (whole block, current value), or (None, None) when the reply is not understood."""
    read_cmd, _, size, offset, highest = HFD_OPS[op]
    block = _hfd_transfer(dev, read_cmd, size)
    if block is None or len(block) != size or block[offset] > highest:
        return None, None
    return block, block[offset]


def hfd_candidate(info):
    """The MINI60HE MAX receiver collection with proven 33-byte reports; no other FEFC product."""
    if not isinstance(info, dict) or not isinstance(info.get("product_string"), str):
        return False
    return (tuple(info.get(k) for k in ("vendor_id", "product_id", "usage_page", "usage")) == HFD_IDENTITY
            and info["product_string"].strip().casefold() == HFD_PRODUCT
            and info.get("interface_number") in (2, 3)
            and _is_valid_physical(info.get("physical_id")) and isinstance(info.get("path"), bytes)
            and _is_report_33(info.get("input_report_sizes")) and _is_report_33(info.get("output_report_sizes")))


def read_hfd_controls(dev, info):
    """-> (controls, control_target) for an opened, eligible receiver. Reads only."""
    from providers import razer_v4
    controls = razer_v4.build_controls()
    if not hfd_candidate(info):
        return controls, None
    _, layout = _hfd_read(dev, "set_key_layout")
    time.sleep(HFD_SETTLE)
    _, level = _hfd_read(dev, "set_backlight")
    if layout is not None:
        controls.update(keyLayoutMode="mac" if layout else "win", canSwitchKeyLayout=True)
    if level is not None:
        controls.update(backlightLevel=level, maxBacklightLevel=HFD_MAX_BRIGHTNESS, canSetBacklight=True)
    if layout is None and level is None:
        return controls, None
    controls.update(supported=True, error=None)
    return controls, {**{key: info.get(key) for key in _HFD_TARGET_KEYS},
                      "provider": HFD_PROVIDER, "branch": "mini60he_max"}


_HFD_TARGET_KEYS = ("vendor_id", "product_id", "usage_page", "usage", "interface_number",
                    "physical_id", "path", "serial_number")


def set_hfd_control(inventory, target, op, value):
    """One user change on the exact receiver in ``target``, confirmed by read-back.

    Refused before opening unless hid_guard gives the provider an explicit user-control lane
    and the active write budget covers read + write + read (9 frames for the layout)."""
    from providers.razer_v4 import control_result

    if op not in HFD_OPS:
        return control_result(op, value, "control_unsupported_op")
    if op == "set_key_layout":
        wanted = HFD_LAYOUTS.get(value) if isinstance(value, str) else None
    else:
        wanted = value if type(value) is int and 0 <= value <= HFD_MAX_BRIGHTNESS else None
    if wanted is None:
        return control_result(op, value, "control_unsupported_value")
    if (not isinstance(target, dict) or target.get("provider") != HFD_PROVIDER
            or target.get("branch") != "mini60he_max" or not isinstance(inventory, (list, tuple))):
        return control_result(op, value, "control_invalid_target")
    _, write_cmd, size, offset, _ = HFD_OPS[op]
    policy = (hid_guard.active_policy()
              or hid_guard.policy_for(HFD_PROVIDER, allowed_paths=(target.get("path"),), allow_dpi_write=True))
    limit = policy.max_writes_per_scope
    if (not policy.explicit_user_control or policy.provider != HFD_PROVIDER
            or limit is not None and limit < 3 * len(_hfd_frames(write_cmd, size))):
        return control_result(op, value, "control_not_authorized")
    matches = [info for info in inventory if hfd_candidate(info)
               and all(info.get(key) == target.get(key) for key in _HFD_TARGET_KEYS)]
    if len(matches) != 1:
        return control_result(op, value, "control_target_changed")

    def shown(raw):
        return ("mac" if raw else "win") if op == "set_key_layout" else raw

    dev, sent = None, False
    try:
        dev = hid_guard.open_device(HFD_PROVIDER, allowed_paths=(matches[0]["path"],), allow_dpi_write=True)
        dev.open_path(matches[0]["path"])
        before, current = _hfd_read(dev, op)
        if before is None:
            return control_result(op, value, "control_read_failed")
        if current == wanted:
            return control_result(op, value, confirmed=value)
        after = bytearray(before)
        after[offset] = wanted
        if op == "set_backlight":   # fixed bytes the vendor block always carries
            after[4], after[14], after[15] = 0xFF, 0xAA, 0x55
        time.sleep(HFD_SETTLE)
        sent = True
        acknowledged = _hfd_transfer(dev, write_cmd, size, after) is not None
        time.sleep(HFD_SETTLE)
        _, confirmed = _hfd_read(dev, op)
        if confirmed is None:
            return control_result(op, value, "control_readback_unconfirmed", unknown=True)
        if confirmed == wanted:
            return control_result(op, value, confirmed=value)
        return control_result(op, value, "control_readback_mismatch" if acknowledged else "control_write_unacknowledged",
                              confirmed=shown(confirmed), unknown=True)
    except (OSError, ValueError):
        return control_result(op, value, "control_readback_unconfirmed" if sent else "control_read_failed",
                              unknown=sent)
    finally:
        if dev is not None:
            try:
                dev.close()
            except (OSError, ValueError):
                pass


class AulaKeyboardProvider(BatteryHidProvider):
    name = "aula_keyboard"
    vid, pids = VID, PIDS
    collection = (0xFF60, 0x0061)
    input_id = output_id = 0
    input_bounds = (33, 33)
    output_bytes = 33
    kind = "keyboard"
    make_request = staticmethod(make_request)
    parse_reply = staticmethod(parse_reply)

    def poll(self):
        """Run the AULA keyboard readers under one public owner."""
        result = super().poll()
        try:
            inventory = hidlist.enumerate(F99_VID) or ()
        except OSError:
            inventory = ()
        dict_inventory = [info for info in inventory if isinstance(info, dict)]
        if any(type(info.get("product_id")) is int and info["product_id"] == F108_PID
               and info.get("product_string") == "F99 MAX Dongle"
               for info in dict_inventory):
            try:
                f99 = AulaF99MaxProvider()
                result.extend(f99.poll())
                self._diag.extend(f99.diagnostics())
            except (OSError, ValueError):
                self._diag.append("AULA F99 MAX poll failed; connection unknown")
        if any(type(info.get("product_id")) is int and info["product_id"] == F108_PID
               and isinstance(info.get("product_string"), str) and info["product_string"] in F108_PRODUCTS
               for info in dict_inventory):
            try:
                f108 = AulaF108ProProvider()
                result.extend(f108.poll())
                self._diag.extend(f108.diagnostics())
            except (OSError, ValueError):
                self._diag.append("AULA F108 Pro poll failed; connection unknown")
        try:
            rk_inventory = hidlist.enumerate(RK_SONIX_VID) or ()
        except OSError:
            rk_inventory = ()
        if any(isinstance(info, dict) and type(info.get("product_id")) is int
               and info["product_id"] == RK_SONIX_PID and info.get("product_string") == RK_SONIX_PRODUCT
               for info in rk_inventory):
            try:
                rk = RkSonix33Provider()
                result.extend(rk.poll())
                self._diag.extend(rk.diagnostics())
            except (OSError, ValueError):
                self._diag.append("RK Sonix poll failed; connection unknown")
        return result

    def device_name(self, info):
        raw = info.get("product_string")
        product = raw.casefold() if isinstance(raw, str) else ""
        return PRODUCTS_FOLDED.get(product) or PIDS.get(info.get("product_id"), "AULA Keyboard")

    def _pick(self, infos):
        self._allow_generic_aa1018 = False
        dict_infos = [i for i in infos if isinstance(i, dict)]
        vendor_cols = [
            i for i in dict_infos
            if type(i.get("vendor_id")) is int and i["vendor_id"] == VID
            and type(i.get("product_id")) is int and i["product_id"] in PIDS
            and type(i.get("usage_page")) is int and type(i.get("usage")) is int
            and (i["usage_page"], i["usage"]) == self.collection
        ]
        if vendor_cols and all(isinstance(i.get("product_string"), str) and i["product_string"].casefold() in PRODUCTS_FOLDED for i in vendor_cols):
            # Narrow verified AULA 0C45:FEFE receivers strictly to MI_03 before
            # candidate uniqueness check so Sonix MI_04 (65B) is excluded while
            # duplicate MI_03 collections still fail closed.
            dict_infos = [
                i for i in dict_infos
                if not (type(i.get("vendor_id")) is int and i["vendor_id"] == VID
                        and type(i.get("product_id")) is int and i["product_id"] in PIDS
                        and type(i.get("usage_page")) is int and type(i.get("usage")) is int
                        and (i["usage_page"], i["usage"]) == self.collection)
                or (type(i.get("interface_number")) is int and i["interface_number"] == INTERFACE)
            ]
        info = super()._pick(dict_infos)
        if info is None:
            return None
        physical = info.get("physical_id")
        raw_product = info.get("product_string")
        product_folded = raw_product.casefold() if isinstance(raw_product, str) else ""
        if not _is_valid_physical(physical):
            self._diag.append("physical parent unresolved; uniqueness unknown: nothing sent")
        elif (type(info.get("interface_number")) is not int
              or info["interface_number"] != INTERFACE
              or product_folded not in PRODUCTS_FOLDED):
            self._diag.append("unverified AULA keyboard interface/product: nothing sent")
        elif (not _is_report_33(info.get("input_report_sizes"))
              or not _is_report_33(info.get("output_report_sizes"))):
            self._diag.append("single unnumbered report 0/33 not proven: nothing sent")
        else:
            return info
        return None

    def _query(self, dev, info):
        """Repeat once when the F87ProV2 query is ignored; other products send once.

        Bring-up observation: an idle F87ProV2 sometimes accepts the output
        report but never answers, and the immediately repeated query returns
        the status page. Only a silent attempt is repeated - a rejected reply
        keeps its diagnostic and waits for the next poll, so this can cost one
        extra 33-byte write and never an extra read loop.

        For MINI 60 HE PRO Dongle (#901) and Langtu T87-2.4G (#4000), send the single AA 10 18 00 query
        without retries or dual-stack 0xA0 probing, and treat a 0% payload as
        asleep/offline rather than a live 0% reading.
        """
        if str(info.get("product_string") or "").casefold() in SINGLE_QUERY_PRODUCTS_FOLDED:
            parsed = super()._query(dev, info)
            if parsed is not None and parsed[0] == 0:
                self._diag.append("device asleep/offline; no new reading; connection unknown")
                return None
            return parsed
        before = len(self._diag)
        parsed = super()._query(dev, info)
        if parsed is not None:
            return parsed
        if (self._diag[before:]
                != ["no valid reply within deadline/read limit; connection unknown"]):
            return None
        self._diag.pop()
        return super()._query(dev, info)

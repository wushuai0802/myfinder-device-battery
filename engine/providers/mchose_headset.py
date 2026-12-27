"""MCHOSE V9 PRO / V9 Turbo+ / X9, exact identities and FF90:0001 (level C).

Protocol facts: research/p2-protocols.md section 4, sources S8-S10 (MIT
projects and upstream hardware reports); S14 is corroboration only, no code
copied. Output/input reports include ID 55 and are exactly 64 bytes. Only
the battery query 55 65 01 is sent. V9 PRO first reads receiver firmware
through Feature AA/64; versions below 0008 cannot read battery in M HUB.
Unknown versions retain the original battery query. Cache either result per
receiver until removal, so polling does not repeatedly send Feature AA.
No EQ, configuration or firmware-update commands are sent.
Turbo+ 3837:600A: 用户实机抓包，#61 confirms 80% discharge twice. Its
charging/off states remain untested; 3837:6008 is lighting, never a target.

M HUB's official BLK parser also maps state 04 to full. For the original
291D:385D receiver, this code trusts 04 only when the trimmed USB product
string casefolds to "mchose v9 pro". Only a reported level of exactly 100
is current; anything else is stale evidence, so the level stays unavailable
while the headset remains online and not actively charging. Turbo+, the
same-PID G9 Pro and unnamed receivers do not inherit state 04.

00/03 mean external power, including fully charged while plugged in. Their
percentage is frozen and must not be displayed. 1A explicitly means off;
silence is not evidence of power-off. Topology supplies the HID caps and
physical grouping; unknown lengths fail closed before opening for I/O.
"""
from __future__ import annotations

import math
import time

try:
    import hid
except ImportError:              # pragma: no cover
    hid = None

import hid_guard
from topology import physical_groups
from . import hidlist
from .base import DeviceStatus, Provider, hexdump, log

PIDS = {
    (0x291D, 0x385D): "MCHOSE V9 PRO",
    (0x3837, 0x600A): "MCHOSE V9 Turbo+",
    (0x3837, 0x600D): "MCHOSE V9 Turbo",
    (0x3837, 0x6045): "MCHOSE X9",
    (0x10D6, 0xB011): "Valkyrie VK S1",
}
USAGE_PAGE, USAGE = 0xFF90, 0x0001
REPORT_LEN = 64
READ_TIMEOUT_MS = 1000
MAX_READS = 32
PRO_ID = (0x291D, 0x385D)
X9_ID = (0x3837, 0x6045)
FIRMWARE_COLLECTION = (0xFF22, 0x0001)
FIRMWARE_REQUEST = [0xAA, 0x01, 0x01] + [0] * 61
FIRMWARE_READ_DELAY_SECONDS = 0.3
ORIGINAL_PRODUCT_NAME = "mchose v9 pro"
G9_PRO_PRODUCT_NAME = "mchose g9 pro"
VK_S1_PRODUCT_PREFIXES = ("vk s1", "valkyrie vk s1")
VALKYRIE_VK_S1_ID = (0x10D6, 0xB011)
# Official M HUB FIXED_P1_MODEL_KEYS / BLK_P1_MODEL_KEYS on 291D:385D:
# M HUB itself throws "属于 BLK P1，不支持该能力" on battery reads (#1766).
FIXED_P1_PRODUCT_NAMES = frozenset({"mchose s9 pro", "mchose g9", "mchose v9"})
# Official M HUB P8_MIN_RECEIVER_VERSION_BY_MODEL_KEY for 291D:385D receivers.
PRO_MIN_RECEIVER_VERSIONS = {
    ORIGINAL_PRODUCT_NAME: 8,
    G9_PRO_PRODUCT_NAME: 6,
}


FIXED_P1_GUIDANCE = "该 MCHOSE 耳机属于早期 BLK P1 硬件版本，官方 M HUB 亦不支持电量读取"
FIRMWARE_GUIDANCE = {
    (model, version): (
        f"{model.upper()} 接收器固件过旧（当前 {version:04d}，需 {minimum:04d} 及以上），"
        "官方 M HUB 亦不支持电量读取，请先使用官方驱动升级接收器固件"
    )
    for model, minimum in PRO_MIN_RECEIVER_VERSIONS.items()
    for version in range(minimum)
}
# Only these locally constructed messages may cross the diagnostics IPC boundary.
GUIDANCE_SUMMARIES = {
    message: f"{model.upper()} 固件 {version:04d}，请用官方驱动升级至 {PRO_MIN_RECEIVER_VERSIONS[model]:04d} 及以上"
    for (model, version), message in FIRMWARE_GUIDANCE.items()
}
GUIDANCE_SUMMARIES[FIXED_P1_GUIDANCE] = FIXED_P1_GUIDANCE


def make_request():
    return [0x55, 0x65, 0x01] + [0] * 61


def _normalized_product_name(info):
    product_name = info.get("product_string")
    return product_name.strip().casefold() if isinstance(product_name, str) else ""


def _is_original_v9_pro(info):
    return (
        (info.get("vendor_id"), info.get("product_id")) == PRO_ID
        and _normalized_product_name(info) == ORIGINAL_PRODUCT_NAME
    )


def _is_g9_pro(info):
    return (
        (info.get("vendor_id"), info.get("product_id")) == PRO_ID
        and _normalized_product_name(info) == G9_PRO_PRODUCT_NAME
    )


def _is_vk_s1(info):
    if (info.get("vendor_id"), info.get("product_id")) != PRO_ID:
        return False
    name = _normalized_product_name(info)
    return any(name == prefix or name.startswith(prefix + " ") for prefix in VK_S1_PRODUCT_PREFIXES)


def _is_fixed_p1(info):
    return (
        (info.get("vendor_id"), info.get("product_id")) == PRO_ID
        and _normalized_product_name(info) in FIXED_P1_PRODUCT_NAMES
    )


def _allow_charging_level(info):
    # Newer 291D:385D receivers (#4253 VK S1 Naruto ver=0009, #4274 V9 PRO ver=0012,
    # #4222 G9 Pro ver=0007) and Valkyrie VK S1 report real 1..100% while state == 0x00.
    # Unnamed/generic 291D:385D and Turbo+ keep frozen-level hiding; BLK P1 is blocked earlier.
    return (
        _is_original_v9_pro(info)
        or _is_g9_pro(info)
        or _is_vk_s1(info)
        or (info.get("vendor_id"), info.get("product_id")) == VALKYRIE_VK_S1_ID
    )


def _min_receiver_firmware(info):
    if _is_g9_pro(info):
        return PRO_MIN_RECEIVER_VERSIONS[G9_PRO_PRODUCT_NAME]
    return PRO_MIN_RECEIVER_VERSIONS[ORIGINAL_PRODUCT_NAME]


def _device_name(info):
    if _is_g9_pro(info):
        return "MCHOSE G9 PRO"
    if _is_vk_s1(info):
        raw = info.get("product_string").strip()
        return "Valkyrie VK S1" if raw.casefold() == "vk s1" else raw
    return PIDS[info["vendor_id"], info["product_id"]]


def parse_reply(reply, *, allow_full=False, allow_charging_level=False):
    """Return (level, external power, online), or reject malformed evidence."""
    if len(reply) != REPORT_LEN or list(reply[:2]) != [0x55, 0x65]:
        return None
    level, state = reply[2:4]
    if state == 0x02 and 0 <= level <= 100:
        return level, False, True
    if state == 0x00:
        if allow_charging_level and 1 <= level <= 100:
            return level, True, True
        return None, True, True
    if state == 0x03:
        return None, True, True
    if state == 0x04 and allow_full:
        if level == 100:
            return level, False, True
        return None, False, True
    if state == 0x1A:
        return None, False, False
    return None


def parse_receiver_firmware(reply):
    """M HUB BLK's decimal concatenation of four version bytes, not hex/BCD."""
    if (len(reply) != REPORT_LEN
            or any(type(value) is not int or not 0 <= value <= 255 for value in reply)
            or list(reply[:2]) != [0xAA, 0x01]
            or list(reply) == FIRMWARE_REQUEST):
        return None
    return int("".join(str(value) for value in reply[2:6]), 10)


class MchoseHeadsetProvider(Provider):
    name = "mchose_headset"

    def __init__(self):
        self._diag = []
        self._firmware_versions = {}  # (physical, battery path) -> version, or None when unknown
        self._seen = set()

    def _pick(self, infos):
        saw_battery_collection = False
        for info in infos:
            device_id = (info.get("vendor_id"), info.get("product_id"))
            if (device_id not in PIDS
                    or (info.get("usage_page"), info.get("usage")) != (USAGE_PAGE, USAGE)):
                continue
            saw_battery_collection = True
            if device_id == X9_ID:
                product_name = info.get("product_string")
                if (not isinstance(product_name, str)
                        or product_name.strip().casefold() != "mchose x9"):
                    self._diag.append("  MCHOSE X9 产品串不符，未发送查询")
                    continue
                if sum((item.get("vendor_id"), item.get("product_id"),
                        item.get("usage_page"), item.get("usage"))
                       == (*X9_ID, USAGE_PAGE, USAGE) for item in infos) != 1:
                    self._diag.append("  MCHOSE X9 电量集合不唯一，未发送查询")
                    continue
            lengths = (info.get("input_report_length"), info.get("output_report_length"))
            if lengths != (REPORT_LEN, REPORT_LEN):
                self._diag.append(f"  input/output lengths {lengths}; require 64/64: nothing sent")
                continue
            return info
        if not saw_battery_collection and any(_is_original_v9_pro(item) for item in infos):
            self._diag.append("  MCHOSE V9 PRO 接收器缺少 FF90:0001 电量接口，未发送查询")
        else:
            self._diag.append("  no eligible V9 PRO/Turbo+ ff90:0001 collection: nothing sent")
        return None

    def _pick_firmware(self, infos):
        # M HUB addresses Feature AA. #305 supplies the FF22 feature-only
        # sibling; its maximum alone does not prove report AA exists.
        candidates = [info for info in infos
                      if (info.get("vendor_id"), info.get("product_id")) == PRO_ID
                      and (info.get("usage_page"), info.get("usage")) == FIRMWARE_COLLECTION]
        if len(candidates) == 1:
            info = candidates[0]
            if (info.get("path") and type(info.get("feature_report_length")) is int
                    and info["feature_report_length"] == REPORT_LEN
                    and info.get("feature_report_sizes") == {"170": REPORT_LEN}
                    and type(info["feature_report_sizes"]["170"]) is int):
                return info
        self._diag.append("  缺少唯一且描述符证明的 FF22:0001 Feature AA/64")
        return None

    def _read_receiver_firmware(self, path):
        dev = None
        try:
            dev = hid_guard.open_device(self.name, allowed_paths=(path,))
            dev.open_path(path)
            # audio.blk.readFirmwareVersion, RECEIVER=1. This selects a read
            # target; it is distinct from BLK's OTA control/data reports.
            if dev.send_feature_report(FIRMWARE_REQUEST) != REPORT_LEN:
                self._diag.append("  接收器固件版本读取失败：查询写入失败或不完整")
                return None
            time.sleep(FIRMWARE_READ_DELAY_SECONDS)
            version = parse_receiver_firmware(dev.get_feature_report(0xAA, REPORT_LEN))
            if version is None:
                self._diag.append("  接收器固件版本回复无效")
            return version
        except (OSError, ValueError, TypeError):
            self._diag.append("  接收器固件版本读取失败")
        finally:
            try:
                if dev is not None:
                    dev.close()
            except (OSError, ValueError):
                pass
        return None

    def _query(self, path, *, allow_full=False, allow_charging_level=False):
        dev = hid_guard.open_device(self.name, allowed_paths=(path,))
        try:
            dev.open_path(path)
            if dev.write(make_request()) != REPORT_LEN:
                self._diag.append("  battery query write failed or short; no retry")
                return None
            deadline = time.monotonic() + READ_TIMEOUT_MS / 1000
            for _ in range(MAX_READS):
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                reply = dev.read(REPORT_LEN, max(1, min(READ_TIMEOUT_MS, math.ceil(remaining * 1000))))
                if not reply:
                    break
                if list(reply[:2]) != [0x55, 0x65]:
                    self._diag.append(f"  skipped non-battery frame: {hexdump(reply, 4)}")
                    continue
                if len(reply) != REPORT_LEN:
                    self._diag.append(f"  rejected battery frame length {len(reply)} (expected 64)")
                    continue
                parsed = parse_reply(
                    reply,
                    allow_full=allow_full,
                    allow_charging_level=allow_charging_level,
                )
                if parsed is None:
                    self._diag.append(f"  rejected battery state=0x{reply[3]:02x} level={reply[2]}")
                    continue
                self._diag.append(f"  battery reply: {hexdump(reply, 4)}")
                return parsed
            self._diag.append("  no valid battery reply within deadline/read limit; connection unknown")
        except (OSError, ValueError) as error:
            self._diag.append(f"  battery I/O: {error}")
        finally:
            try:
                dev.close()
            except (OSError, ValueError):
                pass
        return None

    def poll(self):
        self._diag = []
        self._seen = set()
        if hid is None:
            return []
        infos = []
        for vid in sorted({vid for vid, _ in PIDS}):
            try:
                infos.extend(hidlist.enumerate(vid))
            except Exception as error:  # pragma: no cover
                log.warning("hid.enumerate(mchose_headset, %04x): %s", vid, error)
        matched = [info for info in infos
                   if (info.get("vendor_id"), info.get("product_id")) in PIDS]
        out = []
        for physical, group in physical_groups(matched).items():
            # Official M HUB marks MCHOSE S9 PRO / G9 / V9 as BLK P1 without battery reads (#1766).
            if any(_is_fixed_p1(item) for item in group):
                self._diag.append(FIXED_P1_GUIDANCE)
                self._diag.append("  官方驱动确认该型号（BLK P1）不支持电量读取")
                continue
            # Keep cached results while the receiver path is still present,
            # even if descriptor capabilities are temporarily unavailable.
            self._seen.update((physical, item.get("path")) for item in group
                              if (item.get("vendor_id"), item.get("product_id")) == PRO_ID)
            info = self._pick(group)
            if info is None:
                continue
            # X9 has a 0000 firmware floor in M HUB p8VersionConfig and
            # enableBatteryConfig, so only the original V9 PRO checks FF22.
            if (info["vendor_id"], info["product_id"]) == PRO_ID:
                key = (physical, info["path"])
                if key not in self._firmware_versions:
                    firmware_info = self._pick_firmware(group)
                    self._firmware_versions[key] = (self._read_receiver_firmware(firmware_info["path"])
                                                    if firmware_info is not None else None)
                version = self._firmware_versions[key]
                min_version = _min_receiver_firmware(info)
                if version is None:
                    self._diag.append("  接收器固件版本未知，按原方式查询")
                elif version < min_version:
                    fallback_model = G9_PRO_PRODUCT_NAME if _is_g9_pro(info) else ORIGINAL_PRODUCT_NAME
                    guidance = (
                        FIRMWARE_GUIDANCE.get((_device_name(info).casefold(), version))
                        or FIRMWARE_GUIDANCE.get((fallback_model, version))
                    )
                    if guidance:
                        self._diag.append(guidance)
                    self._diag.append(f"  接收器固件低于 {min_version:04d}，官方驱动也不支持电量")
                    continue
            reading = self._query(
                info["path"],
                allow_full=_is_original_v9_pro(info),
                allow_charging_level=_allow_charging_level(info),
            )
            if reading is None:
                continue
            level, charging, online = reading
            out.append(DeviceStatus(
                f"mchose_headset:{physical}", _device_name(info),
                level, charging, online, self.name, kind="headset",
                connection_known=True, charging_known=online, physical_id=physical,
                level_unavailable=level is None))
        for key in [key for key in self._firmware_versions if key not in self._seen]:
            del self._firmware_versions[key]
        return out

    def diagnostics(self):
        return list(self._diag)

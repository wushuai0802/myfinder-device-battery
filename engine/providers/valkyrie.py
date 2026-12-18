"""Valkyrie VK mouse battery and DPI (374A, USB cable and 2.4G receiver).

Protocol facts come from static analysis of the official ValkyrieVK 1.0.4.5
installer (config.xml PID table and DeviceDriver.exe GetMouseData) and were then
confirmed on a real device: VK M2 Pro (374A:A308, 2.4G, firmware v111) answers
Feature 03 with a 16 byte frame, not the 64 byte one the static analysis
assumed. The frame is a 5 byte header plus an 11 byte payload::

    03 50 00 0b 02 01 e4 21 07 02 30 75 04 a5 5a 00
    |  |  |  |  |  |  `- byte 6: bit7 charging, low 7 bits percent (0x64 == 100)
    |  |  |  |  |  `--- block index inside the payload
    |  |  |  |  `------ data block 02 == battery (block 01 carries DPI/other state)
    |  |  |  `--------- payload byte count (11 == 16 - 5)
    |  |  `------------ ACK 00 (non-zero means the request failed, e.g. sleeping)
    |  `--------------- command echo 50 (GetMouseData)
    `------------------ report ID 03

The same Feature 03 collection also returns a 5 byte status frame while the
device is cold (`03 00 02 00 0f`) and while the vendor app is driving it; that
is not telemetry and is ignored. Per proven physical parent exactly one Feature
report 03 / 64 bytes on FF00:0001 or FF06:0001 is read: one SET_FEATURE, a
100 ms wait and one GET_FEATURE, never retried. No configuration, pairing, reset
or firmware command exists in this reader.

DPI (same Feature 03 channel, main command 4F, request encap 0): the 63 byte
payload is `50 00 00 4F <offset> ...` (0x50 command, data size 0 for read
commands, encap 0, main 4F). A 16 byte answer carries `03 50 00 0b <encap>
<offset> <10 data bytes>`; byte 3 is the payload size (frame length - 5), byte 4
echoes the request encap and byte 5 is the offset low 6 bits. Offsets:

  * 4F:40 getSensorInfo (10 data bytes): byte 0 sensor code, byte 1 bit7
    single-axis adjustment, byte 2 high nibble active DPI stage (1-based) and
    low nibble stored stage count (0 means 6 on this device), byte 3 lift-off
    distance, byte 4 debounce, byte 5 misc flags, bytes 6..8 sleep levels,
    byte 9 current profile.
  * 4F:41 .. 4F:4x the 64 byte DPI table, 10 data bytes per page: byte 0 unused,
    X raw uint16 LE at 1+2*s, RGB at 17+3*s, Y raw uint16 LE at 41+2*s
    (single-axis only). A raw <= maxDpi/50 - 1 encodes 50*(raw+1); a larger raw
    is the literal DPI.
  * 4F:81 getBasics: bytes 4..5 are max DPI (uint16 LE).

Switching an existing stage writes main command 3A offset 0:
`[gear<<4 | maxGear, X low, X high, R, G, B]` (vendor driver's generateDPIVal
inverse). The active stage is read back with 4F:40; the vendor's own driver
validates its applyNow flag client-side only and never retries. A single-axis
device (byte 1 bit 7) is shown read-only because the 9 byte dual-axis write
form is not verified on hardware.
"""
import hashlib
import json
import re
import time
from dataclasses import replace
from datetime import datetime, timezone
from typing import List, Optional, Tuple

import battery_hid
from battery_hid import BatteryHidProvider, report_proof_summary

VID = 0x374A
PIDS = {
    0xA301: "Valkyrie M1 PRO", 0xA302: "Valkyrie M1 PRO",
    0xA304: "Valkyrie M2", 0xA305: "Valkyrie M2",
    0xA307: "Valkyrie M2 Pro", 0xA308: "Valkyrie M2 Pro",
    0xA312: "Valkyrie M3", 0xA313: "Valkyrie M3",
    0xA315: "Valkyrie M3 PRO", 0xA316: "Valkyrie M3 PRO",
    0xA324: "Valkyrie M5 PRO", 0xA325: "Valkyrie M5 PRO", 0xA327: "Valkyrie M5 PRO",
}
COLLECTIONS = {(0xFF00, 0x0001), (0xFF06, 0x0001)}
REPORT_ID = 0x03
REPORT_BYTES = 64        # proven Feature 03 length, also the SET_FEATURE request size
HEADER_BYTES = 5
REPLY_BYTES = 16         # hardware observation: 5 byte header + 11 byte payload
REPLY_LENGTHS = (REPLY_BYTES, REPORT_BYTES)
COMMAND_ECHO = 0x50      # GetMouseData
BATTERY_BLOCK = 0x02
DPI_MAIN = 0x4F
DPI_SENSOR_OFFSET = 0x40
DPI_BLOCK_OFFSET = 0x41
DPI_BASICS_OFFSET = 0x81
DPI_SET_MAIN = 0x3A
DPI_SET_OFFSET = 0x00
DPI_PAGE_BYTES = 10
DPI_MAX_STAGES = 8
DPI_DEFAULT_STAGES = 6
DPI_MIN_DPI = 50
DPI_MAX_DPI = 65535
DPI_PAUSE_S = 0.050
DPI_WRITE_PAUSE_S = 0.100
IDENTITY_KEYS = ("vendor_id", "product_id", "physical_id", "path", "serial_number")
_PARENT = re.compile(r"pnp:usb\\vid_374a&pid_([0-9a-f]{4})(?:&rev_[0-9a-f]{4})?\\[^\\\x00\s]+", re.I)


def make_request():
    # buf[1] = (0x50 + 0x00 + 0x02 + 0x4F + 0x81) & 0xFF over buf[2..63].
    return [0x03, 0x22, 0x50, 0x00, 0x02, 0x4F, 0x81] + [0] * 57


def parse_reply(reply):
    if not isinstance(reply, (bytes, bytearray, list, tuple)):
        return None
    frame = list(reply)
    if (len(frame) not in REPLY_LENGTHS
            or any(type(value) is not int or not 0 <= value <= 255 for value in frame)):
        return None
    # Report ID, command echo, ACK (EC_SUCCESS == 0), battery block 02 and a payload
    # byte count consistent with the reported length; a request echo is not telemetry.
    if (frame[0] != REPORT_ID or frame[1] != COMMAND_ECHO or frame[2] != 0
            or frame[3] != len(frame) - HEADER_BYTES or frame[4] != BATTERY_BLOCK
            or frame == make_request()):
        return None
    level, charging = frame[6] & 0x7F, bool(frame[6] & 0x80)
    if level > 100 or (level == 0 and not charging):
        return None  # 0% while discharging is the offline/sleep placeholder
    return level, charging, ""


def matches_collection(info):
    if not isinstance(info, dict):
        return False
    vid = info.get("vendor_id")
    pid = info.get("product_id")
    usage_page = info.get("usage_page")
    usage = info.get("usage")
    return (type(vid) is int and vid == VID
            and type(pid) is int and pid in PIDS
            and type(usage_page) is int and type(usage) is int
            and (usage_page, usage) in COLLECTIONS)


def _usb_parent(info):
    if not isinstance(info, dict):
        return False
    pid = info.get("product_id")
    physical = info.get("physical_id")
    match = _PARENT.fullmatch(physical) if isinstance(physical, str) else None
    return type(pid) is int and match is not None and int(match[1], 16) == pid


def _status_frame(reply):
    """True for a short status answer (idle register or refused command), not a battery block.

    Live captures: `03 50 02 00 0f` (command refused, device cold) and
    `03 00 02 00 0f` (idle register after a completed exchange).
    """
    if not isinstance(reply, (bytes, bytearray, list, tuple)):
        return False
    frame = list(reply)
    return (len(frame) <= HEADER_BYTES and len(frame) >= 3
            and frame[0] == REPORT_ID and frame[2] != 0)


def _feature_request(main, offset, data=b"", encap=0):
    """64 byte Feature 03 request: [03, checksum, 50, data size, encap, main, offset, data...]."""
    body = [COMMAND_ECHO, len(data) if main != DPI_MAIN else 0x00,
            encap & 0xFF, main & 0xFF, offset & 0xFF] + [b & 0xFF for b in data]
    if len(body) > 62:
        raise ValueError("dpi_invalid_request")
    body += [0] * (62 - len(body))
    checksum = sum(body) & 0xFF
    return [REPORT_ID, checksum] + body


def _parse_frame(reply, encap, offset):
    """Validate a 16/64 byte feature answer and return its data bytes (header stripped)."""
    if not isinstance(reply, (bytes, bytearray, list, tuple)):
        return None
    frame = list(reply)
    if (len(frame) not in REPLY_LENGTHS
            or any(type(value) is not int or not 0 <= value <= 255 for value in frame)):
        return None
    if (frame[0] != REPORT_ID or frame[1] != COMMAND_ECHO or frame[2] != 0
            or frame[3] != len(frame) - HEADER_BYTES
            or frame[4] != (encap & 0xFF) or frame[5] != (offset & 0x3F)):
        return None
    return frame[HEADER_BYTES + 1:]


def _dpi_page(dev, offset):
    request = _feature_request(DPI_MAIN, offset)
    written = dev.send_feature_report(request)
    if type(written) is not int or written <= 0 or written < len(request):
        raise ValueError("dpi_write_failed")
    time.sleep(DPI_PAUSE_S)
    reply = dev.get_feature_report(REPORT_ID, REPORT_BYTES)
    data = _parse_frame(reply, 0, offset)
    if data is None or len(data) < DPI_PAGE_BYTES:
        raise ValueError("dpi_read_failed")
    return data[:DPI_PAGE_BYTES]


def _dpi_encode(value, max_dpi):
    """Inverse of the vendor's parseDPIVal: small code first, literal DPI otherwise."""
    limit = max_dpi // 50 - 1
    if value % 50 == 0:
        raw = value // 50 - 1
        if 0 <= raw <= limit:
            return raw & 0xFF, (raw >> 8) & 0xFF
    return value & 0xFF, (value >> 8) & 0xFF


def _dpi_decode(raw, max_dpi):
    limit = max_dpi // 50 - 1
    return 50 * (raw + 1) if raw <= limit else raw


def _dpi_write_data(gear, max_gear, value, color, max_dpi):
    low, high = _dpi_encode(value, max_dpi)
    return [((gear & 0x0F) << 4) | (max_gear & 0x0F), low, high,
            color[0] & 0xFF, color[1] & 0xFF, color[2] & 0xFF]


def _dpi_token(target):
    identity = dict(target)
    path = identity.get("path")
    if isinstance(path, bytes):
        identity["path"] = path.hex()
    return hashlib.sha256(
        json.dumps(identity, sort_keys=True, separators=(",", ":")).encode()
    ).hexdigest()


def _dpi_view(target, active, error=None):
    axes = target["stages"]
    stages = [pair[0] for pair in axes]
    writable = (
        not error
        and 1 <= len(stages) <= DPI_MAX_STAGES
        and len(set(stages)) == len(stages)
        and all(x == y for x, y in axes)
        and 0 <= active < len(stages)
    )
    return {
        "supported": True,
        "canSet": writable,
        "current": stages[active],
        "stages": stages,
        "stageSource": "onboard",
        "checkedAtUtc": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "targetToken": _dpi_token(target) if writable else None,
        "error": error or (None if writable else "dpi_ambiguous_stages"),
    }


def dpi_state(dev, info, provider_name="valkyrie"):
    """Read stage table and active stage from one open Feature 03 collection."""
    sensor = _dpi_page(dev, DPI_SENSOR_OFFSET)
    single_axis = bool(sensor[1] & 0x80)
    active = (sensor[2] >> 4) & 0x0F
    declared = sensor[2] & 0x0F
    count = declared if 1 <= declared <= DPI_MAX_STAGES else DPI_DEFAULT_STAGES
    basics = _dpi_page(dev, DPI_BASICS_OFFSET)
    max_dpi = basics[4] | (basics[5] << 8)
    if not DPI_MIN_DPI <= max_dpi <= DPI_MAX_DPI:
        raise ValueError("dpi_read_failed")
    needed = 17 + 3 * count
    if single_axis:
        needed = max(needed, 41 + 2 * count)
    pages = (needed + DPI_PAGE_BYTES - 1) // DPI_PAGE_BYTES
    block = bytearray()
    for page in range(pages):
        block.extend(_dpi_page(dev, DPI_BLOCK_OFFSET + page))
    if len(block) < needed:
        raise ValueError("dpi_read_failed")
    stages, colors = [], []
    for index in range(count):
        raw = block[1 + 2 * index] | (block[2 + 2 * index] << 8)
        value = _dpi_decode(raw, max_dpi)
        if not DPI_MIN_DPI <= value <= max_dpi:
            raise ValueError("dpi_invalid_stage")
        if single_axis:
            raw_y = block[41 + 2 * index] | (block[42 + 2 * index] << 8)
            other = _dpi_decode(raw_y, max_dpi)
            if not DPI_MIN_DPI <= other <= max_dpi:
                raise ValueError("dpi_invalid_stage")
        else:
            other = value
        stages.append([value, other])
        base = 17 + 3 * index
        colors.append([block[base], block[base + 1], block[base + 2]])
    if not 1 <= active <= count:
        raise ValueError("dpi_invalid_active_stage")
    target = {key: info.get(key) for key in IDENTITY_KEYS}
    target.update(provider=provider_name, stages=stages, colors=colors,
                  max_dpi=max_dpi, single_axis=single_axis)
    error = "dpi_dual_axis_unsupported" if single_axis else None
    return _dpi_view(target, active - 1, error), target, active - 1


def _dpi_eligible(info):
    sizes = info.get("feature_report_sizes") if isinstance(info, dict) else None
    return (
        isinstance(info, dict)
        and matches_collection(info)
        and _usb_parent(info)
        and isinstance(info.get("path"), (bytes, str))
        and bool(info["path"])
        and info.get("modelSource", info.get("model_source")) != "pack"
        and info.get("feature_report_length") == REPORT_BYTES
        and isinstance(sizes, dict)
        and sizes.get(str(REPORT_ID)) == REPORT_BYTES
    )


def _capture_dpi(info):
    if not info or not _dpi_eligible(info):
        return None, None
    backend = battery_hid.hid
    if backend is None:
        return None, None
    dev = None
    try:
        dev = backend.device()
        dev.open_path(info["path"])
        view, target, _ = dpi_state(dev, info)
        return view, target if view["canSet"] else None
    except (OSError, ValueError, TypeError, AttributeError, KeyError, IndexError):
        return None, None
    finally:
        if dev is not None:
            try:
                dev.close()
            except (OSError, ValueError):
                pass


def set_device_dpi(inventory, target, value, expected_dpi, target_token):
    """Switch one existing stage via main command 3A with mandatory readback; never retry."""
    view, dev, attempted = None, None, False
    backend = battery_hid.hid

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
                or target.get("provider") != "valkyrie"
                or not isinstance(inventory, (list, tuple))
                or not isinstance(target.get("stages"), list)):
            return result("dpi_invalid_target")
        if not isinstance(target_token, str) or _dpi_token(target) != target_token:
            return result("dpi_stale_target")
        if type(value) is not int or type(expected_dpi) is not int:
            return result("dpi_invalid_value")
        offered = [pair[0] for pair in target["stages"]
                   if isinstance(pair, (list, tuple)) and len(pair) == 2]
        if value not in offered or expected_dpi not in offered:
            return result("dpi_unsupported_value")
        matches = [
            info for info in inventory
            if isinstance(info, dict) and _dpi_eligible(info)
            and all(info.get(key) == target.get(key) for key in IDENTITY_KEYS)
        ]
        if len(matches) != 1 or backend is None:
            return result("dpi_target_changed")
        info = matches[0]
        dev = backend.device()
        dev.open_path(info["path"])
        view, fresh, active = dpi_state(dev, info)
        if not view["canSet"] or view["targetToken"] != target_token:
            return result("dpi_target_changed")
        if view["current"] != expected_dpi:
            return result("dpi_current_changed")
        index = offered.index(value)
        if value == expected_dpi:
            return result(success=True)
        if index >= len(fresh["stages"]) or index == active:
            return result("dpi_target_changed")
        color = fresh["colors"][index]
        payload = _dpi_write_data(index + 1, len(fresh["stages"]),
                                  fresh["stages"][index][0], color, fresh["max_dpi"])
        request = _feature_request(DPI_SET_MAIN, DPI_SET_OFFSET, payload)
        attempted = True
        written = dev.send_feature_report(request)
        if type(written) is not int or written <= 0:
            attempted = False
            return result("dpi_write_failed", unknown=False)
        if written < len(request):
            return result("dpi_readback_unconfirmed", unknown=True)
        time.sleep(DPI_WRITE_PAUSE_S)
        try:
            # The reply to the 3A write is discarded; the 4F:40 readback below
            # decides the outcome, so a failed drain cannot change the verdict.
            dev.get_feature_report(REPORT_ID, REPORT_BYTES)
        except (OSError, ValueError, TypeError, AttributeError, KeyError, IndexError):
            pass
        # Single 4F:40 page readback keeps a 6-stage switch within 8 writes (6 + 1 + 1).
        after_sensor = _dpi_page(dev, DPI_SENSOR_OFFSET)
        after_single_axis = bool(after_sensor[1] & 0x80)
        after_active = ((after_sensor[2] >> 4) & 0x0F) - 1
        after_declared = after_sensor[2] & 0x0F
        after_count = after_declared if 1 <= after_declared <= DPI_MAX_STAGES else DPI_DEFAULT_STAGES
        if after_single_axis or after_count != len(fresh["stages"]) or after_active != index:
            if 0 <= after_active < len(fresh["stages"]):
                view = _dpi_view(
                    fresh,
                    after_active,
                    "dpi_dual_axis_unsupported" if after_single_axis else None,
                )
            return result("dpi_readback_mismatch", unknown=True)
        view = _dpi_view(fresh, after_active)
        return result(success=True)
    except Exception:
        return result("dpi_readback_unconfirmed" if attempted else "dpi_read_failed",
                      unknown=attempted)
    finally:
        if dev is not None:
            try:
                dev.close()
            except (OSError, ValueError):
                pass


class ValkyrieProvider(BatteryHidProvider):
    name = "valkyrie"
    vid, pids = VID, PIDS
    kind = "mouse"
    charging_known = True
    unconfirmed = True
    verification_level = "C"

    def poll(self):
        self._picked = {}
        result = super().poll()
        if not result and not self._diag:
            self._diag.append("no eligible Valkyrie collection or HID backend; not opened; nothing sent")
        if getattr(self, "_read_dpi_enabled", True):
            for index, status in enumerate(result):
                info = self._picked.get(status.physical_id)
                dpi, dpi_target = _capture_dpi(info)
                if dpi is not None:
                    result[index] = replace(status, dpi=dpi, dpi_target=dpi_target)
        return result

    def _pick(self, infos):
        candidates = []
        for info in infos:
            if not matches_collection(info):
                continue
            maximum = info.get("feature_report_length")
            sizes = info.get("feature_report_sizes")
            if (type(maximum) is int and REPORT_BYTES <= maximum <= 4096
                    and isinstance(sizes, dict) and sizes
                    and all(isinstance(k, str) and type(n) is int and 2 <= n <= maximum
                            for k, n in sizes.items())
                    and max(sizes.values()) == maximum
                    and sizes.get(str(REPORT_ID)) == REPORT_BYTES):
                candidates.append(info)
            else:
                self._diag.append(f"{info['usage_page']:04X}:0001 Feature 03 length unproven"
                                  + report_proof_summary(info, "feature") + "; not opened; nothing sent")
        if len(candidates) != 1:
            self._diag.append("missing or ambiguous proven Feature 03 collection; not opened; nothing sent")
            return None
        info = candidates[0]
        path = info.get("path")
        if (not isinstance(path, (bytes, str)) or not path
                or (b"\0" if isinstance(path, bytes) else "\0") in path
                or not _usb_parent(info)):
            self._diag.append("collection path/USB physical parent unresolved; not opened; nothing sent")
            return None
        self._diag.append("selected unique Feature 03/64 collection"
                          + report_proof_summary(info, "feature"))
        physical = info.get("physical_id")
        if isinstance(physical, str):
            self._picked[physical] = info
        return info

    def _query(self, dev, info):
        request = make_request()
        written = dev.send_feature_report(request)
        if type(written) is not int or written <= 0 or written < len(request):
            self._diag.append("short/failed battery read request; no retry")
            return None
        time.sleep(0.100)  # vendor driver's receive delay, without a retry policy
        reply = dev.get_feature_report(REPORT_ID, REPORT_BYTES)
        reading = parse_reply(reply)
        if reading is None:
            if _status_frame(reply):
                self._diag.append("device answered a status frame instead of the battery block;"
                                  " no valid battery reply; no new reading; connection unknown")
            else:
                self._diag.append("no valid battery reply; no new reading; connection unknown")
        return reading

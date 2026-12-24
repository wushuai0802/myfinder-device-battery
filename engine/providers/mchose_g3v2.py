"""Read original MCHOSE G3 V2 / G3 V2 Pro / G3 A wireless receivers using their M HUB battery page."""
import math
import re
import time

from battery_hid import BatteryHidProvider, clamp_timeout_ms


VID = 0x3837
PIDS = {0x4245: "MCHOSE G3 V2"}
PRODUCTS = {
    "MCHOSE G3 V2": "MCHOSE G3 V2",
    "MCHOSE G3 V2 Pro": "MCHOSE G3 V2 Pro",
    "MCHOSE G3 A": "MCHOSE G3 A",
}
USB_PARENT = re.compile(r"pnp:usb\\vid_3837&pid_4245(?:&rev_[0-9a-f]{4})?\\[^\\\s\x00-\x1f]{1,256}", re.I | re.ASCII)
HID_PATH = re.compile(
    r"\\\\\?\\hid#vid_3837&pid_4245(?:&rev_[0-9a-f]{4})?&mi_([0-9a-f]{2})(?:&col[0-9a-f]{2})?"
    r"(?:#[^#\\\s\x00-\x1f]{1,256}){1,6}", re.I | re.ASCII)


class MchoseG3V2Provider(BatteryHidProvider):
    name = "mchose_g3v2"
    kind = "mouse"
    charging_known = True
    vid, pids = VID, PIDS
    collection = (0xFF01, 0x0010)
    input_id = output_id = 0
    input_bounds = (65, 65)
    output_bytes = 65
    _payload_bytes = 64
    _deadline_seconds = 0.55
    _max_unrelated = 4
    # #4015: bounded, non-blocking discard of reports already queued on this
    # handle before each request (e.g. replies to another app's queries).
    _max_drain = 8
    _drain_timeout_ms = 1
    # Diagnostics only: a jump this large is logged, never dropped or smoothed.
    _jump_note_points = 20
    _status_request = bytes.fromhex("00 55 ED").ljust(65, b"\0")
    _battery_request = bytes.fromhex("00 55 30 A5 0B 2E 01 01 01").ljust(65, b"\0")

    @classmethod
    def matches_collection(cls, info):
        if not isinstance(info, dict):
            return False
        vid = info.get("vendor_id")
        pid = info.get("product_id")
        up = info.get("usage_page")
        usage = info.get("usage")
        product_string = info.get("product_string")
        physical = info.get("physical_id")
        interface = info.get("interface_number")
        if (type(vid) is not int or vid != VID
                or type(pid) is not int or pid not in PIDS
                or type(product_string) is not str or product_string not in PRODUCTS
                or type(up) is not int or type(usage) is not int or (up, usage) != cls.collection
                or type(interface) is not int or not 0 <= interface <= 255
                or not isinstance(physical, str) or not USB_PARENT.fullmatch(physical)):
            return False
        path = info.get("path")
        if isinstance(path, bytes):
            try:
                path = path.decode("utf-8")
            except UnicodeDecodeError:
                return False
        match = HID_PATH.fullmatch(path) if isinstance(path, str) and len(path) <= 1024 else None
        return bool(match and int(match[1], 16) == interface)

    def device_name(self, info):
        if not isinstance(info, dict):
            return PIDS[0x4245]
        product_string = info.get("product_string")
        if type(product_string) is str and product_string in PRODUCTS:
            return PRODUCTS[product_string]
        pid = info.get("product_id")
        return PIDS[pid] if type(pid) is int and pid in PIDS else PIDS[0x4245]

    def __init__(self):
        super().__init__()
        self._last_raw = {}
        self._unit = None

    def _pick(self, infos):
        # The common picker rejects duplicate collections and proves both report IDs/sizes.
        info = super()._pick(infos)
        if info is not None and self.matches_collection(info):
            return info
        return None

    def _drain(self, dev, label):
        """Read at most ``_max_drain`` queued reports with a 1 ms timeout; never loop unbounded."""
        headers = []
        for _ in range(self._max_drain):
            raw = dev.read(self._payload_bytes, self._drain_timeout_ms)
            if not raw:
                if headers:
                    self._diag.append(f'{label}: discarded {len(headers)} queued report(s) before request'
                                      f' (headers {",".join(headers)})')
                return True
            try:
                headers.append(bytes(raw[:2]).hex())
            except (TypeError, ValueError):
                headers.append('??')
        self._diag.append(f'{label}: input queue still busy after {self._max_drain} reports; nothing sent')
        return False

    def _write_once(self, dev, request, label):
        if not self._drain(dev, label):
            return False
        written = dev.write(request)
        if type(written) is not int or written <= 0 or written < len(request):
            self._diag.append('short/failed ' + label + ' write; no retry')
            return False
        return True

    def _read_frame(self, dev, header, deadline, label):
        skipped = 0
        max_timeout_ms = max(1, int(round(self._deadline_seconds * 1000)))
        for _ in range(self._max_unrelated + 1):
            if deadline is not None:
                now = time.monotonic()
                if not math.isfinite(now):
                    self._diag.append(label + ' deadline expired; connection unknown')
                    return None
                remaining = deadline - now
                if remaining <= 0:
                    self._diag.append(label + ' deadline expired; connection unknown')
                    return None
                timeout_ms = clamp_timeout_ms(remaining, max_timeout_ms)
            else:
                timeout_ms = max_timeout_ms
            raw = dev.read(self._payload_bytes, timeout_ms)
            if not raw:
                self._diag.append(label + ' no reply; connection unknown')
                return None
            if isinstance(raw, (bytes, bytearray)):
                frame = bytes(raw)
            elif (isinstance(raw, (list, tuple))
                  and all(type(b) is int and 0 <= b <= 255 for b in raw)):
                frame = bytes(raw)
            else:
                self._diag.append(label + ' rejected input report type')
                return None
            if len(frame) != self._payload_bytes:
                self._diag.append(label + ' rejected input report length')
                return None
            if frame[:2] != header:
                skipped += 1
                if skipped > self._max_unrelated:
                    self._diag.append(label + ' unrelated-frame limit reached')
                    return None
                if deadline is None:
                    return None
                continue
            return frame
        self._diag.append(label + ' unrelated-frame limit reached')
        return None

    def _online_gate(self, dev, deadline):
        if not self._write_once(dev, self._status_request, 'online-status'):
            return False
        frame = self._read_frame(dev, bytes((0xAA, 0xED)), deadline, 'online-status')
        if frame is None:
            return False
        status = frame[8]
        if status not in (0, 2):
            self._diag.append('rejected online status; no battery query')
            return False
        return True

    def _battery_reading(self, dev, deadline):
        if not self._write_once(dev, self._battery_request, 'battery'):
            return None
        frame = self._read_frame(dev, bytes((0xAA, 0x30)), deadline, 'battery')
        if frame is None:
            return None
        raw = frame[8]
        charge = frame[9]
        # Only the AA 30 header and bytes 8/9 are documented for this receiver.
        # G7/OKR239 captures of the same request also show A5 at byte 2 and
        # 01 01 01 at bytes 5..7, but no G3 V2 capture does yet: log, never gate.
        echo = frame[2:8].hex(' ')
        if raw == 0:
            self._diag.append('battery unavailable; no synthetic level')
            return None
        if not 1 <= raw <= 100:
            self._diag.append('rejected raw battery percentage')
            return None
        if charge not in (0, 1):
            self._diag.append('rejected battery charge flag')
            return None
        # M HUB index-DDwiMk0D.js@1219 (se/ce): 0-14 -> 10 ... 85-94 -> 90, 95-100 -> 100.
        level = min(100, max(10, ((raw + 5) // 10) * 10))
        self._note_jump(raw, echo)
        return level, bool(charge), ''

    def _note_jump(self, raw, echo):
        key = self._unit
        previous = self._last_raw.get(key) if key is not None else None
        if previous is not None and abs(raw - previous) > self._jump_note_points:
            self._diag.append(f'battery raw jumped {previous} -> {raw} (bytes 2..7: {echo}); reading kept')
        if key is not None:
            if key not in self._last_raw and len(self._last_raw) >= 16:
                self._last_raw.clear()
            self._last_raw[key] = raw

    def _query(self, dev, info):
        physical = info.get('physical_id') if isinstance(info, dict) else None
        self._unit = physical if isinstance(physical, str) else None
        start = time.monotonic()
        deadline = start + self._deadline_seconds if math.isfinite(start) else None
        if not self._online_gate(dev, deadline):
            return None
        return self._battery_reading(dev, deadline)

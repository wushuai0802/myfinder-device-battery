"""BY-tech 372E wireless mouse battery reader (EWEADN S7/S9, IPI PIAO, RK M3, MACHENIKE L9 X1).

Read-only Feature 03/64 query from EWEADN Hub's Bytech getBasics path and
ferloom/Wireless-Device-Battery-Monitor (eweadn_s9.rs, piao.rs; protocol facts
restated cleanly, no third-party code copied). No configuration writes.
"""
import time

from battery_hid import BatteryHidProvider, report_proof_summary

VID = 0x372E
PIDS = {
    0x1026: "EWEADN S9 PRO 8K",
    0x1033: "EWEADN 2.4G 无线鼠标",
    0x1055: "EWEADN 2.4G 无线鼠标",
    0x1014: "IPI PIAO",
    0x1019: "RK M3",
    0x102A: "RK M3",
    0x101F: "MACHENIKE L9 X1",
    0x1020: "MACHENIKE L9 X1",
    0x104F: "MACHENIKE L9 X1",
}
SEQ2_PIDS = frozenset({0x1019, 0x102A, 0x101F, 0x1020, 0x104F})
FALLBACK_SEQ2_PIDS = frozenset()
PIAO_PIDS = frozenset({0x1014})
PIAO_RETRY_READS = 3
COLLECTIONS = {(0xFF00, 0x0001), (0xFF06, 0x0001)}
REPORT_ID = 0x03
REPORT_BYTES = 64


def make_request(seq: int = 0):
    # 63-byte WebHID payload; checksum at byte 1 is sum(frame[2:]) & 0xFF.
    if type(seq) is not int:
        raise ValueError("invalid sequence")
    seq_byte = seq & 0xFF
    checksum = (0x50 + seq_byte + 0x4F + 0x81) & 0xFF
    return [REPORT_ID, checksum, 0x50, 0x00, seq_byte, 0x4F, 0x81] + [0] * 57


def parse_reply(reply, piao_subcmd: bool = False, expected_seq: int = 0):
    # Encapsulation index: firmware either echoes the request seq or answers 0 (the
    # v1.4.4-beta.1 behaviour for SEQ2 models). Accept both; never any other value.
    if type(expected_seq) is not int or not isinstance(reply, (bytes, bytearray, list, tuple)):
        return None
    if len(reply) not in (16, REPORT_BYTES):
        return None
    if not isinstance(reply, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in reply):
            return None
    seq_bytes = {0, expected_seq & 0xFF}
    if len(reply) == 16:
        # #315: short replies despite a descriptor-proven Feature 03/64.
        # The short format never carried a checked seq byte before beta.2; keep it unchecked.
        if (reply[0] != REPORT_ID or reply[1] != 0x50 or reply[2] != 0
                or reply[5] != 1):
            return None
        level = reply[6] & 0x7F
        if not 1 <= level <= 100:
            return None
        return level, bool(reply[6] & 0x80), ""
    if (reply[0] != REPORT_ID or reply[2] != 0 or reply[4] not in seq_bytes):
        return None
    # IPI PIAO / BY-tech command-echo format (ferloom piao.rs):
    # reply[1] == 0x50, 1 <= reply[3] <= 58 -> reply[7] when reply[5] == 0x4F;
    # or reply[6] when reply[3] < 7 and reply[5] echoes 0x81/0x01/0x00 for PIAO_PIDS (#2862).
    if reply[1] == 0x50 and 1 <= reply[3] <= REPORT_BYTES - 6:
        if reply[5] == 0x4F:
            raw_level = reply[7]
            level = raw_level & 0x7F
            if not 1 <= level <= 100:
                return None
            return level, bool(raw_level & 0x80), ""
        if piao_subcmd and reply[3] < 7 and reply[5] in (0x81, 0x01, 0x00):
            raw_level = reply[6]
            level = raw_level & 0x7F
            if not 1 <= level <= 100:
                return None
            return level, bool(raw_level & 0x80), ""
    if not 7 <= reply[3] <= REPORT_BYTES - 6:
        return None
    # SDK response signature: ACK=0, encapsulation index is 0 or echoes expected_seq.
    # TYPE/OFFSET and a reply checksum are not established constants; do not invent them.
    level = reply[6] & 0x7F
    if level > 100:
        return None
    return level, bool(reply[6] & 0x80), ""


class EweadnS9ProProvider(BatteryHidProvider):
    name = "eweadn_s9pro"
    vid, pids = VID, PIDS
    kind = "mouse"
    charging_known = True

    def poll(self):
        result = super().poll()
        if not result and not self._diag:
            self._diag.append("no eligible S9 PRO collection or HID backend; not opened; nothing sent")
        elif not result:
            # Keep the selection note in diagnostics, but place concrete failure causes first
            # so FIXED_FIRST_DIAGNOSTIC_PROVIDERS reports the actual failure reason.
            selected = [d for d in self._diag if d.startswith("selected unique Feature 03/64 collection")]
            others = [d for d in self._diag if not d.startswith("selected unique Feature 03/64 collection")]
            self._diag = others + selected
        return result

    def _pick(self, infos):
        candidates = []
        unproven = []
        for info in infos:
            if not isinstance(info, dict):
                continue
            vid = info.get("vendor_id")
            pid = info.get("product_id")
            usage_page = info.get("usage_page")
            usage = info.get("usage")
            if (type(vid) is not int or vid != VID
                    or type(pid) is not int or pid not in PIDS
                    or type(usage_page) is not int or type(usage) is not int
                    or (usage_page, usage) not in COLLECTIONS):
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
                unproven.append(f"{usage_page:04X}:0001 Feature 03 length unproven"
                                + report_proof_summary(info, "feature") + "; not opened; nothing sent")
        if len(candidates) != 1:
            self._diag.extend(unproven)
            self._diag.append("missing or ambiguous proven Feature 03 collection; not opened; nothing sent")
            return None
        info = candidates[0]
        path = info.get("path")
        physical = info.get("physical_id")
        if (not isinstance(path, (bytes, str)) or not path
                or (b"\0" if isinstance(path, bytes) else "\0") in path
                or not isinstance(physical, str) or not physical.strip()
                or "\0" in physical or physical.casefold().startswith("collection:")):
            self._diag.append("collection path/physical parent unresolved; not opened; nothing sent")
            return None
        self._diag.append("selected unique Feature 03/64 collection"
                          + report_proof_summary(info, "feature"))
        return info

    def _query_seq(self, dev, seq: int, piao_subcmd: bool = False, extra_reads: int = 0):
        request = make_request(seq)
        written = dev.send_feature_report(request)
        if type(written) is not int or written <= 0 or written < len(request):
            self._diag.append("short/failed battery read request; no retry")
            return None, True
        for _ in range(1 + max(0, extra_reads)):
            time.sleep(0.100)  # SDK receive delay; read-only polling on PIAO_PIDS when not ready.
            raw = dev.get_feature_report(REPORT_ID, REPORT_BYTES)
            parsed = parse_reply(raw, piao_subcmd=piao_subcmd, expected_seq=seq)
            if parsed is not None:
                return parsed, False
        return None, False

    def _query(self, dev, info):
        pid = info.get("product_id") if isinstance(info, dict) else None
        if type(pid) is not int:
            return None
        piao_mode = pid in PIAO_PIDS
        first_seq = 2 if pid in SEQ2_PIDS else 0
        # IPI PIAO 0x1014 performs up to 4 read-only polls (receiveRetry=3 @ 100ms) on seq=0.
        first_extra = PIAO_RETRY_READS if piao_mode else 0
        reading, write_failed = self._query_seq(
            dev, first_seq, piao_subcmd=piao_mode, extra_reads=first_extra,
        )
        if reading is None and not write_failed and pid in FALLBACK_SEQ2_PIDS:
            reading, _ = self._query_seq(
                dev, 2, piao_subcmd=True, extra_reads=PIAO_RETRY_READS,
            )
        if reading is None:
            self._diag.append("no valid battery reply; no new reading; connection unknown")
        return reading

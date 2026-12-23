"""Receive-only FA60/FA65 web and exact legacy FA65 IN10 battery prefixes.

Shared IDs and model bytes do not prove a brand. Use neutral names, an exact
per-PID collection/model allow-list and descriptor-proven input lengths.
No requests, initialization, charging interpretation or zero readings.
Keep handles open between polls, drain queued inputs and retain silent history
until the receiver disappears, following the passive Rapoo lifecycle.
"""
from __future__ import annotations

from dataclasses import replace
from datetime import datetime, timezone
import time

import hid

from battery_hid import report_proof_summary
import hid_guard
from . import hidlist
from .base import DeviceStatus, Provider

VID = 0x1D57
M800_MINI_MODEL = 0x2A
M800_MINI_NAME = "Delux M800 mini"
M800_MINI_FA60_RELEASE = 0x1108
M800_MINI_FA60_PRODUCT = "2.4G Wireless Device"
M800_MINI_FA2A_RELEASE = 0x0104
M800_MINI_FA2A_PRODUCT = "USB Gaming Mouse"
M800_MINI_FA2A_INTERFACE = 2
IN9_PRO_FA60_MODEL = 0x42
IN9_PRO_FA60_RELEASE = 0x0112
IN9_PRO_FA60_PRODUCT = "2.4G Wireless Device"
IN9_PRO_FA60_INTERFACE = 2
SC680_8K_PRODUCT = "2.4G 8K HS Receiver"
SC680_8K_MODEL = 0x10
SC680_DOUBLE_8K_MODEL = 0x91
SC680_FA60_PRODUCT = "2.4G Wireless Device"
SC680_FA60_MODELS = frozenset((SC680_8K_MODEL, SC680_DOUBLE_8K_MODEL))
KP_8K_PRODUCT = "Inphic KP 8K"
INPHIC_8K_RECEIVER_PRODUCT = "Inphic 2.4G 8K Receiver"
INPHIC_8K_LEGACY_PRODUCTS = frozenset((KP_8K_PRODUCT, INPHIC_8K_RECEIVER_PRODUCT))
KP_8K_LEGACY_RELEASE = 0x0116
KP_8K_MODEL = 0x74
INPHIC_8K_UNNUMBERED_MODELS = frozenset((0x71, 0x73, 0x74, 0x76, 0x77, 0x78, 0x79, 0x90, 0x93, 0x95))
# Delux Gaming Driver 20251112 (DELUX.exe static disassembly 0x41a160..0x41ad70,
# 0x4cf05c..0x4cf3ad, 0x4d89dc, 0x4ec3fa): 1D57:FA65 "2.4G 8K HS Receiver" 000A:0000
# passive 5-byte frames [0x03, model, 0x40, state, pct], rejecting synthetic states 0x02/0x03.
IN9_PRO_8K_MODEL = 0x95
DELUX_8K_HS_MODELS = frozenset((
    0x21, 0x29, 0x30, 0x32, 0x34, 0x37, 0x38, 0x39, 0x3A, 0x3D, 0x3F, 0x50, 0x56,
))
HS_8K_RECEIVER_MODELS = frozenset((SC680_8K_MODEL, SC680_DOUBLE_8K_MODEL, IN9_PRO_8K_MODEL)) | DELUX_8K_HS_MODELS
PIDS = {
    0xFA2A: M800_MINI_NAME,
    0xFA60: "2.4G 无线鼠标（1D57:FA60）",
    0xFA65: "2.4G 无线鼠标（1D57:FA65）",
}
COLLECTIONS = {
    0xFA2A: (0x000A, 0x0000),
    0xFA60: (0x000A, 0x0000),
    0xFA65: (0xFF00, 0x0001),
}
# INPHIC web page bundle k=JSON.parse, byte 2501; FA60 8E: #490 user samples.
# See upstream-protocols.md; the added model has a narrower prefix below.
MODELS = {
    0xFA60: frozenset((0x07, 0x76, 0x77, 0x78, 0x79, 0x8E, 0xE8)),
    0xFA65: frozenset((0x71, 0x73, 0x74, 0x76, 0x77, 0x78, 0x79, 0x90)),
}
# Models on 1D57:FA65 where reconnect can emit a lone unconfirmed 100% spike on state 0x01.
FA65_SPIKE_GUARD_MODELS = frozenset((0x73, 0x74))
UNNUMBERED_FA60_MODELS = frozenset((M800_MINI_MODEL, 0x8E, 0x95))
INPUT_ID = 0x03
READ_WINDOW_MS = 1500
MAX_READS = 32
DRAIN_TIMEOUT_MS = 1
MAX_DRAIN = 256


def parse_battery(raw, pid):
    """Hidapi bytes include the report ID; five bytes are only a prefix.

    State byte 3 has conflicting meanings across shared receivers. Never
    synthesize a percentage or charging state from it. Zero is not displayed.
    """
    if (len(raw) < 5 or raw[0] != INPUT_ID or raw[1] not in MODELS.get(pid, ())
            or raw[2] not in (0x40, 0x41) or not 1 <= raw[4] <= 100):
        return None
    # Only the 40/01 prefix was reported for SC650; other models retain their
    # existing 40/41 and state rules. This is not evidence of charging state.
    if raw[1] == 0x8E and (raw[2], raw[3]) != (0x40, 0x01):
        return None
    # Only the 41/01 prefix was captured for FA65 models 0x73/0x74 (#1919 Inphic KP 8K / IN10R MAX).
    if raw[1] in FA65_SPIKE_GUARD_MODELS and (raw[2], raw[3]) != (0x41, 0x01):
        return None
    return raw[4]


def confirm_readings(readings, *, guard_lone_100=False):
    """Select a reading from drained frames while suppressing lone fake-100% spikes.

    Clean-room adaptation of BatteryHub v2.6 (GPL-3.0, attackshark.rs):
    - If multiple frames arrived and a trailing lone 100% (state 0x01) disagrees with
      an earlier consecutive confirmed pair, prefer the newest consecutive confirmed pair.
    - When `guard_lone_100` is enabled for models prone to reconnect 100% spikes,
      a single unconfirmed `(100, ..., state=0x01)` frame returns `None` until confirmed
      by a second consecutive identical frame.
    Each item is `(level, model, charging, charging_known, state)`.
    """
    if not readings:
        return None
    if len(readings) == 1:
        level, model, charging, charging_known, state = readings[0]
        if guard_lone_100 and level == 100 and state == 0x01:
            return None
        return level, model, charging, charging_known
    # Prefer the newest consecutive identical (level, model) pair when trailing frame is a lone 100% spike.
    last = readings[-1]
    if last[0] == 100 and last[4] == 0x01 and (readings[-2][0], readings[-2][1]) != (last[0], last[1]):
        for idx in range(len(readings) - 2, 0, -1):
            if (readings[idx][0], readings[idx][1]) == (readings[idx - 1][0], readings[idx - 1][1]):
                return readings[idx][:4]
        if guard_lone_100:
            return readings[-2][:4]
    return last[:4]


def parse_legacy_battery(raw):
    """Native IN10 prefix, after the caller checks the proven report length.

    Native states 2/3 display synthetic full/charging UI, not byte-4 readings.
    This route accepts only model 93/event 40; web model/event rules are separate.
    """
    if (len(raw) < 5 or raw[0] != INPUT_ID or raw[1] != 0x93 or raw[2] != 0x40
            or raw[3] in (2, 3) or not 1 <= raw[4] <= 100):
        return None
    return raw[4]


def parse_unnumbered_8e_battery(raw):
    """Exact SC650 (8E) / IN9 PRO (95) / M800 mini (2A) frame on unnumbered FA60 route."""
    if (len(raw) != 5 or raw[0] != INPUT_ID or raw[1] not in UNNUMBERED_FA60_MODELS
            or (raw[2], raw[3]) != (0x40, 0x01) or not 1 <= raw[4] <= 100):
        return None
    return raw[4]


def parse_wired_fa2a_battery(raw):
    """Exact Delux M800 mini wired charging frame (`03 2A 40 03 <pct>`) on 1D57:FA2A (#1340)."""
    if (len(raw) != 5 or raw[0] != INPUT_ID or raw[1] != M800_MINI_MODEL
            or (raw[2], raw[3]) != (0x40, 0x03) or not 1 <= raw[4] <= 100):
        return None
    return raw[4]


def parse_in9_pro_fa60_battery(raw):
    """Exact Inphic IN9 PRO passive frame (`03 42 40 01 <pct>`) on 1D57:FA60 rev=0x0112 (#3456)."""
    if (len(raw) < 5 or raw[0] != INPUT_ID or raw[1] != IN9_PRO_FA60_MODEL
            or (raw[2], raw[3]) != (0x40, 0x01) or not 1 <= raw[4] <= 100):
        return None
    return raw[4]


def parse_sc680_8k_battery(raw):
    """Exact 2.4G 8K HS Receiver OEM telemetry on 1D57:FA65 000A:0000 (#1619/#1531/#1963/#3481).

    Verified in:
    - jinseob-dev/aula-sc680-mac docs/protocol.md (model `0x10`, capture `03 10 40 01 63` -> 99%)
    - Official AULA SC680 8K driver `SOAI.exe` (`0x415fe3` Single 8K model `0x10`,
      `0x423743` Double 8K model `0x91`, Report `0x03` event `0x40`, state `0x02`=full/`0x03`=charging)
    - Official DELUX Gaming Driver 20251112 (`DELUX.exe` static disassembly `0x41a160..0x41ad70`
      + `0x4cf05c..0x4cf3ad`, models `0x21, 0x29, 0x30, 0x32, 0x34, 0x37..0x3A, 0x3D, 0x3F, 0x50, 0x56`):
      Input 03, LE event `0x40<model>` (`<model> 40`), state `0x01` (normal), byte 4 = 1..100%.
      States `0x02` (synthetic 100%) and `0x03` (charging animation) are rejected.
    """
    if (len(raw) < 5 or raw[0] != INPUT_ID or raw[1] not in HS_8K_RECEIVER_MODELS
            or (raw[2], raw[3]) != (0x40, 0x01) or not 1 <= raw[4] <= 100):
        return None
    return raw[4]


def parse_sc680_fa60_battery(raw):
    """Narrow AULA SC680 Single/Double 8K telemetry on shared 1D57:FA60 000A:0000 (#3460/#3481).

    Backed by official `AULA SC680 8K 三模.exe` (`SOAI.exe` registers `1D57:FA60` and
    `1D57:FA65` for both MS1 `0x10` and MS2 `0x91`). Rejects `0x02` (forced 100%) and
    `0x03` (charging animation) so only live discharging readings are emitted.
    """
    if (len(raw) < 5 or raw[0] != INPUT_ID or raw[1] not in SC680_FA60_MODELS
            or (raw[2], raw[3]) != (0x40, 0x01) or not 1 <= raw[4] <= 100):
        return None
    return raw[4]


def parse_kp_8k_unnumbered_battery(raw, *, allow_in10_models=False):
    """Exact Inphic KP 8K / Inphic 2.4G 8K Receiver (1D57:FA65 ver=0116, #2086/#2101/#2146)
    unnumbered 5-byte 000A:0000 passive frame.

    Official INPHIC web product table maps six 8K models (0x71/0x76/0x77/0x78/0x79/0x90)
    to productName "Inphic KP 8K" alongside 0x73/0x74/0x93/0x95. Normal discharging
    states are 0x00 and 0x01; synthetic states 0x02 (forced 100%) and 0x03 (charging
    animation) remain strictly rejected. Zero writes.
    """
    allowed = INPHIC_8K_UNNUMBERED_MODELS if allow_in10_models else (KP_8K_MODEL,)
    if (len(raw) != 5 or raw[0] != INPUT_ID or raw[1] not in allowed
            or raw[2] not in (0x40, 0x41) or raw[3] not in (0x00, 0x01)
            or not 1 <= raw[4] <= 100):
        return None
    return raw[4]


def _norm_product(info):
    return "".join(ch for ch in str(info.get("product_string") or "") if ch.isprintable()).strip()


def is_sc680_8k_receiver(info):
    return (info.get("vendor_id") == VID and info.get("product_id") == 0xFA65
            and _norm_product(info) == SC680_8K_PRODUCT)


def legacy_release(info):
    release = info.get("release_number")
    return type(release) is int and 0 <= release <= 0xFFFF and release & 0xFF == 0x16


def collection_identity(info):
    return tuple(info.get(key) for key in (
        "path", "vendor_id", "product_id", "physical_id", "usage_page", "usage", "release_number"))


class Fa6xPassiveProvider(Provider):
    name = "fa6x_passive"

    def __init__(self):
        self._diag = []
        self._last = {}
        self._paths = {}
        self._handles = {}
        self._pending_100 = {}

    def _pick(self, infos):
        companions = [d for d in infos
                      if (d.get("vendor_id"), d.get("product_id"), d.get("usage_page"), d.get("usage"))
                      == (VID, 0xFA65, 0xFF00, 1)]
        states = [d for d in infos
                  if (d.get("vendor_id"), d.get("product_id"), d.get("usage_page"), d.get("usage"))
                  == (VID, 0xFA65, 0x000A, 0)]
        # Match exact "2.4G 8K HS Receiver" (AULA SC680 8K & Delux M900 Pro 8K #1963)
        # before legacy_release: some LXDDZ 8K receivers also carry bcdDevice 0x0016
        # with an unnumbered 5-byte 000A:0000 report (in:00/5).
        if any(is_sc680_8k_receiver(d) for d in states):
            sc_states = [d for d in states if is_sc680_8k_receiver(d)]
            if len(sc_states) != 1 or not sc_states[0].get("path"):
                self._diag.append("SC680 8K state collection missing or ambiguous; not opened")
                return None
            info = dict(sc_states[0], fa6x_variant="sc680_8k")
        elif not states and any(is_sc680_8k_receiver(d) and d.get("release_number") == 0x0018
                                for d in companions):
            if len(companions) != 1:
                self._diag.append("SC680 8K FF00:0001 集合不唯一")
                return None
            item = companions[0]
            if (not item.get("path") or item.get("interface_number") != 2
                    or item.get("input_report_sizes") != {"3": 5}
                    or item.get("input_report_length") != 5
                    or item.get("output_report_length") != 0 or item.get("feature_report_length") != 0):
                self._diag.append("SC680 8K FF00:0001 的纯输入 Report 03/5 未证明")
                return None
            info = dict(item, fa6x_variant="sc680_8k")
        # A proven release-16 marker on either side blocks web fallback even
        # if its peer or proof is missing; a bare state collection does not.
        elif any(legacy_release(d) for d in companions + states):
            info = self._pick_legacy(companions, states)
            if info is None:
                return None
        else:
            candidates = [d for d in infos
                          if d.get("vendor_id") == VID and d.get("product_id") in PIDS
                          and (d.get("usage_page"), d.get("usage")) == COLLECTIONS[d["product_id"]]]
            if len(candidates) != 1 or not candidates[0].get("path"):
                self._diag.append("missing or ambiguous passive input collection; not opened")
                return None
            info = candidates[0]
        maximum, sizes = info.get("input_report_length"), info.get("input_report_sizes")
        if (info.get("fa6x_variant") == "legacy_in10"
                and _norm_product(info) == "Inphic IN10"
                and info.get("release_number") == 0x0016
                and isinstance(sizes, dict) and "0" in sizes):
            # #2039 live Inphic IN10 (1D57:FA65 ver=0016) descriptor proves unnumbered 5-byte 000A:0000.
            if (type(maximum) is not int or maximum != 5 or sizes != {"0": 5}
                    or type(sizes["0"]) is not int
                    or info.get("input_report_proof") != "descriptor"):
                self._diag.append("legacy FA65 unnumbered frame proof incomplete; not opened")
                return None
            return dict(info, fa6x_variant="legacy_in10_unnumbered")
        if (info.get("fa6x_variant") == "legacy_in10"
                and _norm_product(info) in INPHIC_8K_LEGACY_PRODUCTS
                and info.get("release_number") == KP_8K_LEGACY_RELEASE
                and isinstance(sizes, dict) and "0" in sizes):
            # #2086 Inphic KP 8K & #2101 Inphic 2.4G 8K Receiver (1D57:FA65 ver=0116)
            # live descriptors prove unnumbered 5-byte 000A:0000.
            if (type(maximum) is not int or maximum != 5 or sizes != {"0": 5}
                    or type(sizes["0"]) is not int
                    or info.get("input_report_proof") != "descriptor"):
                self._diag.append("KP 8K unnumbered frame proof incomplete; not opened")
                return None
            return dict(info, fa6x_variant="kp_8k_unnumbered")
        if info.get("fa6x_variant") == "sc680_8k":
            if (isinstance(sizes, dict) and "0" in sizes):
                # SC680/Delux 8K HS Receiver is strictly scoped by exact product_string and {"0": 5};
                # HidP caps proof is at least as strict as raw descriptor fallback.
                if (type(maximum) is not int or maximum != 5 or sizes != {"0": 5}
                        or type(sizes["0"]) is not int
                        or info.get("input_report_proof") not in ("caps", "descriptor")):
                    self._diag.append("SC680 8K input proof incomplete; not opened")
                    return None
                return dict(info, fa6x_variant="sc680_8k_unnumbered")
            if (type(maximum) is not int or not 5 <= maximum <= 4096
                    or not isinstance(sizes, dict) or not sizes
                    or any(type(n) is not int or not 2 <= n <= maximum for n in sizes.values())
                    or max(sizes.values()) != maximum
                    or type(sizes.get("3")) is not int or not 5 <= sizes["3"] <= maximum):
                self._diag.append("input report 03 length unproven"
                                  + report_proof_summary(info, "input", include_declared=True)
                                  + "; not opened")
                return None
            return info
        if info.get("fa6x_variant") != "legacy_in10" and info.get("product_id") == 0xFA2A:
            if (info.get("release_number") != M800_MINI_FA2A_RELEASE
                    or _norm_product(info) != M800_MINI_FA2A_PRODUCT
                    or type(info.get("interface_number")) is not int
                    or info.get("interface_number") != M800_MINI_FA2A_INTERFACE
                    or (info.get("usage_page"), info.get("usage")) != (0x000A, 0)):
                self._diag.append("wired FA2A identity unproven; not opened")
                return None
            if (type(maximum) is not int or maximum != 5 or sizes != {"0": 5}
                    or type(sizes["0"]) is not int
                    or info.get("input_report_proof") != "descriptor"):
                self._diag.append("unnumbered FA2A frame proof incomplete; not opened")
                return None
            return dict(info, fa6x_variant="wired_fa2a_2a")
        if (info.get("fa6x_variant") != "legacy_in10"
                and info.get("product_id") == 0xFA60
                and (info.get("usage_page"), info.get("usage")) == (0x000A, 0)
                and isinstance(sizes, dict) and "0" in sizes):
            # #490 has no Report ID: the firmware fills the leading slot with
            # 03. A mixed 0/3 map must not fall through to the numbered route.
            if (type(maximum) is not int or maximum != 5 or sizes != {"0": 5}
                    or type(sizes["0"]) is not int
                    or info.get("input_report_proof") != "descriptor"):
                self._diag.append("unnumbered FA60 frame proof incomplete; not opened")
                return None
            return dict(info, fa6x_variant="unnumbered_8e")
        if (type(maximum) is not int or not 5 <= maximum <= 4096
                or not isinstance(sizes, dict) or not sizes
                or any(type(n) is not int or not 2 <= n <= maximum for n in sizes.values())
                or max(sizes.values()) != maximum
                or type(sizes.get("3")) is not int or not 5 <= sizes["3"] <= maximum):
            self._diag.append("input report 03 length unproven"
                              + report_proof_summary(info, "input", include_declared=True)
                              + "; not opened")
            return None
        return info

    def _pick_legacy(self, companions, states):
        if len(companions) != 1:
            self._diag.append("legacy FA65 companion missing or ambiguous; not opened")
            return None
        if len(states) != 1:
            self._diag.append("legacy FA65 state collection missing or ambiguous; not opened")
            return None
        companion, state = companions[0], states[0]
        physical = state.get("physical_id")
        if (not isinstance(physical, str) or not physical or physical.startswith("collection:")
                or companion.get("physical_id") != physical):
            self._diag.append("legacy FA65 physical parent unproven; not opened")
            return None
        if not all(legacy_release(d) for d in (companion, state)):
            self._diag.append("legacy FA65 release unproven; not opened")
            return None
        if not all(isinstance(d.get("path"), (bytes, str)) and d["path"]
                   and (b"\0" if isinstance(d["path"], bytes) else "\0") not in d["path"]
                   for d in (companion, state)) or state["path"] == companion["path"]:
            self._diag.append("legacy FA65 collection path unproven; not opened")
            return None
        # The communication collection is metadata only. Never open/read it.
        return dict(state, fa6x_variant="legacy_in10", fa6x_companion=collection_identity(companion))

    def _receive(self, dev, info, newly_opened):
        """Brief first listen; thereafter drain only, keeping the latest value."""
        variant = info.get("fa6x_variant")
        unnumbered = variant in (
            "unnumbered_8e", "wired_fa2a_2a", "sc680_8k_unnumbered",
            "legacy_in10_unnumbered", "kp_8k_unnumbered",
        )
        expected_length = 5 if unnumbered else info["input_report_sizes"]["3"]
        deadline = time.monotonic() + READ_WINDOW_MS / 1000
        readings = []
        for index in range(MAX_DRAIN):
            remaining_ms = min(READ_WINDOW_MS, int((deadline - time.monotonic()) * 1000))
            if remaining_ms <= 0:
                break
            waiting = newly_opened and not readings
            if waiting and index >= MAX_READS:
                break
            raw = dev.read(info["input_report_length"], remaining_ms if waiting else DRAIN_TIMEOUT_MS)
            if not raw:
                break
            if len(raw) != expected_length:
                continue
            if variant == "wired_fa2a_2a":
                parsed = parse_wired_fa2a_battery(raw)
                if parsed is not None:
                    readings.append((parsed, M800_MINI_MODEL, True, True, raw[3]))
                continue
            if variant in ("sc680_8k", "sc680_8k_unnumbered"):
                parsed = parse_sc680_8k_battery(raw)
                if parsed is not None:
                    readings.append((parsed, raw[1], False, False, raw[3]))
                continue
            if variant == "unnumbered_8e":
                parsed = parse_unnumbered_8e_battery(raw)
            elif variant == "kp_8k_unnumbered":
                parsed = parse_kp_8k_unnumbered_battery(raw, allow_in10_models=True)
            else:
                parsed = (parse_legacy_battery(raw) if variant in ("legacy_in10", "legacy_in10_unnumbered")
                          else parse_battery(raw, info["product_id"]))
                if (parsed is None and variant not in ("legacy_in10", "legacy_in10_unnumbered")
                        and info.get("product_id") == 0xFA60
                        and _norm_product(info) == IN9_PRO_FA60_PRODUCT
                        and info.get("release_number") == IN9_PRO_FA60_RELEASE
                        and info.get("interface_number") == IN9_PRO_FA60_INTERFACE):
                    parsed = parse_in9_pro_fa60_battery(raw)
                if (parsed is None and variant not in ("legacy_in10", "legacy_in10_unnumbered")
                        and info.get("product_id") == 0xFA60
                        and _norm_product(info) == SC680_FA60_PRODUCT
                        and (info.get("usage_page"), info.get("usage")) == (0x000A, 0x0000)):
                    parsed = parse_sc680_fa60_battery(raw)
            if parsed is not None:
                readings.append((parsed, raw[1], False, False, raw[3]))
        physical = info.get("physical_id", "")
        guard_lone_100 = (
            info.get("product_id") == 0xFA65
            and variant not in ("legacy_in10", "legacy_in10_unnumbered", "sc680_8k", "sc680_8k_unnumbered")
            and bool(readings)
            and readings[-1][1] in FA65_SPIKE_GUARD_MODELS
        )
        newest = confirm_readings(readings, guard_lone_100=guard_lone_100)
        if newest is None and guard_lone_100 and len(readings) == 1:
            model = readings[0][1]
            if self._pending_100.get(physical) == model:
                newest = readings[0][:4]
            else:
                self._pending_100[physical] = model
                self._diag.append("fa65 first-frame 100% held pending second confirming frame")
                return None
        elif newest is not None:
            self._pending_100.pop(physical, None)
        if newest is None:
            self._diag.append("no battery notification; no new measurement")
        return newest

    def _release(self, physical):
        entry = self._handles.pop(physical, None)
        if entry is not None:
            dev = entry[1]
            try:
                dev.close()
            except OSError:
                self._diag.append("HID handle close failed")

    def close(self):
        for physical in list(self._handles):
            self._release(physical)

    def __del__(self):
        try:
            self.close()
        except (OSError, ValueError, AttributeError, TypeError):
            pass

    @staticmethod
    def _historical(status):
        return replace(status, online=False, cached=True, wake_on_input=True,
                       connection_known=False, charging_known=False)

    def poll(self):
        self._diag = []
        try:
            inventory = hidlist.enumerate(VID)
        except OSError:
            self._diag.append("enumeration failed; retaining history")
            return [self._historical(s) for s in self._last.values()]
        groups, present_paths = {}, set()
        for info in inventory:
            if info.get("vendor_id") != VID or info.get("product_id") not in PIDS:
                continue
            present_paths.add(info.get("path"))
            physical = info.get("physical_id", "")
            if not physical or physical.startswith("collection:"):
                self._diag.append("USB parent unproven; collection uniqueness unknown; not opened")
                continue
            groups.setdefault(physical, []).append(info)
        result, found = [], set()
        for physical, infos in groups.items():
            self._paths[physical] = {d.get("path") for d in infos if d.get("path")}
            reading = None
            info = self._pick(infos)
            if info is None:
                self._release(physical)
            else:
                identity = (info.get("fa6x_variant", "web"), collection_identity(info),
                            info.get("fa6x_companion"), info["input_report_length"],
                            frozenset(info["input_report_sizes"].items()))
                entry = self._handles.get(physical)
                if entry is not None and entry[0] != identity:
                    self._release(physical)
                    entry = None
                try:
                    if entry is None:
                        dev = hid_guard.open_device(self.name, allowed_paths=(info["path"],))
                        try:
                            dev.open_path(info["path"])
                        except (OSError, ValueError):
                            try:
                                dev.close()
                            except OSError:
                                pass
                            raise
                        self._handles[physical] = (identity, dev)
                    else:
                        dev = entry[1]
                    reading = self._receive(dev, info, newly_opened=entry is None)
                except (OSError, ValueError):
                    self._diag.append("input read failed; no new measurement")
                    self._release(physical)
            if reading is not None:
                level, model, charging, charging_known = reading
                device_name = PIDS[info["product_id"]]
                if (info["product_id"] == 0xFA60
                        and model == M800_MINI_MODEL
                        and info.get("release_number") == M800_MINI_FA60_RELEASE
                        and _norm_product(info) == M800_MINI_FA60_PRODUCT):
                    device_name = M800_MINI_NAME
                received = datetime.now(timezone.utc).isoformat(timespec="milliseconds").replace("+00:00", "Z")
                status = DeviceStatus(
                    f"{self.name}:{physical}", device_name,
                    level, charging, True, self.name, kind="mouse",
                    physical_id=physical, connection_known=True,
                    charging_known=charging_known, verification_level="C",
                    measured_at_utc=received, queried_at_utc=received)
                self._last[physical] = status
                found.add(physical)
                result.append(status)
        # Silence, descriptor loss and temporary parent-resolution failure do
        # not expire history. Absence of both the parent and its paths does.
        for physical in list(self._paths):
            if physical in found:
                continue
            if physical in groups or self._paths[physical] & present_paths:
                if physical in self._last:
                    result.append(self._historical(self._last[physical]))
            else:
                self._last.pop(physical, None)
                self._pending_100.pop(physical, None)
                del self._paths[physical]
        for physical in [p for p in self._handles if p not in groups]:
            self._release(physical)
        return result

    def diagnostics(self):
        return list(self._diag)

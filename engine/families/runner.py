"""Interpret one declarative read on an already opened hidapi device.

Only the four read transports of ``spec.TRANSPORTS`` exist. Every reply is
checked against the family's rules before a percentage is accepted; anything
else is "no reading". I/O errors are reported as an anomaly so the caller's
memory can retire the read (``memory.py``).

Frames are indexed as hidapi returns them: input reports with report ID 0 come
without the ID byte; feature reports always start with their report ID.
"""
from __future__ import annotations

import math
import threading
import time
from dataclasses import dataclass, replace
from functools import reduce
from operator import xor
from typing import Optional, Tuple

from .spec import MAX_REPORT, DpiSpec, DpiValue, Family, Gate, Read, Reply


@dataclass(frozen=True)
class Outcome:
    kind: str                 # "reading" | "asleep" | "silent" | "rejected" | "anomaly"
    level: Optional[int] = None
    charging: bool = False
    charging_known: bool = False
    note: str = ""


def _holds(data, rule):
    return data[rule.at] & rule.mask == rule.equals


def _checksum_ok(data, checksum):
    if checksum is None:
        return True
    span = data[checksum.start:checksum.end]
    allowed = checksum.equals_any or (checksum.equals,)
    if checksum.kind == "xor":
        return reduce(xor, span, 0) in allowed
    return (sum(span) & 0xFF) in allowed


def _envelope(data, match, spans=(), checksum=None, length=None):
    """None when the frame is this reply's shape, else a rejection note."""
    if length is not None and len(data) != length:
        return "reply length"
    needed = [r.at for r in match] + [s.at + s.count - 1 for s in spans] + ([checksum.end - 1] if checksum else [])
    if needed and len(data) <= max(needed):
        return "reply too short"
    if not all(_holds(data, r) for r in match):
        return "reply header"
    if not all(s.lo <= b <= s.hi for s in spans for b in data[s.at:s.at + s.count]):
        return "reply field range"
    if not _checksum_ok(data, checksum):
        return "reply checksum"
    return None


def _as_bytes(frame) -> Optional[bytes]:
    if not isinstance(frame, (bytes, bytearray, memoryview, list, tuple)):
        return None
    try:
        return bytes(frame)
    except (TypeError, ValueError):
        return None


def parse(reply: Reply, frame) -> Outcome:
    data = _as_bytes(frame)
    if data is None:
        return Outcome("rejected", note="invalid reply")
    note = _envelope(data, reply.match, reply.spans, reply.checksum, reply.length)
    if note:
        return Outcome("rejected", note=note)
    if any(len(data) > r.at and _holds(data, r) for r in reply.asleep):
        return Outcome("asleep", note="device reports asleep/offline")
    for variant in reply.variants:
        positions = [r.at for r in variant.when] + [variant.percent_at] + [r.at for r in variant.asleep]
        if variant.charging is not None:
            positions.append(variant.charging.at)
        if len(data) <= max(positions):
            continue
        if not all(_holds(data, r) for r in variant.when):
            continue
        if any(_holds(data, r) for r in variant.asleep):
            return Outcome("asleep", note="device reports asleep/offline")
        if not all(len(data) > r.at and _holds(data, r) for r in variant.require):
            return Outcome("rejected", note="reply state")
        level = data[variant.percent_at] & variant.percent_mask
        if not variant.percent_min <= level <= variant.percent_max:
            return Outcome("rejected", note="percent out of range")
        if variant.charging_always:
            return Outcome("reading", level=level, charging=True, charging_known=True)
        if variant.charging is None:
            return Outcome("reading", level=level)
        return Outcome("reading", level=level, charging=_holds(data, variant.charging), charging_known=True)
    return Outcome("rejected", note="no reply layout applies")


def parse_gate(gate: Gate, frame) -> Optional[bool]:
    """True online, False offline (asleep), None not the gate's answer."""
    data = _as_bytes(frame)
    if data is None:
        return None
    if _envelope(data, gate.match, (), gate.checksum, gate.length) is not None:
        return None
    if len(data) > gate.online.at and _holds(data, gate.online):
        return True
    if gate.offline is not None and len(data) > gate.offline.at and _holds(data, gate.offline):
        return False
    return None


def _padded(request: bytes, length: int) -> bytes:
    return request + bytes(max(0, length - len(request)))


def query_validators(family, reads, output_length, read_dpi):
    """Freeze the selected family's authorized reads separately from transport I/O."""
    from . import dpi
    outputs, features, sequences = set(), set(), []
    exchanges = list(reads)
    if any(read not in family.reads for read in exchanges):
        raise ValueError("foreign family read")
    if read_dpi and family.dpi is not None:
        exchanges.extend(family.dpi.exchanges)
    if read_dpi:
        adapter = dpi.adapter_for(family)
        if adapter is not None and hasattr(adapter, "query_frames"):
            outputs.update(adapter.query_frames())
    from . import controls as ctrl_framework
    ctrl_adapter = ctrl_framework.adapter_for(family)
    if ctrl_adapter is not None and hasattr(ctrl_adapter, "query_frames"):
        outputs.update(ctrl_adapter.query_frames())
    if ctrl_adapter is not None and hasattr(ctrl_adapter, "query_feature_frames"):
        features.update(ctrl_adapter.query_feature_frames())
    for read in exchanges:
        if read.transport not in ("output", "feature"):
            continue
        output = read.transport == "output"
        size = (family.output_report if output else family.feature_report).length
        allowed = outputs if output else features
        for prelude in getattr(read, "prelude", ()):
            allowed.add(_padded(prelude, size))
        gate = getattr(read, "gate", None)
        requests = [read.request] + ([gate.request] if gate else [])
        if output and output_length is not None and read in family.reads:
            size = output_length
        for request in requests:
            if not request or len(request) > size:
                raise ValueError("invalid query size")
            frame = _padded(request, size)
            seq = getattr(read, "sequence_at", None)
            if not output and seq is not None:
                sequences.append((seq, frame))
            else:
                allowed.add(frame)

    def check_output(frame):
        return None if frame in outputs else "unlisted family Output query"

    def check_feature(frame):
        if frame in features:
            return None
        for seq, template in sequences:
            if (len(frame) == len(template) and 0 < seq < len(frame) and frame[seq]
                    and frame[:seq] == template[:seq] and frame[seq+1:] == template[seq+1:]):
                return None
        return "unlisted family Feature query"

    return check_output, check_feature


def _echo(request: bytes, report_id: int) -> bytes:
    """The request as it would come back on the input side (no ID byte for report 0)."""
    return request[1:] if report_id == 0 else request


def _finite_clock(clock) -> Optional[float]:
    now = clock()
    if type(now) not in (int, float) or not math.isfinite(now):
        return None
    return float(now)


def _read_inputs(dev, family: Family, read: Read, clock, request: bytes, accept):
    if family.input_report is None:
        return None
    length = family.input_report.length - (family.input_report.report_id == 0)
    echo = _echo(request, family.input_report.report_id) if request else b""
    timeout_s = max(0.0, read.timeout_ms / 1000.0)
    start = _finite_clock(clock)
    if start is None:
        return None
    deadline = start + timeout_s
    last = None
    for _ in range(read.max_reads):
        now = _finite_clock(clock)
        if now is None:
            break
        deadline = min(deadline, now + timeout_s)
        remaining = deadline - now
        if remaining <= 0:
            break
        raw = dev.read(length, max(1, min(read.timeout_ms, math.ceil(remaining * 1000))))
        if not raw:
            break
        frame = _as_bytes(raw)
        if frame is None:
            continue
        if echo and frame[:len(echo)] == echo[:len(frame)]:
            # A T10 with all status fields zero can echo the query byte for byte.
            # Reserve the old-firmware fallback for a receiver that stayed silent.
            if family.id == "xiberia" and read.name == "t10_status":
                last = Outcome("rejected", note="status request echoed")
            continue  # the request read back is never an answer
        result, final = accept(frame)
        if final:
            return result
        last = result
    return last


_feature_seq_lock = threading.Lock()
_feature_seq = 0


def _next_feature_seq() -> int:
    global _feature_seq
    with _feature_seq_lock:
        _feature_seq = (_feature_seq % 255) + 1
        return _feature_seq


def _write_ok(written, expected: int) -> bool:
    return type(written) is int and written > 0 and written >= expected


def _exchange(
    dev,
    family: Family,
    read: Read,
    request: bytes,
    accept,
    clock,
    output_length: Optional[int] = None,
    sleep=None,
):
    """Send one request on the read's transport; returns (result, sent_ok)."""
    if read.transport == "output":
        if not request or family.output_report is None:
            return None, False
        target_len = (
            output_length
            if type(output_length) is int and family.output_report.length < output_length <= MAX_REPORT
            else family.output_report.length
        )
        padded = _padded(request, target_len)
        if not _write_ok(dev.write(list(padded)), len(padded)):
            return None, False
        return _read_inputs(dev, family, read, clock, padded, accept), True
    if not request or read.transport not in ("feature", "featureGet") or family.feature_report is None:
        return None, False
    length = family.feature_report.length
    padded = bytearray(_padded(request, length))
    seq_at = getattr(read, "sequence_at", None)
    if read.transport == "feature" and seq_at is not None and 1 <= seq_at < len(padded):
        padded[seq_at] = _next_feature_seq()
    sent_bytes = bytes(padded)
    if read.transport == "feature" and not _write_ok(dev.send_feature_report(list(padded)), len(padded)):
        return None, False
    wait_ms = getattr(read, "wait_ms", 0) if read.transport == "feature" else 0
    if wait_ms > 0:
        attempts = min(max(1, read.max_reads), 4)
        sleeper = time.sleep if sleep is None else sleep
        last = None
        for _ in range(attempts):
            sleeper(wait_ms / 1000.0)
            raw = dev.get_feature_report(request[0], length)
            if not raw:
                continue
            raw_bytes = _as_bytes(raw)
            if raw_bytes is None:
                continue
            if raw_bytes == sent_bytes:
                continue
            result, final = accept(raw_bytes)
            if final:
                return result, True
            last = result
        return last, True
    raw = dev.get_feature_report(request[0], length)
    if not raw:
        return None, True
    raw_bytes = _as_bytes(raw)
    if raw_bytes is None:
        return None, True
    result, _ = accept(raw_bytes)
    return result, True


def _drain(dev, family: Family, budget: int = 8) -> None:
    """Drop stale input frames left behind by a warm-up write."""
    if family.input_report is None:
        return
    length = family.input_report.length - (family.input_report.report_id == 0)
    for _ in range(budget):
        if not dev.read(length, 30):
            return


def _send_prelude(dev, family: Family, read: Read) -> bool:
    """Write the warm-up frames; False when this transport cannot carry them."""
    if read.transport == "output":
        if family.output_report is None:
            return False
        for item in read.prelude:
            padded = _padded(item, family.output_report.length)
            if not _write_ok(dev.write(list(padded)), len(padded)):
                return False
        return True
    if read.transport == "feature":
        if family.feature_report is None:
            return False
        for item in read.prelude:
            padded = _padded(item, family.feature_report.length)
            if not _write_ok(dev.send_feature_report(list(padded)), len(padded)):
                return False
        return True
    return False


def _wake_and_retry(dev, family: Family, read: Read, outcome: Outcome, ask, sleep=None):
    """Send documented warm-up frames once only when a read explicitly replies asleep."""
    if outcome.kind != "asleep" or not read.prelude or read.gate is not None:
        return outcome
    if not _send_prelude(dev, family, read):
        return outcome
    if read.prelude_delay_ms:
        (time.sleep if sleep is None else sleep)(read.prelude_delay_ms / 1000.0)
    if read.transport == "output":
        _drain(dev, family)
    again, sent = ask()
    if not sent:
        return outcome
    if again is not None and again.kind in ("reading", "anomaly"):
        return again
    return outcome


def _control_retry(dev, family: Family, read: Read, first: Outcome, take, clock, output_length):
    """The same validated request once more as a control transfer, only after a silent plain write.

    Receivers such as 1EA7:0064 ignore interrupt-OUT writes (mouse-battery-tray c94144b
    README.md:54); battery-hub 679d47d hs6209.js tries this only when the plain write got nothing.
    """
    sender = getattr(dev, "set_output_report", None)
    if not callable(sender) or family.output_report is None:
        return first
    target_len = (
        output_length
        if type(output_length) is int and family.output_report.length < output_length <= MAX_REPORT
        else family.output_report.length
    )
    padded = _padded(read.request, target_len)
    if sender(list(padded)) != len(padded):
        return Outcome("silent", note="no reply; control transfer not accepted")
    again = _read_inputs(dev, family, read, clock, padded, take)
    if again is not None:
        return replace(again, note=(again.note + "; " if again.note else "") + "via control transfer")
    return Outcome("silent", note="no reply to write or control transfer")


def port_refusal(family: Family, identity=None, port: Optional[dict] = None) -> Optional[str]:
    """Why this collection may not be used, or None. A family that pins port lengths needs
    ``port`` (the enumerated HID info) as evidence; without it nothing is sent."""
    product_id = port.get("product_id") if isinstance(port, dict) else identity[1] if identity else None
    if product_id is not None and product_id in family.exclude_product_ids:
        return "excluded product id (bootloader)"
    if (family.pins_ports or port is not None) and not family.port_matches(port):
        return "port report length not proven"
    return None


def run(
    dev,
    family: Family,
    read: Read,
    clock=time.monotonic,
    sleep=None,
    allow_prelude: bool = True,
    output_length: Optional[int] = None,
    identity: Optional[Tuple[int, int]] = None,
    port: Optional[dict] = None,
) -> Outcome:
    refusal = port_refusal(family, identity, port)
    if refusal:
        return Outcome("rejected", note=refusal + "; nothing sent")
    try:
        def take(frame):
            outcome = parse(read.reply, frame)
            return outcome, outcome.kind in ("reading", "asleep")

        def ask():
            return _exchange(dev, family, read, read.request, take, clock, output_length=output_length, sleep=sleep)

        if read.transport == "listen":
            return _read_inputs(dev, family, read, clock, b"", take) or Outcome("silent", note="no report within deadline")
        if read.gate is not None:
            def gate_answer(frame):
                answer = parse_gate(read.gate, frame)
                return answer, answer is not None
            answer, sent = _exchange(
                dev, family, read, read.gate.request, gate_answer, clock, output_length=output_length, sleep=sleep
            )
            if not sent:
                return Outcome("anomaly", note="short gate write")
            if answer is False:
                return Outcome("asleep", note="gate: device offline")
            if answer is not True:
                return Outcome("silent", note="gate unanswered; read not sent")
        outcome, sent = ask()
        if not sent:
            return Outcome("anomaly", note="short write")
        first = outcome or Outcome("silent", note="no reply within deadline")
        if first.kind == "silent" and identity is not None and identity in getattr(read, "control_fallback", ()):
            return _control_retry(dev, family, read, first, take, clock, output_length)
        if not allow_prelude:
            return first
        return _wake_and_retry(dev, family, read, first, ask, sleep)
    except (OSError, ValueError):
        # Backend text can carry device paths; keep only the category.
        return Outcome("anomaly", note="I/O error")


def _value(frames, field: DpiValue, offset=0):
    data = frames[field.exchange]
    at = field.at + offset
    if len(data) < at + field.width:
        raise ValueError("dpi field outside reply")
    raw = int.from_bytes(data[at:at + field.width], "big" if field.big_endian else "little")
    return (raw & field.mask) * field.scale


def run_dpi(dev, family: Family, clock=time.monotonic, sleep=None, port: Optional[dict] = None):
    """Read-only DPI evidence: (dict(current=, stages=, stageSource=), note).

    Each exchange is sent once in order on the open handle; any rejected,
    silent or short exchange stops the sequence and yields no DPI at all.
    """
    if family is None or family.dpi is None or not family.dpi.exchanges:
        return None, "dpi unsupported"
    refusal = port_refusal(family, port=port)
    if refusal:
        return None, "dpi: " + refusal
    spec: DpiSpec = family.dpi
    frames = {}
    try:
        for exchange in spec.exchanges:
            def take(frame, exchange=exchange):
                ok = _envelope(frame, exchange.match, exchange.spans, exchange.checksum, exchange.length) is None
                return (frame if ok else None), ok
            frame, sent = _exchange(dev, family, exchange, exchange.request, take, clock, sleep=sleep)
            if not sent:
                return None, f"dpi {exchange.name}: short write"
            if frame is None:
                return None, f"dpi {exchange.name}: no valid reply"
            frames[exchange.name] = bytes(frame)
        count = _value(frames, spec.stage_count) if spec.stage_count else spec.fixed_count
        if not 1 <= count <= 8:
            return None, "dpi stage count out of range"
        stages = [_value(frames, spec.stage_first, i * spec.stride) for i in range(count)]
        if not all(50 <= v <= 65535 for v in stages):
            return None, "dpi stage out of range"
        if spec.current_stage is not None:
            index = _value(frames, spec.current_stage) - spec.stage_base
            if not 0 <= index < count:
                return None, "dpi current stage out of range"
            current = stages[index]
        else:
            current = _value(frames, spec.current)
            if not 50 <= current <= 65535:
                return None, "dpi current out of range"
        return {"current": current, "stages": stages, "stageSource": spec.stage_source}, ""
    except (OSError, ValueError):
        return None, "dpi I/O error"

"""Reviewed control adapter for Dareu 2.4G JM mice (R-06-B: polling rate only).

Protocol facts sourced from official DAREU All in one WEB driver (dr.dareu.com,
jmdevice.js + 1155/1165/1168/1181/1182.json; proprietary protocol facts only,
no third-party code redistributed):
  * Report 0x08 (17 bytes, CompX checksum sum(frame) & 0xFF == 0x55)
  * Read polling rate:  CMD_READ_BUFFER  (0x08) addr 0x0000 len 2 -> [code, (0x55-code)&0xFF]
  * Write polling rate: CMD_WRITE_BUFFER (0x07) addr 0x0000 len 2 -> [code, (0x55-code)&0xFF]
  * Code map: {8: 125 Hz, 4: 250 Hz, 2: 500 Hz, 1: 1000 Hz}
"""
from __future__ import annotations

REVISION = 1
SUPPORTED_OPS = frozenset({"set_polling_rate"})
PACK_VOLATILE_OPS = frozenset({"set_polling_rate"})
MAX_WRITES = 1
MAX_QUERY_WRITES = 2

REPORT_ID = 0x08
PACKET_LEN = 17
CMD_WRITE_BUFFER = 0x07
CMD_READ_BUFFER = 0x08
CHECKSUM_TARGET = 0x55
ADDR_POLLING_RATE = 0x0000

POLLING_CODE_TO_HZ = {
    8: 125,
    4: 250,
    2: 500,
    1: 1000,
}
POLLING_HZ_TO_CODE = {hz: code for code, hz in POLLING_CODE_TO_HZ.items()}
ALLOWED_POLLING_HZ = (125, 250, 500, 1000)

READ_ATTEMPTS = 8
READ_TIMEOUT_MS = 250


def _checksum(prefix) -> int:
    return (CHECKSUM_TARGET - (sum(prefix) & 0xFF)) & 0xFF


def _frame(command: int, address: int, count: int, data=()) -> bytes:
    head = [
        REPORT_ID,
        command & 0xFF,
        0x00,
        (address >> 8) & 0xFF,
        address & 0xFF,
        count & 0xFF,
        *(int(b) & 0xFF for b in data),
    ]
    if len(head) > PACKET_LEN - 1:
        raise ValueError("dareu_control_frame_overflow")
    body = head + [0x00] * (PACKET_LEN - 1 - len(head))
    return bytes(body + [_checksum(body)])


def _write_ok(written) -> bool:
    return written is None or (type(written) is int and written > 0 and written >= PACKET_LEN)


def _as_packet(raw):
    if not isinstance(raw, (bytes, bytearray, list, tuple)) or len(raw) != PACKET_LEN:
        return None
    if not isinstance(raw, (bytes, bytearray)):
        if any(type(b) is not int or not 0 <= b <= 255 for b in raw):
            return None
    return list(raw)


def validate_value(op: str, value) -> bool:
    if op == "set_polling_rate":
        return type(value) is int and value in POLLING_HZ_TO_CODE
    return False


def query_frames():
    """Exact read-only polling-rate frame allowed on background poll or pre/post snapshot."""
    yield _frame(CMD_READ_BUFFER, ADDR_POLLING_RATE, 2)


def control_frames(op: str):
    """Exact write frames allowed for ``op`` (strictly 125/250/500/1000 Hz at addr 0x0000)."""
    if op != "set_polling_rate":
        return
    for code in POLLING_CODE_TO_HZ:
        yield _frame(CMD_WRITE_BUFFER, ADDR_POLLING_RATE, 2, (code, (CHECKSUM_TARGET - code) & 0xFF))


def read_controls(dev, info) -> dict:
    req = _frame(CMD_READ_BUFFER, ADDR_POLLING_RATE, 2)
    written = dev.write(req)
    if not _write_ok(written):
        raise ValueError("dareu_control_short_write")
    for _ in range(READ_ATTEMPTS):
        raw = dev.read(PACKET_LEN, READ_TIMEOUT_MS)
        if not raw:
            break
        r = _as_packet(raw)
        if (r is not None
                and r[0] == REPORT_ID
                and r[1] == CMD_READ_BUFFER
                and (sum(r) & 0xFF) == CHECKSUM_TARGET
                and ((r[3] << 8) | r[4]) == ADDR_POLLING_RATE
                and r[5] == 2):
            code, pair_chk = r[6], r[7]
            if ((code + pair_chk) & 0xFF) != CHECKSUM_TARGET:
                raise ValueError("dareu_polling_rate_checksum")
            hz = POLLING_CODE_TO_HZ.get(code)
            if hz is None:
                raise ValueError("dareu_polling_rate_unknown_code")
            return {
                "pollingRatesHz": list(ALLOWED_POLLING_HZ),
                "currentPollingHz": hz,
                "canSetPollingRate": True,
            }
    raise ValueError("dareu_control_read_timeout")


def apply_control(dev, info, op: str, value) -> None:
    if not validate_value(op, value):
        raise ValueError("dareu_control_invalid_value")
    code = POLLING_HZ_TO_CODE[value]
    req = _frame(CMD_WRITE_BUFFER, ADDR_POLLING_RATE, 2, (code, (CHECKSUM_TARGET - code) & 0xFF))
    written = dev.write(req)
    if not _write_ok(written):
        raise ValueError("dareu_control_short_write")
    for _ in range(READ_ATTEMPTS):
        raw = dev.read(PACKET_LEN, READ_TIMEOUT_MS)
        if not raw:
            break
        r = _as_packet(raw)
        if (r is not None
                and r[0] == REPORT_ID
                and r[1] == CMD_WRITE_BUFFER
                and (sum(r) & 0xFF) == CHECKSUM_TARGET
                and ((r[3] << 8) | r[4]) == ADDR_POLLING_RATE):
            return
    raise ValueError("dareu_control_write_unconfirmed")

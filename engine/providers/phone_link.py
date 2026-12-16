"""Pure read-only Microsoft Phone Link Start Menu Adaptive Card battery reader.

Reads `%LOCALAPPDATA%\\Packages\\Microsoft.YourPhone_8wekyb3d8bbwe\\LocalState\\StartMenu\\StartMenuCompanion.json`
without any HID, Bluetooth, or network writes.

Supported locales (Clean-Room cross-checked against BatteryHub v2.6, GPL-3.0):
- zh-CN: "<name> - 已连接到你的电脑", tooltip "电池电量剩余 <N>%" (+ "，正在充电" / "，未在充电" / "，未充电")
- en-US: "<name> - Connected to your PC", tooltip "Battery <N>% remaining" (+ ", charging")
- ja-JP: "<name> - PC に接続しました", tooltip "バッテリー 残量 <N>%"

If the card file mtime is older than 30 minutes (1800s), the stale percentage is
explicitly withheld (`level=None`, `level_unavailable=True`) rather than fabricating
or freezing an outdated phone battery reading.
"""
from __future__ import annotations

from dataclasses import dataclass
from datetime import datetime, timezone
import json
import math
import os
from pathlib import Path
import stat
import sys
import time
from typing import Callable, List, Optional, Tuple

from .base import DeviceStatus, Provider, log

MAX_CARD_BYTES = 2 * 1024 * 1024  # 2 MiB safety cap
MAX_TOOLTIP_LEN = 160
MAX_JSON_DEPTH = 16
MAX_JSON_NODES = 512
EXPIRY_SECONDS = 1800.0  # 30 minutes
MAX_FUTURE_SKEW_SECONDS = 60.0

CONNECTED_SUFFIXES: Tuple[str, ...] = (
    " - 已连接到你的电脑",
    " - Connected to your PC",
    " - PC に接続しました",
)

_CARD_REL_PARTS = (
    "Packages",
    "Microsoft.YourPhone_8wekyb3d8bbwe",
    "LocalState",
    "StartMenu",
    "StartMenuCompanion.json",
)


@dataclass(frozen=True)
class PhoneLinkReading:
    name: str
    percent: Optional[int]
    charging: bool
    charging_known: bool
    expired: bool
    age_seconds: float
    mtime_utc: str


def default_card_path() -> Optional[Path]:
    """Return the local Windows Phone Link StartMenuCompanion.json path if available."""
    if sys.platform != "win32":
        return None
    local_app_data = os.environ.get("LOCALAPPDATA")
    if not local_app_data:
        return None
    return Path(local_app_data).joinpath(*_CARD_REL_PARTS)


def _utc_iso(ts: float) -> Optional[str]:
    if not isinstance(ts, (int, float)) or isinstance(ts, bool) or not math.isfinite(ts):
        return None
    try:
        return datetime.fromtimestamp(ts, tz=timezone.utc).isoformat().replace("+00:00", "Z")
    except (OSError, OverflowError, ValueError):
        return None


def parse_tooltip_status(tooltip: str) -> Optional[Tuple[int, bool, bool]]:
    """Parse `(percent, charging, charging_known)` from a localized battery tooltip."""
    if not isinstance(tooltip, str) or not tooltip or len(tooltip) > MAX_TOOLTIP_LEN:
        return None
    text = tooltip.strip()
    if text.startswith("电池电量剩余 "):
        rest = text[len("电池电量剩余 "):]
        states: Tuple[Tuple[str, bool, bool], ...] = (
            ("，正在充电", True, True),
            ("", False, True),
            ("，未在充电", False, True),
            ("，未充电", False, True),
        )
    elif text.startswith("Battery "):
        rest = text[len("Battery "):]
        states = (
            (" remaining, charging", True, True),
            (" remaining", False, True),
        )
    elif text.startswith("バッテリー 残量 "):
        rest = text[len("バッテリー 残量 "):]
        # Charging indicator is not established for Japanese cards.
        states = (("", False, False),)
    else:
        return None

    if "%" not in rest:
        return None
    number_str, state_raw = rest.split("%", 1)
    # Require strictly ASCII digits (reject full-width/Unicode numerals like '９５').
    if not number_str or not number_str.isascii() or not number_str.isdigit() or len(number_str) > 3:
        return None
    percent = int(number_str)
    if not 0 <= percent <= 100:
        return None
    state = state_raw.rstrip("。.")
    for expected, charging, charging_known in states:
        if state == expected:
            return percent, charging, charging_known
    return None


def _find_battery_tooltip(root: object) -> Optional[Tuple[int, bool, bool]]:
    """Bounded iterative traversal over Adaptive Card `body` / `columns` / `items`."""
    stack: List[Tuple[object, int]] = [(root, 0)]
    visited = 0
    while stack and visited < MAX_JSON_NODES:
        node, depth = stack.pop()
        visited += 1
        if not isinstance(node, dict):
            continue
        tooltip = node.get("tooltip")
        if isinstance(tooltip, str):
            parsed = parse_tooltip_status(tooltip)
            if parsed is not None:
                return parsed
        if depth >= MAX_JSON_DEPTH:
            continue
        # Push in reverse order so body -> columns -> items preserves document order.
        for field in ("items", "columns", "body"):
            children = node.get(field)
            if isinstance(children, list):
                for child in reversed(children):
                    if isinstance(child, dict):
                        stack.append((child, depth + 1))
    return None


def parse_companion_card(raw_text: str) -> Optional[Tuple[str, int, bool, bool]]:
    """Parse `(phone_name, percent, charging, charging_known)` from StartMenuCompanion.json."""
    if not isinstance(raw_text, str) or not raw_text:
        return None
    cleaned = raw_text.lstrip("\ufeff")
    try:
        card = json.loads(cleaned)
    except (ValueError, RecursionError):
        return None
    if not isinstance(card, dict):
        return None
    spoken = card.get("speak")
    if not isinstance(spoken, str) or not spoken:
        return None

    phone_name: Optional[str] = None
    for suffix in CONNECTED_SUFFIXES:
        if spoken.endswith(suffix):
            candidate = spoken[: -len(suffix)].strip()
            if candidate:
                phone_name = candidate
            break
    if not phone_name:
        return None

    status = _find_battery_tooltip(card)
    if status is None:
        return None
    percent, charging, charging_known = status
    return phone_name, percent, charging, charging_known


def read_phone_link_card(
    card_path: Optional[Path],
    *,
    now: Optional[float] = None,
) -> Optional[PhoneLinkReading]:
    """Read and validate the local Phone Link Adaptive Card JSON (bounded, read-only)."""
    if not isinstance(card_path, (Path, str)):
        return None
    target = Path(card_path)
    try:
        with target.open("rb") as fh:
            st = os.fstat(fh.fileno())
            if not stat.S_ISREG(st.st_mode) or st.st_size <= 0 or st.st_size > MAX_CARD_BYTES:
                return None
            raw_bytes = fh.read(MAX_CARD_BYTES + 1)
    except OSError:
        return None
    if not raw_bytes or len(raw_bytes) > MAX_CARD_BYTES:
        return None
    try:
        raw_text = raw_bytes.decode("utf-8")
    except UnicodeDecodeError:
        return None

    parsed = parse_companion_card(raw_text)
    if parsed is None:
        return None
    name, percent, charging, charging_known = parsed

    now_ts = time.time() if now is None else now
    mtime = float(st.st_mtime)
    if (not isinstance(now_ts, (int, float)) or isinstance(now_ts, bool)
            or not math.isfinite(now_ts) or not math.isfinite(mtime)):
        return None
    mtime_utc = _utc_iso(mtime)
    if mtime_utc is None:
        return None
    raw_age = float(now_ts) - mtime
    if not math.isfinite(raw_age):
        return None
    if raw_age >= EXPIRY_SECONDS or raw_age < -MAX_FUTURE_SKEW_SECONDS:
        return PhoneLinkReading(
            name=name,
            percent=None,
            charging=False,
            charging_known=False,
            expired=True,
            age_seconds=raw_age,
            mtime_utc=mtime_utc,
        )
    return PhoneLinkReading(
        name=name,
        percent=percent,
        charging=charging,
        charging_known=charging_known,
        expired=False,
        age_seconds=max(0.0, raw_age),
        mtime_utc=mtime_utc,
    )


class PhoneLinkProvider(Provider):
    """Pure read-only Microsoft Phone Link phone battery provider."""

    name = "phone_link"

    def __init__(
        self,
        *,
        card_path_resolver: Optional[Callable[[], Optional[Path]]] = None,
        wall_clock: Callable[[], float] = time.time,
    ):
        self._card_path_resolver = card_path_resolver or default_card_path
        self._wall_clock = wall_clock
        self._diag: List[str] = []

    def diagnostics(self) -> List[str]:
        return list(self._diag)

    def poll(self) -> List[DeviceStatus]:
        self._diag = []
        path = self._card_path_resolver()
        if path is None:
            self._diag = ["Phone Link card path unavailable"]
            return []
        reading = read_phone_link_card(path, now=self._wall_clock())
        if reading is None:
            self._diag = ["no connected Phone Link card"]
            return []

        key = f"phone_link:{reading.name}"
        if reading.expired:
            self._diag = ["Phone Link card expired (>=30m); awaiting refresh"]
            return [DeviceStatus(
                key=key,
                name=reading.name,
                level=None,
                charging=False,
                online=True,
                source=self.name,
                kind="phone",
                via="phone_link",
                source_quality="device_reply",
                measured_at_utc=None,
                connection_known=False,
                charging_known=False,
                level_unavailable=True,
            )]

        log.debug("phone_link: %s -> %d%% (charging=%s)", reading.name, reading.percent, reading.charging)
        return [DeviceStatus(
            key=key,
            name=reading.name,
            level=reading.percent,
            charging=reading.charging,
            online=True,
            source=self.name,
            kind="phone",
            via="phone_link",
            source_quality="device_reply",
            measured_at_utc=reading.mtime_utc,
            connection_known=True,
            charging_known=reading.charging_known,
        )]

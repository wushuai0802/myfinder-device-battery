"""双飞燕 / 血手幽灵 R72 Pro Duo（机械狗）电量读取。

协议由 USBPcap 抓包 + 实机验证得出（2026-12-05）：

  写：接口 usage 0xFF02:0001 的 feature report id 0（共 9 字节）
      80 FF 00 00 00 00 00 80     (末字节 = 0xFF - sum(前 7 字节))
  读：接口 usage 0xFF01:0001 的中断 IN（8 字节帧）
      06 56 <pct> ...              pct 在第三字节，0x50 = 80%

hidapi 的 send_feature_report 会把首字节当 report id，因此必须显式补 0x00，
否则 0x80 被当成报告 ID，设备收到的是垃圾，只会回上一条的残留帧。

注意：0xFF01 这个集合才是电量应答的落点，0xFF02 只回命令自身的回显
（80 01 07 00 0C 01 之类），抓 0xFF02 是看不到电量的。

备用通道：8B 命令回 8B <pct>，但鼠标未以 2.4G 连上基站时只回 0/1，
此时按「无线未连接」处理，不报百分比。

接收器有两种 PID：0x3064（Duo 充电基站，固件 DC91）和 0x3031（微型接收器），
协议一致，都要认。
"""
from __future__ import annotations

import time

import hid

from .base import DeviceStatus, Provider

VID = 0x1956
PIDS = (0x3064, 0x3031)
NAME = "血手幽灵 R72 Pro Duo（机械狗）"
KEY = "device:bloody-r72pro-duo"

WRITE_USAGE = (0xFF02, 0x0001)
READ_USAGE = (0xFF01, 0x0001)

CMD_CACHED = bytes([0x80, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x80])
CMD_DIRECT = bytes([0x8B, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x74])


def _usage(entry):
    return (entry.get("usage_page"), entry.get("usage"))


def _open(entry):
    dev = hid.device()
    dev.open_path(entry.get("path"))
    dev.set_nonblocking(1)
    return dev


def _drain(dev):
    while True:
        try:
            if not dev.read(65):
                return
        except Exception:
            return


class BloodyR72ProProvider(Provider):
    name = "bloody_r72pro"

    def __init__(self):
        self._diag = []

    def diagnostics(self):
        return list(self._diag[-6:])

    def _find(self):
        for pid in PIDS:
            entries = hid.enumerate(VID, pid)
            if not entries:
                continue
            writer = next((e for e in entries if _usage(e) == WRITE_USAGE), None)
            if writer:
                reader = next((e for e in entries if _usage(e) == READ_USAGE), None)
                return pid, writer, reader
        return None, None, None

    def _read_level(self, writer, reader):
        """先问基站缓存，再退回设备直读。返回 (level, source)。"""
        w = _open(writer)
        r = _open(reader) if reader else None
        try:
            if r is not None:
                _drain(r)
                w.send_feature_report(b"\x00" + CMD_CACHED)
                deadline = time.time() + 1.0
                while time.time() < deadline:
                    frame = r.read(65)
                    if not frame:
                        time.sleep(0.003)
                        continue
                    if frame[0] == 0x06 and frame[1] == 0x56:
                        return frame[2], "cache"

            _drain(w)
            w.send_feature_report(b"\x00" + CMD_DIRECT)
            deadline = time.time() + 0.8
            while time.time() < deadline:
                frame = w.read(65)
                if not frame:
                    time.sleep(0.004)
                    continue
                if frame[0] == 0x8B:
                    return frame[1], "direct"
            return None, None
        finally:
            try:
                w.close()
            except Exception:
                pass
            if r is not None:
                try:
                    r.close()
                except Exception:
                    pass

    def poll(self):
        pid, writer, reader = self._find()
        if not writer:
            self._diag.append("receiver not enumerated")
            return []

        try:
            level, source = self._read_level(writer, reader)
        except Exception as exc:
            self._diag.append("hid failed: " + type(exc).__name__)
            return []

        if level is None:
            self._diag.append("no battery reply")
            return []

        if source == "direct" and level <= 1:
            # 鼠标没以 2.4G 连上接收器：0/1 不是电量
            self._diag.append("direct reply %d: mouse not linked" % level)
            return [DeviceStatus(
                key=KEY, name=NAME, level=None, online=False, charging=False,
                approx="无线未连接",
                source=self.name, kind="mouse", connection_known=False,
                charging_known=False, level_unavailable=True,
                source_quality="device_reply", verification_level="C")]

        if not 0 <= level <= 100:
            self._diag.append("level out of range: %r" % (level,))
            return []

        self._diag.append("battery %d%% (%s, pid %04X)" % (level, source, pid))
        return [DeviceStatus(
            key=KEY, name=NAME, level=level, online=True, charging=False,
            source=self.name, kind="mouse", connection_known=True,
            charging_known=False, source_quality="device_reply",
            verification_level="C")]
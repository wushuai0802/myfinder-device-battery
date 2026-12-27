"""Offline sweep verification tests for MCHOSE V2 mice (3837:100B and 5253:1020)."""
from __future__ import annotations

from pathlib import Path
import sys
import types
import unittest
from unittest.mock import MagicMock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401, E402
import hid_guard  # noqa: E402
import server  # noqa: E402
import topology  # noqa: E402
from providers import mchose as M  # noqa: E402


def _v2_reply(
    length: int = 21,
    *,
    report_id: int = M.SHORT_REPORT,
    cmd_echo: int = M.CMD_STATUS ^ 0xFF,
    vid: int = 0x3837,
    model: int = 0x4021,
    firmware: int = 0x04022E05,
    flags: int = 0x09,
    level: int = 98,
    charge: int = 0,
    trailing: int = 0x00,
) -> bytes:
    """Build a MCHOSE V2 0x11/0x12 reply with inverted payload bytes."""
    payload = (
        vid.to_bytes(2, "little")
        + model.to_bytes(2, "little")
        + firmware.to_bytes(4, "little")
        + bytes([flags, level & 0xFF, charge & 0xFF])
    )
    inv = bytes(b ^ 0xFF for b in payload)
    frame = bytes([report_id, cmd_echo]) + inv
    return frame.ljust(length, bytes([trailing]))[:length]


def _receiver_inventory(
    vid: int,
    pid: int,
    product: str,
    *,
    feature_len: int | None = 65,
    include_ff01: bool = True,
    tag: str = "unit",
) -> list[dict]:
    """Build realistic multi-collection HID inventory matching #1682/#2699/#2079."""
    parent = rf"pnp:usb\vid_{vid:04x}&pid_{pid:04x}\{tag}"
    common = {
        "vendor_id": vid,
        "product_id": pid,
        "product_string": product,
        "manufacturer_string": "RealTek",
        "physical_id": parent,
    }
    rows = [
        dict(common, path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_00#{tag}".encode(),
             interface_number=0, usage_page=0x0001, usage=0x0002),
        dict(common, path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_01&col01#{tag}".encode(),
             interface_number=1, usage_page=0x0001, usage=0x0006),
        dict(common, path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_01&col02#{tag}".encode(),
             interface_number=1, usage_page=0x000C, usage=0x0001),
        dict(common, path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_02&col01#{tag}".encode(),
             interface_number=2, usage_page=0xFF0B, usage=0x0104),
    ]
    if include_ff01:
        ff01 = dict(
            common,
            path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_02&col02#{tag}".encode(),
            interface_number=2,
            usage_page=0xFF01,
            usage=0x0001,
        )
        if feature_len is not None:
            ff01["feature_report_length"] = feature_len
        rows.append(ff01)
    return rows


class _RecordingHidDevice:
    def __init__(self, reply_by_path: dict[bytes, bytes] | None = None, *, cython_21b_fail: bool = False):
        self.reply_by_path = reply_by_path or {}
        self.cython_21b_fail = cython_21b_fail
        self.current_path: bytes | None = None
        self.opens: list[bytes] = []
        self.sent: list[tuple[bytes, bytes]] = []
        self.gets: list[tuple[bytes, int, int]] = []
        self.closed = 0

    def open_path(self, path: bytes) -> None:
        self.current_path = path
        self.opens.append(path)

    def close(self) -> None:
        self.closed += 1

    def send_feature_report(self, data: bytes) -> int:
        frame = bytes(data)
        self.sent.append((self.current_path or b"", frame))
        if self.cython_21b_fail and len(frame) == 21:
            return -1
        return len(frame)

    def get_feature_report(self, report_id: int, length: int) -> list[int] | bytes:
        self.gets.append((self.current_path or b"", report_id, length))
        if self.cython_21b_fail and length == 21:
            return []
        reply = self.reply_by_path.get(self.current_path or b"")
        if reply is None:
            return [0x00] * length
        return reply[:length]


class MchoseSweepProtocolBytesTests(unittest.TestCase):
    def test_short_status_request_wire_bytes_and_invalid_lengths(self):
        # OpenMouse src/mchose/index.ts: report 0x11 + 20 inverted bytes (0x06 ^ 0xFF, 19 * 0xFF)
        # + 44 un-inverted 0x00 bytes for 65B Windows buffers.
        req_21 = M.make_short_status_request(21)
        self.assertEqual(len(req_21), 21)
        self.assertEqual(req_21, b"\x11\xf9" + b"\xff" * 19)

        req_65 = M.make_short_status_request(65)
        self.assertEqual(len(req_65), 65)
        self.assertEqual(req_65[:21], req_21)
        self.assertEqual(req_65[21:], b"\x00" * 44)

        for bad_len in (0, 20, 22, 64, 66):
            with self.subTest(bad_len=bad_len):
                with self.assertRaises(ValueError):
                    M.make_short_status_request(bad_len)

    def test_hid_guard_permits_readonly_0x11_0x06_and_blocks_reset_or_0x12(self):
        path = b"mchose-guard-test"
        inner = _RecordingHidDevice()
        with patch.object(M.hid, "device", return_value=inner):
            guarded = hid_guard.open_device("mchose", allowed_paths=(path,))
        guarded.open_path(path)
        self.assertEqual(guarded.send_feature_report(M.make_short_status_request(21)), 21)
        self.assertEqual(guarded.send_feature_report(M.make_short_status_request(65)), 65)
        self.assertEqual(len(inner.sent), 2)

        for forbidden in (
            b"\x11\xf4" + b"\xff" * 19,  # 0x11 0x0B factory reset
            b"\x12\xf9" + b"\xff" * 63,  # undocumented 0x12 0x06
            b"\x12\xa8" + b"\xff" * 63,  # 0x12 0x57 config write during poll
        ):
            with self.subTest(prefix=forbidden[:2].hex()):
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    guarded.send_feature_report(forbidden)
        self.assertEqual(len(inner.sent), 2)


class MchoseSweepCollectionAndIdentityTests(unittest.TestCase):
    def setUp(self):
        self.time_patch = patch.object(
            M, "time", types.SimpleNamespace(sleep=lambda *_: None, time=lambda: 1000.0)
        )
        self.time_patch.start()
        self.addCleanup(self.time_patch.stop)

    def _poll(self, infos, dev, *, running_procs=frozenset()):
        import vendor_coexist
        vendor_coexist.reset()
        self.addCleanup(vendor_coexist.reset)
        if running_procs:
            # #3416: these cases assert the per-device opt-out (stand aside for M HUB).
            vendor_coexist.set_overrides({vendor_coexist.public_id(d["physical_id"]): False
                                          for d in infos if d.get("physical_id")})
        with patch.object(
            M.hidlist,
            "enumerate",
            side_effect=lambda vid=0: [d for d in infos if d["vendor_id"] == vid],
        ), patch.object(M.hid, "device", return_value=dev):
            prov = M.MchoseProvider(running=lambda names: any(p in names for p in running_procs))
            return prov.poll(), prov

    def test_3837_100b_selects_only_ff01_0001_and_zero_io_on_mismatch_or_mhub(self):
        infos = _receiver_inventory(0x3837, 0x100B, "MCHOSE A7 V2 Ultra+", feature_len=65)
        ff01_path = infos[-1]["path"]
        reply = _v2_reply(65, vid=0x3837, model=0x4021, level=98, charge=0)
        dev = _RecordingHidDevice({ff01_path: reply})

        out, _ = self._poll(infos, dev)
        self.assertEqual(len(out), 1)
        self.assertEqual(dev.opens, [ff01_path])
        self.assertEqual(dev.sent, [(ff01_path, M.make_short_status_request(65))])

        # Missing FF01:0001 (only FF0B:0104 + standard mouse/keyboard): zero opens & writes.
        no_ff01 = _receiver_inventory(
            0x3837, 0x100B, "MCHOSE A7 V2 Ultra+", include_ff01=False
        )
        dev_no_ff01 = _RecordingHidDevice()
        out_no_ff01, _ = self._poll(no_ff01, dev_no_ff01)
        self.assertEqual(out_no_ff01, [])
        self.assertEqual((dev_no_ff01.opens, dev_no_ff01.sent), ([], []))

        # M HUB stand-aside: zero opens & writes.
        for proc in M.MCHOSE_STAND_ASIDE_PROCESSES:
            with self.subTest(proc=proc):
                dev_mhub = _RecordingHidDevice({ff01_path: reply})
                out_mhub, prov = self._poll(infos, dev_mhub, running_procs={proc})
                self.assertEqual(out_mhub, [])
                self.assertEqual((dev_mhub.opens, dev_mhub.sent), ([], []))
                self.assertIn("M HUB running; stepping aside", prov.reader_diagnostics())

        # Unlisted 0x3837 PIDs (e.g. 0x1012 MagDock) never open or write.
        for unlisted_pid in (0x1012, 0x9999):
            with self.subTest(unlisted_pid=f"{unlisted_pid:04x}"):
                unlisted = _receiver_inventory(0x3837, unlisted_pid, "MCHOSE MagDock", feature_len=65)
                dev_unlisted = _RecordingHidDevice()
                out_unlisted, _ = self._poll(unlisted, dev_unlisted)
                self.assertEqual(out_unlisted, [])
                self.assertEqual((dev_unlisted.opens, dev_unlisted.sent), ([], []))

    def test_5253_1020_selects_only_ff01_0001_and_zero_io_on_mismatch_or_mhub(self):
        infos = _receiver_inventory(0x5253, 0x1020, "MCHOSE A7 Ultra", feature_len=65)
        ff01_path = infos[-1]["path"]
        reply = _v2_reply(65, vid=0x5253, model=0x0000, level=85, charge=0)
        dev = _RecordingHidDevice({ff01_path: reply})

        out, _ = self._poll(infos, dev)
        self.assertEqual(len(out), 1)
        self.assertEqual(dev.opens, [ff01_path])
        self.assertEqual(dev.sent, [(ff01_path, M.make_short_status_request(65))])

        # Missing FF01:0001: zero opens & writes.
        no_ff01 = _receiver_inventory(0x5253, 0x1020, "MCHOSE A7 Ultra", include_ff01=False)
        dev_no_ff01 = _RecordingHidDevice()
        out_no_ff01, _ = self._poll(no_ff01, dev_no_ff01)
        self.assertEqual(out_no_ff01, [])
        self.assertEqual((dev_no_ff01.opens, dev_no_ff01.sent), ([], []))

        # M HUB stand-aside: zero opens & writes.
        dev_mhub = _RecordingHidDevice({ff01_path: reply})
        out_mhub, prov = self._poll(infos, dev_mhub, running_procs={"m hub.exe"})
        self.assertEqual(out_mhub, [])
        self.assertEqual((dev_mhub.opens, dev_mhub.sent), ([], []))
        self.assertIn("M HUB running; stepping aside", prov.reader_diagnostics())

    def test_topology_feature_length_and_server_candidate_count(self):
        def run_discover(vid: int, pid: int, page: int, usage: int, feat_len: int) -> dict:
            kernel, hid = MagicMock(), MagicMock()
            kernel.CreateFileW.return_value = 1

            def get_attrs(_handle, pointer):
                pointer._obj.vendor, pointer._obj.product = vid, pid
                return 1

            def get_caps(_data, pointer):
                caps = pointer._obj
                caps.page, caps.usage, caps.feature = page, usage, feat_len
                return 0x00110000

            def get_name(_handle, buffer, _size):
                buffer.value = "MCHOSE Receiver"
                return 1

            hid.HidD_GetAttributes.side_effect = get_attrs
            hid.HidD_GetPreparsedData.return_value = 1
            hid.HidP_GetCaps.side_effect = get_caps
            hid.HidD_GetProductString.side_effect = get_name
            dlls = {"kernel32": kernel, "hid": hid}
            path = rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_02#unit"
            parent = rf"pnp:usb\vid_{vid:04x}&pid_{pid:04x}\unit"
            with patch.object(topology, "os", types.SimpleNamespace(name="nt")), \
                 patch.object(topology.c, "WinDLL", side_effect=lambda k, **_: dlls[k], create=True), \
                 patch.object(topology, "usb_parent", return_value=parent), \
                 patch.object(topology, "_descriptor_cache", {}), \
                 patch.object(topology, "_descriptor_paths", None):
                info, = topology.discover([path])
            return info

        self.assertEqual(run_discover(0x3837, 0x100B, 0xFF01, 1, 65).get("feature_report_length"), 65)
        self.assertEqual(run_discover(0x5253, 0x1020, 0xFF01, 1, 21).get("feature_report_length"), 21)
        self.assertIsNone(run_discover(0x3837, 0x100B, 0xFF0B, 0x0104, 65).get("feature_report_length"))
        self.assertIsNone(run_discover(0x3837, 0x1012, 0xFF01, 1, 65).get("feature_report_length"))

        candidates = [
            {"vendor_id": 0x3837, "product_id": 0x100B},
            {"vendor_id": 0x5253, "product_id": 0x1020},
        ]
        self.assertEqual(server.recognized_candidate_count("mchose", candidates), 2)


class MchoseSweepReplyParsingAndRejectionTests(unittest.TestCase):
    def setUp(self):
        self.time_patch = patch.object(
            M, "time", types.SimpleNamespace(sleep=lambda *_: None, time=lambda: 1000.0)
        )
        self.time_patch.start()
        self.addCleanup(self.time_patch.stop)

    def test_3837_100b_parses_level_charging_and_21b_65b_fallback(self):
        for rlen, rid, level, chg in (
            (21, 0x11, 98, 0),
            (65, 0x11, 100, 1),
            (21, 0x12, 0, 0),
        ):
            with self.subTest(rlen=rlen, rid=rid, level=level, chg=chg):
                raw = _v2_reply(rlen, report_id=rid, vid=0x3837, model=0x4021, level=level, charge=chg)
                self.assertEqual(M.parse_status(raw), (level, chg, 0x4021, 0x09))

        # Verify cython-hidapi silent -1/[] on 21B falls back to 65B and reads 98% (#1449/#2699).
        infos = _receiver_inventory(0x3837, 0x100B, "MCHOSE A7 V2 Ultra+", feature_len=None)
        ff01_path = infos[-1]["path"]
        reply_65 = _v2_reply(65, vid=0x3837, model=0x4021, level=98, charge=0)
        dev = _RecordingHidDevice({ff01_path: reply_65}, cython_21b_fail=True)
        with patch.object(M.hidlist, "enumerate", side_effect=lambda vid=0: infos if vid == 0x3837 else []), \
             patch.object(M.hid, "device", return_value=dev):
            prov = M.MchoseProvider(running=lambda *_: False)
            out = prov.poll()
        self.assertEqual(len(out), 1)
        s = out[0]
        self.assertEqual((s.key, s.name, s.level, s.charging, s.online, s.source, s.kind, s.dpi),
                         ("mchose:3837", "MCHOSE A7 V2 Ultra+", 98, False, True, "mchose", "mouse", None))
        self.assertEqual([len(frame) for _, frame in dev.sent], [21, 65])
        self.assertEqual(dev.sent[1][1], M.make_short_status_request(65))

    def test_5253_1020_parses_m7_ultra_a7_ultra_and_wired_dedup(self):
        # M7 Ultra on 5253:1020: model 0x0031 maps to "MCHOSE M7 Ultra".
        infos_m7 = _receiver_inventory(0x5253, 0x1020, "MCHOSE Receiver", feature_len=65, tag="m7")
        dev_m7 = _RecordingHidDevice({infos_m7[-1]["path"]: _v2_reply(65, vid=0x5253, model=0x0031, level=74, charge=1)})
        with patch.object(M.hidlist, "enumerate", side_effect=lambda vid=0: infos_m7 if vid == 0x5253 else []), \
             patch.object(M.hid, "device", return_value=dev_m7):
            out_m7 = M.MchoseProvider(running=lambda *_: False).poll()
        self.assertEqual([(s.key, s.name, s.level, s.charging) for s in out_m7],
                         [("mchose", "MCHOSE M7 Ultra", 74, True)])

        # A7 Ultra on 5253:1020: model=0x0000 falls back cleanly to product_string ("MCHOSE A7 Ultra").
        infos_a7 = _receiver_inventory(0x5253, 0x1020, "MCHOSE A7 Ultra", feature_len=21, tag="a7")
        dev_a7 = _RecordingHidDevice({infos_a7[-1]["path"]: _v2_reply(21, vid=0x5253, model=0x0000, level=63, charge=0)})
        with patch.object(M.hidlist, "enumerate", side_effect=lambda vid=0: infos_a7 if vid == 0x5253 else []), \
             patch.object(M.hid, "device", return_value=dev_a7):
            out_a7 = M.MchoseProvider(running=lambda *_: False).poll()
        self.assertEqual([(s.key, s.name, s.level, s.charging) for s in out_a7],
                         [("mchose", "MCHOSE A7 Ultra", 63, False)])

        # Dongle (silent/asleep) + wired 5253:0031 (charging): single "mchose" icon preferring charging.
        wired = _receiver_inventory(0x5253, 0x0031, "MCHOSE M7 Ultra", feature_len=21, tag="wired")
        combined = infos_m7 + wired
        dev_combo = _RecordingHidDevice({wired[-1]["path"]: _v2_reply(21, vid=0x5253, model=0x0031, level=89, charge=1)})
        with patch.object(M.hidlist, "enumerate", side_effect=lambda vid=0: combined if vid == 0x5253 else []), \
             patch.object(M.hid, "device", return_value=dev_combo):
            out_combo = M.MchoseProvider(running=lambda *_: False).poll()
        self.assertEqual([(s.key, s.name, s.level, s.charging) for s in out_combo],
                         [("mchose", "MCHOSE M7 Ultra", 89, True)])

    def test_rejects_malformed_wrong_vid_wrong_echo_and_out_of_range_frames(self):
        bad_frames = [
            None,
            b"",
            _v2_reply(21)[:12],                                           # truncated < 13B
            _v2_reply(21, report_id=0x13),                                # wrong report ID
            _v2_reply(21, report_id=0x00),                                # unnumbered report ID
            _v2_reply(21, cmd_echo=0x06),                                 # uninverted cmd echo
            _v2_reply(21, cmd_echo=0x00),                                 # zero cmd echo
            _v2_reply(21, vid=0x0000, model=0x0000, flags=0, level=0),    # sleeping all-zeros payload
            _v2_reply(21, vid=0x1234),                                    # unknown VID
            _v2_reply(21, vid=0x41E4),                                    # non-V2-legacy VID
            _v2_reply(21, level=101),                                     # > 100%
            _v2_reply(21, level=255),                                     # 0xFF invalid level
        ]
        for frame in bad_frames:
            with self.subTest(frame=frame[:4] if isinstance(frame, bytes) else frame):
                self.assertIsNone(M.parse_status(frame))

        # End-to-end poll() with sleeping/corrupt replies must return [] and cache nothing.
        infos = _receiver_inventory(0x3837, 0x100B, "MCHOSE A7 V2 Ultra+", feature_len=21)
        ff01_path = infos[-1]["path"]
        for bad_reply in (
            b"\x11\xf9" + b"\xff" * 19,                                  # inverted all-zeros sleep reply
            _v2_reply(21, vid=0x3837, level=101),
            _v2_reply(21, vid=0x1234, level=50),
        ):
            dev = _RecordingHidDevice({ff01_path: bad_reply})
            with patch.object(M.hidlist, "enumerate", side_effect=lambda vid=0: infos if vid == 0x3837 else []), \
                 patch.object(M.hid, "device", return_value=dev):
                prov = M.MchoseProvider(running=lambda *_: False)
                self.assertEqual(prov.poll(), [])
                self.assertEqual(prov._last, {})


if __name__ == "__main__":
    unittest.main()

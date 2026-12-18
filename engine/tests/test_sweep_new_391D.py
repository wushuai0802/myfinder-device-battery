"""Offline regression tests for VGN Siren V2 2.4G receiver (391D:0010)."""
from __future__ import annotations

import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import _hidstub  # noqa: E402, F401
import hid_guard  # noqa: E402
import known_ids  # noqa: E402
import server  # noqa: E402
from providers import vgn_siren_v2 as VS  # noqa: E402


EXPECTED_REQ = bytes.fromhex("02 0B 01") + bytes(62)


def _siren_reply(raw_level: int, *, b3: int = 0x00, rid: int = 0x02,
                 cmd: int = 0x0B, subcmd: int = 0x01, length: int = 13) -> bytes:
    buf = bytearray(length)
    if length >= 1:
        buf[0] = rid
    if length >= 2:
        buf[1] = cmd
    if length >= 3:
        buf[2] = subcmd
    if length >= 4:
        buf[3] = b3
    if length >= 5:
        buf[4] = raw_level
    return bytes(buf)


def _siren_inventory(
    *,
    vid: int = 0x391D,
    pid: int = 0x0010,
    physical: str | None = None,
    proof: str = "valid",
    duplicate_008c: bool = False,
    col02_iface: int = 3,
):
    """Real Issue #1637 multi-collection MI_03 USB descriptor inventory for 391D:0010."""
    phys = physical if physical is not None else rf"pnp:usb\vid_{vid:04x}&pid_{pid:04x}\6&1a2b3c4d&0&2"
    base = {
        "vendor_id": vid,
        "product_id": pid,
        "product_string": "VGN Siren V2 Mixer",
        "manufacturer_string": "Generic",
        "physical_id": phys,
    }
    col01 = dict(
        base,
        interface_number=3,
        usage_page=0x000C,
        usage=0x0001,
        path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_03&col01#7&siren&0&0000".encode(),
        input_report_length=3,
        output_report_length=0,
        input_report_sizes={"1": 3},
    )
    col02 = dict(
        base,
        interface_number=col02_iface,
        usage_page=0x008C,
        usage=0x0001,
        path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_{col02_iface:02x}&col02#7&siren&0&0001".encode(),
        input_report_length=13,
        output_report_length=65,
        input_report_sizes={"2": 13},
        output_report_sizes={"2": 65},
    )
    col03 = dict(
        base,
        interface_number=3,
        usage_page=0xFFAB,
        usage=0x0000,
        path=rf"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_03&col03#7&siren&0&0002".encode(),
        input_report_length=64,
        output_report_length=64,
        input_report_sizes={"171": 64},
        output_report_sizes={"171": 64},
    )
    if proof == "missing_sizes":
        col02.pop("input_report_sizes")
        col02.pop("output_report_sizes")
    elif proof == "wrong_in_len":
        col02["input_report_length"] = 64
        col02["input_report_sizes"] = {"2": 64}
    elif proof == "wrong_out_len":
        col02["output_report_length"] = 64
        col02["output_report_sizes"] = {"2": 64}
    elif proof == "wrong_in_id":
        col02["input_report_sizes"] = {"3": 13}
    elif proof == "wrong_out_id":
        col02["output_report_sizes"] = {"1": 65}
    elif proof == "missing_path":
        col02["path"] = b""
    elif proof == "nul_path":
        col02["path"] = b"bad\x00path"

    rows = [col01, col02, col03]
    if duplicate_008c:
        rows.append(dict(col02, path=col02["path"] + b"_dup"))
    return rows


class _FakeSirenHid:
    def __init__(self, post_write_frames=(), *, stale_frames=(), short_write=False, raise_io=False):
        self._stale = list(stale_frames)
        self._frames = list(post_write_frames)
        self.short_write = short_write
        self.raise_io = raise_io
        self.opened = []
        self.writes = []
        self.reads = []
        self.closed = 0
        self.now = 0.0
        self._written = False

    def open_path(self, path):
        self.opened.append(path)

    def write(self, data):
        frame = bytes(data)
        self.writes.append(frame)
        if self.raise_io:
            raise OSError("HID write failed")
        if self.short_write:
            return len(frame) - 1
        self._written = True
        return len(frame)

    def read(self, length, timeout_ms=0):
        assert length == 13
        assert timeout_ms >= 1
        self.reads.append((length, timeout_ms))
        if not self._written:
            if self._stale:
                return self._stale.pop(0)
            return b""
        if self._frames:
            val = self._frames.pop(0)
            if isinstance(val, Exception):
                raise val
            self.now += 0.01
            return val
        self.now += timeout_ms / 1000.0
        return b""

    def send_feature_report(self, _data):
        raise AssertionError("VGN Siren V2 must never send Feature reports")

    def get_feature_report(self, _rid, _length):
        raise AssertionError("VGN Siren V2 must never read Feature reports")

    def close(self):
        self.closed += 1


class SweepNew391DTests(unittest.TestCase):
    def test_collection_identity_selection_and_zero_writes_on_mismatch(self):
        inv = _siren_inventory()
        matched = [r for r in inv if VS.matches_collection(r)]
        self.assertEqual(len(matched), 1)
        self.assertEqual((matched[0]["usage_page"], matched[0]["usage"]), (0x008C, 0x0001))
        self.assertEqual(matched[0]["interface_number"], 3)
        self.assertTrue(VS.reports_proven(matched[0]))

        # Non-matching, ambiguous, or unproven inventories must never open or write anything.
        bad_cases = [
            ("wrong_vid", _siren_inventory(vid=0x040B, pid=0x0010)),
            ("other_siren_pid_0005", _siren_inventory(pid=0x0005)),
            ("other_siren_pid_0006", _siren_inventory(pid=0x0006)),
            ("wrong_interface_mi02", _siren_inventory(col02_iface=2)),
            ("wrong_interface_minus1", _siren_inventory(col02_iface=-1)),
            ("only_000c_and_ffab", [r for r in _siren_inventory() if r["usage_page"] != 0x008C]),
            ("duplicate_008c", _siren_inventory(duplicate_008c=True)),
            ("unresolved_collection_parent", _siren_inventory(physical="collection:391d-0010")),
            ("mismatched_parent_pid", _siren_inventory(physical=r"pnp:usb\vid_391d&pid_0003\dev")),
            ("mismatched_parent_pid_0003", _siren_inventory(pid=0x0003, physical=r"pnp:usb\vid_391d&pid_0010\dev")),
            ("missing_report_sizes", _siren_inventory(proof="missing_sizes")),
            ("wrong_input_length", _siren_inventory(proof="wrong_in_len")),
            ("wrong_output_length", _siren_inventory(proof="wrong_out_len")),
            ("wrong_input_report_id", _siren_inventory(proof="wrong_in_id")),
            ("wrong_output_report_id", _siren_inventory(proof="wrong_out_id")),
            ("missing_path", _siren_inventory(proof="missing_path")),
            ("nul_path", _siren_inventory(proof="nul_path")),
        ]
        for label, bad_inv in bad_cases:
            with self.subTest(label=label):
                prov = VS.VgnSirenV2Provider()
                with patch.object(VS.hidlist, "enumerate", return_value=bad_inv), \
                     patch.object(VS.hid_guard, "open_device") as mock_open:
                    self.assertEqual(prov.poll(), [])
                mock_open.assert_not_called()

    def test_request_bytes_and_valid_reply_step_decoding_and_normalise(self):
        self.assertEqual(VS.BATTERY_REQUEST, EXPECTED_REQ)
        self.assertEqual(VS.make_request(), EXPECTED_REQ)
        self.assertEqual(len(VS.BATTERY_REQUEST), 65)

        # Exact 10% step table from Octans/Volti/VHUB: 0xFF -> 10%, 0..9 -> (raw+1)*10
        for raw, expected_pct in (
            (0xFF, 10),
            (0x00, 10),
            (0x01, 20),
            (0x04, 50),
            (0x07, 80),
            (0x09, 100),
        ):
            with self.subTest(raw=raw):
                self.assertEqual(VS.parse_reply(_siren_reply(raw)), expected_pct)
                # Non-zero byte[3] (payload[2]) is also accepted
                self.assertEqual(VS.parse_reply(_siren_reply(raw, b3=0x03)), expected_pct)
                # Unprefixed 12B payload (Report ID 0x02 already stripped)
                self.assertEqual(VS.parse_reply(_siren_reply(raw)[1:]), expected_pct)

        # End-to-end poll: only MI_03 Col02 (008C:0001) opened; stale frames drained; FFAB untouched
        inv = _siren_inventory()
        col02_path = inv[1]["path"]
        fake = _FakeSirenHid(
            stale_frames=[_siren_reply(0x01)],
            post_write_frames=[
                bytes(13),               # unrelated noise after write
                _siren_reply(0x07),      # 80%
            ],
        )
        prov = VS.VgnSirenV2Provider()
        open_calls = []

        def _fake_open(name, allowed_paths=None):
            open_calls.append((name, allowed_paths))
            return hid_guard.GuardedHidDevice(
                fake,
                hid_guard.WritePolicy(
                    provider=name,
                    read_only=False,
                    allow_write=True,
                    allow_feature=False,
                    allowed_paths=hid_guard._resolve_allowed_paths(allowed_paths)[0],
                ),
            )

        with patch.object(VS.hidlist, "enumerate", return_value=inv), \
             patch.object(VS, "hid", SimpleNamespace(device=lambda: fake)), \
             patch.object(hid_guard, "_resolve_hid_module", return_value=SimpleNamespace(device=lambda: fake)), \
             patch.object(VS, "time", SimpleNamespace(monotonic=lambda: fake.now)), \
             patch.object(hid_guard, "open_device", side_effect=_fake_open):
            statuses = prov.poll()

        self.assertEqual(open_calls, [("vgn_siren_v2", (col02_path,))])
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual(fake.opened, [col02_path])
        self.assertEqual(fake.writes, [EXPECTED_REQ])
        self.assertEqual(fake.closed, 1)
        self.assertEqual(st.name, "VGN Siren V2")
        self.assertEqual(st.level, 80)
        self.assertEqual(st.kind, "headset")
        self.assertEqual(st.source, "vgn_siren_v2")
        self.assertFalse(st.charging)
        self.assertFalse(st.charging_known)
        self.assertTrue(st.online)
        self.assertTrue(st.connection_known)
        self.assertEqual(st.verification_level, "C")
        self.assertTrue(st.unconfirmed)
        self.assertTrue(bool(st.approx))

        norm = server.normalise(st, None, server.utcnow())
        self.assertEqual(norm["percent"], 80)
        self.assertEqual(norm["kind"], "headset")
        self.assertIsNone(norm["charging"])
        self.assertFalse(norm["chargingKnown"])
        self.assertTrue(norm["approximate"])
        self.assertTrue(norm["unconfirmed"])

    def test_rejects_bad_frames_echoes_and_io_errors(self):
        bad_frames = [
            EXPECTED_REQ,                             # 65B Output request echo
            _siren_reply(0x07, rid=0x03),             # wrong Report ID
            _siren_reply(0x07, rid=0xAB),             # FFAB report leaked
            _siren_reply(0x07, cmd=0x0C),             # wrong command
            _siren_reply(0x07, subcmd=0x02),          # wrong subcommand
            _siren_reply(0x0A),                       # out-of-range raw 10
            _siren_reply(0x64),                       # out-of-range raw 100
            _siren_reply(0xFE),                       # out-of-range raw 0xFE
            _siren_reply(0x07, length=12),            # 12B with leading 0x02 (not 0x0B)
            _siren_reply(0x07, length=11),            # too short
            _siren_reply(0x07, length=14),            # too long
            bytes(13),                                # all zeros
            None,
            "020B010007",
            [0x02, 0x0B, 0x01, 0x00, 256] + [0] * 8,  # byte > 255
            [0x02, True, 0x01, 0x00, 0x07] + [0] * 8, # bool element
        ]
        for bad in bad_frames:
            with self.subTest(bad=repr(bad)[:40]):
                self.assertIsNone(VS.parse_reply(bad))

        # Short write, timeout, and I/O error must close handle and return []
        inv = _siren_inventory()
        for kwargs, expect_diag in (
            ({"short_write": True}, "short/failed"),
            ({"post_write_frames": [_siren_reply(0x0A), bytes(13)]}, "no valid battery reply"),
            ({"raise_io": True}, "battery I/O failed"),
        ):
            with self.subTest(kwargs=kwargs):
                fake = _FakeSirenHid(**kwargs)
                prov = VS.VgnSirenV2Provider()
                with patch.object(VS.hidlist, "enumerate", return_value=inv), \
                     patch.object(VS, "time", SimpleNamespace(monotonic=lambda: fake.now)), \
                     patch.object(
                         hid_guard,
                         "open_device",
                         side_effect=lambda name, allowed_paths=None: hid_guard.GuardedHidDevice(
                             fake,
                             hid_guard.WritePolicy(
                                 provider=name,
                                 read_only=False,
                                 allow_write=True,
                                 allow_feature=False,
                                 allowed_paths=hid_guard._resolve_allowed_paths(allowed_paths)[0],
                             ),
                         ),
                     ):
                    self.assertEqual(prov.poll(), [])
                self.assertEqual(fake.closed, 1)
                self.assertTrue(any(expect_diag in d for d in prov.diagnostics()))

    def test_proposed_hid_guard_write_validator_contract(self):
        # Proposed hid_guard allowlist: only exact 65B [02 0B 01 00*62] permitted; Feature forbidden.
        def validator(frame: bytes):
            if frame != VS.BATTERY_REQUEST:
                return "VGN Siren V2 non-readonly output command forbidden (allowlist: 65B 02 0B 01 00...)"
            return None

        pol = hid_guard.WritePolicy(
            provider="vgn_siren_v2",
            allowed_paths=hid_guard.UNRESTRICTED_PATHS,
            read_only=False,
            allow_write=True,
            allow_feature=False,
            write_validator=validator,
            feature_validator=hid_guard._forbid_feature_write("VGN Siren V2"),
            tier=hid_guard.WriteTier.TIER_1_BATTERY_QUERY,
        )

        class _Sink:
            def __init__(self):
                self.writes = []

            def write(self, data):
                self.writes.append(bytes(data))
                return len(data)

            def send_feature_report(self, _data):
                raise AssertionError("Feature forbidden")

        sink = _Sink()
        guarded = hid_guard.GuardedHidDevice(sink, pol)
        self.assertEqual(guarded.write(EXPECTED_REQ), 65)
        self.assertEqual(sink.writes, [EXPECTED_REQ])

        for bad_write in (
            bytes((0x02, 0x0B, 0x02)) + bytes(62),
            bytes((0x02, 0x0B, 0x01, 0x01)) + bytes(61),
            bytes((0x02, 0x0B, 0x01)) + bytes(61),  # 64B instead of 65B
            bytes((0xAB, 0x0B, 0x01)) + bytes(62),  # FFAB report ID
        ):
            with self.assertRaises(hid_guard.HidWriteBlockedError):
                guarded.write(bad_write)
        with self.assertRaises(hid_guard.HidWriteBlockedError):
            guarded.send_feature_report(EXPECTED_REQ)

    def test_known_ids_static_source_extracts_vid_and_pids(self):
        src = known_ids.StaticSource(ENGINE / "providers" / "vgn_siren_v2.py")
        self.assertEqual(src.get("VID"), 0x391D)
        rows = [(src.literal(k), src.name(v)) for k, v in src.table("PIDS")]
        self.assertEqual(rows, [(0x0010, "VGN Siren V2"), (0x0003, "VGN Siren V2")])

    def test_malformed_inventory_strict_int_nonfinite_clock_and_close_value_error(self):
        col02 = _siren_inventory()[1]
        # Unhashable product_id, bool usage (True == 1), float VID/PID, non-dict entries must not crash or match
        self.assertFalse(VS.matches_collection(None))
        self.assertFalse(VS.matches_collection("bad"))
        self.assertFalse(VS.matches_collection(dict(col02, product_id=["unhashable"])))
        self.assertFalse(VS.matches_collection(dict(col02, usage=True)))
        self.assertFalse(VS.matches_collection(dict(col02, vendor_id=float(0x391D))))
        self.assertFalse(VS.matches_collection(dict(col02, product_id=float(0x0010))))

        # None enumerate return safely returns [] without opening HID
        prov_none = VS.VgnSirenV2Provider()
        with patch.object(VS.hidlist, "enumerate", return_value=None), \
                patch.object(VS.hid_guard, "open_device") as mock_open:
            self.assertEqual(prov_none.poll(), [])
        mock_open.assert_not_called()

        # Non-finite monotonic clock + ValueError on close() must still return valid reading without OverflowError
        inv = [None, "junk", dict(col02, product_id=["bad"])] + _siren_inventory()
        fake = _FakeSirenHid(post_write_frames=[_siren_reply(0x07)])

        def _bad_close():
            fake.closed += 1
            raise ValueError("already closed")

        fake.close = _bad_close
        prov = VS.VgnSirenV2Provider()
        with patch.object(VS.hidlist, "enumerate", return_value=inv), \
                patch.object(VS, "time", SimpleNamespace(monotonic=lambda: float("nan"))), \
                patch.object(
                    hid_guard,
                    "open_device",
                    side_effect=lambda name, allowed_paths=None: hid_guard.GuardedHidDevice(
                        fake,
                        hid_guard.WritePolicy(
                            provider=name,
                            read_only=False,
                            allow_write=True,
                            allow_feature=False,
                            allowed_paths=hid_guard._resolve_allowed_paths(allowed_paths)[0],
                        ),
                    ),
                ):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 80)
        self.assertEqual(fake.closed, 1)
        self.assertTrue(any("close failed" in d for d in prov.diagnostics()))

    def test_siren_v2_0003_live_descriptor_reads_battery(self):
        inv = _siren_inventory(pid=0x0003)
        col02_path = inv[1]["path"]
        fake = _FakeSirenHid(post_write_frames=[_siren_reply(0x05)])
        prov = VS.VgnSirenV2Provider()
        with patch.object(VS.hidlist, "enumerate", return_value=inv), \
             patch.object(VS, "hid", SimpleNamespace(device=lambda: fake)), \
             patch.object(hid_guard, "_resolve_hid_module", return_value=SimpleNamespace(device=lambda: fake)), \
             patch.object(VS, "time", SimpleNamespace(monotonic=lambda: fake.now)), \
             patch.object(
                 hid_guard,
                 "open_device",
                 side_effect=lambda name, allowed_paths=None: hid_guard.GuardedHidDevice(
                     fake,
                     hid_guard.WritePolicy(
                         provider=name,
                         read_only=False,
                         allow_write=True,
                         allow_feature=False,
                         allowed_paths=hid_guard._resolve_allowed_paths(allowed_paths)[0],
                     ),
                 ),
             ):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].verification_level), ("VGN Siren V2", 60, "C"))
        self.assertEqual(fake.opened, [col02_path])
        self.assertEqual(fake.writes, [EXPECTED_REQ])


if __name__ == "__main__":
    unittest.main()

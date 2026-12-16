"""Offline regression tests for 2026-12-10 Triage Wave 1:
- #2565 (A) Razer DeathAdder V4 Pro Carbon (1532:00F0): razer_profiles KNOWN MI_03 000C:0001
- #2565 (B) Edifier Halo Space (2D99:E048): edifier_audio EC reader & topology.py guard
- #2561 VEGA108 2.4G (0C45:FEF9): weikav_nut75 PRODUCTS & topology.py guard
- #2557 XIBERIA K01S (10D6:4801 "K01S"): xiberia_actions_4801 declarative family
- #2554 Valkyrie VK 87 Max V2 (374A:A272): rongyuan declarative family (preferProductName)
- #2487 ASUS ROG Keris II Ace wired (0B05:1B16): asus KNOWN MI_00 FF01:0001
"""
from __future__ import annotations

import pathlib
import sys
import types
import unittest
from unittest.mock import patch

ENGINE = pathlib.Path(__file__).resolve().parents[1]
TESTS = pathlib.Path(__file__).resolve().parent
for p in (str(TESTS), str(ENGINE)):
    if p not in sys.path:
        sys.path.insert(0, p)

import _hidstub  # noqa: F401
import families
import known_ids
from providers import asus as A
from providers import edifier_audio as EA
from providers import razer as R
from providers import razer_profiles as RP
from providers import weikav_nut75 as WN


class _FakeRazerBus:
    def __init__(self, devices):
        self.devices = devices  # path -> dict(reply_map)
        self.opened = []

    def device_class(self):
        bus = self

        class FakeDevice:
            def open_path(self, path):
                if path not in bus.devices:
                    raise OSError(f"unexpected open: {path!r}")
                bus.opened.append(path)
                self._state = bus.devices[path]
                self._last_cmd = None

            def send_feature_report(self, data):
                req = bytes(data[1:])
                self._last_cmd = (req[1], req[6], req[7])
                return len(data)

            def get_feature_report(self, report_id, length):
                tid, cls, cid = self._last_cmd
                out = bytearray(90)
                out[1] = tid
                out[5] = 0x02
                out[6] = cls
                out[7] = cid
                if tid == 0x1F and cls == 0x07 and cid in (0x80, 0x84):
                    out[0] = R.STATUS_OK
                    out[9] = self._state.get(cid, 0)
                else:
                    out[0] = R.STATUS_NOT_SUPPORTED
                return [0x00] + list(out)

            def close(self):
                pass

        return FakeDevice


class _FakeEcHeadsetDev:
    def __init__(self, enc_mode=0x10, pct=78, chg_state=0):
        self.enc_mode = enc_mode
        self.pct = pct
        self.chg_state = chg_state
        self.writes = []
        self.pending = []
        self.closed = False

    def open_path(self, path):
        self.path = path

    def write(self, data):
        buf = bytes(data)
        self.writes.append(buf)
        cmd = buf[3]
        if cmd == 0x65:
            frame = bytearray(64)
            frame[:8] = [0x2F, 0xBB, 0xEC, 0x65, 0x00, 0x02, 0x00, self.enc_mode]
            frame[8] = sum(frame[1:8]) & 0xFF
            self.pending.append(bytes(frame))
        elif cmd == 0xF2:
            raw = bytes((0x00, 0x00, 0x00, self.pct, self.chg_state))
            if self.enc_mode == 0x10:
                payload = bytes(b ^ 0xA5 for b in raw)
            elif self.enc_mode == 0x30:
                payload = bytes((~b) & 0xFF for b in raw)
            else:
                payload = raw
            frame = bytearray(64)
            frame[:6] = [0x2F, 0xBB, 0xEC, 0xF2, 0x00, len(payload)]
            frame[6:6 + len(payload)] = payload
            frame[6 + len(payload)] = sum(frame[1:6 + len(payload)]) & 0xFF
            self.pending.append(bytes(frame))
        return len(buf)

    def read(self, length, timeout_ms=0):
        if timeout_ms == 1 or not self.pending:
            return []
        return list(self.pending.pop(0))

    def close(self):
        self.closed = True


class _FakeNut75Dev:
    def __init__(self, pct=84):
        self.pct = pct
        self.writes = []
        self.pending = []

    def open_path(self, path):
        self.path = path

    def write(self, data):
        buf = bytes(data)
        self.writes.append(buf)
        if len(buf) == 65 and list(buf[:8]) == [0x00, 0xAA, 0x10, 0x30, 0x00, 0x00, 0x00, 0x01]:
            reply = bytearray(64)
            reply[0:4] = [0x55, 0x10, 0x30, 0x00]
            reply[25] = self.pct
            self.pending.append(bytes(reply))
        return len(buf)

    def read(self, length, timeout_ms=0):
        if timeout_ms == 1 or not self.pending:
            return []
        return list(self.pending.pop(0))

    def close(self):
        pass


class _FakeAsusMouse:
    def __init__(self, pct=65, charging=1):
        self.pct = pct
        self.charging = charging
        self.writes = []
        self.queue = []
        self.opened = 0

    def open_path(self, path):
        self.path = path
        self.opened += 1

    def set_nonblocking(self, on):
        self.nonblocking = bool(on)

    def write(self, data):
        buf = list(data)
        self.writes.append(buf)
        if buf[:3] == A.REQUEST:
            self.queue.append([0x12, 0x07, 0x00, 0x00, self.pct, 0, 0, 0, 0, self.charging] + [0] * 54)
        return len(buf)

    def read(self, n, timeout=None):
        return self.queue.pop(0) if self.queue else []

    def close(self):
        pass


class Triage20261210Wave1Tests(unittest.TestCase):
    def test_razer_deathadder_v4_pro_00f0_polls_mi03_feature91(self):
        self.assertIn(0x00F0, RP.KNOWN)
        self.assertEqual(RP.KNOWN[0x00F0], ("Razer DeathAdder V4 Pro", 0x1F))
        self.assertTrue(R.maybe_wireless(0x00F0, "Razer DeathAdder V4 Pro"))

        # Descriptor summary from #2565: MI_03 000C:0001 precedes MI_04 FF13:0001
        mi04 = {
            "vendor_id": 0x1532, "product_id": 0x00F0, "interface_number": 4,
            "usage_page": 0xFF13, "usage": 0x0001,
            "path": b"\\\\?\\hid#vid_1532&pid_00f0&mi_04#fake",
            "product_string": "Razer DeathAdder V4 Pro",
            "serial_number": "DA4CARBON01",
            "feature_report_length": 62,
        }
        mi03 = {
            "vendor_id": 0x1532, "product_id": 0x00F0, "interface_number": 3,
            "usage_page": 0x000C, "usage": 0x0001,
            "path": b"\\\\?\\hid#vid_1532&pid_00f0&mi_03#fake",
            "product_string": "Razer DeathAdder V4 Pro",
            "serial_number": "DA4CARBON01",
            "feature_report_length": 91,
        }
        bus = _FakeRazerBus({mi03["path"]: {0x80: 0xCC, 0x84: 0}})
        prov = R.RazerProvider()
        prov._read_dpi_enabled = False
        with patch.object(R.hid, "device", bus.device_class()), \
             patch.object(R.hidlist, "enumerate", return_value=[mi04, mi03]), \
             patch.object(R.time, "sleep", lambda _s: None):
            out = prov.poll()
        self.assertEqual(len(out), 1)
        self.assertEqual((out[0].name, out[0].level, out[0].charging),
                         ("Razer DeathAdder V4 Pro", 80, False))
        # MI_03 (000C:0001) answers first, so MI_04 is never opened
        self.assertEqual(bus.opened, [mi03["path"]])

        # When only MI_04 FF13:0001 (62B) exists without MI_03, no fabricated reading is returned
        fail_bus = _FakeRazerBus({})
        prov2 = R.RazerProvider()
        with patch.object(R.hid, "device", fail_bus.device_class()), \
             patch.object(R.hidlist, "enumerate", return_value=[mi04]), \
             patch.object(R.time, "sleep", lambda _s: None):
            self.assertEqual(prov2.poll(), [])

    def test_edifier_halo_space_2d99_e048_ec_reader_and_topology_guard(self):
        self.assertEqual(EA.PIDS[(0x2D99, 0xE048)], "花再 Halo Space")
        info = {
            "vendor_id": 0x2D99, "product_id": 0xE048, "interface_number": 4,
            "usage_page": 0xFF14, "usage": 0x0001,
            "product_string": "花再 Halo Space",
            "physical_id": r"pnp:usb\vid_2d99&pid_e048\5&halo1",
            "path": rb"\\?\hid#vid_2d99&pid_e048&mi_04&col02#8&halo1",
            "input_report_sizes": {"47": 64},
            "output_report_sizes": {"46": 64},
            "input_report_length": 64,
            "output_report_length": 64,
        }
        fake = _FakeEcHeadsetDev(enc_mode=0x10, pct=78, chg_state=0)
        prov = EA.EdifierAudioProvider()
        with patch.object(EA, "hid", object()), \
             patch.object(EA.hidlist, "enumerate", side_effect=lambda v: [info] if v == 0x2D99 else []), \
             patch.object(EA, "open_hid_device", return_value=fake):
            out = prov.poll()
        self.assertEqual(len(out), 1)
        self.assertEqual((out[0].name, out[0].kind, out[0].level, out[0].charging, out[0].charging_known),
                         ("花再 Halo Space", "headset", 78, False, True))
        self.assertTrue(fake.closed)

        # Unproven report sizes on 2D99:E048 must fail closed and emit 2D99:E048 diag
        unproven = dict(info, input_report_sizes={}, output_report_sizes={})
        prov2 = EA.EdifierAudioProvider()
        with patch.object(EA, "hid", object()), \
             patch.object(EA.hidlist, "enumerate", side_effect=lambda v: [unproven] if v == 0x2D99 else []), \
             patch.object(EA, "open_hid_device", side_effect=AssertionError("unproven must not open")):
            self.assertEqual(prov2.poll(), [])
        self.assertTrue(any("2D99:E048" in line for line in prov2.diagnostics()))

        topo_src = (ENGINE / "topology.py").read_text(encoding="utf-8")
        self.assertIn("(0xE048, 0xE049)", topo_src)

        # Ambiguous duplicate proven collections on 2D99:E048 must also fail closed
        dup = [info, dict(info, path=rb"\\?\hid#vid_2d99&pid_e048&mi_04&col02#8&halo2")]
        prov3 = EA.EdifierAudioProvider()
        with patch.object(EA, "hid", object()), \
             patch.object(EA.hidlist, "enumerate", side_effect=lambda v: dup if v == 0x2D99 else []), \
             patch.object(EA, "open_hid_device", side_effect=AssertionError("ambiguous must not open")):
            self.assertEqual(prov3.poll(), [])

        # A failed optional probe or first battery request must leave the 0xD0 fallback available.
        for fail_on_cmd, bad_ret in ((0x65, -1), (0x65, None), (0xF2, 0), (0xF2, False), (0xF2, 10)):
            with self.subTest(fail_on_cmd=hex(fail_on_cmd), bad_ret=bad_ret):
                class _ShortEcDev(_FakeEcHeadsetDev):
                    def write(self, data):
                        buf = bytes(data)
                        self.writes.append(buf)
                        if buf[3] == fail_on_cmd:
                            return bad_ret
                        if buf[3] == 0xD0:
                            reply = bytearray(64)
                            reply[:7] = [0x2F, 0xBB, 0xEC, 0xD0, 0, 1, self.pct ^ 0xA5]
                            reply[7] = sum(reply[1:7]) & 0xFF
                            self.pending.append(bytes(reply))
                        return len(buf)

                short_dev = _ShortEcDev()
                prov_short = EA.EdifierAudioProvider()
                with patch.object(EA, "hid", object()), \
                     patch.object(EA.hidlist, "enumerate", side_effect=lambda v: [info] if v == 0x2D99 else []), \
                     patch.object(EA, "open_hid_device", return_value=short_dev):
                    [st] = prov_short.poll()
                self.assertEqual(st.level, short_dev.pct)
                self.assertTrue(short_dev.closed)
                self.assertEqual([w[3] for w in short_dev.writes], [0x65, 0xF2, 0xD0])

        # Malformed inventory (None, non-dict, unhashable pid, bool usage=True, NUL path), open_device failure, non-finite clock
        self.assertIsNone(EA.parse_ec_enc_mode([0x2F, 0xBB, 0xEC, 0x65, 0, 2, 0, True, 0]))
        self.assertIsNone(EA._proven_ec(dict(info, usage=True)))
        bad_rows = [
            "not-a-dict",
            dict(info, product_id=[0xE048]),
            dict(info, usage=True),
            dict(info, path=b"bad\x00path"),
        ]
        prov_bad = EA.EdifierAudioProvider()
        with patch.object(EA, "hid", object()), \
             patch.object(EA.hidlist, "enumerate", side_effect=lambda v: bad_rows if v == 0x2D99 else None):
            self.assertEqual(prov_bad.poll(), [])

        with patch.object(EA, "hid", object()), \
             patch.object(EA.hidlist, "enumerate", side_effect=lambda v: [info] if v == 0x2D99 else []), \
             patch.object(EA, "open_hid_device", side_effect=EA.HidWriteBlockedError("blocked")):
            self.assertEqual(prov_bad.poll(), [])

        inf_dev = _FakeEcHeadsetDev()
        with patch.object(EA, "hid", object()), \
             patch.object(EA.hidlist, "enumerate", side_effect=lambda v: [info] if v == 0x2D99 else []), \
             patch.object(EA, "open_hid_device", return_value=inf_dev), \
             patch.object(EA.time, "monotonic", return_value=float("inf")):
            self.assertEqual(prov_bad.poll(), [])
        self.assertTrue(inf_dev.closed)

    def test_vega108_0c45_fef9_enrolled_and_guarded(self):
        self.assertEqual(WN.PRODUCTS.get("VEGA108 2.4G"), "VEGA108 2.4G")
        info = {
            "vendor_id": 0x0C45, "product_id": 0xFEF9, "interface_number": 3,
            "usage_page": 0xFF60, "usage": 0x0061,
            "product_string": "VEGA108 2.4G",
            "physical_id": r"pnp:usb\vid_0c45&pid_fef9\5&vega1",
            "path": rb"\\?\hid#vid_0c45&pid_fef9&mi_03#8&vega1",
            "input_report_length": 65,
            "output_report_length": 65,
            "input_report_sizes": {"0": 65},
            "output_report_sizes": {"0": 65},
        }
        fake = _FakeNut75Dev(pct=84)
        prov = WN.Nut75Provider()
        with patch("battery_hid.hid", types.SimpleNamespace(device=lambda: fake)), \
             patch("battery_hid.hidlist.enumerate", return_value=[info]):
            out = prov.poll()
        self.assertEqual(len(out), 1)
        self.assertEqual((out[0].name, out[0].kind, out[0].level), ("VEGA108 2.4G", "keyboard", 84))

        # Fail closed on non-65B collection or unlisted product string
        self.assertIsNone(prov._pick([dict(info, input_report_length=33, output_report_length=33)]))
        self.assertIsNone(prov._pick([dict(info, product_string="Unknown 0C45:FEF9 Keyboard")]))

        topo_src = (ENGINE / "topology.py").read_text(encoding="utf-8")
        self.assertIn('"VEGA108 2.4G"', topo_src)

    def test_xiberia_k01s_and_vk87_max_v2_declarative_specs(self):
        loaded = families.load()
        xib = loaded["xiberia_actions_4801"]
        self.assertIsNone(xib.device_for(0x10D6, 0x4801, "K01S"))
        k03s = xib.device_for(0x36F9, 0xC009, "XIBERIA K03S")
        self.assertIsNotNone(k03s)
        self.assertEqual(k03s.name, "XIBERIA K03S")

        ry = loaded["rongyuan"]
        vk87 = ry.device_for(0x374A, 0xA272, "VK 87 Max V2")
        self.assertIsNotNone(vk87)
        self.assertTrue(ry.prefer_product_name)

    def test_asus_rog_keris_ii_ace_1b16_wired(self):
        self.assertEqual(A.KNOWN[0x1B16], ("ROG Keris II Ace", A.PERCENT))
        info = {
            "vendor_id": 0x0B05, "product_id": 0x1B16,
            "interface_number": 0, "usage_page": 0xFF01, "usage": 0x0001,
            "product_string": "ROG KERIS II ACE",
            "physical_id": r"pnp:usb\vid_0b05&pid_1b16\5&keris1",
            "path": rb"\\?\hid#vid_0b05&pid_1b16&mi_00#8&keris1",
            "input_report_length": 65,
            "output_report_length": 65,
        }
        fake = _FakeAsusMouse(pct=65, charging=1)
        prov = A.AsusProvider()
        prov._read_dpi_enabled = False
        with patch.object(A.hid, "device", return_value=fake), \
             patch.object(A.hidlist, "enumerate", return_value=[info]):
            out = prov.poll()
        self.assertEqual(len(out), 1)
        self.assertEqual((out[0].name, out[0].kind, out[0].level, out[0].charging),
                         ("ROG Keris II Ace", "mouse", 65, True))
        self.assertEqual(fake.opened, 1)

        # ROG OMNI receiver (0B05:1ACE) must stay isolated from wired 0B05:1B16
        omni_info = {
            "vendor_id": 0x0B05, "product_id": 0x1ACE,
            "interface_number": 0, "usage_page": 0xFF01, "usage": 0x0001,
            "product_string": "ROG OMNI RECEIVER",
            "physical_id": r"pnp:usb\vid_0b05&pid_1ace\5&omni1",
            "path": rb"\\?\hid#vid_0b05&pid_1ace&mi_00#8&omni1",
            "input_report_length": 65,
            "output_report_length": 65,
        }
        omni_dev = _FakeAsusMouse(pct=80, charging=0)
        wired_dev2 = _FakeAsusMouse(pct=65, charging=1)

        def pick_dev():
            # Last opened path isn't known before open_path, so route via wrapper
            class Router:
                def open_path(self, p):
                    self.target = omni_dev if p == omni_info["path"] else wired_dev2
                    self.target.open_path(p)
                def set_nonblocking(self, on):
                    self.target.set_nonblocking(on)
                def write(self, data):
                    return self.target.write(data)
                def read(self, n, timeout=None):
                    return self.target.read(n, timeout)
                def close(self):
                    self.target.close()
            return Router()

        prov_mix = A.AsusProvider()
        prov_mix._read_dpi_enabled = False
        with patch.object(A.hid, "device", side_effect=pick_dev), \
             patch.object(A.hidlist, "enumerate", return_value=[omni_info, info]):
            out_mix = prov_mix.poll()
        self.assertEqual([s.name for s in out_mix], ["ROG Keris II Ace"])
        self.assertEqual(omni_dev.opened, 0)
        self.assertEqual(omni_dev.writes, [])

    def test_known_ids_index_includes_all_wave1_entries(self):
        index = known_ids.build_index()
        for p in ("razer", "edifier_audio", "asus", "families", "weikav_nut75"):
            self.assertNotIn(p, index["unparsed"])
        entries = {(r["provider"], r["vendorId"], r["productId"]) for r in index["devices"]}
        self.assertIn(("razer", 0x1532, 0x00F0), entries)
        self.assertIn(("edifier_audio", 0x2D99, 0xE048), entries)
        self.assertIn(("asus", 0x0B05, 0x1B16), entries)
        self.assertIn(("families", 0x10D6, 0x4801), entries)  # K03S only, #2864
        self.assertIn(("families", 0x36F9, 0xC009), entries)
        self.assertIn(("families", 0x374A, 0xA272), entries)


if __name__ == "__main__":
    unittest.main()

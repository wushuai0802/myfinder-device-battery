"""Focused offline regressions for 2026-12-04 v1.4.3-beta.1 wave 2 fixes & adaptations."""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
TESTS = Path(__file__).resolve().parent
for p in (str(ENGINE), str(TESTS)):
    if p not in sys.path:
        sys.path.insert(0, p)

import _hidstub  # noqa: F401,E402

import diagnostics_projection as diag_proj  # noqa: E402
import known_ids  # noqa: E402
import server  # noqa: E402
from providers import (  # noqa: E402
    barracuda,
    keychron,
    lunafury,
    mchose,
    mchose_headset,
)


def _pa_reply(cmd: int, value: int) -> bytes:
    r = bytearray(64)
    r[0], r[1], r[2] = 0x01, 0x80, 0x0E
    r[3], r[4] = barracuda.MARKER_REPLY
    r[5] = 0x08
    r[13], r[14], r[15], r[16] = cmd, 0x01, 1, value
    return bytes(r)


class BarracudaX0552Tests(unittest.TestCase):
    def test_barracuda_x_0552_hardware_capture_pa_flow_and_known_ids(self):
        """#1765: 1532:0552 Barracuda X PA protocol (51%, not charging) + known_ids indexing."""
        info = {
            "vendor_id": 0x1532,
            "product_id": 0x0552,
            "usage_page": 0xFF00,
            "usage": 0x0000,
            "path": rb"\\?\hid#vid_1532&pid_0552&mi_03&col01#synthetic",
        }
        pending = []

        class FakeDev:
            def open_path(self, p):
                pass

            def write(self, frame):
                if frame[7] == barracuda.TYPE_QUERY:
                    if frame[8] == barracuda.CMD_BATTERY:
                        pending.append(_pa_reply(barracuda.CMD_BATTERY, 0x33))  # 51%
                    elif frame[8] == barracuda.CMD_CHARGING:
                        pending.append(_pa_reply(barracuda.CMD_CHARGING, 0x00))
                return len(frame)

            def read(self, n, timeout=0):
                return pending.pop(0) if pending else []

            def close(self):
                pass

        prov = barracuda.BarracudaProvider()
        with patch("providers.hidlist.enumerate", return_value=[info]), \
             patch.object(barracuda.hid, "device", return_value=FakeDev()), \
             patch.object(barracuda.time, "sleep"):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.key, st.name, st.level, st.charging, st.online, st.kind),
                         ("barracuda:0552", "Razer Barracuda X (2.4 GHz)", 51, False, True, "headset"))

        idx = known_ids.build_index()
        rows = {(d["vendorId"], d["productId"]): d["name"]
                for d in idx["devices"] if d["provider"] == "barracuda"}
        self.assertIn((0x1532, 0x053A), rows)
        self.assertIn((0x1532, 0x0552), rows)

        # Wrong usage (FF00:0001) or duplicate FF00:0000 on 1532:0552 must fail closed (zero I/O).
        for bad_inv in ([dict(info, usage=0x0001)], [info, dict(info, path=b"dup")]):
            with self.subTest(bad_inv=len(bad_inv)), \
                 patch("providers.hidlist.enumerate", return_value=bad_inv), \
                 patch.object(barracuda.hid, "device", side_effect=AssertionError("must not open")):
                self.assertEqual(barracuda.BarracudaProvider().poll(), [])


class MchoseA5V2AndS9ProTests(unittest.TestCase):
    def test_3837_100c_accepts_coexisting_11_21b_and_12_65b_descriptor_proof(self):
        """#1766/#1790: RealTek 3837:100C FF01 with 0x11/21B + 0x12/65B and descriptor proof."""
        path = r"\\?\hid#vid_3837&pid_100c&mi_02&col03#a5v2"
        cfu = r"\\?\hid#vid_3837&pid_100c&mi_02&col04#a5v2"
        parent = r"pnp:usb\vid_3837&pid_100c\unit1"
        proof = {"paths": [path, cfu], "parent": parent, "collection": path}
        common = dict(
            vendor_id=0x3837,
            product_id=0x100C,
            product_string="MCHOSE A5 V2 Ultra",
            physical_id=parent,
            a5v2_descriptor_complete=True,
            a5v2_topology=proof,
        )
        infos = [
            dict(
                common,
                path=path.encode(),
                usage_page=0xFF01,
                usage=1,
                feature_report_length=65,
                feature_report_sizes={"17": 21, "18": 65},
                feature_report_proof="descriptor",
            ),
            dict(common, path=cfu.encode(), usage_page=0xFF0B, usage=0x104),
        ]
        payload = (0x3837).to_bytes(2, "little") + (0x4021).to_bytes(2, "little") + bytes([1, 2, 3, 4, 0x09, 88, 0])
        frame65 = bytes([0x11, 0xF9]) + bytes(b ^ 0xFF for b in payload) + bytes(65 - 13)

        class FakeDev:
            def __init__(self):
                self.sent = []

            def open_path(self, p):
                pass

            def send_feature_report(self, data):
                self.sent.append(bytes(data))
                return len(data)

            def get_feature_report(self, rid, n):
                return frame65

            def close(self):
                pass

        dev = FakeDev()
        prov = mchose.MchoseProvider()
        with patch.object(mchose.hidlist, "enumerate", side_effect=lambda v: infos if v == 0x3837 else []), \
             patch.object(mchose.hid, "device", return_value=dev), \
             patch.object(mchose.processes, "running", return_value=frozenset()), \
             patch.object(mchose.time, "sleep"):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].charging),
                         ("MCHOSE A5 V2 Ultra", 88, False))
        self.assertEqual(len(dev.sent), 2)
        self.assertTrue(all(f[0] == 0x11 and len(f) == 65 for f in dev.sent))

    def test_mchose_s9_pro_blk_p1_zero_io_and_projected_diagnostic(self):
        """#1766: official M HUB FIXED_P1 models (S9 PRO/G9/V9) skip I/O and project clear reason."""
        info = {
            "vendor_id": 0x291D,
            "product_id": 0x385D,
            "product_string": "MCHOSE S9 PRO",
            "physical_id": r"pnp:usb\vid_291d&pid_385d\s9",
            "path": rb"\\?\hid#vid_291d&pid_385d&mi_03#s9",
            "usage_page": 0xFF90,
            "usage": 0x0001,
            "input_report_length": 64,
            "output_report_length": 64,
        }
        prov = mchose_headset.MchoseHeadsetProvider()
        with patch.object(mchose_headset.hidlist, "enumerate", side_effect=lambda v: [info] if v == 0x291D else []), \
             patch.object(mchose_headset.hid, "device", side_effect=AssertionError("must not open BLK P1")):
            self.assertEqual(prov.poll(), [])
        filtered = diag_proj.filter_provider_diagnostics("mchose_headset", prov.diagnostics())
        self.assertEqual(filtered, ["官方驱动确认该型号（BLK P1）不支持电量读取"])
        health = {"state": "unavailable"}
        diag_proj.apply_reader_diagnostics(health, "mchose_headset", [], filtered, [])
        self.assertEqual(health["diagnosticSummary"], "官方驱动确认该型号（BLK P1）不支持电量读取")


class KeychronUltraLink8KTests(unittest.TestCase):
    def test_keychron_d028_prefers_ffc1_output_and_parses_b4_charging_and_b6(self):
        """#1767: 3434:D028 uses proven FFC1:0001 Output 0xB3 and parses B4/B6 replies."""
        mouse_col = {
            "vendor_id": 0x3434,
            "product_id": 0xD028,
            "usage_page": 0x0001,
            "usage": 0x0002,
            "interface_number": 0,
            "path": rb"\\?\hid#vid_3434&pid_d028&mi_00#mouse",
        }
        ffc1_col = {
            "vendor_id": 0x3434,
            "product_id": 0xD028,
            "usage_page": 0xFFC1,
            "usage": 0x0001,
            "interface_number": 2,
            "path": rb"\\?\hid#vid_3434&pid_d028&mi_02#ffc1",
            "input_report_length": 64,
            "output_report_length": 64,
            "input_report_sizes": {"180": 64},
            "output_report_sizes": {"179": 64},
        }
        b4_charging = [0xB4, 0x06] + [0] * 18 + [0x80 | 74] + [0] * 43
        b6_status = [0xB6, 0xE2, 0x01, 0x01, 0x00, 62] + [0] * 58

        for reply_frame, exp_level, exp_chg in (
            (b4_charging, 74, True),
            (b6_status, 62, False),
        ):
            written = []

            class FakeDev:
                def open_path(self, p):
                    self.opened = p

                def set_nonblocking(self, v):
                    pass

                def write(self, data):
                    written.append(list(data))
                    return len(data)

                def send_feature_report(self, data):
                    raise AssertionError("FFC1:0001 must use Output write, not Feature report")

                def read(self, n, timeout=0):
                    return reply_frame if written else []

                def close(self):
                    pass

            prov = keychron.KeychronProvider()
            with self.subTest(reply_id=reply_frame[0]), \
                 patch.object(keychron.hidlist, "enumerate", return_value=[mouse_col, ffc1_col]), \
                 patch.object(keychron.hid, "device", return_value=FakeDev()):
                statuses = prov.poll()
                self.assertEqual(len(statuses), 1)
                st = statuses[0]
                self.assertEqual((st.name, st.level, st.charging, st.charging_known, st.kind),
                                 ("Keychron Ultra-Link 8K", exp_level, exp_chg, True, "mouse"))
                self.assertEqual(written[0][:2], [0xB3, 0x06])

        # Missing FFC1 / interface 4 must NOT fall back to mouse collection and must project diagnostic.
        prov2 = keychron.KeychronProvider()
        with patch.object(keychron.hidlist, "enumerate", return_value=[mouse_col]), \
             patch.object(keychron.hid, "device", side_effect=AssertionError("must not open mouse")):
            self.assertEqual(prov2.poll(), [])
        self.assertEqual(server.reader_diagnostics(prov2), ["FFC1:0001 vendor collection missing: nothing sent"])
        self.assertIn("keychron", diag_proj.FIXED_FIRST_DIAGNOSTIC_PROVIDERS)

    def test_keychron_short_or_failed_writes_keep_retries_and_ignore_malformed_inventory(self):
        ffc1_col = {
            "vendor_id": 0x3434,
            "product_id": 0xD028,
            "interface_number": 4,
            "usage_page": 0xFFC1,
            "usage": 0x0001,
            "output_report_length": 64,
            "input_report_length": 64,
            "output_report_sizes": {"179": 64},
            "input_report_sizes": {"180": 64},
            "path": b"\\\\?\\hid#vid_3434&pid_d028&mi_04#ffc1",
        }
        # 1) Output short/failed write: no read, but the 3 attempts are kept (as before #3012)
        for bad_ret in (0, -1, 10, None):
            writes = [0]
            reads = [0]

            class ShortOutDev:
                def open_path(self, p):
                    pass

                def set_nonblocking(self, flag):
                    pass

                def write(self, data):
                    writes[0] += 1
                    return bad_ret

                def read(self, n, timeout=0):
                    if timeout:
                        reads[0] += 1
                    return []

                def close(self):
                    pass

            prov = keychron.KeychronProvider()
            with self.subTest(bad_ret=bad_ret), \
                 patch.object(keychron.hidlist, "enumerate", return_value=[ffc1_col]), \
                 patch.object(keychron.hid, "device", return_value=ShortOutDev()), \
                 patch.object(keychron.time, "sleep"):
                self.assertEqual(prov.poll(), [])
            self.assertEqual(writes[0], keychron.ATTEMPTS)
            self.assertEqual(reads[0], 0)

        # 2) Write exception retries on the next attempt
        writes_err = [0]

        class ErrOutDev:
            def open_path(self, p):
                pass

            def set_nonblocking(self, flag):
                pass

            def write(self, data):
                writes_err[0] += 1
                raise OSError("write failed")

            def read(self, n, timeout=0):
                return []

            def close(self):
                pass

        prov_err = keychron.KeychronProvider()
        with patch.object(keychron.hidlist, "enumerate", return_value=[ffc1_col]), \
             patch.object(keychron.hid, "device", return_value=ErrOutDev()), \
             patch.object(keychron.time, "sleep"):
            self.assertEqual(prov_err.poll(), [])
        self.assertEqual(writes_err[0], keychron.ATTEMPTS)

        # 3) Feature short write is logged; the status report is still read each attempt
        feat_col = {
            "vendor_id": 0x3434,
            "product_id": 0xD048,
            "feature_report_length": 64, "feature_report_sizes": {"179": 64},
            "interface_number": 4,
            "usage_page": None,
            "usage": None,
            "path": b"\\\\?\\hid#vid_3434&pid_d048&mi_04#feat",
        }
        feat_sends = [0]
        feat_reads = [0]

        class ShortFeatDev:
            def open_path(self, p):
                pass

            def send_feature_report(self, data):
                feat_sends[0] += 1
                return 8

            def read(self, n, timeout=0):
                feat_reads[0] += 1
                return []

            def close(self):
                pass

        bad_entries = [None, {"product_id": "d048", "path": b"x"}, {"product_id": 0xD048, "path": b""}]
        prov_feat = keychron.KeychronProvider()
        with patch.object(keychron.hidlist, "enumerate", return_value=bad_entries + [feat_col]), \
             patch.object(keychron.hid, "device", return_value=ShortFeatDev()), \
             patch.object(keychron.time, "sleep"):
            self.assertEqual(prov_feat.poll(), [])
        self.assertEqual(feat_sends[0], keychron.ATTEMPTS)
        self.assertEqual(feat_reads[0], keychron.ATTEMPTS)


class LunafuryLuna33Tests(unittest.TestCase):
    def test_luna33_0033_and_0032_read_and_indexed(self):
        """#1432: 373E:0033 LUNA33 8K & 373E:0032 wired via official XVI 0x83 Feature 0."""
        reply = bytes([0x00, 0xA1, 0x00, 0x00, 0x02, 0x00, 0x83, 0x00, 81]) + bytes(56)

        class FakeDev:
            def open_path(self, p):
                pass

            def send_feature_report(self, data):
                return len(data)

            def get_feature_report(self, rid, n):
                return reply

            def close(self):
                pass

        for pid, expected_name in ((0x0033, "Lunafury LUNA33 8K"), (0x0032, "Lunafury LUNA33")):
            info = {
                "vendor_id": 0x373E,
                "product_id": pid,
                "usage_page": 0xFFFF,
                "usage": 0x0001,
                "physical_id": rf"pnp:usb\vid_373e&pid_{pid:04x}\luna",
                "path": rf"\\?\hid#vid_373e&pid_{pid:04x}&mi_01#luna".encode(),
                "feature_report_length": 65,
                "feature_report_sizes": {"0": 65},
            }
            prov = lunafury.LunafuryProvider()
            with self.subTest(pid=pid), \
                 patch.object(lunafury.hidlist, "enumerate", return_value=[info]), \
                 patch.object(lunafury.hid, "device", return_value=FakeDev()), \
                 patch.object(lunafury.time, "sleep"):
                statuses = prov.poll()
                self.assertEqual(len(statuses), 1)
                self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].charging),
                                 (expected_name, 81, False))

        idx = known_ids.build_index()
        luna_pids = {d["productId"] for d in idx["devices"] if d["provider"] == "lunafury"}
        self.assertTrue({0x0032, 0x0033, 0x0054, 0x0084, 0x0086}.issubset(luna_pids))


if __name__ == "__main__":
    unittest.main()

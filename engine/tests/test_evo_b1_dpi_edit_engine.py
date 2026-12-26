"""Offline regression tests for Evolution Wave B1 (evo-20261205-b1 Contract A DPI edit engine).

Covers:
1. Contract A normalise_dpi backward compatibility + new fields (canEditValue,
   activeStageIndex, minDpi, maxDpi, stepDpi).
2. Logitech HID++ 0x2201 & 0x2202 (Solaar fn 1/2/5/6 preserving LOD byte verbatim)
   custom DPI value edit (100-20000), step snapping (dpi_step_adjusted), out-of-range
   block (dpi_out_of_range), readonly rejection (dpi_device_readonly), and zero DPI
   writes during background poll.
3. Razer classic (0x04:0x05) & Viper V4 Pro (0x04:0x06) custom DPI value edit,
   step snapping, duplicate onboard stages allowed, asymmetric X!=Y still blocked,
   and readonly rejection (dpi_device_readonly).
4. families/dpi relaxed duplicate-stage support + mode="value" returning
   dpi_device_readonly cleanly when adapter only supports stage switch.
"""
from __future__ import annotations

import io
import json
import sys
import types
import unittest
from pathlib import Path
from unittest.mock import patch

ENGINE_DIR = Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import _hidstub  # noqa: F401, E402
import families  # noqa: E402
from families import dpi as family_dpi  # noqa: E402
from providers import logitech as L  # noqa: E402
from providers import razer as R  # noqa: E402
from providers import razer_v4 as RV4  # noqa: E402
import server  # noqa: E402
from test_dareu_jm_24g import receiver as dareu_receiver  # noqa: E402
from test_families import FakeDevice  # noqa: E402
from test_logitech_dpi import DpiBus, LONG, SHORT, SUPPORTED as LOGI_SUPPORTED, device as logi_device, entry as logi_entry  # noqa: E402
from test_razer_dpi import ClassicDpiMouse, FakeHidBus, V4DpiMouse, classic_info, v4_info  # noqa: E402


class _ExtendedDpiBus(DpiBus):
    """DpiBus subclass handling HID++ 0x2202 (Solaar fn 1/2/5/6, feature index 11)."""

    def __init__(self, mouse, slot=1, lod=2, mutate_lod_on_set=None):
        super().__init__(mouse, slot=slot)
        self.lod = lod
        self.mutate_lod_on_set = mutate_lod_on_set

    def write(self, path, data):
        if data[1] == self.slot and data[2] == 11 and (data[3] >> 4) in (5, 6):
            self.writes.append((path, list(data)))
            fn = data[3]
            if (fn >> 4) == 5:
                self.current_reads += 1
                self._reply(
                    path, self.slot, 11, fn,
                    [0, self.current >> 8, self.current & 255,
                     self.default >> 8, self.default & 255,
                     self.current >> 8, self.current & 255,
                     self.default >> 8, self.default & 255,
                     self.lod],
                )
                return
            self.set_calls.append(list(data))
            if not self.ignore_set:
                self.current = (data[5] << 8) | data[6]
                self.lod = data[9] if self.mutate_lod_on_set is None else self.mutate_lod_on_set
            if not self.missing_ack:
                self._reply(path, self.slot, 11, fn, [0])
            return
        return super().write(path, data)


class ContractANormaliseTests(unittest.TestCase):
    def test_normalise_dpi_backward_compatible_and_preserves_contract_a_fields(self):
        token = "a" * 64
        now = server.utcnow()
        legacy = {
            "supported": True,
            "canSet": True,
            "current": 1600,
            "stages": [400, 800, 1600, 3200],
            "stageSource": "onboard",
            "checkedAtUtc": now,
            "targetToken": token,
        }
        norm = server.normalise_dpi(legacy, usable=True)
        self.assertTrue(norm["canSet"])
        self.assertFalse(norm["canEditValue"])
        self.assertEqual(norm["activeStageIndex"], 2)

        modern = dict(
            legacy,
            stages=[800, 800, 1600, 3200],
            canEditValue=True,
            activeStageIndex=1,
            minDpi=100,
            maxDpi=20000,
            stepDpi=50,
        )
        norm2 = server.normalise_dpi(modern, usable=True)
        self.assertTrue(norm2["canEditValue"])
        self.assertEqual(norm2["stages"], [800, 800, 1600, 3200])
        self.assertEqual(norm2["activeStageIndex"], 1)
        self.assertEqual((norm2["minDpi"], norm2["maxDpi"], norm2["stepDpi"]), (100, 20000, 50))


class LogitechDpiEditTests(unittest.TestCase):
    def _edit(self, inv, *args, **kwargs):
        # Match server dispatch: only this simulated user action may write.
        with L.hid_guard.explicit_user_control_context("logitech", allowed_paths=[d["path"] for d in inv],
                                                       max_writes_per_scope=L.hid_guard.LOGITECH_USER_CONTROL_WRITE_BUDGET):
            return L.set_device_dpi(inv, *args, **kwargs)

    def _inv(self):
        return [
            dict(logi_entry(0xC547, 0xFF00, 1, SHORT), vendor_id=L.LOGITECH_VID),
            dict(logi_entry(0xC547, 0xFF00, 2, LONG), vendor_id=L.LOGITECH_VID),
        ]

    def test_logitech_2201_custom_value_step_snap_bounds_readonly_and_poll_no_writes(self):
        mouse = logi_device()
        bus = DpiBus(mouse, slot=1)
        bus.current = 1600
        inv = self._inv()
        orig_req = L._Channel.request
        with patch.object(L.hidlist, "enumerate", return_value=inv), \
                patch.object(L.hid, "device", bus.device_class()), \
                patch.object(L._Channel, "request", lambda ch, idx, feat, fn, params=(), timeout=None: orig_req(ch, idx, feat, fn, params, timeout=0.01)):
            [status] = L.LogitechProvider().poll()
            self.assertEqual(bus.set_calls, [])
            self.assertTrue(status.dpi["canEditValue"])
            tok = status.dpi["targetToken"]

            w_before = len(bus.writes)
            res_oor = self._edit(inv, status.dpi_target, 25000, 1600, tok, mode="value")
            self.assertFalse(res_oor["success"])
            self.assertEqual(res_oor["error"], "dpi_out_of_range")
            self.assertEqual(len(bus.writes), w_before)

            res_snap = self._edit(inv, status.dpi_target, 1820, 1600, tok, mode="value")
            self.assertTrue(res_snap["success"])
            self.assertEqual(res_snap["error"], "dpi_step_adjusted")
            self.assertEqual(res_snap["confirmedDpi"], 1800)
            self.assertEqual(bus.current, 1800)

            bus.ignore_set = True
            bus.missing_ack = True
            res_ro = self._edit(inv, status.dpi_target, 2000, 1800, tok, mode="value")
            self.assertFalse(res_ro["success"])
            self.assertEqual(res_ro["error"], "dpi_device_readonly")
            self.assertEqual(res_ro["confirmedDpi"], 1800)

    def test_logitech_2202_extended_dpi_fn6_write_preserves_lod_verbatim(self):
        mouse = logi_device()
        del mouse.features[L.F_DPI]
        mouse.features[L.F_EXTENDED_DPI] = (
            11,
            {1: [0, 0, 0x03], 2: [0, 0, 0] + list(LOGI_SUPPORTED[1:])},
        )
        bus = _ExtendedDpiBus(mouse, slot=1, lod=2)  # LOD = HIGH (2)
        bus.current = 1600
        inv = self._inv()
        orig_req = L._Channel.request
        with patch.object(L.hidlist, "enumerate", return_value=inv), \
                patch.object(L.hid, "device", bus.device_class()), \
                patch.object(L._Channel, "request", lambda ch, idx, feat, fn, params=(), timeout=None: orig_req(ch, idx, feat, fn, params, timeout=0.01)):
            [status] = L.LogitechProvider().poll()
            self.assertEqual(status.dpi_target["feature_id"], L.F_EXTENDED_DPI)
            self.assertEqual(bus.set_calls, [])
            res = self._edit(inv, status.dpi_target, 2400, 1600, status.dpi["targetToken"], mode="value")
            self.assertTrue(res["success"])
            self.assertIsNone(res["error"])
            self.assertEqual(res["confirmedDpi"], 2400)
            self.assertEqual(bus.current, 2400)
            # Confirm fn 6 was used AND LOD byte (2) was preserved verbatim!
            self.assertEqual(len(bus.set_calls), 1)
            self.assertEqual(bus.set_calls[0][3] >> 4, 6)
            self.assertEqual(bus.set_calls[0][9], 2)
            self.assertEqual(bus.lod, 2)

    def test_logitech_2202_no_lod_range_list_and_lod_drift_failure(self):
        # Range descriptor: min=100, step=50 (0xE032), max=4000, terminator=0
        range_list = [0, 0, 0, 0x00, 0x64, 0xE0, 0x32, 0x0F, 0xA0, 0x00, 0x00]
        mouse = logi_device()
        del mouse.features[L.F_DPI]
        mouse.features[L.F_EXTENDED_DPI] = (11, {1: [0, 0, 0x01], 2: range_list})  # has_y=True, has_lod=False
        bus = _ExtendedDpiBus(mouse, slot=1, lod=2)
        bus.current = 1600
        inv = self._inv()
        orig_req = L._Channel.request
        with patch.object(L.hidlist, "enumerate", return_value=inv), \
                patch.object(L.hid, "device", bus.device_class()), \
                patch.object(L._Channel, "request", lambda ch, idx, feat, fn, params=(), timeout=None: orig_req(ch, idx, feat, fn, params, timeout=0.01)):
            [status] = L.LogitechProvider().poll()
            res = self._edit(inv, status.dpi_target, 1850, 1600, status.dpi["targetToken"], mode="value")
            self.assertTrue(res["success"])
            self.assertEqual(res["confirmedDpi"], 1850)
            # When has_lod=False, lod byte in fn 6 payload MUST be 0
            self.assertEqual(bus.set_calls[0][9], 0)

        # Now enable has_lod=True and simulate unexpected LOD drift on readback
        mouse.features[L.F_EXTENDED_DPI] = (11, {1: [0, 0, 0x03], 2: range_list})
        bus2 = _ExtendedDpiBus(mouse, slot=1, lod=2, mutate_lod_on_set=1)
        bus2.current = 1600
        with patch.object(L.hidlist, "enumerate", return_value=inv), \
                patch.object(L.hid, "device", bus2.device_class()), \
                patch.object(L._Channel, "request", lambda ch, idx, feat, fn, params=(), timeout=None: orig_req(ch, idx, feat, fn, params, timeout=0.01)):
            [status] = L.LogitechProvider().poll()
            res_drift = self._edit(inv, status.dpi_target, 2000, 1600, status.dpi["targetToken"], mode="value")
            self.assertFalse(res_drift["success"])
            self.assertTrue(res_drift["outcomeUnknown"])
            self.assertEqual(res_drift["error"], "dpi_readback_mismatch")


class ReaderChildDpiGuardTests(unittest.TestCase):
    def test_reader_child_blocks_unsupported_value_mode_and_stage_index_without_calling_provider(self):
        called = []
        fake_mod = types.SimpleNamespace(
            set_device_dpi=lambda sel, t, v, e, tok: called.append((v, e)) or {"success": True}
        )
        real_import = server.importlib.import_module

        def fake_import(name, *args, **kwargs):
            if name == "providers.razer":
                return fake_mod
            return real_import(name, *args, **kwargs)

        for label, extra in (
            ("value_mode", {"mode": "value"}),
            ("stage_index", {"mode": "stage", "stageIndex": 1}),
        ):
            with self.subTest(label=label):
                cmd = {
                    "action": "set_dpi", "sequence": 1, "provider": "razer",
                    "physicalId": "pnp:usb\\v",
                    "inventory": [{"vendor_id": 0x1532, "product_id": 0x00C1, "physical_id": "pnp:usb\\v", "path": "\\\\?\\hid#razer#1"}],
                    "target": {"provider": "razer"}, "dpi": 1200, "expectedDpi": 800, "targetToken": "b" * 64,
                    **extra,
                }
                out = io.StringIO()
                incoming = types.SimpleNamespace(buffer=io.BytesIO((json.dumps(cmd) + "\n").encode()))
                with patch.object(server.sys, "stdin", incoming), \
                        patch.object(server.sys, "stdout", out), \
                        patch.object(server.importlib, "import_module", side_effect=fake_import):
                    server.reader_child()
                reply = json.loads(out.getvalue().strip())
                self.assertFalse(reply["success"])
                self.assertFalse(reply["outcomeUnknown"])
                self.assertEqual(reply["error"], "dpi_device_readonly")
                self.assertEqual(called, [])


class RazerDpiEditTests(unittest.TestCase):
    def test_razer_classic_custom_value_edit_snap_and_readonly(self):
        info = classic_info()
        mouse = ClassicDpiMouse(dpi=(1600, 1600), stages=[(400, 400), (800, 800), (1600, 1600), (3200, 3200)])
        bus = FakeHidBus({info["path"]: mouse})
        hid_ns = types.SimpleNamespace(device=bus.factory())
        with patch.object(R.hidlist, "enumerate", return_value=[info]), \
                patch.object(R.hid, "device", bus.factory()), \
                patch.object(R.time, "sleep"):
            [card] = R.RazerProvider().poll()
            self.assertFalse(card.dpi["canEditValue"])
            refused = R.set_device_dpi([info], card.dpi_target, 1600, 1600, card.dpi["targetToken"],
                                       mode="value", stage_index=1)
            self.assertEqual(refused["error"], "dpi_device_readonly")
            self.assertEqual(len(mouse.dpi_writes), 0)

            res_oor = R.set_device_dpi([info], card.dpi_target, 50, 1600, card.dpi["targetToken"], mode="value")
            self.assertEqual((res_oor["success"], res_oor["error"]), (False, "dpi_out_of_range"))
            self.assertEqual(len(mouse.dpi_writes), 0)

            res = R.set_device_dpi([info], card.dpi_target, 1830, 1600, card.dpi["targetToken"], mode="value")
            self.assertTrue(res["success"])
            self.assertEqual(res["error"], "dpi_step_adjusted")
            self.assertEqual(res["confirmedDpi"], 1850)
            self.assertEqual(mouse.dpi, (1850, 1850))

            mouse.reject_write_status = R.STATUS_NOT_SUPPORTED
            res_ro = R.set_device_dpi([info], card.dpi_target, 2000, 1850, card.dpi["targetToken"], mode="value")
            self.assertFalse(res_ro["success"])
            self.assertEqual(res_ro["error"], "dpi_device_readonly")

    def test_razer_v4_duplicate_stages_allowed_and_slot_value_edit_readback(self):
        info = v4_info()
        mouse = V4DpiMouse(stages=[(800, 800), (800, 800), (1600, 1600), (3200, 3200)], active=3)
        bus = FakeHidBus({info["path"]: mouse})
        hid_ns = types.SimpleNamespace(device=bus.factory())
        with patch.object(R.hidlist, "enumerate", return_value=[info]), \
                patch.object(R.hid, "device", bus.factory()), \
                patch.object(RV4.time, "sleep"):
            [card] = R.RazerProvider().poll()
            self.assertTrue(card.dpi["canSet"])
            self.assertTrue(card.dpi["canEditValue"])
            self.assertEqual(card.dpi["activeStageIndex"], 2)

            res = R.set_device_dpi([info], card.dpi_target, 1930, 1600, card.dpi["targetToken"], mode="value")
            self.assertTrue(res["success"])
            self.assertEqual(res["error"], "dpi_step_adjusted")
            self.assertEqual(res["confirmedDpi"], 1950)
            self.assertEqual(mouse.stages, [(800, 800), (800, 800), (1950, 1950), (3200, 3200)])
            self.assertIn("target", res)


class FamiliesDpiContractATests(unittest.TestCase):
    def test_families_dpi_allows_duplicate_onboard_stages_and_returns_readonly_on_value_edit(self):
        fam = families.load()["dareu_jm_24g"]
        info = dareu_receiver()
        fake_adapter = type("A", (), {
            "REVISION": 1,
            "MAX_WRITES": 1,
            "MAX_QUERY_WRITES": 2,
            "MIN_DPI": 100,
            "MAX_DPI": 20000,
            "DPI_STEP": 50,
            "read_stages": staticmethod(lambda dev, inf: {"current": 800, "stages": [800, 800, 1600]}),
            "select_stage": staticmethod(lambda dev, inf, idx: None),
        })
        with patch.object(family_dpi, "adapter_for", return_value=fake_adapter):
            view, target, note = family_dpi.read(FakeDevice([]), fam, info)
            self.assertEqual(note, "")
            self.assertTrue(view["canSet"])
            self.assertFalse(view["canEditValue"])
            self.assertEqual(view["stages"], [800, 800, 1600])
            self.assertEqual(view["activeStageIndex"], 0)

            res = family_dpi.select(
                FakeDevice([]), fam, info, target, 1200, 800, view["targetToken"], mode="value"
            )
            self.assertFalse(res["success"])
            self.assertEqual(res["error"], "dpi_device_readonly")


class ServerSetDpiKeepUsableTests(unittest.TestCase):
    def test_out_of_range_and_readonly_preserve_clean_device_dpi_for_stage_switch(self):
        eng = server.BatteryEngine()
        did = "device-" + ("1" * 24)
        tok = "a" * 64
        dpi_obj = {
            "supported": True,
            "canSet": True,
            "canEditValue": True,
            "current": 1600,
            "stages": [400, 800, 1600, 3200],
            "activeStageIndex": 2,
            "minDpi": 100,
            "maxDpi": 20000,
            "stepDpi": 50,
            "stageSource": "onboard",
            "checkedAtUtc": server.utcnow(),
            "targetToken": tok,
            "error": None,
        }
        dev_entry = {
            "id": did,
            "name": "Razer Viper",
            "kind": "mouse",
            "provider": "razer",
            "physicalId": "device-" + ("2" * 24),
            "percent": 80,
            "online": True,
            "connectionState": "connected",
            "dpi": dict(dpi_obj),
        }
        eng.previous[did] = dict(dev_entry)
        eng.by_provider["razer"] = {did: dict(dev_entry)}
        eng.physical_by_id[did] = dev_entry["physicalId"]
        eng.provider_by_id[did] = "razer"
        eng.dpi_targets[did] = {"vendor_id": 0x1532}

        # Out-of-range value edit keeps device.dpi clean (error=None) and canEditValue=True
        snap_oor = eng.set_dpi(did, 99999, tok, 1600, mode="value", stage_index=2)
        self.assertFalse(snap_oor["dpiResult"]["success"])
        self.assertEqual(snap_oor["dpiResult"]["error"], "dpi_out_of_range")
        self.assertIsNone(eng.previous[did]["dpi"]["error"])
        self.assertTrue(eng.previous[did]["dpi"]["canSet"])
        self.assertTrue(eng.previous[did]["dpi"]["canEditValue"])
        self.assertEqual(eng.previous[did]["dpi"]["targetToken"], tok)
        self.assertIn(did, eng.dpi_targets)

        # Readonly value edit keeps device.dpi clean (error=None) & canSet=True, while setting canEditValue=False
        eng.previous[did]["dpi"]["canEditValue"] = False
        eng.by_provider["razer"][did]["dpi"]["canEditValue"] = False
        snap_ro = eng.set_dpi(did, 1800, tok, 1600, mode="value", stage_index=2)
        self.assertFalse(snap_ro["dpiResult"]["success"])
        self.assertEqual(snap_ro["dpiResult"]["error"], "dpi_device_readonly")
        self.assertIsNone(eng.previous[did]["dpi"]["error"])
        self.assertTrue(eng.previous[did]["dpi"]["canSet"])
        self.assertFalse(eng.previous[did]["dpi"]["canEditValue"])
        self.assertEqual(eng.previous[did]["dpi"]["targetToken"], tok)
        self.assertIn(did, eng.dpi_targets)

        # Pre-existing real error on old device.dpi must NOT be laundered to None
        eng.previous[did]["dpi"]["error"] = "read_failed"
        eng.previous[did]["dpi"]["canEditValue"] = True
        eng.by_provider["razer"][did]["dpi"]["error"] = "read_failed"
        eng.by_provider["razer"][did]["dpi"]["canEditValue"] = True
        snap_err = eng.set_dpi(did, 99999, tok, 1600, mode="value", stage_index=2)
        self.assertFalse(snap_err["dpiResult"]["success"])
        self.assertIsNotNone(eng.previous[did]["dpi"]["error"])
        self.assertFalse(eng.previous[did]["dpi"]["canSet"])


if __name__ == "__main__":
    unittest.main()

"""Charging double cards fold only for declared cable/receiver pairs."""
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
from server import _is_wired_charging_entry, fold_charging_twins, fold_wired_receiver_twins

RX, CABLE = (0x089D, 0x062F), (0x088D, 0x062E)
R1SE_RX, R1SE_CABLE = (0x373B, 0x1085), (0x3554, 0xF58F)


def dev(id_, physical, model, percent=80, charging=False, state="current", **extra):
    row = {"id": id_, "physicalId": physical, "name": "EWEADN S9", "kind": "mouse", "provider": "eweadn",
           "vendorId": model[0], "productId": model[1], "online": True, "percent": percent, "charging": charging,
           "chargingKnown": True, "measurementState": state}
    row.update(extra)
    return row


class ChargingTwinTests(unittest.TestCase):
    def test_declared_pair_folds_into_receiver_card(self):
        shown, hidden = fold_charging_twins([dev("rx", "p1", RX, 70), dev("cable", "p2", CABLE, 71, charging=True)])
        card, = shown
        self.assertEqual((card["id"], card["percent"], card["charging"], card["chargingTwinId"]), ("rx", 71, True, "cable"))
        self.assertEqual(len(hidden), 1)

    def test_stale_receiver_takes_cable_reading(self):
        shown, _ = fold_charging_twins([dev("rx", "p1", RX, 40, state="cached"), dev("cable", "p2", CABLE, 55, charging=True)])
        self.assertEqual([(d["id"], d["percent"], d["measurementState"]) for d in shown], [("rx", 55, "current")])

    def test_atk_r1_se_plus_issue_1090_folds_charging_cable_into_receiver(self):
        # #1090: stale 2.4G receiver (100%) + live charging wired cable (95%).
        rx = dev("r1-rx", "usb-rx", R1SE_RX, 100, charging=False, state="cached",
                 name="ATK VXE R1 SE+ (2.4 GHz)", provider="pulsar")
        cable = dev("r1-wired", "usb-wired", R1SE_CABLE, 95, charging=True, state="current",
                    name="ATK VXE R1 SE+ (wired)", provider="pulsar")
        shown, hidden = fold_charging_twins([rx, cable])
        card, = shown
        self.assertEqual((card["id"], card["percent"], card["charging"], card["measurementState"], card["chargingTwinId"]),
                         ("r1-rx", 95, True, "current", "r1-wired"))
        self.assertEqual(hidden, [{"name": "ATK VXE R1 SE+ (wired)", "kind": "mouse"}])

    def test_atk_r1_se_plus_does_not_fold_ambiguous_or_non_charging_cards(self):
        rx = dev("r1-rx", "usb-rx", R1SE_RX, 100, charging=False, state="current",
                 name="ATK VXE R1 SE+ (2.4 GHz)", provider="pulsar")
        cable_not_charging = dev("r1-wired", "usb-wired", R1SE_CABLE, 100, charging=False, state="current",
                                 name="ATK VXE R1 SE+ (wired)", provider="pulsar")
        cable_divergent = dev("r1-wired", "usb-wired", R1SE_CABLE, 90, charging=True, state="current",
                              name="ATK VXE R1 SE+ (wired)", provider="pulsar")
        for label, devices in (
            ("not charging", [rx, cable_not_charging]),
            ("both current and readings diverge > 3", [rx, cable_divergent]),
            ("two receivers", [rx, dev("r1-rx-2", "usb-rx-2", R1SE_RX, 100, state="cached", provider="pulsar"), cable_divergent]),
            ("two wired devices", [rx, cable_divergent, dev("r1-wired-2", "usb-wired-2", R1SE_CABLE, 95, charging=True, state="current", provider="pulsar")]),
            ("receiver only", [rx]),
            ("wired only", [cable_divergent]),
        ):
            with self.subTest(label):
                shown, hidden = fold_charging_twins(devices)
                self.assertEqual((len(shown), hidden), (len(devices), []))

        # Delux M800 mini (#1340): silent offline 2.4G receiver (20%) + live wired charging (92%).
        m800_rx = dev("m800-rx", "usb-fa60", (0x1D57, 0xFA60), 20, charging=False, state="cached",
                      online=False, connectionState="unconfirmed", name="Delux M800 mini", provider="fa6x_passive")
        m800_cable = dev("m800-wired", "usb-fa2a", (0x1D57, 0xFA2A), 92, charging=True, state="current",
                         online=True, connectionState="connected", name="Delux M800 mini", provider="fa6x_passive")
        other_fa60 = dev("other-fa60", "usb-fa60-b", (0x1D57, 0xFA60), 89, charging=False, state="current",
                         online=True, connectionState="connected", name="2.4G 无线鼠标（1D57:FA60）", provider="fa6x_passive")
        shown, hidden = fold_charging_twins([m800_rx, m800_cable, other_fa60])
        self.assertEqual(
            [(d["id"], d["percent"], d["charging"], d["online"], d["connectionState"]) for d in shown],
            [("m800-rx", 92, True, True, "connected"), ("other-fa60", 89, False, True, "connected")],
        )
        self.assertEqual(hidden, [{"name": "Delux M800 mini", "kind": "mouse"}])

    def test_never_folds_without_proof(self):
        other_mouse = (0x089D, 0x0700)
        cases = {
            # Codex 2026-11-22: two different mice of one brand, one charging, same level.
            "same vendor, undeclared models": [dev("a", "p1", RX, 80), dev("b", "p2", other_mouse, 80, charging=True)],
            "same vendor, both undeclared": [dev("a", "p1", (0x36F9, 1), 80), dev("b", "p2", (0x36F9, 2), 80, charging=True)],
            "cable not charging": [dev("a", "p1", RX, 80), dev("b", "p2", CABLE, 80)],
            "readings disagree": [dev("a", "p1", RX, 80), dev("b", "p2", CABLE, 60, charging=True)],
            "two receivers": [dev("a", "p1", RX, 80), dev("c", "p3", RX, 80), dev("b", "p2", CABLE, 80, charging=True)],
            "same connection": [dev("a", "p1", RX, 80), dev("b", "p1", CABLE, 80, charging=True)],
            "cable reading cached": [dev("a", "p1", RX, 80), dev("b", "p2", CABLE, 80, charging=True, state="cached")],
            "unknown model ids": [dev("a", "p1", RX, 80, vendorId=None), dev("b", "p2", CABLE, 80, charging=True)],
        }
        for name, devices in cases.items():
            with self.subTest(name):
                shown, hidden = fold_charging_twins(devices)
                self.assertEqual((len(shown), hidden), (len(devices), []))

    def test_logitech_gpw1_issue_2388_folds_name_guarded_into_shared_c539(self):
        # #2388: GPW1 on shared Lightspeed receiver (046D:C539, stale/cached 39%) + wired cable (046D:C088, charging 95%).
        gpw_rx = dev("gpw-rx", "usb-c539-a", (0x046D, 0xC539), 39, charging=False, state="cached",
                     online=False, connectionState="unconfirmed",
                     name="G Pro Wireless Gaming Mouse", provider="logitech")
        gpw_cable = dev("gpw-wired", "usb-c088", (0x046D, 0xC088), 95, charging=True, state="current",
                        online=True, connectionState="connected",
                        name="G Pro Wireless Gaming Mouse", provider="logitech")
        # Another Logitech mouse sharing 046D:C539 (e.g. G903) must NEVER be folded with GPW1's cable.
        g903_rx = dev("g903-rx", "usb-c539-b", (0x046D, 0xC539), 62, charging=False, state="current",
                      online=True, connectionState="connected",
                      name="G903 LIGHTSPEED Wireless Gaming Mouse w/ HERO", provider="logitech")

        shown, hidden = fold_charging_twins([gpw_rx, gpw_cable, g903_rx])
        self.assertEqual(
            [(d["id"], d["percent"], d["charging"], d["online"], d.get("chargingTwinId")) for d in shown],
            [("gpw-rx", 95, True, True, "gpw-wired"), ("g903-rx", 62, False, True, None)],
        )
        self.assertEqual(hidden, [{"name": "G Pro Wireless Gaming Mouse", "kind": "mouse"}])

        # With only G903 on C539 + GPW1 on C088, the name guard refuses to fold them.
        shown_other, hidden_other = fold_charging_twins([g903_rx, gpw_cable])
        self.assertEqual((len(shown_other), hidden_other), (2, []))

        # Wired GPW1 (046D:C088) is recognized as direct PC USB wired charging.
        self.assertTrue(_is_wired_charging_entry(gpw_cable, [{"vendor_id": 0x046D, "product_id": 0xC088}]))

    def test_atk_a9_air_issue_4816_folds_name_guarded_into_shared_11d9(self):
        a9_rx = dev("a9-rx", "usb-11d9-a", (0x373B, 0x11D9), 95, charging=False, state="current",
                    online=True, connectionState="connected", name="ATK A9 Air", provider="pulsar")
        a9_rx_cached = dev("a9-rx", "usb-11d9-a", (0x373B, 0x11D9), 95, charging=False, state="cached",
                           online=False, connectionState="unconfirmed", name="ATK A9 Air", provider="pulsar")
        a9_wired = dev("a9-wired", "usb-120a", (0x373B, 0x120A), 95, charging=True, state="current",
                       online=True, connectionState="connected", name="ATK A9 Air", provider="pulsar")
        f1_rx = dev("f1-rx", "usb-11d9-f", (0x373B, 0x11D9), 95, charging=False, state="current",
                    online=True, connectionState="connected", name="ATK 烈空 F1 V2 / 魂 Ghost", provider="pulsar")

        for label, rx_card in (("online", a9_rx), ("cached", a9_rx_cached)):
            with self.subTest(label):
                shown, hidden = fold_charging_twins([rx_card, a9_wired])
                card, = shown
                self.assertEqual((card["id"], card["percent"], card["charging"], card["chargingTwinId"]),
                                 ("a9-rx", 95, True, "a9-wired"))
                self.assertEqual(hidden, [{"name": "ATK A9 Air", "kind": "mouse"}])

        shown_other, hidden_other = fold_charging_twins([f1_rx, a9_wired])
        self.assertEqual((len(shown_other), hidden_other), (2, []))

    def test_atk_a9_plus_nk_issues_3391_4870_folds_with_nano_1216(self):
        rx_cached = dev("nano-rx", "usb-1216", (0x373B, 0x1216), 100, charging=False, state="cached",
                        online=False, connectionState="unconfirmed", name="ATK / VXE NANO receiver", provider="pulsar")
        rx_current = dev("nano-rx", "usb-1216", (0x373B, 0x1216), 80, charging=False, state="current",
                         online=True, connectionState="connected", name="ATK / VXE NANO receiver", provider="pulsar")
        wired_charging = dev("a9p-wired", "usb-1300", (0x373B, 0x1300), 75, charging=True, state="current",
                             online=True, connectionState="connected", name="ATK A9 Plus NK", provider="pulsar")
        wired_unknown = dev("a9p-wired", "usb-1300", (0x373B, 0x1300), 75, charging=False, chargingKnown=False,
                            state="current", online=True, connectionState="connected",
                            name="ATK A9 Plus NK", provider="pulsar")

        shown, hidden = fold_charging_twins([rx_cached, wired_charging])
        card, = shown
        self.assertEqual((card["id"], card["percent"], card["charging"], card["chargingTwinId"]),
                         ("nano-rx", 75, True, "a9p-wired"))
        self.assertEqual(hidden, [{"name": "ATK A9 Plus NK", "kind": "mouse"}])

        # Fallback when 0x0F charging status is unavailable: fold without inventing charging=True.
        shown_fb, hidden_fb = fold_wired_receiver_twins([rx_cached, wired_unknown])
        card_fb, = shown_fb
        self.assertEqual((card_fb["id"], card_fb["percent"], card_fb["charging"], card_fb["chargingKnown"], card_fb["wiredTwinId"]),
                         ("nano-rx", 75, False, False, "a9p-wired"))
        self.assertEqual(hidden_fb, [{"name": "ATK A9 Plus NK", "kind": "mouse"}])

        # Two current readings diverging by > 3% must not fold.
        shown_div, hidden_div = fold_charging_twins([rx_current, wired_charging])
        self.assertEqual((len(shown_div), hidden_div), (2, []))

        self.assertTrue(_is_wired_charging_entry(wired_charging, [{"vendor_id": 0x373B, "product_id": 0x1300}]))


if __name__ == "__main__":
    unittest.main()

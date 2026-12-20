"""Regression tests for wired/receiver twin folding without fabricating charging (#3504)."""
from __future__ import annotations

import pathlib
import sys
import unittest

ENGINE_DIR = pathlib.Path(__file__).resolve().parents[1]
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import server  # noqa: E402


def _card(dev_id, vid, pid, name, physical_id, *, percent=79, state="current", online=True,
          charging=None, charging_known=False, kind="headset"):
    return {
        "id": dev_id,
        "name": name,
        "kind": kind,
        "provider": "families" if pid == 0x056E else "razer",
        "vendorId": vid,
        "productId": pid,
        "physicalId": physical_id,
        "percent": percent,
        "measurementState": state,
        "online": online,
        "fresh": state == "current" and online,
        "charging": charging,
        "chargingKnown": charging_known,
        "confirmedAtUtc": "2026-12-20T09:30:00Z",
        "measuredAtUtc": "2026-12-20T09:30:00Z",
        "queriedAtUtc": "2026-12-20T09:30:00Z",
        "chargingCheckedAtUtc": None,
        "sourceQuality": "direct" if state == "current" else "cached",
        "connectionState": "connected" if online else "unconfirmed",
    }


class WiredReceiverTwinFoldTests(unittest.TestCase):
    def test_blackshark_v2_hs_wired_folds_into_inactive_receiver_without_inventing_charging(self):
        rx = _card("rx-1", 0x1532, 0x0565, "Razer BlackShark V2 HS 2.4", "p-rx",
                   percent=66, state="cached", online=False, charging=None, charging_known=False)
        usb = _card("usb-1", 0x1532, 0x056E, "Razer BlackShark V2 HyperSpeed", "p-usb",
                    percent=79, state="current", online=True, charging=None, charging_known=False)
        out, suppressed = server.fold_wired_receiver_twins([rx, usb])
        self.assertEqual(len(out), 1)
        self.assertEqual(out[0]["id"], "rx-1")
        self.assertEqual(out[0]["name"], "Razer BlackShark V2 HS 2.4")
        self.assertEqual(out[0]["percent"], 79)
        self.assertTrue(out[0]["online"])
        self.assertTrue(out[0]["fresh"])
        self.assertEqual(out[0]["measurementState"], "current")
        self.assertIsNone(out[0]["charging"])
        self.assertFalse(out[0]["chargingKnown"])
        self.assertEqual(out[0]["wiredTwinId"], "usb-1")
        self.assertEqual(suppressed, [{"name": "Razer BlackShark V2 HyperSpeed", "kind": "headset"}])

    def test_two_current_headsets_never_fold(self):
        rx = _card("rx-1", 0x1532, 0x0565, "Razer BlackShark V2 HS 2.4", "p-rx",
                   percent=66, state="current", online=True)
        usb = _card("usb-1", 0x1532, 0x056E, "Razer BlackShark V2 HyperSpeed", "p-usb",
                    percent=79, state="current", online=True)
        out, suppressed = server.fold_wired_receiver_twins([rx, usb])
        self.assertEqual(len(out), 2)
        self.assertEqual(suppressed, [])

    def test_ambiguous_or_unpaired_cards_never_fold(self):
        rx = _card("rx-1", 0x1532, 0x0565, "Razer BlackShark V2 HS 2.4", "p-rx",
                   percent=66, state="cached", online=False)
        usb1 = _card("usb-1", 0x1532, 0x056E, "Razer BlackShark V2 HyperSpeed", "p-u1", percent=79)
        usb2 = _card("usb-2", 0x1532, 0x056E, "Razer BlackShark V2 HyperSpeed", "p-u2", percent=80)
        out, suppressed = server.fold_wired_receiver_twins([rx, usb1, usb2])
        self.assertEqual(len(out), 3)
        self.assertEqual(suppressed, [])

        out_only, sup_only = server.fold_wired_receiver_twins([usb1])
        self.assertEqual(len(out_only), 1)
        self.assertEqual(sup_only, [])


if __name__ == "__main__":
    unittest.main()

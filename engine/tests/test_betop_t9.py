import json
import sys
from pathlib import Path
from types import SimpleNamespace
import unittest
from unittest.mock import patch


ROOT = Path(__file__).resolve().parents[2]
ENGINE_DIR = ROOT / "engine"
if str(ENGINE_DIR) not in sys.path:
    sys.path.insert(0, str(ENGINE_DIR))

import hid_guard as HG
import known_ids
import server
from providers import betop_t9 as T9


class _FakePassiveHid:
    def __init__(self, replies):
        self.replies = list(replies)
        self.opened = []
        self.writes = []
        self.features = []
        self.closed = False

    def open_path(self, path):
        self.opened.append(path)

    def read(self, _size, _timeout_ms=0):
        if self.replies:
            return self.replies.pop(0)
        return b""

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def send_feature_report(self, data):
        self.features.append(bytes(data))
        return len(data)

    def close(self):
        self.closed = True


class BetopT9Tests(unittest.TestCase):
    def test_parse_report_maps_discrete_tiers_and_rejects_noise(self):
        self.assertEqual(T9.parse_report(bytes.fromhex("04 02 80 80 80 80 00 00") + bytes(16)), (80, 2))
        self.assertEqual(T9.parse_report(bytes.fromhex("04 0c 80 80 80 80 00 00") + bytes(16)), (100, 4))
        self.assertEqual(T9.parse_report([0x04, 0x00]), (0, 0))
        self.assertEqual(T9.parse_report([0x04, 0x01]), (50, 1))
        self.assertEqual(T9.parse_report([0x04, 0x03]), (100, 3))
        self.assertIsNone(T9.parse_report([0x04, 0x05]))
        self.assertIsNone(T9.parse_report([0x02, 0x02, 0x00]))
        self.assertIsNone(T9.parse_report([0x04]))

    def test_poll_is_passive_and_normalizes_gamepad_metadata(self):
        phys = r"pnp:usb\vid_20bc&pid_5073\zeus2"
        devs = [
            {
                "vendor_id": 0x20BC, "product_id": 0x5073, "path": b"t9-ff00-0001",
                "physical_id": phys, "usage_page": 0xFF00, "usage": 0x0001,
            },
            {
                "vendor_id": 0x20BC, "product_id": 0x5073, "path": b"t9-ff00-0002",
                "physical_id": phys, "usage_page": 0xFF00, "usage": 0x0002,
                "input_report_sizes": {"4": 24},
            },
        ]
        fake = _FakePassiveHid([bytes.fromhex("01 00 00"), bytes.fromhex("04 02 80 80 80 80 00 00") + bytes(16)])
        prov = T9.BetopT9Provider()
        with patch.object(T9.hidlist, "enumerate", return_value=devs), \
             patch.object(T9.hid, "device", lambda: fake):
            cards = prov.poll()

        self.assertEqual(len(cards), 1)
        st = cards[0]
        self.assertEqual((st.level, st.kind, st.source, st.verification_level), (80, "gamepad", "betop_t9", "C"))
        self.assertTrue(st.approximate if hasattr(st, "approximate") else bool(st.approx))
        self.assertTrue(st.unconfirmed)
        self.assertIsNone(st.charging_known)
        self.assertEqual(fake.writes, [])
        self.assertEqual(fake.features, [])
        self.assertTrue(fake.closed)

        self.assertIn("betop_t9", HG.PASSIVE_READ_ONLY_PROVIDERS)
        guarded = HG.GuardedHidDevice(fake, HG.policy_for("betop_t9", allowed_paths=HG.UNRESTRICTED_PATHS))
        with self.assertRaises(HG.HidWriteBlockedError):
            guarded.write([0x02, 0x15])
        with self.assertRaises(HG.HidWriteBlockedError):
            guarded.send_feature_report([0x02, 0x15])

        norm = server.normalise(st, None, server.utcnow())
        self.assertTrue(norm["approximate"])
        self.assertFalse(norm["chargingKnown"])
        self.assertTrue(norm["unconfirmed"])
        self.assertIn("betop_t9", server.GAMEPAD_PROVIDERS)
        self.assertIn("betop_t9", server.DEDICATED_GAMEPAD_PROVIDERS)
        self.assertIn("betop_t9", server.NO_CHARGING_EVIDENCE)

    def test_known_ids_indexes_zeus2_pids_and_5075_collection_alias(self):
        payload = json.loads(json.dumps(known_ids.build_index()))
        rows = [d for d in payload["devices"] if d["vendorId"] == 0x20BC and d["productId"] in (0x5073, 0x5075)]
        self.assertEqual({d["productId"] for d in rows}, {0x5073, 0x5075})
        self.assertTrue(all(d["provider"] == "betop_t9" and d["kind"] == "gamepad" for d in rows))

        # Verify 00FF:0002 works for 5075 and collection missing diagnostics emit cleanly.
        phys_5075 = r"pnp:usb\vid_20bc&pid_5075\zeus2w"
        dev5075 = [{
            "vendor_id": 0x20BC, "product_id": 0x5075, "path": b"t9-00ff-0002",
            "physical_id": phys_5075, "usage_page": 0x00FF, "usage": 0x0002,
        }]
        fake5075 = _FakePassiveHid([bytes.fromhex("04 0c 80 80 80 80 00 00") + bytes(16)])
        prov = T9.BetopT9Provider()
        with patch.object(T9.hidlist, "enumerate", return_value=dev5075), \
             patch.object(T9.hid, "device", lambda: fake5075):
            cards = prov.poll()
        self.assertEqual(len(cards), 1)
        self.assertEqual(cards[0].level, 100)


if __name__ == "__main__":
    unittest.main()

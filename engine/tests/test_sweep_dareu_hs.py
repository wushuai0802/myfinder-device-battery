"""Offline unit tests for Dareu Flex 87 2.4G (260D:0211) in dareu_hs."""
from __future__ import annotations

from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import hid_guard
import server
from providers import dareu_hs

FLEX87_PATH_COL09 = rb"\\?\hid#vid_260d&pid_0211&mi_01&col09#7&1234&0&0008#{4d1e55b2-f16f-11cf-88cb-001111000030}"
FLEX87_PATH_COL02 = rb"\\?\hid#vid_260d&pid_0211&mi_01&col02#7&1234&0&0001#{4d1e55b2-f16f-11cf-88cb-001111000030}"
FLEX87_PATH_MI00 = rb"\\?\hid#vid_260d&pid_0211&mi_00&col02#7&1234&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}"
FLEX87_PHYS = r"pnp:usb\vid_260d&pid_0211\6&123456&0&1"


def _flex87_col09(**overrides):
    info = {
        "vendor_id": 0x260D,
        "product_id": 0x0211,
        "interface_number": 1,
        "usage_page": 0x000C,
        "usage": 0x0001,
        "product_string": "2.4G Receiver",
        "manufacturer_string": "TOGRAN",
        "path": FLEX87_PATH_COL09,
        "physical_id": FLEX87_PHYS,
        "feature_report_length": 65,
        "feature_report_sizes": {"10": 65},
    }
    info.update(overrides)
    return info


def _flex87_inventory():
    # Mirrors the #1646 Windows descriptor layout where MI_01 exposes two 000C:0001 collections:
    # Col02 (Input 0x02, 24B, no Feature) and Col09 (Feature 0x0A, 65B).
    return [
        {
            "vendor_id": 0x260D,
            "product_id": 0x0211,
            "interface_number": 0,
            "usage_page": 0xFFB1,
            "usage": 0x0001,
            "product_string": "2.4G Receiver",
            "manufacturer_string": "TOGRAN",
            "path": FLEX87_PATH_MI00,
            "physical_id": FLEX87_PHYS,
            "output_report_length": 13,
        },
        {
            "vendor_id": 0x260D,
            "product_id": 0x0211,
            "interface_number": 1,
            "usage_page": 0x000C,
            "usage": 0x0001,
            "product_string": "2.4G Receiver",
            "manufacturer_string": "TOGRAN",
            "path": FLEX87_PATH_COL02,
            "physical_id": FLEX87_PHYS,
            "input_report_length": 24,
            "feature_report_length": 0,
        },
        _flex87_col09(),
    ]


class _FakeRawHid:
    def __init__(self, replies):
        self.replies = list(replies)
        self.sent = []
        self.opened = []
        self.closed = False

    def open_path(self, path):
        self.opened.append(path)

    def send_feature_report(self, data):
        self.sent.append(bytes(data))
        return len(data)

    def get_feature_report(self, _rid, _size):
        if not self.replies:
            return []
        return list(self.replies.pop(0))

    def close(self):
        self.closed = True


class DareuFlex87Tests(unittest.TestCase):
    def test_identity_registered_with_expected_fields(self):
        self.assertEqual(dareu_hs.PIDS[0x0211], "Dareu Flex 87")
        self.assertEqual(
            dareu_hs.DEVICES[0x0211],
            (1, 0x0A, dareu_hs.TARGET_FIRST, "keyboard", "Dareu Flex 87"),
        )
        self.assertIn("dareu_hs", server.NO_CHARGING_EVIDENCE)

    def test_collection_selection_and_zero_send_on_mismatch_or_unproven(self):
        prov = dareu_hs.DareuHsProvider()
        picked = prov._pick(_flex87_inventory())
        self.assertIsNotNone(picked)
        self.assertEqual(picked["path"], FLEX87_PATH_COL09)
        self.assertEqual(prov.kind, "keyboard")

        # Sibling MI_01 Col02 alone (no 65B Feature 0x0A proof) sends nothing.
        with patch("battery_hid.hidlist.enumerate", return_value=_flex87_inventory()[:2]), \
             patch("battery_hid.hid.device") as hid_cls:
            self.assertEqual(prov.poll(), [])
        hid_cls.assert_not_called()
        self.assertTrue(
            any(d.startswith("feature 65B collection not proven: nothing sent") for d in prov.diagnostics()),
            prov.diagnostics(),
        )

        # Several numbered Feature IDs are fine when all are 65B (v1.4.4-beta.1 gate).
        multi = dareu_hs.DareuHsProvider()._pick(
            [_flex87_col09(feature_report_sizes={"10": 65, "11": 65})])
        self.assertIsNotNone(multi)

        # Wrong interface, missing feature size proof, mixed report lengths, or unresolved physical_id -> zero send.
        bad_cases = [
            [_flex87_col09(interface_number=0)],
            [_flex87_col09(usage_page=0xFF00, usage=0x0001)],
            [_flex87_col09(feature_report_sizes=None)],
            [_flex87_col09(feature_report_length=64, feature_report_sizes={"10": 64})],
            [_flex87_col09(feature_report_sizes={"10": 65, "11": 64})],
            [_flex87_col09(feature_report_sizes={"11": 65})],
            [_flex87_col09(feature_report_sizes={"10": "65"})],
            [_flex87_col09(physical_id="collection:1")],
        ]
        for inv in bad_cases:
            with patch("battery_hid.hidlist.enumerate", return_value=inv), \
                 patch("battery_hid.hid.device") as hid_cls:
                self.assertEqual(prov.poll(), [])
            hid_cls.assert_not_called()

    def test_request_bytes_reply_parsing_and_guarded_poll(self):
        expected_req = bytes([0x0A, 0x10, 0x03, 0x07, 0x80]) + bytes(60)
        self.assertEqual(dareu_hs.make_request(0x0A, dareu_hs.TARGET_FIRST), expected_req)

        forwarding = bytearray(65)
        forwarding[0] = 0x0A
        forwarding[1:5] = bytes([0x11, 0x03, 0x07, 0x80])

        done_reply = bytearray(65)
        done_reply[0] = 0x0A
        done_reply[1:10] = bytes([0x12, 0x04, 0x07, 0x80, 0x00, 0x00, 0x00, 0x52, 0x64])  # 82 / 100

        raw_dev = _FakeRawHid([forwarding, done_reply])
        guarded = hid_guard.GuardedHidDevice(
            raw_dev,
            hid_guard.policy_for("dareu_hs", allowed_paths=(FLEX87_PATH_COL09,)),
        )
        prov = dareu_hs.DareuHsProvider()
        with patch("battery_hid.hidlist.enumerate", return_value=_flex87_inventory()), \
             patch("battery_hid.hid.device", return_value=guarded), \
             patch.object(dareu_hs.time, "sleep"):
            statuses = prov.poll()

        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging, st.kind), ("Dareu Flex 87", 82, False, "keyboard"))
        self.assertFalse(st.charging_known)
        self.assertEqual(st.verification_level, "C")
        self.assertEqual(raw_dev.opened, [FLEX87_PATH_COL09])
        self.assertEqual(raw_dev.sent, [expected_req, expected_req])
        self.assertTrue(raw_dev.closed)
        # Kind resets after poll().
        self.assertEqual(prov.kind, "mouse")

        # max == 0 with 1 <= level <= 100 scales against 100 (matching existing dareu_hs contract).
        zero_max = bytearray(done_reply)
        zero_max[8] = 63
        zero_max[9] = 0
        self.assertEqual(dareu_hs.parse_reply(bytes(zero_max), 0x0A, 0x10), (63, False, ""))

    def test_reject_malformed_or_mismatched_replies(self):
        base = bytearray(65)
        base[0] = 0x0A
        base[1:10] = bytes([0x12, 0x04, 0x07, 0x80, 0x00, 0x00, 0x00, 0x4B, 0x64])
        self.assertEqual(dareu_hs.parse_reply(bytes(base), 0x0A, 0x10), (75, False, ""))

        # Wrong length / report ID / forwarding status / target slot / class / command / bounds
        self.assertIsNone(dareu_hs.parse_reply(bytes(base[:64]), 0x0A, 0x10))

        bad_mutations = [
            (0, 0x00),   # wrong report ID
            (1, 0x11),   # still forwarding
            (1, 0x22),   # wrong target slot (0x20 instead of 0x10)
            (1, 0x02),   # wired slot 0x00 instead of dongle slot 0x10
            (3, 0x00),   # wrong command class (not CLASS_POWER 0x07)
            (4, 0x81),   # wrong command (not GET_BAT_STATUS 0x80)
            (8, 101),    # level > max
            (9, 101),    # max > 100
        ]
        for idx, val in bad_mutations:
            frame = bytearray(base)
            frame[idx] = val
            self.assertIsNone(dareu_hs.parse_reply(bytes(frame), 0x0A, 0x10), f"idx={idx} val={val:#x}")

        zero_both = bytearray(base)
        zero_both[8] = 0
        zero_both[9] = 0
        self.assertIsNone(dareu_hs.parse_reply(bytes(zero_both), 0x0A, 0x10))

        # hid_guard blocks non-readonly commands or write()
        policy = hid_guard.policy_for("dareu_hs", allowed_paths=hid_guard.UNRESTRICTED_PATHS)
        self.assertIsNone(policy.feature_validator(dareu_hs.make_request(0x0A, 0x10)))
        self.assertIsNotNone(policy.feature_validator(bytes([0x0A, 0x10, 0x03, 0x07, 0x00]) + bytes(60)))
        self.assertIsNotNone(policy.write_validator(bytes([0x0A, 0x10, 0x03, 0x07, 0x80]) + bytes(60)))

    def test_short_write_or_write_error_retries_and_inventory_guarded(self):
        info = _flex87_col09()
        # Tier-0: short write, None, bool True, <=0, OSError, ValueError on send_feature_report are retried (never read) until MAX_ATTEMPTS
        for outcome in (None, True, 0, -1, 64, OSError("write failed"), ValueError("bad frame")):
            with self.subTest(outcome=repr(outcome)):
                class _BadWriteDev:
                    def __init__(self, res=outcome):
                        self.res = res
                        self.sends = 0
                        self.gets = 0

                    def send_feature_report(self, _req):
                        self.sends += 1
                        if isinstance(self.res, Exception):
                            raise self.res
                        return self.res

                    def get_feature_report(self, _rid, _n):
                        self.gets += 1
                        return []

                dev = _BadWriteDev()
                prov = dareu_hs.DareuHsProvider()
                with patch.object(dareu_hs.time, "sleep"):
                    self.assertIsNone(prov._query(dev, info))
                # failed/short writes are retried (bounded by MAX_ATTEMPTS), never read
                self.assertEqual(dev.sends, dareu_hs.MAX_ATTEMPTS)
                self.assertEqual(dev.gets, 0)

        # #2417: A980 Pro wired returns -1 intermittently; the retry must still read.
        class _FlakyDev:
            def __init__(self):
                self.sends = 0

            def send_feature_report(self, req):
                self.sends += 1
                return -1 if self.sends == 1 else len(req)

            def get_feature_report(self, _rid, _n):
                out = bytearray(65)
                out[0] = 0x0A
                out[1:10] = bytes([0x12, 0x04, 0x07, 0x80, 0x00, 0x00, 0x00, 0x50, 0x64])
                return list(out)

        with patch.object(dareu_hs.time, "sleep"):
            self.assertEqual(dareu_hs.DareuHsProvider()._query(_FlakyDev(), info), (80, False, ""))

        # Corrupt reply elements (e.g. non-int/out-of-range) and ValueError on get_feature_report do not crash _query
        class _BadReplyDev:
            def __init__(self):
                self.calls = 0

            def send_feature_report(self, req):
                return len(req)

            def get_feature_report(self, _rid, _n):
                self.calls += 1
                if self.calls == 1:
                    raise ValueError("bad read")
                if self.calls == 2:
                    return [0x0A, 256] + [0] * 63
                out = bytearray(65)
                out[0] = 0x0A
                out[1:10] = bytes([0x12, 0x04, 0x07, 0x80, 0x00, 0x00, 0x00, 0x50, 0x64])
                return list(out)

        prov_r = dareu_hs.DareuHsProvider()
        with patch.object(dareu_hs.time, "sleep"):
            self.assertEqual(prov_r._query(_BadReplyDev(), info), (80, False, ""))

        # Malformed inventory items: None, non-dict, unhashable product_id, bool usage/iface, float feature_len, NUL path
        prov_p = dareu_hs.DareuHsProvider()
        self.assertIsNone(prov_p._pick(None))
        self.assertEqual(prov_p.device_name(None), "Dareu 2.4G Device")
        self.assertEqual(prov_p.device_name({"product_id": ["unhashable"]}), "Dareu 2.4G Device")
        malformed = [
            None,
            "junk",
            _flex87_col09(product_id=["unhashable"]),
            _flex87_col09(usage=True),
            _flex87_col09(interface_number=True),
            _flex87_col09(feature_report_length=65.0),
            _flex87_col09(path=b"bad\x00path"),
        ]
        self.assertIsNone(prov_p._pick(malformed))



EK75_PATH_MI03 = rb"\\?\hid#vid_260d&pid_0042&mi_03#7&5678&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}"
EK75_PATH_MI02_COL02 = rb"\\?\hid#vid_260d&pid_0042&mi_02&col02#7&5678&0&0001#{4d1e55b2-f16f-11cf-88cb-001111000030}"
EK75_PHYS = r"pnp:usb\vid_260d&pid_0042\6&abcdef&0&2"


def _ek75_inventory(**mi03_overrides):
    # Mirrors #3110/#3114: MI_02 Col02 000C:0001 Input 0x02 24B (no Feature) and
    # MI_03 000C:0001 with a lone unnumbered 65B Feature report (official 0042.json: FwType 0).
    mi03 = {
        "vendor_id": 0x260D, "product_id": 0x0042, "interface_number": 3,
        "usage_page": 0x000C, "usage": 0x0001, "product_string": "USB 2.4G Receiver",
        "path": EK75_PATH_MI03, "physical_id": EK75_PHYS,
        "feature_report_length": 65, "feature_report_sizes": {"0": 65},
    }
    mi03.update(mi03_overrides)
    return [
        {"vendor_id": 0x260D, "product_id": 0x0042, "interface_number": 2,
         "usage_page": 0x000C, "usage": 0x0001, "product_string": "USB 2.4G Receiver",
         "path": EK75_PATH_MI02_COL02, "physical_id": EK75_PHYS,
         "input_report_length": 24, "feature_report_length": 0},
        mi03,
    ]


class DareuEk75DongleTests(unittest.TestCase):
    def test_ek75_dongle_uses_tg_unnumbered_report_on_mi03(self):
        self.assertEqual(dareu_hs.DEVICES[0x0042][:3], (3, 0x00, dareu_hs.TARGET_FIRST))
        expected_req = bytes([0x00, 0x10, 0x03, 0x07, 0x80]) + bytes(60)
        done_reply = bytearray(65)
        done_reply[1:10] = bytes([0x12, 0x04, 0x07, 0x80, 0x00, 0x00, 0x00, 0x4B, 0x64])  # 75 / 100
        raw_dev = _FakeRawHid([done_reply])
        guarded = hid_guard.GuardedHidDevice(
            raw_dev, hid_guard.policy_for("dareu_hs", allowed_paths=(EK75_PATH_MI03,)))
        prov = dareu_hs.DareuHsProvider()
        with patch("battery_hid.hidlist.enumerate", return_value=_ek75_inventory()), \
             patch("battery_hid.hid.device", return_value=guarded), \
             patch.object(dareu_hs.time, "sleep"):
            statuses = prov.poll()
        self.assertEqual(len(statuses), 1)
        self.assertEqual((statuses[0].name, statuses[0].level, statuses[0].kind),
                         ("Dareu EK75 Pro", 75, "keyboard"))
        self.assertEqual(raw_dev.opened, [EK75_PATH_MI03])
        self.assertEqual(raw_dev.sent, [expected_req])

    def test_ek75_dongle_fails_closed_without_unnumbered_proof(self):
        bad = [
            _ek75_inventory(feature_report_sizes={"10": 65}),
            _ek75_inventory(feature_report_sizes={"0": 65, "7": 65}),
            _ek75_inventory(interface_number=2),
            _ek75_inventory(feature_report_sizes=None, feature_report_length=64),
            _ek75_inventory(feature_report_sizes=None, physical_id=None),
            _ek75_inventory(feature_report_sizes={"0": 64}),
            # Two caps-less MI_03 candidates under one parent: ambiguous, nothing sent.
            _ek75_inventory(feature_report_sizes=None) + [dict(
                _ek75_inventory(feature_report_sizes=None)[1],
                path=EK75_PATH_MI03.replace(b"0000#", b"0002#"))],
        ]
        for inv in bad:
            prov = dareu_hs.DareuHsProvider()
            with patch("battery_hid.hidlist.enumerate", return_value=inv), \
                 patch("battery_hid.hid.device") as hid_cls:
                self.assertEqual(prov.poll(), [])
            hid_cls.assert_not_called()

    def test_ek75_replays_beta2_diagnostic_mi03_without_feature_caps(self):
        # #3110/#3114 MI_03 row: {"mi":"03","up":"000C","u":"0001","len":[0,0,65]} and no
        # "rep" entry; beta.2 logged "feature 65B collection not proven: nothing sent".
        # Topology leaves feature_report_sizes None (no caps, descriptor rebuilt from caps).
        expected_req = bytes([0x00, 0x10, 0x03, 0x07, 0x80]) + bytes(60)
        for sizes in (None, {}):
            done_reply = bytearray(65)
            done_reply[1:10] = bytes([0x12, 0x04, 0x07, 0x80, 0, 0, 0, 0x4B, 0x64])
            raw_dev = _FakeRawHid([done_reply])
            guarded = hid_guard.GuardedHidDevice(
                raw_dev, hid_guard.policy_for("dareu_hs", allowed_paths=(EK75_PATH_MI03,)))
            prov = dareu_hs.DareuHsProvider()
            inv = _ek75_inventory(feature_report_sizes=sizes)
            with patch("battery_hid.hidlist.enumerate", return_value=inv), \
                 patch("battery_hid.hid.device", return_value=guarded), \
                 patch.object(dareu_hs.time, "sleep"):
                statuses = prov.poll()
            self.assertEqual([(s.name, s.level) for s in statuses], [("Dareu EK75 Pro", 75)])
            self.assertEqual(raw_dev.sent, [expected_req])

    def test_length_only_exception_is_ek75_only(self):
        # The verified A98 dongle (0037) keeps the beta.1 gate: no sizes, nothing sent.
        inv = [dict(_ek75_inventory(feature_report_sizes=None)[1], product_id=0x0037,
                    path=EK75_PATH_MI03.replace(b"0042", b"0037"),
                    physical_id=EK75_PHYS.replace("0042", "0037"))]
        prov = dareu_hs.DareuHsProvider()
        with patch("battery_hid.hidlist.enumerate", return_value=inv), \
             patch("battery_hid.hid.device") as hid_cls:
            self.assertEqual(prov.poll(), [])
        hid_cls.assert_not_called()


if __name__ == "__main__":
    unittest.main()

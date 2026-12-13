"""Offline driver survey fixtures. All handles and inventory are synthetic."""
import sys
import unittest
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import _hidstub  # noqa: F401
import hid
import hid_guard
from providers import driver_queries as q


def frame(prefix, n=64):
    return bytes.fromhex(prefix).ljust(n, b"\0")


def checksum(prefix, n=64, *, inverse=False):
    data = bytes.fromhex(prefix)
    check = sum(data) & 255
    return (data + bytes([255 - check if inverse else check])).ljust(n, b"\0")


def case_frames(data=b'{"UPDATE-BAT-CHA":74}'):
    total = (len(data) + 12) // 13
    return [bytes((2, 238, 238, i, total)) + data[i*13:i*13+13].ljust(14, b"\0") + b"\xef\xef"
            for i in range(total)]


def sample(key):
    gate = q.GATES[key]
    vid, pid = key
    mi = gate.interface if gate.interface is not None else 2
    col = 6 if pid == 0x2201 else 1
    page, usage = gate.collection or (0xFF90, 1)
    info = dict(path=fr"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_{mi:02x}&col{col:02x}#test".encode(),
                physical_id=fr"pnp:usb\vid_{vid:04x}&pid_{pid:04x}\fake",
                vendor_id=vid, product_id=pid, usage_page=page, usage=usage, interface_number=mi,
                product_string=gate.products[0] if gate.products else "USB")
    request = q.QUERIES[q.IDENTITIES[key][2]][0]
    for d in q.directions(info):
        info[d+"_report_sizes"] = {str(request[0]): len(request)}
        info[d+"_report_length"] = len(request)
        info[d+"_report_proof"] = "caps"
    return info


# Each fixture is independent of the implementation's command table.
SAMPLES = {
    "cherry": ([frame("04 AA 00 AA"), frame("04 20 00 1A 06")],
               [frame("04 00 00 AA 00 00 00 00 FF"), frame("04 00 00 1A 06 00 00 00 4A")], None),
    "sonix": ([frame("00 20 01", 32) + b"\x21"], [frame("20 01 00 4A", 31) + b"\x6b"], None),
    "v5": ([frame("00 0A AA FF DD", 32) + b"\x6f"], [frame("0A AA FF DD 4A", 32)], None),
    "taidu": ([frame("55 65 01")], [frame("55 65 4A 03")], True),
    "lomz": ([frame("55 65 01")], [frame("55 65 4A 03")], None),
    "am_case": ([bytes.fromhex("02 EE EE 00 02 7B 22 46 41 43 54 2D 43 4D 44 22 3A 33 00 EF EF"),
                 frame("02 EE EE 01 02 7D", 19) + b"\xef\xef", frame("02 BB BB 00 01", 19) + b"\xbf\xbf"],
                [b"", b"", b""] + case_frames(), None),
    "miclink": ([frame("0C 4D 04 61 4C", 33), frame("0C 4D 04 69 4C", 33)],
                [frame("0C 4D 06 61", 33), frame("0C 4D 06 69 00 4A", 33)], None),
    "bykb": ([frame("09 87 00 00 01", 63) + b"\x6e"],
             [checksum(frame("09 87 00 00 01 00 02 4A 10", 63).hex(), inverse=True)], True),
    "uni21": ([frame("08 02 00 00 00 F5", 21)], [checksum("08 02 00 00 04 00 01 CA 00", 21, inverse=True)], True),
    "uni64": ([frame("08 FD 00 FA"), frame("08 02 00 00 00 F5")],
              [checksum(frame("08 FD 00 01", 13).hex(), inverse=True),
               checksum("08 02 00 00 04 00 01 4A 00", inverse=True)], False),
    "v12": ([frame("08 2E", 63) + b"\x36"], [checksum(frame("08 2E 00 00 4A 01 01", 63).hex())], True),
    "g87": ([frame("06 87 00 00 01 00 02", 520)], [frame("06 87 00 00 01 00 02 00 4A 10", 520)], True),
    "ajazz": ([frame("20 11 64 29 01 00 01 00 08", 65)],
              [frame("20 11 00 29 01 00 01 00 08", 17) + b"J" + bytes(47)], None),
}


class Fake:
    def __init__(self, replies=(), short=False):
        self.opens, self.outputs, self.features, self.closed = [], [], [], False
        self.replies, self.short = list(replies), short

    def open_path(self, path):
        self.opens.append(path)

    def write(self, data):
        self.outputs.append(data)
        return len(data) - self.short

    def send_feature_report(self, data):
        self.features.append(data)
        return len(data) - self.short

    def get_feature_report(self, rid, length):
        assert (rid, length) == (6, 520)
        return self.replies.pop(0)

    def read(self, size, timeout):
        return self.replies.pop(0) if self.outputs and self.replies else b""

    def close(self):
        self.closed = True


def poll(rows, replies=(), short=False):
    dev = Fake(replies, short)
    with patch.object(hid, "device", return_value=dev), patch.object(q.time, "sleep"), \
            patch.object(q.hidlist, "enumerate", side_effect=lambda v: [d for d in rows if d["vendor_id"] == v]):
        result = q.DriverQueriesProvider().poll()
    return dev, result


class DriverQueryTests(unittest.TestCase):
    def test_offline_index_and_scoped_dispatch(self):
        import device_pack
        import known_ids
        import server
        name = q.DriverQueriesProvider.name
        self.assertIn(name, device_pack.BRAND_PROVIDERS)
        self.assertEqual(server.PROVIDER_VIDS[name], q.VENDORS)
        index = known_ids.build_index()
        self.assertNotIn(name, index["unparsed"])
        self.assertEqual({(x["vendorId"], x["productId"]) for x in index["devices"] if x["provider"] == name},
                         set(q.IDENTITIES) - {(0x05AC, 0x024F)})
        for key, (_, _, protocol) in q.IDENTITIES.items():
            info = sample(key)
            self.assertEqual(server.recognized_candidate_count(name, [info]), 1)
            dev = Fake(SAMPLES[protocol][1])
            with patch.object(hid, "device", return_value=dev), patch.object(q.time, "sleep"):
                rows = server.scoped_poll(q.DriverQueriesProvider(), [info], info["physical_id"])
            self.assertEqual([r.level for r in rows], [74])
            self.assertEqual(dev.opens, [info["path"]])

    def test_exact_transactions_and_charging(self):
        self.assertEqual(len(q.IDENTITIES), 15)
        self.assertEqual(set(q.GATES), set(q.IDENTITIES))
        for key, (name, kind, protocol) in q.IDENTITIES.items():
            with self.subTest(key=key):
                info = sample(key)
                requests, replies, charging = SAMPLES[protocol]
                dev, statuses = poll([info], replies)
                self.assertEqual(dev.opens, [info["path"]])
                self.assertTrue(dev.closed)
                self.assertEqual(dev.features, requests if protocol == "g87" else [])
                self.assertEqual(dev.outputs, [] if protocol == "g87" else requests)
                status, = statuses
                self.assertEqual((status.level, status.kind, status.charging_known, status.charging),
                                 (74, kind, charging is not None, bool(charging)))
                self.assertEqual((status.verification_level, status.unconfirmed), ("C", True))
                if protocol == "am_case":
                    self.assertIn("充电盒", status.name)

    def test_fail_closed_on_bad_identity_missing_proofs_and_duplicate_collections(self):
        for key, gate in q.GATES.items():
            info = sample(key)
            bad = [dict(info, physical_id="collection:unknown"), dict(info, usage_page=1), dict(info, path=b"")]
            if gate.products:
                bad.append(dict(info, product_string="2.4G"))
            if gate.interface is not None:
                bad.append(dict(info, interface_number=9))
            for d in q.directions(info):
                for suffix, value in (("length", 9), ("sizes", {}), ("sizes", {"99": 64}), ("proof", "failed")):
                    bad.append(dict(info, **{d+"_report_"+suffix: value}))
            for rows in [[i] for i in bad] + [[info, dict(info)]]:
                with self.subTest(key=key, rows=rows):
                    dev, result = poll(rows)
                    self.assertEqual((dev.opens, dev.outputs, dev.features, result), ([], [], [], []))

    def test_unbound_wrong_query_foreign_path_and_repeat_blocked(self):
        for key, (_, _, protocol) in q.IDENTITIES.items():
            info = sample(key)
            path = info["path"]
            inner = Fake()
            dev = hid_guard.GuardedHidDevice(inner, hid_guard.policy_for("driver_queries", allowed_paths=[path]))
            call = dev.send_feature_report if protocol == "g87" else dev.write
            cmd = SAMPLES[protocol][0][0]
            with self.assertLogs("halo_battery", level="WARNING"):
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    call(cmd)
                dev.bind_driver_queries(info)
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    dev.open_path(b"foreign")
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    call(cmd[:1] + b"\x88" + cmd[2:])
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    (dev.write if protocol == "g87" else dev.send_feature_report)(cmd)
                self.assertEqual(call(cmd), len(cmd))
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    call(cmd)
            self.assertEqual(inner.outputs + inner.features, [cmd])

    def test_short_writes_echo_and_short_replies_never_publish(self):
        for key, (_, _, protocol) in q.IDENTITIES.items():
            requests, replies, _ = SAMPLES[protocol]
            with self.subTest(protocol=protocol):
                device, result = poll([sample(key)], replies, short=True)
                self.assertEqual((device.closed, len(device.outputs + device.features), result), (True, 1, []))
                for last in (requests[-1], replies[-1][:-2]):
                    self.assertEqual(poll([sample(key)], replies[:-1]+[last])[1], [])

    def test_gates_variants_and_conflicts(self):
        hi = sample((0x258A, 0x02D7))
        hi["product_string"] = "X98 Wireless 8K Dongle"
        self.assertEqual(poll([hi], SAMPLES["bykb"][1])[1][0].name, "EWEADN X98 Pro")
        pro = sample((0x391D, 0x1A37))
        alternate = dict(pro, usage_page=0xFF00)
        self.assertTrue(q.reports_proven(alternate))
        self.assertFalse(q.reports_proven(dict(alternate, path=b"&mi_01&col02")))
        self.assertFalse(poll([pro, alternate])[0].opens)
        wired = sample((0x41E4, 0x2201))
        self.assertFalse(q.matches_collection(dict(wired, path=b"&mi_01&col05")))
        for key in ((0x391D, 0x1A2E), (0x391D, 0x2A06)):
            self.assertFalse(q.matches_collection(dict(sample(key), usage_page=0xFF00, usage=1)))
        self.assertFalse(q.matches_collection(dict(sample((0x05AC, 0x024F)), product_string="F108Pro Dongle")))

    def test_no_second_write_after_failed_handshake(self):
        for key in ((0x391D, 0x1A37), (0x046A, 0x01E8), (0x248A, 0x60AB), (0x0E8D, 0x0101)):
            dev, result = poll([sample(key)], [bytes(21)])
            self.assertEqual((len(dev.outputs), result), (1, []))

    def test_offline_checksum_ranges_and_feature_semantics(self):
        for proto in ("uni21", "uni64", "v12", "bykb"):
            reply = bytearray(SAMPLES[proto][1][-1])
            reply[1 if proto == "bykb" else 7] ^= 1
            self.assertIsNone(q.parse(proto, bytes(reply)))
        self.assertIsNone(q.parse("uni21", checksum("08 02 00 00 04 00 00 37 00", 21, inverse=True)))
        self.assertIsNone(q.parse("taidu", frame("55 65 4A 1A")))
        self.assertIsNone(q.parse("taidu", frame("55 65 65 03")))
        self.assertIsNone(q.parse("v5", frame("0A AA FF DD 00", 32)))
        self.assertEqual(q.parse("g87", frame("06 87 00 00 01 00 02 00 64 10", 520)), (100, False))
        self.assertIsNone(q.parse("ajazz", frame("20", 8) + b"\xf0\x20" + bytes(8) + b"J" + bytes(46)))

    def test_am_case_incomplete_duplicated_or_invalid_value(self):
        for replies in (case_frames()[::-1], case_frames()[:1] * 2, case_frames(b'{"UPDATE-BAT-CHA":true}'),
                        case_frames(b'{"UPDATE-BAT-CHA":108}'), case_frames(b'{"battery":30}')):
            self.assertEqual(poll([sample((0x0E8D, 0x0101))], [b""]*3+replies)[1], [])

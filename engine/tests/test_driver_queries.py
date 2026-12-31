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


def reload_frame(level, flag, mv=0):
    data = bytes((8, 4, 0, 0, 0, 4, level, flag, mv >> 8, mv & 255)).ljust(16, b"\0")
    return data + bytes([(0x55 - sum(data)) & 255])


def compx_frame(prefix):
    data = frame(prefix, 16)
    return data + bytes([(0x55 - sum(data)) & 255])


def sample(key):
    gate = q.GATES[key]
    vid, pid = key
    mi = gate.interface if gate.interface is not None else 2
    col = {0x2201: 6, 0x1074: 2, 0x10AD: 4, 0xA239: 2, 0x20D9: 2}.get(pid, 1)
    page, usage = gate.collection or (0xFF90, 1)
    info = dict(path=fr"\\?\hid#vid_{vid:04x}&pid_{pid:04x}&mi_{mi:02x}&col{col:02x}#test".encode(),
                physical_id=fr"pnp:usb\vid_{vid:04x}&pid_{pid:04x}\fake",
                vendor_id=vid, product_id=pid, usage_page=page, usage=usage, interface_number=mi,
                product_string=gate.products[0] if gate.products else "USB")
    request = q.QUERIES[q.IDENTITIES[key][2]][0]
    if key == (0x3837, 0x3016):
        info.update(input_report_length=8, output_report_length=0)
    if key == (0x342D, 0xE554):
        info.update(manufacturer_string="LEKU", release_number=0x2004, feature_report_length=0,
                    path=info["path"].replace(b"&col01", b""))
    if key in ((0x3654, 0x4255), (0x36EB, 0x1074)):
        info.update(manufacturer_string="GTAI" if vid == 0x36EB else "Jieli Technology",
                    release_number=0x0100, feature_report_length=0)
        if vid == 0x3654:
            info["path"] = info["path"].replace(b"&col01", b"")
    for d in q.directions(info):
        info[d+"_report_sizes"] = {str(request[0]): len(request)}
        info[d+"_report_length"] = len(request)
        info[d+"_report_proof"] = "caps"
    if pid in (0x10AD, 0xA239, 0x20D9):
        info["feature_report_length"] = 0
    if key == (0x0ECB, 0x20D9):
        info["input_report_sizes"] = {"7": 62}
    return info


def layout(info):
    def sibling(page, usage, suffix, mi, ilen=0, olen=0):
        path = info["path"].split(b"&mi_")[0] + b"&mi_" + suffix + b"#test"
        return dict(info, usage_page=page, usage=usage, path=path, interface_number=mi,
                    input_report_length=ilen, output_report_length=olen,
                    input_report_sizes={}, output_report_sizes={})
    if info["product_string"] == "DaiLingG4":
        return [info, sibling(0xFF02, 2, b"04&col02", 4, 64, 64)]
    if info["product_string"] == "SAVAGE TR50":
        return [info, sibling(12, 1, b"03&col01", 3, 3)]
    if info["product_string"] == "2.4G Wireless 8K Receiver":
        return [info, sibling(0xFF03, 0, b"01&col06", 1), sibling(0xFF04, 2, b"01&col07", 1)]
    return [info]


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
    "reload": ([frame("08 04", 16) + b"\x49"], [reload_frame(74, 1)], True),
    "tr50": ([frame("02 12 01", 62) + b"\x71\x12"], [frame("02 12 01 00 4a", 62) + b"\x79\xaf"], False),
    "g4": ([frame("00 55 65 01", 65)], [frame("55 65 4a 03")], True),
    "vgn_king": ([frame("20 11 00 28 01 00 01 00 08")],
                 [frame("20 00 00 00 00 00 00 00 08", 16) + b"\x02\x4a" + bytes(46)], None),
    "g2_max": ([frame("D0 35 BB 01 00")], [frame("D0 35 BB 04 00 01 4A 01")], True),
    "akg_n9": ([frame("06 07 80 05 5A 03 00 D6 0C 00", 62)],
               [frame("07 10 80 05 5B 03 00 D6 0C 00 05 5D 05 00 D6 0C 00 00 4A", 62)], None),
    "nut108": ([frame("00 28", 33), frame("00 2E", 33)],
               [frame("28 02", 32), frame("2E 00 4A 06 02 02 01", 32)], True),
    "ikf55": ([frame("55 65 01")], [frame("55 65 4a 02")], False),
    "k99_usb": ([frame("00 55 05 00 38 38", 65)], [frame("AA 05 00 02 38", 40) + b"\xca" + bytes(23)], True),
    "p729": ([frame("00 12 07", 65)], [frame("12 07 00 00 4A 00 00 00 00 01")], True),
    "g87": ([frame("06 87 00 00 01 00 02", 520)], [frame("06 87 00 00 01 00 02 00 4A 10", 520)], True),
    "g75_usb": ([frame("06 87 00 00 01 00 02", 520)], [frame("06 87 00 00 01 00 02 00 4A 10", 520)], True),
    "ajazz": ([frame("20 11 64 29 01 00 01 00 08", 65)],
              [frame("20 11 00 29 01 00 01 00 08", 17) + b"J" + bytes(47)], None),
}


class Fake:
    def __init__(self, replies=(), short=False):
        self.opens, self.outputs, self.features, self.closed = [], [], [], False
        self.replies, self.short = list(replies), short
        self.control_reads = []
        self.idle = frame("07 00 80", 62)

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

    def get_input_report(self, rid, length):
        self.control_reads.append((rid, length))
        if not self.outputs:
            return self.idle
        return self.replies.pop(0) if self.replies else b""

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
                         set(q.IDENTITIES) - {(0x05AC, 0x024F), (0x3554, 0xFB35),
                                              (0x3654, 0x4255), (0x0D8C, 0x0334), (0x342D, 0xE554)})
        for key, (_, _, protocol) in q.IDENTITIES.items():
            info = sample(key)
            self.assertEqual(server.recognized_candidate_count(name, [info]), 1)
            dev = Fake(SAMPLES[protocol][1])
            with patch.object(hid, "device", return_value=dev), patch.object(q.time, "sleep"):
                rows = server.scoped_poll(q.DriverQueriesProvider(), layout(info), info["physical_id"])
            self.assertEqual([r.level for r in rows], [74])
            self.assertEqual(dev.opens, [info["path"]])

    def test_exact_transactions_and_charging(self):
        self.assertEqual(len(q.IDENTITIES), 28)
        self.assertEqual(set(q.GATES), set(q.IDENTITIES))
        for key, (name, kind, protocol) in q.IDENTITIES.items():
            with self.subTest(key=key):
                info = sample(key)
                requests, replies, charging = SAMPLES[protocol]
                dev, statuses = poll(layout(info), replies)
                self.assertEqual(dev.opens, [info["path"]])
                self.assertTrue(dev.closed)
                self.assertEqual(dev.features, requests if protocol in ("g87", "g75_usb") else [])
                self.assertEqual(dev.outputs, [] if protocol in ("g87", "g75_usb") else requests)
                status, = statuses
                self.assertEqual((status.level, status.kind, status.charging_known, status.charging),
                                 (74, kind, charging is not None, bool(charging)))
                self.assertEqual((status.verification_level, status.unconfirmed),
                                 ("C", protocol not in q.CONFIRMED_PROTOCOLS))
                if protocol == "am_case":
                    self.assertIn("充电盒", status.name)

    def test_fail_closed_on_bad_identity_missing_proofs_and_duplicate_collections(self):
        for key, gate in q.GATES.items():
            info = sample(key)
            bad = [dict(info, physical_id="collection:unknown"), dict(info, usage_page=2 if info["usage_page"] == 1 else 1),
                   dict(info, path=b"")]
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
            call = dev.send_feature_report if protocol in ("g87", "g75_usb") else dev.write
            cmd = SAMPLES[protocol][0][0]
            with self.assertLogs("halo_battery", level="WARNING"):
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    call(cmd)
                dev.bind_driver_queries(info, peers=layout(info))
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    dev.open_path(b"foreign")
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    call(cmd[:1] + b"\x88" + cmd[2:])
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    (dev.write if protocol in ("g87", "g75_usb") else dev.send_feature_report)(cmd)
                self.assertEqual(call(cmd), len(cmd))
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    call(cmd)
            self.assertEqual(inner.outputs + inner.features, [cmd])

    def test_short_writes_echo_and_short_replies_never_publish(self):
        for key, (_, _, protocol) in q.IDENTITIES.items():
            requests, replies, _ = SAMPLES[protocol]
            with self.subTest(protocol=protocol):
                device, result = poll(layout(sample(key)), replies, short=True)
                self.assertEqual((device.closed, len(device.outputs + device.features), result), (True, 1, []))
                for last in (requests[-1], replies[-1][:-2]):
                    self.assertEqual(poll(layout(sample(key)), replies[:-1]+[last])[1], [])

    def test_dec14_collections_are_exact_and_the_guard_covers_padding(self):
        for key in ((0x372E, 0x10AD), (0x35BB, 0xA239), (0x0ECB, 0x20D9)):
            info = sample(key)
            path = info["path"]
            sibling = dict(info, path=path.split(b"&col")[0] + b"&col03#sibling")
            for changed in (sibling, dict(info, product_id=key[1]-1), dict(info, feature_report_length=1),
                            dict(info, input_report_sizes={**info["input_report_sizes"], "9": 6}),
                            dict(info, path=path.replace(b"&mi_0", b"&mi_1"))):
                device, result = poll([changed])
                self.assertEqual((device.opens, device.outputs, device.control_reads, result), ([], [], [], []))
            requests, replies, _ = SAMPLES[q.IDENTITIES[key][2]]
            device, result = poll([sibling, info], replies)
            self.assertEqual((device.opens, device.outputs, result[0].level), ([path], requests, 74))
            raw = Fake()
            guard = hid_guard.GuardedHidDevice(raw, hid_guard.policy_for("driver_queries", allowed_paths=[path]))
            guard.bind_driver_queries(info)
            cmd, = requests
            for bad in (cmd[:-1], cmd+b"\0", cmd[:-1]+b"\1", b"\xed"+cmd[1:]):
                with self.assertLogs("halo_battery", level="WARNING"), self.assertRaises(hid_guard.HidWriteBlockedError):
                    guard.write(bad)
            self.assertEqual(raw.outputs, [])

    def test_king_and_g2_reject_foreign_status_offline_and_placeholders(self):
        for key, changes in (
                ((0x372E, 0x10AD), [(0, 0), (8, 0x88), (8, 0xF0), (17, 0), (17, 101)]),
                ((0x35BB, 0xA239), [(0, 0xED), (1, 0), (2, 0), (3, 2), (3, 65), (4, 1),
                                    (5, 0), (5, 2), (6, 0), (6, 101), (7, 3)])):
            requests, replies, _ = SAMPLES[q.IDENTITIES[key][2]]
            for pos, value in changes:
                bad = bytearray(replies[0])
                bad[pos] = value
                device, result = poll([sample(key)], [bad])
                self.assertEqual((device.outputs, result), (requests, []))
        self.assertEqual(q.parse("g2_max", frame("D0 35 BB 03 00 01 28")), (40, None))
        self.assertEqual(q.parse("g2_max", frame("D0 35 BB 04 00 01 64 02")), (100, False))
        # #3686 real hardware capture: payload_len=0x0A, 85% (0x55) and 100% (0x64)
        self.assertEqual(q.parse("g2_max", frame("D0 35 BB 0A 00 01 55 00")), (85, False))
        self.assertEqual(q.parse("g2_max", frame("D0 35 BB 0A 00 01 64 00")), (100, False))
        self.assertEqual(q.parse("g2_max", frame("D0 35 BB 0A 00 01 55 01")), (85, True))
        self.assertIsNone(q.parse("g2_max", frame("D0 35 BB 05 00 01 55 00")))
        self.assertIsNone(q.parse("g2_max", frame("D0 35 BB 0B 00 01 55 00")))
        self.assertIsNone(q.parse("g2_max", frame("D0 35 BB 0A 00 01 55 03")))
        dev_g2, g2_statuses = poll([sample((0x35BB, 0xA239))], [frame("D0 35 BB 0A 00 01 55 00")])
        self.assertEqual(dev_g2.outputs, SAMPLES["g2_max"][0])
        self.assertEqual(len(g2_statuses), 1)
        self.assertEqual((g2_statuses[0].level, g2_statuses[0].charging, g2_statuses[0].unconfirmed), (85, False, False))
        # Non-confirmed protocols stay unconfirmed=True
        _, g4_statuses = poll(layout(sample((0x3654, 0x4255))), SAMPLES["g4"][1])
        self.assertEqual(len(g4_statuses), 1)
        self.assertTrue(g4_statuses[0].unconfirmed)

    def test_g4_waits_for_power_frame_like_mousedock(self):
        # #3132: MouseDock waits up to 2 s after the single query and skips non-55 65 frames.
        info = layout(sample((0x3654, 0x4255)))
        good = SAMPLES["g4"][1][0]
        noise = [b"", frame("00 AA 01", 65), SAMPLES["g4"][0][0]]
        dev, statuses = poll(info, noise + [good])
        self.assertEqual(dev.outputs, SAMPLES["g4"][0])
        self.assertEqual(len(statuses), 1)
        self.assertEqual(statuses[0].level, 74)
        # The request read back without its ID byte is skipped, not parsed (DeepSeek review).
        dev, statuses = poll(info, [SAMPLES["g4"][0][0][1:], good])
        self.assertEqual([s.level for s in statuses], [74])
        # A 55 65 frame with an invalid state ends the round; nothing is resent.
        dev, statuses = poll(info, [frame("00 55 65 4A 09", 65), good])
        self.assertEqual((dev.outputs, statuses), (SAMPLES["g4"][0], []))

    def test_g2_max_skips_unrelated_frames_like_octans(self):
        # #3105: Octans reads up to six reports after the one D0 query and skips non-status frames.
        info = sample((0x35BB, 0xA239))
        good = frame("D0 35 BB 04 00 01 4A 01")
        stale = [frame("D0 35 BB 02 01 4A"), frame("ED 01"), b""]
        dev, statuses = poll([info], stale + [good])
        self.assertEqual(dev.outputs, SAMPLES["g2_max"][0])
        self.assertEqual((statuses[0].level, statuses[0].charging), (74, True))
        dev, statuses = poll([info], [frame("ED 01")] * 6 + [good])
        self.assertEqual((dev.outputs, statuses), (SAMPLES["g2_max"][0], []))
        # The D0 request read back (length byte 01) is skipped like Octans does.
        dev, statuses = poll([info], [SAMPLES["g2_max"][0][0], good])
        self.assertEqual([s.level for s in statuses], [74])
        # An explicit offline status reply ends the round without a reading or resend.
        dev, statuses = poll([info], [frame("D0 35 BB 04 00 00 4A 00"), good])
        self.assertEqual((dev.outputs, statuses), (SAMPLES["g2_max"][0], []))

    def test_n9_control_reports_ignore_cached_tail_and_require_this_ack(self):
        info = sample((0x0ECB, 0x20D9))
        ack = "05 5B 03 00 D6 0C 00"
        result = "05 5D 05 00 D6 0C 00 00 32"
        whole = frame(f"07 10 80 {ack} {result}", 62)
        part = frame(f"07 0B 80 {ack} 05 5D 05 00", 62)
        for replies in ([whole], [part, part, frame("07 05 80 D6 0C 00 00 32", 62)],
                        [frame(f"07 10 80 {result} {ack}", 62), frame(f"07 09 80 {result}", 62)]):
            dev, statuses = poll([info], replies)
            self.assertEqual(dev.control_reads, [(7, 62)] * (1 + len(replies)))
            self.assertEqual((statuses[0].level, statuses[0].charging_known), (50, False))
            self.assertEqual(dev.outputs, SAMPLES["akg_n9"][0])
        for pos, value in ((0, 6), (1, 7), (1, 60), (2, 0), (3, 1), (5, 2), (9, 1),
                           (11, 0x5C), (14, 0), (16, 1), (17, 1), (18, 0), (18, 101)):
            bad = bytearray(whole)
            bad[pos] = value
            self.assertEqual(poll([info], [bad])[1], [])
        self.assertEqual(poll([info], [frame(f"07 09 80 {result}", 62)])[1], [])
        self.assertEqual(poll([info], [frame(f"07 10 80 {result} {ack}", 62)])[1], [])
        dev = Fake()
        dev.idle = whole
        with patch.object(q.time, "sleep"):
            self.assertIsNone(q._akg_status(dev, SAMPLES["akg_n9"][0][0]))
        self.assertEqual(dev.outputs, [])

    def test_n9_waits_through_backlog_and_empty_reads_like_upstream_hardware(self):
        # vigil-watt akg.md section 3: the first claim needed 13 non-empty fragments before len=0,
        # and empty or other-ID control reads must not end the round (#2578).
        ack_result = frame("07 10 80 05 5B 03 00 D6 0C 00 05 5D 05 00 D6 0C 00 00 4B", 62)
        backlog = [frame(f"07 3B 80 {i:02X}", 62) for i in range(13)] + [frame("07 00 80 6D", 62)]
        after = [b"", frame("08 01", 62), frame("07 00 80", 62), ack_result]

        class Backlog:
            def __init__(self):
                self.writes, self.reads = [], 0
                self.before, self.after = list(backlog), list(after)

            def get_input_report(self, rid, length):
                self.reads += 1
                queue = self.after if self.writes else self.before
                return queue.pop(0) if queue else b""

            def write(self, data):
                self.writes.append(bytes(data))
                return len(data)

        query = SAMPLES["akg_n9"][0][0]
        dev = Backlog()
        with patch.object(q.time, "sleep"):
            self.assertEqual(q._akg_status(dev, query), q._reading(75))
        self.assertEqual((dev.writes, dev.reads), ([query], len(backlog) + len(after)))
        # A receiver that never goes idle inside the window is never written to.
        dev = Backlog()
        dev.before = [frame("07 3B 80 01", 62)] * (q.AKG_IDLE_READS + 1)
        with patch.object(q.time, "sleep"):
            self.assertIsNone(q._akg_status(dev, query))
        self.assertEqual(dev.writes, [])

    def test_nut108_no_stock_vendor_command_or_unknown_firmware_fallback(self):
        info = sample((0x342D, 0xE554))
        for change in (dict(manufacturer_string=""), dict(release_number=1), dict(feature_report_length=33),
                       dict(product_id=0xE51A), dict(product_string="NUT108 USB")):
            self.assertFalse(poll([dict(info, **change)])[0].opens)
        for raw in (b"", frame("28 02", 31), frame("28 02 01", 32), frame("28 00", 32),
                    frame("FE", 32), frame("FF", 32), frame("21 45 01", 32)):
            dev, results = poll([info], [raw])
            self.assertEqual((dev.outputs, dev.features, results), ([frame("00 28", 33)], [], []))

    def test_nut108_connected_radio_not_usb_cached_full_or_unhandled(self):
        info = sample((0x342D, 0xE554))
        for raw in ("2E 00 64 00 01 00 03", "2E 00 64 06 02 02 00", "2E 00 42 06 02 03 00",
                    "2E 00 42 06 01 02 00", "2E 00 42 01 02 02 00", "2E 01 42 06 02 02 00",
                    "2E 00 42 06 02 02 80", "2E 00 00 06 02 02 00", "FF 00 42 06 02 02 00"):
            dev, results = poll([info], [frame("28 02", 32), frame(raw, 32)])
            self.assertEqual((dev.outputs, results), (SAMPLES["nut108"][0], []))
        # Public NUT108 69.1.0 2.4G trace, not a MyFinder hardware reading.
        replies = [frame("00 28 02", 33), frame("00 2E 00 64 06 02 02 02", 33)]
        self.assertEqual(poll([info], replies)[1][0].level, 100)

    def test_g75_usb_requires_unique_status_collection_and_exact_reply_header(self):
        item = sample((0x3837, 0x3016))
        reply = frame("06 87 00 00 01 00 02 00 3F 00", 520)
        other = dict(item, path=b"other", input_report_length=64, output_report_length=64)
        third = dict(item, path=b"third", feature_report_length=6, feature_report_sizes={"6": 6})
        dev, rows = poll([other, item, third], [reply])
        self.assertEqual((dev.opens, dev.outputs, len(dev.features)), ([item["path"]], [], 1))
        self.assertEqual((rows[0].level, rows[0].charging_known), (63, False))
        self.assertEqual(q.parse("g75_usb", frame("06 87 00 00 01 00 02 00 63 10", 520)), (99, True))
        for change in (dict(product_id=0x3033), dict(product_string="MCHOSE G87"),
                       dict(input_report_length=64), dict(output_report_length=8),
                       dict(feature_report_sizes={"6": 520, "7": 8}), dict(interface_number=-1)):
            self.assertFalse(poll([dict(item, **change)], [reply])[0].opens)
        for n in range(8):
            altered = bytearray(reply)
            altered[n] ^= 1
            self.assertIsNone(q.parse("g75_usb", bytes(altered)))
        for value in (0, 101, 255):
            self.assertIsNone(q.parse("g75_usb", reply[:8] + bytes([value]) + reply[9:]))

    def test_tr50_exact_frame_status_and_special_values(self):
        info = sample((0x36EB, 0x1074))
        crc = 65535
        for byte in b"\x02\x12\x01" + bytes(59):
            crc ^= byte
            for _ in range(8):
                crc = (crc >> 1) ^ (0x8005 if crc & 1 else 0)
        self.assertEqual(crc, 0x7112)
        for raw in ("02 12 01 00 BC", "02 12 01 00 FF", "02 12 01 00 65",
                    "02 12 01 00 00", "02 12 01 01 4A", "02 12 01 02 4A",
                    "02 13 01 00 4A", "02 12 02 00 4A", "01 12 01 00 4A"):
            dev, rows = poll(layout(info), [frame(raw)])
            self.assertEqual((dev.outputs, rows), (SAMPLES["tr50"][0], []))
        self.assertEqual(q.parse("tr50", frame("02 12 01 00 64")), (100, False))
        normal = layout(info)
        self.assertFalse(poll(normal + [dict(info, path=b"extra", usage_page=0xFF00)])[0].opens)
        self.assertFalse(poll([info, dict(normal[1], path=b"wrong-collection")])[0].opens)
        for change in (dict(product_string="TR50 Boot"), dict(manufacturer_string=""),
                       dict(path=info["path"].replace(b"col02", b"col03")), dict(release_number=0)):
            self.assertFalse(poll(layout(dict(info, **change)))[0].opens)

    def test_new_receivers_require_normal_siblings_on_the_same_parent(self):
        for item in (sample((0x36EB, 0x1074)), sample((0x3654, 0x4255)),
                     dict(sample((0x3554, 0xFB35)), product_string="2.4G Wireless 8K Receiver")):
            full = layout(item)
            for idx in range(1, len(full)):
                rest = full[:idx] + full[idx+1:]
                p = full[idx]
                for rows in (rest, full + [p], rest + [dict(p, physical_id=p["physical_id"]+"x")],
                             rest + [dict(p, product_string="Boot")], rest + [dict(p, path=b"")]):
                    self.assertFalse(poll(rows)[0].opens)
            inner = Fake()
            guard = hid_guard.GuardedHidDevice(
                inner, hid_guard.policy_for("driver_queries", allowed_paths=[item["path"]]))
            with self.assertLogs("halo_battery", level="WARNING"), self.assertRaises(hid_guard.HidWriteBlockedError):
                guard.bind_driver_queries(item)
            self.assertEqual(inner.outputs, [])

    def test_g4_does_not_send_on_g3_jieli_report02_or_wrong_revision(self):
        info, other = layout(sample((0x3654, 0x4255)))
        for change in (dict(product_string="DaiLing G3"), dict(release_number=257),
                       dict(feature_report_length=8), dict(manufacturer_string="Unknown"),
                       dict(input_report_sizes={"0": 65, "2": 64}), dict(output_report_sizes={"2": 64})):
            self.assertFalse(poll(layout(dict(info, **change)))[0].opens)
        self.assertFalse(poll([other])[0].opens)
        self.assertFalse(poll([info, dict(other, input_report_length=65)])[0].opens)
        for prefix in ("55 65 01 00", "02 55 65 4A 03", "55 65 4A 05", "55 65 00 03"):
            self.assertFalse(poll([info, other], [frame(prefix)])[1])
        self.assertEqual(q.parse("g4", frame("00 55 65 32 04", 65)), (50, False))
        self.assertEqual(q.parse("g4", frame("55 65 32 04", 65)), (50, False))
        self.assertIsNone(q.parse("g4", frame("55 65 32 04") + b"\x01"))

    def test_ikf_report02_is_not_a_report55_transport(self):
        item = sample((0x0D8C, 0x0334))
        for change in (dict(input_report_sizes={"2": 64}, output_report_sizes={"2": 64}),
                       dict(usage_page=12, usage=1), dict(product_string="iKF-V11 Pro"),
                       dict(product_id=0x0381), dict(output_report_sizes={"85": 64, "2": 64})):
            self.assertFalse(poll([dict(item, **change)])[0].opens)
        self.assertIsNone(q.parse("ikf55", frame("55 65 32 99")))
        self.assertEqual(q.parse("ikf55", frame("55 65 32 03")), (50, True))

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

    def test_v12m_ultra_is_not_v12m_or_v12l(self):
        info = sample((0x395A, 0x000A))
        self.assertEqual(info["product_string"], "V12M Ultra RECEIVER")
        for change in (dict(product_id=6), dict(product_id=4), dict(product_string="V12L RECEIVER")):
            self.assertFalse(poll([dict(info, **change)])[0].opens)
        reply = checksum(frame("08 2E 00 00 4A 00 00", 63).hex())
        self.assertFalse(poll([info], [reply])[1])  # offline, not a stale 74%

    def test_reload_not_generic_g53_and_no_placeholder_battery(self):
        info = sample((0x3554, 0xFB35))
        self.assertEqual(info["product_string"], "Reload")
        for change in (dict(product_string="2.4G Wireless 8K Receiver"), dict(interface_number=0),
                       dict(usage_page=0xFF04), dict(input_report_sizes={"8": 16})):
            self.assertFalse(poll([dict(info, **change)])[0].opens)
        for reply in (reload_frame(0, 0), reload_frame(255, 0), reload_frame(82, 2),
                      reload_frame(63, 1, 1000), reload_frame(74, 1)[:-1]+b"\0"):
            self.assertFalse(poll([info], [reply])[1])
        self.assertEqual(q.parse("reload", reload_frame(1, 0, 3880)), (50, False))
        self.assertEqual(q.parse("reload", reload_frame(1, 1, 4110)), (99, True))

    def test_fb35_paired_8k_id_online_power_and_identity_recheck(self):
        import server
        info = dict(sample((0x3554, 0xFB35)), product_string="2.4G Wireless 8K Receiver")
        online = compx_frame("08 03 00 00 00 01 01")
        power = compx_frame("08 04 00 00 00 02 46 01")
        for mid in (13, 19, 20, 23):
            model = compx_frame(f"08 01 00 00 00 07 11 22 33 44 29 {mid:02X} 05")
            dev = Fake([model, online, power, model])
            with patch.object(hid, "device", return_value=dev), \
                    patch.object(q.os, "urandom", side_effect=[b"abcd", b"efgh"]):
                rows = server.scoped_poll(q.DriverQueriesProvider(), layout(info), info["physical_id"])
            self.assertEqual(dev.outputs, [compx_frame("08 01 00 00 00 08 61 62 63 64"),
                                           compx_frame("08 03"), compx_frame("08 04"),
                                           compx_frame("08 01 00 00 00 08 65 66 67 68")])
            self.assertEqual(dev.features, [])
            self.assertEqual([(r.name, r.level, r.charging, r.unconfirmed) for r in rows],
                             [("2.4G Wireless 8K Receiver", 70, True, True)])

    def test_fb35_reject_foreign_model_offline_or_changed_pair_without_fallback(self):
        info = dict(sample((0x3554, 0xFB35)), product_string="2.4G Wireless 8K Receiver")
        model = compx_frame("08 01 00 00 00 07 11 22 33 44 29 0D 05")
        online = compx_frame("08 03 00 00 00 01 01")
        power = compx_frame("08 04 00 00 00 02 46 01")
        for index, packet in ((0, model[:-1]), (0, model[:-1] + bytes([model[-1] ^ 1])),
                              (0, compx_frame("08 01 00 00 00 07 11 22 33 44 29 10 05")),
                              (0, compx_frame("08 01 00 00 00 07 11 22 33 44 29 0D 03")),
                              (1, compx_frame("08 03 00 00 00 01 00")),
                              (2, compx_frame("08 04 01 00 00 02 46 00")),
                              (2, compx_frame("08 04 00 00 00 02 FF 01")),
                              (2, compx_frame("08 04 00 00 00 02 46 02")),
                              (3, compx_frame("08 01 00 00 00 07 11 22 33 44 29 13 05"))):
            replies = [model, online, power, model]
            replies[index] = packet
            dev, rows = poll(layout(info), replies)
            self.assertEqual((len(dev.outputs), dev.features, rows), (index+1, [], []))
        for field in ("input_report_length", "output_report_length"):
            self.assertFalse(poll(layout(dict(info, **{field: 65})))[0].opens)
        self.assertEqual(len(poll(layout(info), [model], short=True)[0].outputs), 1)

    def test_fb35_guard_pins_nonce_order_and_budget(self):
        info = dict(sample((0x3554, 0xFB35)), product_string="2.4G Wireless 8K Receiver")
        dev = Fake()
        handle = hid_guard.GuardedHidDevice(
            dev, hid_guard.policy_for("driver_queries", allowed_paths=[info["path"]]))
        requests = handle.bind_driver_queries(info, peers=layout(info))
        handle.open_path(info["path"])
        with self.assertLogs("halo_battery", level="WARNING"):
            altered = bytearray(requests[0])
            altered[6] ^= 1
            for frame_out in (requests[2], bytes(altered), compx_frame("08 07")):
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    handle.write(frame_out)
            for packet in requests:
                handle.write(packet)
            with self.assertRaises(hid_guard.HidWriteBlockedError):
                handle.write(requests[-1])
        self.assertEqual(dev.outputs, list(requests))

    def test_p729_usb_uses_only_the_proven_report_on_its_own_parent(self):
        info = sample((0x0B05, 0x1DB0))
        self.assertEqual(info["product_string"], "ROG GLADIUS IV ACE")
        for change in (dict(product_id=0x1DBF), dict(usage_page=0xFFC1),
                       dict(output_report_sizes={"0": 65, "3": 64}), dict(input_report_sizes={"3": 64})):
            self.assertFalse(poll([dict(info, **change)])[0].opens)
        numbered = dict(info, input_report_length=64, output_report_length=64,
                        input_report_sizes={"3": 64}, output_report_sizes={"3": 64})
        dev, rows = poll([numbered], [frame("03 12 07 00 00 3D 00 00 00 00 00")])
        self.assertEqual(dev.outputs, [frame("03 12 07")])
        self.assertEqual([(row.level, row.charging) for row in rows], [(61, False)])
        for bad in ("03 12 01 00 00 30", "03 12 07 01 00 30", "03 12 07 00 00 65",
                    "03 12 07 00 00 30 00 00 00 00 02", "03 FF AA"):
            self.assertFalse(poll([numbered], [frame(bad)])[1])
        self.assertFalse(poll([info, numbered])[0].opens)

    def test_p729_numbered_guard_never_falls_back_or_changes_command(self):
        info = dict(sample((0x0B05, 0x1DB0)), input_report_length=64, output_report_length=64,
                    input_report_sizes={"3": 64}, output_report_sizes={"3": 64})
        path = info["path"]
        inner = Fake()
        dev = hid_guard.GuardedHidDevice(inner, hid_guard.policy_for("driver_queries", allowed_paths=[path]))
        dev.bind_driver_queries(info)
        dev.open_path(path)
        with self.assertLogs("halo_battery", level="WARNING"):
            for write, packet in ((dev.write, frame("00 12 07", 65)), (dev.write, frame("03 12 01")),
                                  (dev.send_feature_report, frame("03 12 07"))):
                with self.assertRaises(hid_guard.HidWriteBlockedError):
                    write(packet)
            self.assertEqual(dev.write(frame("03 12 07")), 64)
            with self.assertRaises(hid_guard.HidWriteBlockedError):
                dev.write(frame("03 12 07"))
        self.assertEqual((inner.outputs, inner.features), ([frame("03 12 07")], []))

    def test_conflicting_sibling_never_yields_an_apparently_unique_target(self):
        for key in ((0x0B05, 0x1DB0), (0x3554, 0xFB35), (0x3837, 0x200E), (0x3837, 0x2020), (0x395A, 0x000A)):
            info = sample(key)
            sibling = dict(info, path=info["path"] + b"2", product_string="")
            self.assertFalse(poll([info, sibling])[0].opens)
            sibling["physical_id"] += "2"
            self.assertEqual(poll([info, sibling])[0].opens, [info["path"]])

    def test_k99_wired_single_checked_config_read_no_firmware_or_radio(self):
        info = sample((0x3837, 0x2020))
        self.assertEqual((info["usage_page"], info["usage"], info["product_string"]), (1, 0, "MCHOSE K99 V3"))
        for change in (dict(usage_page=0xFF00), dict(usage=6), dict(product_id=0x3033),
                       dict(product_string="MCHOSE K99 V3 2.4G"), dict(product_id=0x2010),
                       dict(output_report_sizes={"0": 65, "3": 65})):
            self.assertFalse(poll([dict(info, **change)])[0].opens)
        reply = frame("AA 05 00 6D 38", 40) + b"\x35" + bytes(23)
        dev, cards = poll([info], [reply])
        self.assertEqual(dev.outputs, [frame("00 55 05 00 38 38", 65)])
        self.assertEqual([(c.level, c.charging, c.unconfirmed) for c in cards], [(53, False, True)])
        for idx, value in ((1, 3), (2, 1), (3, 0), (4, 55), (5, 64), (7, 1), (40, 0), (40, 101)):
            bad = bytearray(reply)
            bad[idx] = value
            if idx != 3:
                bad[3] = sum(bad[4:]) & 255
            self.assertEqual(poll([info], [bytes(bad)])[1], [])

    def test_k87s_wired_single_checked_config_read(self):
        info = sample((0x3837, 0x200E))
        self.assertEqual((info["interface_number"], info["usage_page"], info["usage"], info["product_string"]),
                         (1, 1, 0, "MCHOSE K87S"))
        for change in (dict(interface_number=2), dict(usage_page=0xFF00), dict(usage=6),
                       dict(product_id=0x3033), dict(product_string="MCHOSE K87S 2.4G"),
                       dict(output_report_sizes={"0": 65, "3": 65})):
            self.assertFalse(poll([dict(info, **change)])[0].opens)
        for byte_val, expected_charging in ((0x28, False), (0xA8, True)):
            with self.subTest(byte_val=byte_val):
                reply = bytearray(frame("AA 05 00 00 38", 40) + bytes([byte_val]) + bytes(23))
                reply[3] = sum(reply[4:]) & 255
                dev, cards = poll([info], [bytes(reply)])
                self.assertEqual(dev.outputs, [frame("00 55 05 00 38 38", 65)])
                self.assertEqual(
                    [(c.name, c.level, c.charging, c.unconfirmed) for c in cards],
                    [("MCHOSE K87S 有线", 40, expected_charging, True)],
                )
        for idx, value in ((1, 3), (2, 1), (3, 0), (4, 55), (5, 64), (7, 1), (40, 0), (40, 101)):
            bad = bytearray(frame("AA 05 00 00 38", 40) + b"\x28" + bytes(23))
            bad[idx] = value
            if idx != 3:
                bad[3] = sum(bad[4:]) & 255
            else:
                bad[3] = (sum(bad[4:]) + 1) & 255
            self.assertEqual(poll([info], [bytes(bad)])[1], [])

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

    def test_per_vid_enumeration_error_malformed_entries_and_bool_length_guards(self):
        # 1) Boolean False must not masquerade as integer 0 in report-length checks
        self.assertFalse(q.matches_collection(dict(sample((0x3837, 0x3016)), output_report_length=False)))
        self.assertFalse(q.reports_proven(dict(sample((0x36EB, 0x1074)), feature_report_length=False)))
        self.assertFalse(q.reports_proven(dict(sample((0x342D, 0xE554)), feature_report_length=False)))
        self.assertEqual(q.identity(None), (None, None))
        self.assertFalse(q.matches_collection("not-a-dict"))

        # 2) OSError on one VID and malformed entries do not abort other vendors
        good_key = (0x395A, 0x000A)
        good_info = sample(good_key)
        good_reply = SAMPLES["v12"][1][-1]

        def flaky_enum(vid=0):
            if vid == 0x046A:
                raise OSError("usb busy")
            if vid == 0x395A:
                return [None, "bad", good_info]
            return []

        prov = q.DriverQueriesProvider()
        fake = Fake([good_reply])
        with patch.object(q.hidlist, "enumerate", side_effect=flaky_enum), \
             patch.object(hid, "device", return_value=fake):
            cards = prov.poll()
        self.assertEqual(len(cards), 1)
        self.assertTrue(any("046a" in line for line in prov.diagnostics()))

        # 3) None reply returns clean no-response diagnostic, and headset emits headset-tagged diagnostic (#4701)
        fake_none = Fake([None])
        prov_none = q.DriverQueriesProvider()
        with patch.object(q.hidlist, "enumerate", side_effect=lambda vid=0: [good_info] if vid == 0x395A else []), \
             patch.object(hid, "device", return_value=fake_none):
            self.assertEqual(prov_none.poll(), [])
        self.assertIn("No valid battery response", prov_none.diagnostics())

        hs_rows = list(layout(sample((0x3654, 0x4255))))
        fake_hs_none = Fake([None])
        prov_hs_none = q.DriverQueriesProvider()
        with patch.object(q.hidlist, "enumerate", side_effect=lambda vid=0: hs_rows if vid == 0x3654 else []), \
             patch.object(hid, "device", return_value=fake_hs_none):
            self.assertEqual(prov_hs_none.poll(), [])
        self.assertIn("Headset: no valid battery response", prov_hs_none.diagnostics())

        fake_close_err = Fake([good_reply])
        fake_close_err.close = lambda: (_ for _ in ()).throw(OSError("close failed"))
        prov_close = q.DriverQueriesProvider()
        with patch.object(q.hidlist, "enumerate", side_effect=lambda vid=0: [good_info] if vid == 0x395A else []), \
             patch.object(hid, "device", return_value=fake_close_err):
            cards_close = prov_close.poll()
        self.assertEqual(len(cards_close), 1)
        self.assertIn("Device close failed", prov_close.diagnostics())

"""Offline HID tests for Astro A50 Gen 5 (046D:0B1C) and Gen 4 (9886:002C)."""
from contextlib import contextmanager
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

ENGINE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ENGINE))
import _hidstub  # noqa: E402,F401
from providers import astro as A  # noqa: E402


def gen4_entry(**changes):
    info = {
        "vendor_id": 0x9886,
        "product_id": 0x002C,
        "product_string": "Astro A50",
        "interface_number": 6,
        "usage_page": 0xFF32,
        "usage": 0x0074,
        "input_report_length": 64,
        "output_report_length": 64,
        "input_report_sizes": {"2": 64},
        "output_report_sizes": {"2": 64},
        "path": b"astro-gen4-ff32",
        "physical_id": r"pnp:usb\vid_9886&pid_002c\0001",
    }
    info.update(changes)
    return info


def gen4_reply(payload_byte, status=A.GEN4_STATUS_OK, rid=A.REPORT_ID):
    buf = bytearray(64)
    buf[0] = rid
    buf[1] = status
    buf[2] = 1
    buf[3] = payload_byte
    return bytes(buf)


class FakeBus:
    def __init__(self, replies=(), write_result=None):
        self.replies = list(replies)
        self.write_result = write_result
        self.opened, self.closed, self.writes, self.reads = [], [], [], []

    def device(self):
        bus = self

        class Handle:
            def open_path(self, path):
                self.path = path
                bus.opened.append(path)

            def write(self, data):
                bus.writes.append((self.path, bytes(data)))
                return len(data) if bus.write_result is None else bus.write_result

            def read(self, size, timeout):
                if timeout == 0:
                    raise AssertionError("blocking dev.read(len, 0) forbidden")
                if timeout == A.GEN4_DRAIN_TIMEOUT_MS:
                    return b""
                bus.reads.append((size, timeout))
                return bus.replies.pop(0) if bus.replies else b""

            def close(self):
                bus.closed.append(self.path)

        return Handle()


@contextmanager
def fixture(replies=(), inventory=None, **kwargs):
    bus = FakeBus(replies, **kwargs)
    inv = list(inventory or ())

    def fake_enum(vid=0):
        return [d for d in inv if d.get("vendor_id") == vid]

    with patch.object(A.hid, "device", bus.device), patch.object(A.hidlist, "enumerate", side_effect=fake_enum):
        yield bus


class AstroGen4Tests(unittest.TestCase):
    def test_gen4_checks_link_status_then_reads_battery(self):
        # Linked (bit 1 = 0x02), battery 82% + charging bit (0x80 | 82 = 0xD2).
        frames = [gen4_reply(0x02), gen4_reply(0x80 | 82)]
        with fixture(frames, [gen4_entry()]) as bus:
            statuses = A.AstroProvider().poll()
        self.assertEqual(len(statuses), 1)
        st = statuses[0]
        self.assertEqual((st.name, st.level, st.charging, st.charging_known, st.kind, st.verification_level),
                         ("Astro A50 Gen 4", 82, True, True, "headset", "C"))
        self.assertEqual([pkt[:2] for _, pkt in bus.writes], [b"\x02\x54", b"\x02\x7c"])
        self.assertTrue(all(len(pkt) == 64 for _, pkt in bus.writes))
        self.assertEqual(bus.opened, bus.closed)

        # Discharging (bit 7 clear): 87%, charging=False, charging_known=True (#343).
        with fixture([gen4_reply(0x02), gen4_reply(87)], [gen4_entry()]) as bus2:
            statuses2 = A.AstroProvider().poll()
        self.assertEqual(len(statuses2), 1)
        st2 = statuses2[0]
        self.assertEqual((st2.level, st2.charging, st2.charging_known), (87, False, True))
        self.assertEqual(bus2.opened, bus2.closed)

    def test_gen4_unlinked_skips_battery_query_to_avoid_stale_base_cache(self):
        # Docked but not linked (0x01): must NOT send 0x7C.
        with fixture([gen4_reply(0x01)], [gen4_entry()]) as bus:
            self.assertEqual(A.AstroProvider().poll(), [])
        self.assertEqual([pkt[:2] for _, pkt in bus.writes], [b"\x02\x54"])
        self.assertEqual(bus.opened, bus.closed)

    def test_gen4_rejects_bad_replies_and_unproven_descriptors(self):
        for bad_bat in (gen4_reply(0), gen4_reply(101), gen4_reply(80, status=0x01), b"\x02\x02"):
            with self.subTest(bad=bad_bat[:4]), fixture([gen4_reply(0x02), bad_bat], [gen4_entry()]) as bus:
                self.assertEqual(A.AstroProvider().poll(), [])
                self.assertEqual(bus.opened, bus.closed)

        for bad_inv in (
            [gen4_entry(input_report_sizes=None)],
            [gen4_entry(output_report_sizes={"3": 64})],
            [gen4_entry(physical_id="collection:unknown")],
            [gen4_entry(), gen4_entry(path=b"dup")],
            [gen4_entry(), gen4_entry(physical_id=r"pnp:usb\VID_9886&PID_002C\0001", path=b"dup-case")],
            [gen4_entry(path=b"astro\x00bad")],
        ):
            with self.subTest(inv=bad_inv[0]), fixture([gen4_reply(0x02), gen4_reply(70)], bad_inv) as bus:
                self.assertEqual(A.AstroProvider().poll(), [])
                self.assertEqual((bus.opened, bus.writes), ([], []))

    def test_gen5_reads_after_short_write_and_guards_malformed_inventory(self):
        gen5_reply = bytearray(64)
        gen5_reply[0], gen5_reply[1], gen5_reply[4], gen5_reply[6], gen5_reply[8] = (
            A.REPORT_ID, A.MARKER, A.CMD_BATTERY, 73, 1
        )
        gen5_entry = {
            "vendor_id": A.ASTRO_VID,
            "product_id": A.ASTRO_PID_A50_GEN5,
            "interface_number": 3,
            "usage_page": A.USAGE_PAGE,
            "usage": A.USAGE,
            "path": b"astro-gen5-ff32",
        }
        # 1. Short or failed writes still allow a battery reply to be read
        for bad_written in (-1, 0, False, 10, len(A.make_request(A.CMD_BATTERY, 0)) - 1):
            with self.subTest(bad_written=bad_written), fixture([bytes(gen5_reply)], [gen5_entry], write_result=bad_written) as bus:
                prov = A.AstroProvider()
                [st] = prov.poll()
                self.assertEqual((st.level, st.charging), (73, True))
                self.assertTrue(bus.reads)
                self.assertEqual(bus.opened, bus.closed)
                self.assertTrue(any("short write" in line for line in prov.diagnostics()))

        # 2. Malformed inventory (None, non-dict, None usage_page/usage fallback, NUL/empty path, bool/unhashable fields)
        malformed = [
            "not-a-dict",
            {"vendor_id": A.ASTRO_VID, "product_id": [A.ASTRO_PID_A50_GEN5], "path": b"bad"},
            {"vendor_id": A.ASTRO_VID, "product_id": A.ASTRO_PID_A50_GEN5, "path": b"bad\x00path"},
            {"vendor_id": A.ASTRO_VID, "product_id": A.ASTRO_PID_A50_GEN5, "path": b"astro-gen5-none", "usage_page": None, "usage": None},
        ]
        bus = FakeBus([bytes(gen5_reply)], write_result=64)
        prov = A.AstroProvider()
        with patch.object(A.hid, "device", bus.device), \
                patch.object(A.hidlist, "enumerate", side_effect=lambda vid=0: malformed if vid == A.ASTRO_VID else ["bad", None]):
            [st] = prov.poll()
        self.assertEqual((st.level, st.charging), (73, True))
        self.assertTrue(any("None:None" in line for line in prov.diagnostics()))

        # 3. hid_guard.open_device() error is caught cleanly instead of escaping poll()
        with patch.object(A.hidlist, "enumerate", side_effect=lambda vid=0: [gen5_entry] if vid == A.ASTRO_VID else None), \
                patch.object(A.hid_guard, "open_device", side_effect=OSError("guard boom")):
            self.assertEqual(prov.poll(), [])
            self.assertTrue(any("open: guard boom" in line for line in prov.diagnostics()))

        # 4. Gen 4 non-dict / non-int checks
        self.assertFalse(A.gen4_matches_collection("bad"))
        self.assertFalse(A.gen4_reports_proven("bad"))
        self.assertFalse(A.gen4_reports_proven(gen4_entry(input_report_length=64.0)))


if __name__ == "__main__":
    unittest.main()

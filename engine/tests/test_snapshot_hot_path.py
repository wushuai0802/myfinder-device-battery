"""Offline contracts for the snapshot hot-path redaction and dedup optimizations.

These helpers run for every reader status and every snapshot request. The
optimizations must stay output-equivalent while avoiding repeated regex
compilation and quadratic scans; the bounded caches they use keep memory flat.
"""
from __future__ import annotations

from importlib.util import module_from_spec, spec_from_file_location
from pathlib import Path
import sys
import unittest

ENGINE = Path(__file__).resolve().parents[1]
if str(ENGINE) not in sys.path:
    sys.path.insert(0, str(ENGINE))

import server  # noqa: E402

HID_INVENTORY = ENGINE / "hid_inventory.py"
_SPEC = spec_from_file_location("hid_inventory_hot_path", HID_INVENTORY)
hid_inventory = module_from_spec(_SPEC)
_SPEC.loader.exec_module(hid_inventory)


def device(index, provider, name, kind="mouse", percent=70, **extra):
    value = {
        "id": server.public_id(f"hot-path-{index}"),
        "provider": provider,
        "name": name,
        "kind": kind,
        "percent": percent,
        "online": True,
        "physicalId": f"physical-{index}",
    }
    value.update(extra)
    return value


class SecretRedactionTests(unittest.TestCase):
    def test_longest_secret_wins_and_placeholder_is_never_rescanned(self):
        inventory = [
            {"serial_number": "ABC123", "path": r"\\?\hid#vid_046d&pid_c52b#inst",
             "physical_id": "pnp:usb\\vid_046d&pid_c52b\\abc123"},
        ]
        name = "Mouse ABC123 at \\\\?\\HID#VID_046D&PID_C52B#INST (pnp:usb\\vid_046d&pid_c52b\\abc123)"
        cleaned = server.inventory_safe_name(name, inventory)
        self.assertNotIn("ABC123", cleaned.upper())
        self.assertNotIn("INST", cleaned.upper())
        self.assertEqual(cleaned.count("[redacted]"), 3)

        # A secret that is a substring of the placeholder must not turn
        # "[redacted]" into "[reda[redacted]ted]".
        self.assertEqual(server.inventory_safe_name("Prod act 1", [{"serial_number": "act"}]),
                         "Prod [redacted] 1")

    def test_bytes_values_and_case_insensitive_secrets(self):
        inventory = [{"path": rb"\\?\hid#vid_1234&pid_abcd#slot7", "serial_number": "Sn-42"}]
        cleaned = server.inventory_safe_name(r"Receiver \\?\HID#VID_1234&PID_ABCD#SLOT7 sn-42", inventory)
        self.assertEqual(cleaned, "Receiver [redacted] [redacted]")

    def test_missing_name_falls_back_and_empty_inventory_is_a_no_op(self):
        self.assertEqual(server.inventory_safe_name(None, []), "Wireless device")
        self.assertEqual(server.inventory_safe_name("Device", []), "Device")

    def test_optional_precomputed_redaction_matches_the_inventory_derived_one(self):
        inventory = [{"serial_number": "SECRET-9"}]
        derived = server.inventory_safe_name("Mouse SECRET-9", inventory)
        redaction = server._secret_redaction(server._redaction_secrets(inventory))
        self.assertEqual(server.inventory_safe_name("Mouse SECRET-9", (), redaction), derived)

    def test_explicit_none_redaction_is_final_and_does_not_rescan_inventory(self):
        inventory = [{"serial_number": "SECRET-9"}]
        calls = []
        original = server._redaction_secrets

        def spy(rows):
            calls.append(rows)
            return original(rows)

        server._redaction_secrets = spy
        try:
            # None is the valid "no secrets" result of _secret_redaction(()), not
            # a request to derive them again from the inventory on every status.
            self.assertEqual(server.inventory_safe_name("Mouse SECRET-9", inventory, None), "Mouse SECRET-9")
            self.assertEqual(calls, [])
            self.assertEqual(server.inventory_safe_name("Mouse SECRET-9", inventory), "Mouse [redacted]")
            self.assertEqual(len(calls), 1)
        finally:
            server._redaction_secrets = original

    def test_empty_or_none_secrets_never_become_an_alternation_branch(self):
        self.assertIsNone(server._secret_redaction(()))
        self.assertIsNone(server._secret_redaction(("",)))
        self.assertIsNone(server._secret_redaction(("", None)))
        self.assertEqual(server._secret_redaction(("", "SECRET-9")).pattern, "SECRET\\-9")
        # Without filtering, "" would match before every character of the name.
        self.assertEqual(server._secret_redaction(("", "SECRET-9")).sub("[redacted]", "abc"), "abc")
        self.assertEqual(server.inventory_safe_name("Prod act 1", [{"serial_number": "act"}]),
                         "Prod [redacted] 1")

    def test_redaction_cache_is_bounded(self):
        info = server._secret_redaction.cache_info()
        self.assertEqual(info.maxsize, 256)
        try:
            for index in range(300):
                server._secret_redaction((f"secret-{index}",))
            self.assertLessEqual(server._secret_redaction.cache_info().currsize, 256)
        finally:
            server._secret_redaction.cache_clear()


class UnadaptedRedactionTests(unittest.TestCase):
    def test_product_string_loses_inventory_secrets_and_static_identifiers(self):
        info = {
            "vendor_id": 0x1234,
            "product_id": 0x5678,
            "path": rb"\\?\hid#vid_1234&pid_5678#instance9",
            "serial_number": "SER-778899",
            "physical_id": "pnp:usb\\vid_1234&pid_5678\\instance9",
            "product_string": "Widget SER-778899 C:\\Users\\alice\\widget 00:1A:2B:3C:4D:5E",
            "usage_page": 0xFF00,
            "usage": 0x0001,
        }
        result = server.unadapted_devices([info], {})
        self.assertEqual(len(result), 1)
        product = result[0]["product"]
        for secret in ("SER-778899", "alice", "00:1A:2B", "instance9"):
            self.assertNotIn(secret, product)
        self.assertEqual(result[0]["inferredKind"], "other")

    def test_pair_scan_classifies_mixed_keyboard_mouse_collections(self):
        infos = [
            {"vendor_id": 0x1234, "product_id": 0x9999, "physical_id": "grp",
             "path": b"p", "serial_number": "s", "product_string": "Gaming Receiver",
             "usage_page": 1, "usage": 2},
            {"vendor_id": 0x1234, "product_id": 0x9999, "physical_id": "grp",
             "path": b"p2", "serial_number": "s", "product_string": "Gaming Receiver",
             "usage_page": 1, "usage": 6},
        ]
        result = server.unadapted_devices(infos, {})
        self.assertEqual(len(result), 1)
        self.assertEqual(result[0]["inferredKind"], "mouse")
        self.assertEqual(result[0]["collections"],
                         [{"usagePage": 1, "usage": 2}, {"usagePage": 1, "usage": 6}])

    def test_row_without_path_or_physical_id_uses_collection_group_and_redacts_it(self):
        info = {"vendor_id": 0x1234, "product_id": 0x9999, "product_string": "Widget collection:slot",
                "usage_page": 1, "usage": 2}
        result = server.unadapted_devices([info], {})
        self.assertEqual(len(result), 1)
        # physical_instance() falls back to "collection:" + path; it is never empty
        # for a group key, and the group key itself is redacted from product strings.
        self.assertEqual(result[0]["product"], "Widget [redacted]slot")


class SnapshotDedupTests(unittest.TestCase):
    def test_old_connections_group_identical_cached_cards_only(self):
        first = device(1, "bluetooth", "Wireless Mouse", percent=80,
                       physicalId="a", measurementState="cached",
                       confirmedAtUtc="2026-12-29T10:00:00Z")
        second = device(2, "bluetooth", "Wireless Mouse", percent=82,
                        physicalId="b", measurementState="cached",
                        confirmedAtUtc="2026-12-29T09:00:00Z")
        # Cached-only group: the newer reading survives, the older is hidden.
        kept, hidden = server.suppress_old_connections([first, second])
        self.assertEqual([d["id"] for d in kept], [first["id"]])
        self.assertEqual(hidden, [{"name": "Wireless Mouse", "kind": "mouse"}])

        current = device(3, "bluetooth", "Wireless Mouse", percent=81,
                         physicalId="c", measurementState="current",
                         confirmedAtUtc="2026-12-29T09:30:00Z")
        kept, hidden = server.suppress_old_connections([first, second, current])
        # A current reading always outranks cached ones in the same group.
        self.assertEqual([d["id"] for d in kept], [current["id"]])
        self.assertEqual(len(hidden), 2)

    def test_dongle_name_matches_only_same_provider_kind_and_close_percent(self):
        base = device(1, "logitech", "Logi Bolt Receiver", percent=60, physicalId="x",
                      measurementState="cached", confirmedAtUtc="2026-12-29T10:00:00Z")
        same_name = device(2, "logitech", "Logi Bolt Receiver", percent=63, physicalId="y",
                           measurementState="cached", confirmedAtUtc="2026-12-29T09:00:00Z")
        far_percent = device(3, "logitech", "Logi Bolt Receiver", percent=70, physicalId="z",
                             measurementState="cached", confirmedAtUtc="2026-12-29T09:00:00Z")
        other_kind = device(4, "logitech", "Logi Bolt Receiver", kind="keyboard", percent=61,
                            physicalId="w", measurementState="cached",
                            confirmedAtUtc="2026-12-29T09:00:00Z")
        legacy = device(5, "cherry", "Wireless Mouse", percent=61, physicalId="v",
                        measurementState="cached", confirmedAtUtc="2026-12-29T09:00:00Z")
        legacy2 = device(6, "cherry", "Wireless Mouse", percent=62, physicalId="u",
                         measurementState="cached", confirmedAtUtc="2026-12-29T08:00:00Z")
        kept, hidden = server.suppress_old_connections([base, same_name, far_percent, other_kind, legacy, legacy2])
        kept_ids = {d["id"] for d in kept}
        self.assertNotIn(same_name["id"], kept_ids)
        self.assertIn(far_percent["id"], kept_ids)
        self.assertIn(other_kind["id"], kept_ids)
        self.assertIn(legacy["id"], kept_ids)
        self.assertIn(legacy2["id"], kept_ids)
        self.assertEqual(len(hidden), 1)

    def test_charging_twin_folds_cable_into_receiver_and_keeps_ambiguous_pairs(self):
        cable = device(1, "p", "Mouse Pro", percent=80, vendorId=0x088D, productId=0x062E,
                       charging=True, measurementState="current", physicalId="cable")
        receiver = device(2, "p", "Mouse Pro", percent=79, vendorId=0x089D, productId=0x062F,
                          charging=False, measurementState="cached", physicalId="receiver")
        kept, hidden = server.fold_charging_twins([cable, receiver])
        self.assertEqual([d["id"] for d in kept], [receiver["id"]])
        self.assertEqual(kept[0]["chargingTwinId"], cable["id"])
        self.assertEqual(kept[0]["percent"], 80)
        self.assertEqual(hidden, [{"name": "Mouse Pro", "kind": "mouse"}])

        second_cable = device(3, "p", "Mouse Pro", percent=75, vendorId=0x088D, productId=0x062E,
                              charging=True, measurementState="current", physicalId="cable-2")
        kept, hidden = server.fold_charging_twins([cable, second_cable, receiver])
        self.assertEqual(len(kept), 3)
        self.assertEqual(hidden, [])

    def test_bluetooth_hidpp_duplicate_is_hidden_and_token_cache_is_bounded(self):
        keeper = device(1, "logitech", "Logitech MX Master 3S", percent=80,
                        transport="Bluetooth", vendorId=0x046D, productId=0xB034)
        duplicate = device(2, "bluetooth", "MX Master 3S", kind="device", percent=78)
        unrelated = device(3, "bluetooth", "Keyboard K380", kind="device", percent=80)
        try:
            kept, suppressed = server.suppress_bluetooth_hidpp_duplicates([keeper, duplicate, unrelated])
            self.assertEqual([d["id"] for d in kept], [keeper["id"], unrelated["id"]])
            self.assertEqual(suppressed[0]["reason"], "bluetooth_hidpp_duplicate")
            self.assertEqual(suppressed[0]["keptId"], keeper["id"])
            self.assertEqual(server._bt_model_tokens_cached.cache_info().maxsize, 512)
            for index in range(600):
                server._bt_model_tokens(f"Unique Model {index}")
            self.assertLessEqual(server._bt_model_tokens_cached.cache_info().currsize, 512)
        finally:
            server._bt_model_tokens_cached.cache_clear()

    def test_phone_link_duplicate_is_hidden_once_per_keeper(self):
        keeper = device(1, "phone_link", "iPhone 15", kind="phone", percent=82)
        bt_same = device(2, "bluetooth", "iPhone 15", kind="phone", percent=80)
        bt_second = device(3, "bluetooth", "iPhone 15", kind="phone", percent=81)
        kept, suppressed = server.suppress_bluetooth_phone_link_duplicates([keeper, bt_same, bt_second])
        self.assertEqual([d["id"] for d in kept], [keeper["id"], bt_second["id"]])
        self.assertEqual(suppressed[0]["keptId"], keeper["id"])


class InventoryRedactionTests(unittest.TestCase):
    def test_path_fields_matches_usb_and_bluetooth_paths(self):
        self.assertEqual(
            hid_inventory.path_fields(
                r"\\?\hid#vid_05ac&pid_024f&mi_03&col01#9&FIXTURE&0&0000#{4d1e55b2}"
            ),
            {"vid": "05AC", "pid": "024F", "mi": "03", "col": "01"},
        )
        self.assertEqual(
            hid_inventory.path_fields(
                r"\\?\hid#{00001812-0000-1000-8000-00805f9b34fb}_dev_vid&02046d_pid&b034&col02#8&123"
            ),
            {"vid": "046D", "pid": "B034", "mi": None, "col": "02"},
        )
        self.assertEqual(hid_inventory.path_fields("no-hash-path"),
                         {"vid": None, "pid": None, "mi": None, "col": None})

    def test_clean_field_keeps_redaction_and_control_filtering(self):
        self.assertEqual(
            hid_inventory.clean_field("Mouse \u202eC:\\Users\\alice\\file.txt\u2028ok"),
            "Mouse [path]",
        )
        self.assertEqual(hid_inventory.clean_field("Keyboard \ud83d\u0007 Pro"), "Keyboard    Pro")
        self.assertEqual(
            hid_inventory.clean_field("Dev instance 9&FIXTURE&0&0000", "9&FIXTURE&0&0000"),
            "Dev instance [private]",
        )


if __name__ == "__main__":
    unittest.main()

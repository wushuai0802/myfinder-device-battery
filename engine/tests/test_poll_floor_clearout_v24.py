"""v2.4 Pillar 1: every former `_PollFloor` reader now has a reviewed, fail-closed poll allowlist.

For each of the 59 retired providers (62 channels) this checks, with fake HID handles only:
- every frame its provider module builds for the background poll passes the reviewed check (the
  frames come from the provider builders, so a provider change that the guard did not review fails);
- mutated opcodes, wrong lengths, non-zero padding, foreign report IDs and every Tier-0 destructive
  prefix are blocked before reaching the device, and the unused channel is closed;
- poll_floor_gap_register() is empty and matches tools/check_code_hygiene.py FROZEN_POLL_FLOOR_DEBT.
"""
from __future__ import annotations

import importlib.util
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import _hidstub  # noqa: F401
import by_keyboard
import hid_guard as HG
from providers import (
    ajazz_aj179_nlp, ajazz_ak980, am_infinity, am_infinity_97, astro, asus_headset, atk_headset,
    atk_hechi, atk_hfd_keyboard, audeze, aula_f99max, aula_keyboard, aula_mouse, barracuda, barracuda_x,
    betop, cherry, cherry_mw5500, darkrim_headset, darmoshark_m3, delux, edifier_audio, eweadn,
    eweadn_s9pro, eweadn_x87, g3m, gamesir, hyperx, hyperx_alpha2, hyperx_cloud3, hyperx_cloud3s,
    hyperx_cloud_flight, hyperx_stinger_core, ikf_headset, keychron, lofree, logitech_centurion as LC,
    lunafury, mchose_g3v2, mchose_glw_keyboard, mchose_headset, mchose_k99v3, mchose_qhw_keyboard,
    mchose_v9pro2, moondrop, nzxt, pmo_keyboard, pulsar, sony_inzone, vgn_dragonfly3, vgn_kc2,
    vgn_keyboard, vgn_keyboard_wired, vgn_ry_ms, vgn_v4_keyboard as V4, xiaomi_mouse, zhuaudio,
)

ROOT = Path(__file__).resolve().parents[2]

# The debt this pillar retired: tools/check_code_hygiene.py FROZEN_POLL_FLOOR_DEBT at v2.3.0-rc7.
RETIRED = {
    "ajazz_aj179_nlp": ("output",), "ajazz_ak980": ("output",), "am_infinity": ("feature",),
    "am_infinity_97": ("output",), "astro": ("output",), "asus_azoth": ("output",),
    "asus_headset": ("output",), "atk_headset": ("output",), "atk_hechi": ("output",),
    "atk_hfd_keyboard": ("output",), "audeze": ("output",), "aula_keyboard": ("output",),
    "aula_mouse": ("output",), "barracuda": ("output",), "barracuda_x": ("output",),
    "betop": ("output",), "cherry": ("output",), "cherry_mw5500": ("feature",), "dareu": ("feature",),
    "darkrim_headset": ("output",), "darmoshark_m3": ("feature",), "delux": ("output",),
    "edifier_audio": ("output",), "eweadn": ("output",), "eweadn_s9pro": ("feature",),
    "eweadn_x87": ("output",), "g3m": ("output",), "gamesir": ("output",), "hyperx": ("output",),
    "hyperx_alpha2": ("output",), "hyperx_cloud3": ("output", "feature"), "hyperx_cloud3s": ("output",),
    "hyperx_cloud_flight": ("output",), "hyperx_stinger_core": ("feature",), "ikf_headset": ("output",),
    "keychron": ("output", "feature"), "lofree": ("output",), "logitech_centurion": ("output",),
    "lunafury": ("feature",), "mchose_by_keyboard": ("output",), "mchose_g3v2": ("output",),
    "mchose_glw_keyboard": ("output",), "mchose_headset": ("output", "feature"),
    "mchose_k99v3": ("output",), "mchose_qhw_keyboard": ("output",), "mchose_v9pro2": ("output",),
    "moondrop": ("output",), "nzxt": ("output",), "pmo_keyboard": ("output",), "sony_inzone": ("output",),
    "vgn_beiying": ("output",), "vgn_dragonfly3": ("output",), "vgn_kc2": ("output",),
    "vgn_keyboard": ("output",), "vgn_keyboard_wired": ("output",), "vgn_ry_ms": ("feature",),
    "vgn_v4_keyboard": ("output",), "xiaomi_mouse": ("output",), "zhuaudio": ("output",),
}

# Tier-0 destructive prefixes (one synthetic frame per TIER0_FLOOR_DENYLIST signature, never sent).
TIER0_FRAMES = {
    "mchose_v2_factory_reset": b"\x11\xf4" + bytes(62),
    "mchose_v2_factory_reset_raw": b"\x11\x0b" + bytes(62),
    "mchose_v2_config_write": b"\x12\xa8" + bytes(62),
    "v2_headset_factory_reset": b"\x00\x55\x22\x01" + bytes(61),
    "v2_headset_enter_update": b"\x55\x55\x01" + bytes(61),
    "nordic_factory_reset": b"\x06\xa5\xad\x52\x3d" + bytes(59),
    "nordic_factory_reset_body": b"\x00\xa5\xad\x52\x3d" + bytes(60),
    "rs7_factory_reset": b"\x03\x96\x15" + bytes(29),
    "zowie_reboot_unpair": b"\x00\xa5\x09" + bytes(62),
    "hx_pairing": b"\x0b\x89" + bytes(62),
    "hx_factory_reset": b"\x0b\x93" + bytes(62),
    "pulsar_enter_pair": b"\x08\x05" + bytes(15),
    "pulsar_clear_setting": b"\x08\x09" + bytes(15),
    "pulsar_write_flash": b"\x08\x07" + bytes(15),
    "pulsar_set_vid_pid": b"\x08\x0b" + bytes(15),
    "pulsar_set_descriptor": b"\x08\x0c" + bytes(15),
    "pulsar_usb_update_mode": b"\x08\x0d" + bytes(15),
    "pulsar_mtk_mode": b"\x08\x11" + bytes(15),
    "updater_prepare_download": b"\x08\xb0" + bytes(15),
    "updater_download_file": b"\x08\xb1" + bytes(15),
    "hidpp10_receiver_unpair": b"\x10\xff\x80\xb2\x03\x01\x00",
}

_GLW_READS = [(4, 0, 56)] + [(5, 64 * p, 56) for p in range(4)] + [(5, 64 * p + 56, 8) for p in range(4)]


def _w8k_frames(report_id, report_bytes):
    frames = []
    for sync in range(8):
        split, _ = V4.w8k_split_frames(V4.make_request(report_id), report_id, start_sync=sync,
                                       report_bytes=report_bytes)
        for _s, _t, _c, pkt in split:
            frames += [pkt, V4.w8k_make_ack(report_id, pkt[1:5], report_bytes)]
    return frames


def _centurion_frames():
    frames = [bytes(LC.LEGACY_REQUEST + [0] * (LC.FRAME_SIZE - len(LC.LEGACY_REQUEST)))]
    for pre in (LC.DEFAULT_PREFIX, LC.G522_PREFIX):
        frames += [LC.direct_frame(0, 0, [0, 1], prefix=pre), LC.direct_frame(0, 0, [0, 3], prefix=pre),
                   LC.direct_frame(2, 0, prefix=pre), LC.bridge_frame(3, 0, 0, [0, 1], prefix=pre),
                   LC.bridge_frame(3, 0, 0, [1, 4], prefix=pre), LC.bridge_frame(3, 1, 0, prefix=pre),
                   LC.bridge_frame(3, 5, 0, prefix=pre), LC.bridge_frame(4, 2, 0, prefix=pre)]
        frames += [LC.direct_frame(2, 0x10, [n], prefix=pre) for n in range(16)]
        frames += [LC.bridge_frame(3, 1, 0x10, [n], prefix=pre) for n in range(16)]
    return frames


def legit_frames():
    """provider -> channel -> every frame the provider module sends in its background poll."""
    by = [by_keyboard.identity_request(), by_keyboard.make_request()]
    return {
        "ajazz_aj179_nlp": {"output": [ajazz_aj179_nlp.make_request()]},
        "ajazz_ak980": {"output": [ajazz_ak980.make_request(65), ajazz_ak980.make_request(33),
                                   ajazz_ak980.make_sonix_request()]},
        "am_infinity": {"feature": [[0x00, am_infinity.STATUS_POLL_OPCODE] + [0] * (n - 2)
                                    for n in am_infinity.POLL_LENGTHS]},
        "am_infinity_97": {"output": [am_infinity_97.make_request(n) for n in (62, 64, 65, 4096)]},
        "astro": {"output": [astro.make_request(astro.CMD_BATTERY, astro.HANDLE_BATTERY),
                             astro.make_gen4_request(astro.GEN4_CMD_STATUS),
                             astro.make_gen4_request(astro.GEN4_CMD_BATTERY)]},
        # asus_azoth builds these inline in _query / _identity (read_echo).
        "asus_azoth": {"output": [b"\x00\x12\x01".ljust(65, b"\0"), b"\x02\x12\x01".ljust(64, b"\0"),
                                  b"\x01\xa0".ljust(64, b"\0")]},
        "asus_headset": {"output": [asus_headset.make_request(k, n) for k in (asus_headset.BATTERY_KEY,
                                    asus_headset.CHARGING_KEY) for n in (5, 64, 65, 4096)]},
        "atk_headset": {"output": [atk_headset.make_request()]},
        "atk_hechi": {"output": [atk_hechi.make_request()]},
        "atk_hfd_keyboard": {"output": [atk_hfd_keyboard.make_request()]},
        "audeze": {"output": [audeze.packet(r) for r in audeze.REQUESTS]},
        "aula_keyboard": {"output": [aula_keyboard.make_request(), aula_keyboard.make_f108_request(),
                                     aula_f99max.REQUEST_0, aula_f99max.REQUEST_18]},
        "aula_mouse": {"output": [aula_mouse.make_request()]},
        "barracuda": {"output": [barracuda.frame_query(barracuda.CMD_BATTERY),
                                 barracuda.frame_query(barracuda.CMD_CHARGING),
                                 barracuda.frame_remote(True), barracuda.frame_remote(False)]},
        "barracuda_x": {"output": [barracuda_x.build_ys_frame(barracuda_x.build_remote_payload(s, on))
                                   for s in range(1, 128) for on in (True, False)]
                        + [barracuda_x.build_ys_frame(barracuda_x.build_get_payload(s, c))
                           for s in range(1, 128) for c in (barracuda_x.CMD_BATTERY, barracuda_x.CMD_CABLE)]},
        "betop": {"output": [betop.make_request(m, n) for m in ("plain", "scrambled", "asura_ns")
                             for n in (5, 17, 32, 64)]},
        "cherry": {"output": [cherry.make_request()]},
        "cherry_mw5500": {"feature": [cherry_mw5500.make_request()]},
        "dareu": {"feature": [pulsar.make_request()]},
        "darkrim_headset": {"output": [darkrim_headset.build_request()]},
        "darmoshark_m3": {"feature": [darmoshark_m3.SUBSCRIBE_REQUEST]},
        "delux": {"output": [delux.make_request()]},
        "edifier_audio": {"output": [edifier_audio.make_ec_request(c, n) for c in (0x65, 0xD0, 0xF2)
                                     for n in (64, 65, 512)]
                          + [edifier_audio.make_tws_request(n) for n in (5, 64, 512)]},
        "eweadn": {"output": [eweadn.make_request()]},
        "eweadn_s9pro": {"feature": [eweadn_s9pro.make_request(0), eweadn_s9pro.make_request(2)]},
        "eweadn_x87": {"output": [eweadn_x87.INFO_REQUEST.ljust(33, b"\0"),
                                  eweadn_x87.INFO_REQUEST.ljust(65, b"\0"), eweadn_x87.SONIX_REQUEST]},
        "g3m": {"output": [g3m.make_request()]},
        "gamesir": {"output": [gamesir.make_status_pad_request(), gamesir.make_sapjoy_request()]
                    + [gamesir.make_report12_request(c) for c in (0x03, 0x0B, 0xF2)]},
        "hyperx": {"output": [hyperx.make_request(c, n) for c in (hyperx.CMD_LEVEL, hyperx.CMD_CHARGING)
                              for n in (5, 20, 52, 64)]},
        "hyperx_alpha2": {"output": [hyperx_alpha2.make_request()]},
        "hyperx_cloud3": {ch: [hyperx_cloud3.make_request(hyperx_cloud3.CMD_BATTERY),
                               hyperx_cloud3.make_request(hyperx_cloud3.CMD_CHARGING)]
                          for ch in ("output", "feature")},
        "hyperx_cloud3s": {"output": [hyperx_cloud3s.make_request(hyperx_cloud3s.CMD_BATTERY),
                                      hyperx_cloud3s.make_request(hyperx_cloud3s.CMD_CHARGING)]},
        "hyperx_cloud_flight": {"output": [hyperx_cloud_flight.REQUEST]},
        "hyperx_stinger_core": {"feature": [hyperx_stinger_core.make_request(p, n)
                                            for p in (hyperx_stinger_core.BATTERY_PREFIX,
                                                      hyperx_stinger_core.CONNECTION_PREFIX)
                                            for n in (32, 64, 65, 128)]},
        "ikf_headset": {"output": [ikf_headset.make_request()]},
        "keychron": {ch: [keychron.make_request()] for ch in ("output", "feature")},
        "lofree": {"output": [lofree.frame(lofree.START), lofree.frame(lofree.END)]
                   + [[lofree.REPORT_ID, 0, 0, c, 0, 0, 0, 0] + [0] * (lofree.FRAME - 7)
                      for c in (lofree.CMD_ONLINE, lofree.CMD_BATTERY)]},
        "logitech_centurion": {"output": _centurion_frames()},
        "lunafury": {"feature": [lunafury.make_request()]},
        "mchose_by_keyboard": {"output": by},
        "mchose_g3v2": {"output": [mchose_g3v2.MchoseG3V2Provider._status_request,
                                   mchose_g3v2.MchoseG3V2Provider._battery_request]},
        # KeyboardProvider._exchange prepends output_id 0 and pads to the 65B output length.
        "mchose_glw_keyboard": {"output": [[0] + mchose_glw_keyboard.make_request(*a) for a in _GLW_READS]},
        "mchose_headset": {"output": [mchose_headset.make_request()],
                           "feature": [mchose_headset.FIRMWARE_REQUEST]},
        "mchose_k99v3": {"output": [mchose_k99v3.make_request(*a) for a in _GLW_READS]},
        "mchose_qhw_keyboard": {"output": [[0x4D] + mchose_qhw_keyboard.make_request(s) + [0] * pad
                                           for s in range(256) for pad in (0, 2, 56)]},
        "mchose_v9pro2": {"output": [mchose_v9pro2.make_request()]},
        "moondrop": {"output": [moondrop.make_request(n) for n in (4, 64, 65, 4096)]},
        "nzxt": {"output": [nzxt.REQUEST]},
        "pmo_keyboard": {"output": [pmo_keyboard.build_request(c, 0, n, report_bytes=rb) for rb in (33, 65)
                                    for c, n in ((0x10, 56), (0x10, 0), (0x11, 56), (0x11, 0),
                                                 (0x12, 56), (0x30, 24))]},
        "sony_inzone": {"output": [sony_inzone.battery_get(t) for t in (2, 3, 255, 256, 4097, 65534, 65535)]},
        "vgn_beiying": {"output": [by_keyboard.make_request()]},
        "vgn_dragonfly3": {"output": [vgn_dragonfly3.make_request()]},
        "vgn_kc2": {"output": [vgn_kc2.make_request()]},
        "vgn_keyboard": {"output": [vgn_keyboard.make_request()]},
        "vgn_keyboard_wired": {"output": [vgn_keyboard_wired.make_request()]},
        "vgn_ry_ms": {"feature": [vgn_ry_ms.make_request(False), vgn_ry_ms.make_request(True)]},
        "vgn_v4_keyboard": {"output": [V4.make_request(r) for r in (1, 4, 7, 9, 255)]
                            + [f for r in (4, 9) for rb in (20, 64) for f in _w8k_frames(r, rb)]},
        "xiaomi_mouse": {"output": [xiaomi_mouse.XiaomiMouseProvider().make_request()]},
        "zhuaudio": {"output": [zhuaudio.status_request()] + [zhuaudio.battery_request(s) for s in range(256)]},
    }


def _poll(provider):
    """Background poll policy device for one provider, on a recording fake handle."""
    raw = _RawHid()
    return raw, HG.GuardedHidDevice(raw, HG.policy_for(provider, allowed_paths=HG.UNRESTRICTED_PATHS))


class _RawHid:
    def __init__(self):
        self.writes, self.features = [], []

    def write(self, data):
        self.writes.append(bytes(data))
        return len(data)

    def send_feature_report(self, data):
        self.features.append(bytes(data))
        return len(data)

    def close(self):
        pass


def _send(dev, channel):
    return dev.write if channel == "output" else dev.send_feature_report


def _mutations(frame):
    """Opcode / report-ID flips, truncation, extension and a non-zero trailing padding byte."""
    out = []
    for i in range(min(len(frame), 6)):
        for delta in (0x01, 0x80):
            m = bytearray(frame)
            m[i] ^= delta
            out.append(("flip[%d]^%02X" % (i, delta), bytes(m)))
    out.append(("truncated", frame[:-1]))
    out.append(("extended", frame + b"\0"))
    out.append(("extended_ff", frame + b"\xff"))
    m = bytearray(frame)
    m[-1] ^= 0x5A
    out.append(("last_byte", bytes(m)))
    if len(frame) > 24:
        m = bytearray(frame)
        m[len(frame) - 3] ^= 0xA5
        out.append(("padding", bytes(m)))
    out.append(("empty", b""))
    return out


def _equivalent(name, frame, label):
    """Mutations that produce the same reviewed query by design, so they are not counted as escapes.

    - Variable-length grammars zero-pad to the runtime-proven report length: one zero byte more or
      less inside the documented bounds is the same query (bounds: StructuralGrammarTests).
    - logitech_centurion: the byte after <len> <flags> is the HID++ feature/bridge index the provider
      negotiates at runtime (root index 0 stays restricted to the listed lookups).
    - vgn_v4_keyboard: byte 0 is the descriptor-proven report ID (1..255); ACKs and middle chunks do
      not carry it, and the direct/first/last frames re-check it through the CRC.
    """
    if name in VARIABLE_LENGTH and label in ("truncated", "extended"):
        return True
    if name == "logitech_centurion":
        index_at = 4 if frame[:2] == b"\x50\x23" else 3
        return label.startswith(f"flip[{index_at}]")
    return name == "vgn_v4_keyboard" and label.startswith("flip[0]")


VARIABLE_LENGTH = frozenset({"am_infinity_97", "asus_headset", "betop", "edifier_audio", "hyperx",
                             "hyperx_stinger_core", "mchose_qhw_keyboard", "moondrop"})


class RetiredRegisterTests(unittest.TestCase):
    def test_register_is_empty_and_matches_frozen_debt(self):
        spec = importlib.util.spec_from_file_location("hygiene_v24", ROOT / "tools" / "check_code_hygiene.py")
        hygiene = importlib.util.module_from_spec(spec)
        previous = sys.dont_write_bytecode
        sys.dont_write_bytecode = True
        try:
            spec.loader.exec_module(hygiene)
        finally:
            sys.dont_write_bytecode = previous
        register = HG.poll_floor_gap_register()
        self.assertEqual(register, ())
        self.assertEqual(dict(register), hygiene.FROZEN_POLL_FLOOR_DEBT)
        self.assertEqual((hygiene.FROZEN_POLL_FLOOR_POLICIES, hygiene.FROZEN_POLL_FLOOR_CHANNELS), (0, 0))
        errors = []
        self.assertEqual(hygiene.check_poll_floor_ratchet(errors), (0, 0))
        self.assertEqual(errors, [])
        self.assertEqual(HG.poll_floor_gap_summary(), "total\tpolicies=0 channels=0")

    def test_every_retired_reader_has_a_reviewed_check_for_each_channel(self):
        self.assertEqual(len(RETIRED), 59)
        self.assertEqual(sum(len(c) for c in RETIRED.values()), 62)
        self.assertEqual(set(HG._CLEARED_POLL_CHECKS), set(RETIRED))
        for name, channels in RETIRED.items():
            with self.subTest(provider=name):
                cap = HG.PROVIDER_WRITE_CAPABILITIES[name]
                self.assertEqual(cap.tier, HG.WriteTier.TIER_1_BATTERY_QUERY)
                self.assertEqual(tuple(c for c, on in (("output", cap.allow_write),
                                                       ("feature", cap.allow_feature)) if on), channels)
                policy = HG.policy_for(name, allowed_paths=HG.UNRESTRICTED_PATHS)
                self.assertIs(policy.write_validator, HG._POLL_CHECKS[name][0])
                self.assertIs(policy.feature_validator, HG._POLL_CHECKS[name][1])
                for validator in (policy.write_validator, policy.feature_validator):
                    self.assertIsNotNone(validator)
                    self.assertNotIsInstance(validator, HG._PollFloor)

    def test_the_floor_is_still_the_default_for_an_unreviewed_reader(self):
        caps = {**HG.PROVIDER_WRITE_CAPABILITIES, "zz_new_reader": HG.QUERY_BOTH}
        with patch.object(HG, "PROVIDER_WRITE_CAPABILITIES", caps):
            self.assertEqual(HG.poll_floor_gap_register(), (("zz_new_reader", ("output", "feature")),))
            policy = HG.policy_for("zz_new_reader", allowed_paths=HG.UNRESTRICTED_PATHS)
        self.assertIsInstance(policy.write_validator, HG._PollFloor)
        self.assertIs(policy.write_validator, policy.feature_validator)


class ReviewedPollAllowlistTests(unittest.TestCase):
    def test_every_provider_frame_passes_and_reaches_the_fake_device(self):
        frames = legit_frames()
        self.assertEqual(set(frames), set(RETIRED))
        for name, channels in frames.items():
            self.assertEqual(tuple(c for c in ("output", "feature") if c in channels), RETIRED[name], name)
            for channel, sent in channels.items():
                raw, dev = _poll(name)
                for frame in sent:
                    frame = bytes(frame)
                    with self.subTest(provider=name, channel=channel, frame=frame[:8].hex()):
                        self.assertIsNone(HG.tier0_denylist_reason(frame))
                        self.assertEqual(_send(dev, channel)(frame), len(frame))
                self.assertEqual(len(raw.writes if channel == "output" else raw.features), len(sent))

    def test_fixed_allowlists_are_exactly_the_provider_frames(self):
        # A fixed-set allowlist may not grow past what the provider sends: probe each one with every
        # frame any other retired reader sends, plus every legit frame of its own.
        everything = {bytes(f) for chans in legit_frames().values() for fs in chans.values() for f in fs}
        for name, channels in legit_frames().items():
            for channel, sent in channels.items():
                check = HG._POLL_CHECKS[name][0 if channel == "output" else 1]
                own = {bytes(f) for f in sent}
                extra = sorted(f[:10].hex(" ") for f in everything - own if check(f) is None)
                with self.subTest(provider=name, channel=channel):
                    self.assertEqual(extra, [], "allowlist accepts frames its provider never sends")

    def test_mutated_opcodes_lengths_and_padding_are_blocked(self):
        for name, channels in legit_frames().items():
            for channel, sent in channels.items():
                allowed = {bytes(f) for f in sent}
                check = HG._POLL_CHECKS[name][0 if channel == "output" else 1]
                for frame in sorted(allowed)[:16]:
                    for label, mutated in _mutations(frame):
                        if mutated in allowed or _equivalent(name, frame, label):
                            continue
                        with self.subTest(provider=name, channel=channel, mutation=label,
                                          frame=frame[:6].hex()):
                            self.assertIsNotNone(check(mutated), mutated[:12].hex(" "))
                raw, dev = _poll(name)
                with self.assertRaises(HG.HidWriteBlockedError):
                    _send(dev, channel)(bytes(sorted(allowed)[0])[:-1])
                self.assertEqual(raw.writes + raw.features, [])

    def test_tier0_destructive_prefixes_are_blocked_on_every_channel(self):
        self.assertEqual(set(TIER0_FRAMES), {s.name for s in HG.TIER0_FLOOR_DENYLIST})
        for name in RETIRED:
            for channel in ("output", "feature"):
                raw, dev = _poll(name)
                for signature, frame in TIER0_FRAMES.items():
                    with self.subTest(provider=name, channel=channel, signature=signature):
                        self.assertIsNotNone(HG.tier0_denylist_reason(frame))
                        with self.assertRaises(HG.HidWriteBlockedError):
                            _send(dev, channel)(frame)
                self.assertEqual(raw.writes + raw.features, [])

    def test_unused_channel_is_closed(self):
        for name, channels in legit_frames().items():
            for channel in ("output", "feature"):
                cap = HG.PROVIDER_WRITE_CAPABILITIES[name]
                if channel in channels:
                    continue
                frames = next(iter(channels.values()))
                raw, dev = _poll(name)
                with self.subTest(provider=name, channel=channel):
                    with self.assertRaises(HG.HidWriteBlockedError):
                        _send(dev, channel)(bytes(frames[0]))
                    check = HG._POLL_CHECKS[name][0 if channel == "output" else 1]
                    if (cap.allow_write if channel == "output" else cap.allow_feature):
                        self.fail("channel allowed by capability but absent from provider frames")
                    self.assertIsNotNone(check(bytes(frames[0])))
                self.assertEqual(raw.writes + raw.features, [])


class StructuralGrammarTests(unittest.TestCase):
    """Edge cases of the structurally bounded (non fixed-set) grammars."""

    def _blocked(self, name, frame, channel="output"):
        check = HG._POLL_CHECKS[name][0 if channel == "output" else 1]
        self.assertIsNotNone(check(bytes(frame)), (name, bytes(frame)[:12].hex(" ")))

    def test_barracuda_x_requires_crc_sequence_and_documented_command(self):
        good = barracuda_x.build_ys_frame(barracuda_x.build_get_payload(5, barracuda_x.CMD_BATTERY))
        bad_crc = bytearray(good)
        bad_crc[3] ^= 1
        self._blocked("barracuda_x", bad_crc)
        for seq in (0, 128, 255):
            payload = bytes((0x50, 0x41, 0x08, seq, 0x03, 0x21, 0x00, 0x00))
            self._blocked("barracuda_x", barracuda_x.build_ys_frame(payload))
        for cmd in (0x20, 0x22, 0x29, 0x2B, 0xE1):
            self._blocked("barracuda_x", barracuda_x.build_ys_frame(bytes((0x50, 0x41, 0x08, 5, 0x03, cmd, 0, 0))))
        # A remote-mode value other than on/off, or a SET (type 02) on the customer group.
        self._blocked("barracuda_x", barracuda_x.build_ys_frame(bytes((0x50, 0x41, 0x0E, 5, 0x02, 0xE1, 0x02))))
        self._blocked("barracuda_x", barracuda_x.build_ys_frame(bytes((0x50, 0x41, 0x08, 5, 0x02, 0x21, 0, 0))))

    def test_sony_inzone_requires_valid_tid_and_checksum(self):
        for tid in (2, 1000, 65535):
            self.assertIsNone(HG._sony_inzone_poll_output(sony_inzone.battery_get(tid)))
        for tid in (0, 1):
            report = bytearray(sony_inzone.battery_get(2))
            report[11:13] = tid.to_bytes(2, "little")
            report[13] = sum(report[6:13]) & 255
            self._blocked("sony_inzone", report)
        report = bytearray(sony_inzone.battery_get(77))
        report[13] ^= 1
        self._blocked("sony_inzone", report)
        report = bytearray(sony_inzone.battery_get(77))
        report[10] = 0x02                            # a SET instead of the GET opcode
        report[13] = sum(report[6:13]) & 255
        self._blocked("sony_inzone", report)

    def test_mchose_qhw_checks_the_xor_check_code(self):
        good = [0x4D] + mchose_qhw_keyboard.make_request(9)
        self.assertIsNone(HG._mchose_qhw_poll_output(bytes(good)))
        good[8] ^= 1
        self._blocked("mchose_qhw_keyboard", good)
        other_cmd = [0x4D, 1, 3, 0, 5, 9, 0, 9, 0x0E ^ 9]
        self._blocked("mchose_qhw_keyboard", other_cmd)

    def test_vgn_v4_only_carries_the_battery_request(self):
        rid = 9
        other = bytearray(V4.make_request(rid))
        other[1] = 0x88                              # a different vendor-bytech command
        other[63] = V4.calculate_crc(rid, bytes(other[1:]))
        self._blocked("vgn_v4_keyboard", other)
        split, _ = V4.w8k_split_frames(bytes(other), rid, report_bytes=20)
        self._blocked("vgn_v4_keyboard", split[0][3])
        # The chunk index must match the carried slice (chunk 1 holds 0x87; chunks 2..4 are zero, so
        # relabel chunk 1 as chunk 2), and a chunk needs a valid sum checksum.
        frames, _ = V4.w8k_split_frames(V4.make_request(rid), rid, report_bytes=20)
        swapped = bytearray(frames[0][3])
        swapped[3] = (swapped[3] & 0x80) | 2
        swapped[5 + (swapped[4] & 0x7F)] = sum(swapped[1:5 + (swapped[4] & 0x7F)]) & 0xFF
        self._blocked("vgn_v4_keyboard", swapped)
        bad_sum = bytearray(frames[0][3])
        bad_sum[5 + (bad_sum[4] & 0x7F)] ^= 1
        self._blocked("vgn_v4_keyboard", bad_sum)
        self._blocked("vgn_v4_keyboard", bytes((0,)) + V4.make_request(rid)[1:])

    def test_logitech_centurion_only_sends_lookups_and_reads(self):
        good = LC.bridge_frame(3, 5, 0x00)
        self.assertIsNone(HG._logitech_centurion_poll_output(bytes(good)))
        for frame in (
            LC.direct_frame(0, 0, [0x00, 0xC0]),          # root lookup of a firmware feature
            LC.direct_frame(0, 0, [0x18, 0x02]),          # root lookup of device reset
            LC.direct_frame(0, 0x10, [0x00, 0x01]),       # root fn 1 (ping) with an argument
            LC.direct_frame(2, 0x20, [1]),                 # fn 2
            LC.direct_frame(2, 0x10, [1, 2]),              # fn 1 with two arguments
            LC.direct_frame(2, 0x00, [1]),                 # fn 0 with an argument
            LC.bridge_frame(3, 5, 0x10, [1, 1]),           # bridged fn 1 with two arguments
            LC.bridge_frame(3, 0, 0, [0x00, 0x03]),        # bridge-only roots differ from receiver roots
            LC.direct_frame(0, 0, [0x01, 0x04]),
        ):
            self._blocked("logitech_centurion", frame)
        wrong_sw = list(good)
        wrong_sw[9] = 0x02                                # software ID 2
        self._blocked("logitech_centurion", wrong_sw)
        wrong_len = list(good)
        wrong_len[5] = 0x04                               # sub-length does not match the sub-payload
        self._blocked("logitech_centurion", wrong_len)

    def test_variable_length_grammars_stay_zero_padded_and_bounded(self):
        cases = (("am_infinity_97", "output", bytes.fromhex("06 06 80 05 5A 02 00 CF 30"), 62, 4096),
                 ("moondrop", "output", b"\x4b\x80\x27\x00", 4, 4096),
                 ("asus_headset", "output", b"\xcc\x12\x07\x00\x00", 5, 4096),
                 ("betop", "output", b"\x02\xad", 5, 64),
                 ("hyperx", "output", b"\x06\xff\xbb\x02", 5, 64),
                 ("edifier_audio", "output", bytes((0x2E, 0xAA, 0xEC, 0xF2, 0, 0, 0x88)), 64, 512),
                 ("hyperx_stinger_core", "feature", hyperx_stinger_core.BATTERY_PREFIX, 32, 128),
                 ("mchose_qhw_keyboard", "output", bytes([0x4D] + mchose_qhw_keyboard.make_request(3)), 9, 4096))
        self.assertEqual({c[0] for c in cases}, VARIABLE_LENGTH)
        for name, channel, head, lo, hi in cases:
            with self.subTest(provider=name):
                check = HG._POLL_CHECKS[name][0 if channel == "output" else 1]
                self.assertIsNone(check(head.ljust(lo, b"\0")))
                self.assertIsNone(check(head.ljust(hi, b"\0")))
                self.assertIsNotNone(check(head.ljust(lo, b"\0")[:lo - 1]))
                self.assertIsNotNone(check(head.ljust(hi + 1, b"\0")))
                self.assertIsNotNone(check(head.ljust(lo, b"\0") + b"\x01"))
        self.assertIsNotNone(HG._asus_headset_poll_output(b"\xcc\x12\x09".ljust(64, b"\0")))
        self.assertIsNotNone(HG._betop_poll_output(b"\x02\x15" + bytes(63)))   # 65B > Report 02 maximum
        self.assertIsNotNone(HG._betop_poll_output(b"\x02\x16" + bytes(62)))
        self.assertIsNotNone(HG._hyperx_stinger_poll_feature(hyperx_stinger_core.BATTERY_PREFIX.ljust(129, b"\0")))
        self.assertIsNotNone(HG._edifier_audio_poll_output(bytes((0x2E, 0xAA, 0xEC, 0x66, 0, 0, 0x02)).ljust(64, b"\0")))
        bad_sum = bytearray(edifier_audio.make_ec_request(0xD0, 64))
        bad_sum[6] ^= 1
        self.assertIsNotNone(HG._edifier_audio_poll_output(bytes(bad_sum)))
        self.assertIsNotNone(HG._pmo_keyboard_poll_output(pmo_keyboard.build_request(0x30, 0, 56)))
        self.assertIsNotNone(HG._zhuaudio_poll_output(bytes(zhuaudio.battery_request(4)[:11]) + b"\xab" + bytes(52)))


if __name__ == "__main__":
    unittest.main()

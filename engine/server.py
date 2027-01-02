"""Private offline manager; bounded readers and request-tagged partial snapshots.

No GUI, socket, updater or persistent service. Vendor
readers see only one proven physical instance at a time. Two lazy child slots
are controlled by kill-on-close jobs, including nested Bluetooth helpers.
Verified DPI edits and device controls share the same bounded, identity-scoped readers.
"""
from __future__ import annotations

import argparse
import hashlib
import importlib
import json
import logging
import math
import queue
import re
import secrets
import sys
import threading
import time
from collections import Counter
from contextlib import contextmanager
from dataclasses import asdict, replace
from datetime import datetime, timezone, timedelta
from functools import lru_cache

_REAL_SLEEP = time.sleep

from device_pack import EMPTY_PACK, load_pack, parse_pack
from diagnostics_projection import (
    A5V2_FAILURE_REASONS,
    ASUS_OMNI_DIAGNOSTICS,
    CHERRY_DIAGNOSTICS,
    FA6X_DIAGNOSTICS,
    LINGBAO_DIAGNOSTICS,
    PROJECTED_DIAGNOSTIC_PROVIDERS,
    READER_DIAGNOSTIC_LIMIT,
    READER_HEALTH_LIMIT,
    ZHUAUDIO_DIAGNOSTICS,
    apply_reader_diagnostics,
    fa6x_diagnostic_summary,
    filter_provider_diagnostics,
    reader_health_summary,
)

PROVIDERS = (
    ("asus_azoth", "AsusAzothProvider"), ("mchose_g3v2", "MchoseG3V2Provider"),
    ("eweadn_x23", "EweadnX23Provider"), ("eweadn_x87", "EweadnX87Provider"),
    ("eweadn_x98_8k", "EweadnX98Provider"),
    ("weikav_nut75", "Nut75Provider"), ("veekos_shine60", "Shine60Provider"),
    ("aula_mouse", "AulaMouseProvider"), ("aula_keyboard", "AulaKeyboardProvider"),
    ("aula_f87v2c", "AulaF87V2CProvider"),
    ("razer", "RazerProvider"), ("audeze", "AudezeProvider"),
    ("wlmouse", "WLmouseProvider"), ("mchose", "MchoseProvider"),
    ("mchose_headset", "MchoseHeadsetProvider"),
    ("atk_headset", "AtkHeadsetProvider"),
    ("atk_n9_serial", "AtkN9SerialProvider"),
    ("atk_hechi", "AtkHechiProvider"),
    ("atk_hfd_keyboard", "AtkHfdKeyboardProvider"),
    ("atk_axe_gamepad", "AtkAxeGamepadProvider"),
    ("moondrop", "MoondropProvider"),
    ("sony_inzone", "SonyInzoneProvider"),
    ("misiom_scorpio", "MisiomScorpioProvider"),
    ("sony_gamepad", "SonyGamepadProvider"),
    ("ikf_headset", "IkfHeadsetProvider"),
    ("pmo_keyboard", "PmoKeyboardProvider"),
    ("darmoshark_m3", "DarmosharkM3Provider"),
    ("darkrim_headset", "DarkrimHeadsetProvider"),
    ("barracuda_x", "BarracudaXProvider"),
    ("zhuaudio", "ZhuAudioProvider"),
    ("g3m", "G3mProvider"), ("eweadn", "EweadnProvider"),
    ("eweadn_s9pro", "EweadnS9ProProvider"),
    ("valkyrie", "ValkyrieProvider"),
    ("vgn_keyboard", "VgnKeyboardProvider"),
    ("vgn_keyboard_wired", "VgnKeyboardWiredProvider"),
    ("cherry", "CherryProvider"),
    ("lingbao", "LingbaoProvider"),
    ("vgn_beiying", "VgnBeiyingProvider"),
    ("vgn_v4_keyboard", "VgnV4KeyboardProvider"),
    ("vgn_dragonfly3", "VgnDragonfly3Provider"),
    ("vgn_ry_ms", "VgnRyMsProvider"),
    ("vgn_kc2", "VgnKc2Provider"),
    ("ajazz_aj179_nlp", "AjazzAj179NlpProvider"),
    ("ajazz_ak980", "AjazzAk980Provider"),
    ("am_infinity_97", "AmInfinity97Provider"),
    ("inphic", "InphicProvider"),
    ("ninjutso_legacy", "NinjutsoLegacyProvider"),
    ("flydigi", "FlydigiProvider"),
    ("betop", "BetopProvider"),
    ("betop_t9", "BetopT9Provider"),
    ("mchose_qhw_keyboard", "MchoseQhwKeyboardProvider"),
    ("mchose_glw_keyboard", "MchoseGlwKeyboardProvider"),
    ("mchose_k99v3", "MchoseK99V3Provider"), ("mchose_v9pro2", "MchoseV9Pro2Provider"),
    ("mchose_by_keyboard", "MchoseByKeyboardProvider"),
    ("hyperx_alpha2", "HyperXAlpha2Provider"), ("hyperx_cloud3", "HyperXCloud3Provider"),
    ("hyperx_cloud_flight", "HyperXCloudFlightProvider"),
    ("hyperx_flight_s", "HyperXFlightSProvider"),
    ("hyperx_stinger_core", "HyperXStingerCoreProvider"),
    ("hecate_g5max", "HecateG5MaxProvider"),
    ("langtu_m8led", "LangtuM8LedProvider"),
    ("leobog_gm3", "LeobogGm3Provider"),
    ("aula_sc360se", "AulaSc360SeProvider"),
    ("cherry_mw5500", "CherryMW5500Provider"),
    ("hyperx", "HyperXProvider"), ("keychron", "KeychronProvider"),
    ("pulsar", "PulsarProvider"), ("jbl", "JblProvider"),
    ("dareu", "DareuProvider"),
    ("dareu_hs", "DareuHsProvider"),
    ("dareu_headset", "DareuHeadsetProvider"),
    ("delux", "DeluxProvider"),
    ("rapoo", "RapooProvider"),
    ("rapoo_mt560", "RapooMT560Provider"),
    ("rapoo_vt9", "RapooVT9Provider"),
    ("fa6x_passive", "Fa6xPassiveProvider"),
    ("rainyrt", "RainyRTProvider"),
    ("logitech", "LogitechProvider"), ("steelseries", "SteelSeriesProvider"),
    ("barracuda", "BarracudaProvider"), ("asus", "AsusProvider"),
    ("asus_omni", "AsusOmniProvider"), ("asus_headset", "AsusHeadsetProvider"),
    ("gwolves", "GWolvesProvider"), ("lofree", "LofreeProvider"),
    ("astro", "AstroProvider"), ("corsair", "CorsairProvider"),
    ("lamzu", "LamzuProvider"), ("am_infinity", "AmInfinityProvider"),
    ("steelseries_elite", "SteelSeriesEliteProvider"),
    ("logitech_centurion", "LogitechCenturionProvider"),
    ("hyperx_cloud3s", "HyperXCloud3SProvider"), ("nzxt", "NzxtProvider"),
    ("xiaomi_mouse", "XiaomiMouseProvider"),
    ("lunafury", "LunafuryProvider"),
    ("vaxee", "VaxeeProvider"),
    ("nuphy_io", "NuPhyIoProvider"),
    ("atk_holtek", "AtkHoltekProvider"),
    ("logitech_f2", "LogitechF2Provider"),
    ("nintendo_switch", "NintendoSwitchProvider"),
    ("eightbitdo", "EightBitDoProvider"),
    ("atk_mercury", "AtkMercuryProvider"),
    ("vgn_zhou", "VgnZhouProvider"),
    ("incott", "IncottProvider"),
    ("aula_sc580se", "AulaSc580seProvider"),
    ("bigbigwon", "BigBigWonProvider"),
    ("gamesir", "GameSirProvider"),
    ("zowie", "ZowieProvider"),
    ("hyperx_flight2", "HyperxFlight2Provider"),
    ("edifier_audio", "EdifierAudioProvider"),
    ("sony_inzone_h9", "SonyInzoneH9Provider"),
    ("bloody_r72pro", "BloodyR72ProProvider"),
    ("acer_okr239", "AcerOkr239Provider"),
    ("machenike_l7mix", "MachenikeL7MixProvider"),
    ("atk_nearlink", "AtkNearlinkProvider"),
    ("razer_kraken_v3pro", "RazerKrakenV3ProProvider"),
    ("vgn_f1_compx", "VgnF1CompxProvider"),
    ("machenike_iton", "MachenikeItonProvider"),
    ("vgn_siren_v2", "VgnSirenV2Provider"),
    ("sony_inzone_mouse", "SonyInzoneMouseProvider"),
    ("akko_yzw", "AkkoYzwProvider"),
    ("ikbc_1a81", "Ikbc1a81Provider"),
    ("leadjoy_zhiwan", "LeadJoyZhiwanProvider"),
    ("blackshark_joybuds_ble", "BlackSharkJoyBudsBleProvider"),
    ("saitek_rat9", "SaitekRat9Provider"),
    ("driver_queries", "DriverQueriesProvider"),
    ("bluetooth", "BluetoothProvider"),
    ("xinput", "XInputProvider"),
    ("airpods_ble", "AirPodsBleProvider"),
    ("phone_link", "PhoneLinkProvider"),
    ("families", "FamiliesProvider"),
)
PROVIDER_VIDS = {
    "asus_azoth": (0x0B05,), "mchose_g3v2": (0x3837,),
    "eweadn_x23": (0x04F3,), "eweadn_x87": (0x0C45,),
    "eweadn_x98_8k": (0x372E,),
    "weikav_nut75": (0x0C45,), "veekos_shine60": (0x3151,),
    "aula_mouse": (0x320F,), "aula_keyboard": (0x0C45, 0x05AC, 0x342D),
    "aula_f87v2c": (0x0C45,),
    "razer": (0x1532,), "audeze": (0x3329,), "wlmouse": (0x36A7,),
    "mchose": (0x5253, 0x3837, 0xA8A5, 0x2023, 0x0BDA, 0x41E4), "hyperx_alpha2": (0x03F0,),
    "mchose_headset": (0x291D, 0x3837, 0x10D6),
    "atk_headset": (0x373B,),
    "atk_n9_serial": (0x373B,),
    "atk_hechi": (0x373B,),
    "atk_hfd_keyboard": (0x373B,),
    "atk_axe_gamepad": (0x413D, 0x373B),
    "moondrop": (0x35D8,),
    "sony_inzone": (0x054C,),
    "misiom_scorpio": (0x3206, 0x39A5),
    "sony_gamepad": (0x054C,),
    "ikf_headset": (0x38B1,),
    "pmo_keyboard": (0x36B0,),
    "darmoshark_m3": (0x248A,),
    "darkrim_headset": (0x3654,),
    "barracuda_x": (0x1532,),
    "zhuaudio": (0x3654,),
    "g3m": (0x320F,), "eweadn": (0x089D,), "flydigi": (0x37D7,),
    "betop": (0x20BC, 0x20DD),
    "betop_t9": (0x20BC,),
    "eweadn_s9pro": (0x372E,),
    "valkyrie": (0x374A,),
    "vgn_keyboard": (0x320F,), "vgn_keyboard_wired": (0x320F,),
    "cherry": (0x046A,), "cherry_mw5500": (0x046A,),
    "hyperx_flight_s": (0x0951,),
    "hyperx_stinger_core": (0x03F0, 0x0951),
    "lingbao": (0x088D,),
    "vgn_beiying": (0x258A, 0x391D),
    "vgn_v4_keyboard": (0x391D, 0x373B, 0x372E),
    "vgn_dragonfly3": (0x391D,), "vgn_ry_ms": (0x391D,), "vgn_kc2": (0x391D,), "ninjutso_legacy": (0x1915,),
    "ajazz_aj179_nlp": (0x7768,),
    "ajazz_ak980": (0x0C45,),
    "am_infinity_97": (0x0E8D,),
    "inphic": (0x7768,),
    "mchose_qhw_keyboard": (0x3837,), "mchose_glw_keyboard": (0x3837,), "mchose_k99v3": (0x3837,),
    "mchose_v9pro2": (0x3837,),
    "mchose_by_keyboard": (0x05AC, 0x3554, 0x3837, 0x41E4),
    "hyperx_cloud3": (0x03F0,), "hyperx": (0x03F0,), "keychron": (0x3434,),
    "hyperx_cloud_flight": (0x0951, 0x03F0),
    "hecate_g5max": (0x35BB,),
    "langtu_m8led": (0xB6A4,),
    "leobog_gm3": (0x258A,),
    "aula_sc360se": (0x249A, 0x248A),
    "pulsar": (0x3554, 0x35BB, 0x373B, 0x3770, 0x3710, 0x391D), "jbl": (0x0ECB,),
    "dareu": (0x260D,),
    "dareu_hs": (0x260D,),
    "dareu_headset": (0x260D,),
    "delux": (0x3554,),
    "rapoo": (0x24AE,),
    "rapoo_mt560": (0x24AE,),
    "rapoo_vt9": (0x24AE,),
    "fa6x_passive": (0x1D57,),
    "rainyrt": (0x36B0,),
    "logitech": (0x046D,), "steelseries": (0x1038,), "barracuda": (0x1532,),
    "asus": (0x0B05,), "gwolves": (0x33E4,), "lofree": (0x388D,),
    "asus_omni": (0x0B05,), "asus_headset": (0x0B05,),
    "astro": (0x046D, 0x9886), "corsair": (0x1B1C,), "lamzu": (0x373E, 0x37B0),
    "am_infinity": (0x3151,), "steelseries_elite": (0x1038,),
    "logitech_centurion": (0x046D,), "hyperx_cloud3s": (0x03F0,), "nzxt": (0x1E71,),
    "xiaomi_mouse": (0x2717,),
    "lunafury": (0x373E,),
    "vaxee": (0x3057,),
    "nuphy_io": (0x19F5,),
    "atk_holtek": (0x373B,),
    "logitech_f2": (0x046D, 0x9886),
    "nintendo_switch": (0x057E,),
    "eightbitdo": (0x2DC8,),
    "atk_mercury": (0x373B,),
    "vgn_zhou": (0x372E,),
    "incott": (0x093A,),
    "aula_sc580se": (0x248D,),
    "bigbigwon": (0x413D, 0xE2B7),
    "gamesir": (0x3537,),
    "zowie": (0x04A5,),
    "hyperx_flight2": (0x03F0,),
    "edifier_audio": (0x2D99, 0x35BB),
    "sony_inzone_h9": (0x054C,),
    "bloody_r72pro": (0x1956,),
    "acer_okr239": (0xA8A6,),
    "machenike_l7mix": (0x248A,),
    "atk_nearlink": (0x373B,),
    "razer_kraken_v3pro": (0x1532,),
    "vgn_f1_compx": (0x25A7,),
    "machenike_iton": (0x369B,),
    "vgn_siren_v2": (0x391D,),
    "sony_inzone_mouse": (0x054C,),
    "akko_yzw": (0x25A7,),
    "ikbc_1a81": (0x1A81,),
    "leadjoy_zhiwan": (0x4131,),
    "blackshark_joybuds_ble": (0x3654,),
    "saitek_rat9": (0x0738,),
    "driver_queries": (0x046A, 0x05AC, 0x0738, 0x0B05, 0x0D8C, 0x0E8D, 0x0ECB, 0x248A, 0x258A, 0x2B0D, 0x342D, 0x3554, 0x35BB, 0x3654, 0x36EB, 0x372E, 0x3837, 0x391D, 0x395A, 0x41E4, 0x997C),
}
# Architecture v2: declarative families (engine/families) declare their own vendors.
from families import vendor_ids as _family_vendor_ids  # noqa: E402
PROVIDER_VIDS["families"] = _family_vendor_ids()
NATIVE = {(0x373B, 0x1278), (0x03F0, 0x098D)}
MAX_DEVICES = 64
MAX_RETAIN_SECONDS = 300
MAX_ROUND_SECONDS = 36
MAX_PARTIALS = 96
MAX_READER_TASKS = 96
BLUETOOTH_EMPTY_POLL_THRESHOLD = 3
BLUETOOTH_POLL_SECONDS = 60
# A healthy watcher prints a snapshot at least once a minute; older means it is wedged.
BLUETOOTH_WATCHER_FRESH_SECONDS = 150
# #4244: after a cable/receiver attach or detach the battery PMIC needs a few
# seconds before its charging flag flips; one settle re-poll reads it again.
PMIC_SETTLE_SECONDS = 3.5
BLUETOOTH_EMPTY_POLL_SECONDS = 300
AIRPODS_BLE_POLL_SECONDS = 8
PHONE_LINK_POLL_SECONDS = 12
SYSTEM_PROVIDERS = frozenset({"bluetooth", "xinput", "airpods_ble", "phone_link"})
GAMEPAD_PROVIDERS = frozenset({"flydigi", "betop", "betop_t9", "bigbigwon", "gamesir", "sony_gamepad", "nintendo_switch", "eightbitdo", "bluetooth", "xinput", "atk_axe_gamepad", "leadjoy_zhiwan"})
# Providers whose per-physical query is gated by recognized_candidate_count()
# so unrecognised PIDs under a shared vendor ID never spawn empty queries.
CANDIDATE_GATED_PROVIDERS = frozenset({
    "driver_queries",
    "delux", "vgn_ry_ms", "vgn_kc2", "sony_inzone", "sony_gamepad", "darkrim_headset", "barracuda_x", "asus_headset", "valkyrie",
    "vgn_keyboard_wired", "weikav_nut75", "veekos_shine60", "eweadn_x23", "eweadn_x87", "eweadn_x98_8k", "mchose_g3v2", "asus_azoth",
    "rainyrt", "xiaomi_mouse", "lunafury", "darmoshark_m3", "ajazz_ak980", "aula_f87v2c", "aula_keyboard",
    "mchose_by_keyboard", "mchose_glw_keyboard", "mchose_k99v3", "mchose_qhw_keyboard", "atk_n9_serial", "hecate_g5max", "langtu_m8led", "leobog_gm3", "aula_sc360se",
    "vaxee", "nuphy_io", "atk_holtek", "logitech_f2", "nintendo_switch",
    "dareu_hs", "dareu_headset", "eightbitdo", "atk_mercury", "vgn_zhou", "incott",
    "aula_sc580se", "bigbigwon", "gamesir", "zowie", "hyperx_flight2", "edifier_audio", "sony_inzone_h9",
    "bloody_r72pro", "acer_okr239", "machenike_l7mix", "atk_nearlink", "atk_axe_gamepad", "razer_kraken_v3pro", "vgn_f1_compx",
    "misiom_scorpio", "machenike_iton", "vgn_siren_v2", "sony_inzone_mouse", "akko_yzw", "ikbc_1a81", "leadjoy_zhiwan", "blackshark_joybuds_ble", "saitek_rat9",
})
# Automatic polls of a device-scoped reader that keeps finding its device but no
# reading (asleep, off, out of range) back off: 60, 120, then 300 seconds, so an
# idle receiver is not asked again every round (#588). Any reading, a forced
# sync, a targeted (device/physical) refresh or a topology change resumes at once.
# Passive and system readers send nothing or run their own schedule.
IDLE_BACKOFF_SECONDS = (60, 120, 300)
IDLE_BACKOFF_AFTER = 2
IDLE_BACKOFF_EXEMPT = frozenset({"rapoo", "rapoo_mt560", "rapoo_vt9", "fa6x_passive", "rainyrt", "inphic", "jbl", "eweadn_x23", "sony_gamepad", "dareu_headset", "incott", "hyperx_flight2", "atk_axe_gamepad", "ikbc_1a81", "blackshark_joybuds_ble", "standard_hid"}) | SYSTEM_PROVIDERS
NO_CHARGING_EVIDENCE = {"delux", "vgn_ry_ms", "vgn_kc2", "vgn_v4_keyboard", "vgn_zhou", "ikf_headset", "pmo_keyboard", "darmoshark_m3", "atk_n9_serial", "atk_mercury", "misiom_scorpio", "saitek_rat9", "betop_t9", "bluetooth", "xinput", "standard_hid", "lofree", "keychron", "am_infinity", "xiaomi_mouse", "rapoo_vt9", "hyperx_flight_s", "inphic", "ajazz_ak980", "aula_f87v2c", "langtu_m8led", "leobog_gm3", "dareu_hs", "dareu_headset", "bloody_r72pro", "vgn_siren_v2", "ikbc_1a81"}
READER_DIAGNOSTICS = {"bluetooth", "families", "ninjutso_legacy", "betop", "betop_t9", "bigbigwon", "gamesir", "sony_inzone", "sony_inzone_h9", "sony_gamepad", "ikf_headset", "pmo_keyboard", "darmoshark_m3", "darkrim_headset", "barracuda_x", "keychron", "eweadn_x23", "eweadn_x98_8k", "delux", "vgn_ry_ms", "vgn_kc2", "vgn_v4_keyboard", "vgn_zhou", "ajazz_aj179_nlp", "ajazz_ak980", "aula_keyboard", "aula_f87v2c", "aula_sc360se", "aula_sc580se", "am_infinity_97", "inphic", "incott", "mchose_qhw_keyboard", "mchose_glw_keyboard", "mchose_k99v3", "mchose_by_keyboard", "mchose_headset", "atk_headset", "atk_n9_serial", "atk_hechi", "atk_hfd_keyboard", "atk_axe_gamepad", "atk_holtek", "atk_mercury", "vgn_keyboard", "vgn_keyboard_wired", "vgn_beiying", "rapoo", "rapoo_mt560", "rapoo_vt9", "moondrop", "mchose", "eweadn_s9pro", "valkyrie", "pulsar", "fa6x_passive", "rainyrt", "cherry", "cherry_mw5500", "hyperx_cloud3", "hyperx_cloud_flight", "hyperx_flight2", "hyperx_flight_s", "hyperx_stinger_core", "hecate_g5max", "edifier_audio", "langtu_m8led", "leobog_gm3", "lingbao", "zhuaudio", "asus_azoth", "asus_omni", "xiaomi_mouse", "lunafury", "vaxee", "zowie", "nuphy_io", "logitech_f2", "nintendo_switch", "dareu_hs", "dareu_headset", "eightbitdo", "bloody_r72pro", "acer_okr239", "machenike_l7mix", "atk_nearlink", "razer_kraken_v3pro", "vgn_f1_compx", "machenike_iton", "vgn_siren_v2", "sony_inzone_mouse", "akko_yzw", "ikbc_1a81", "leadjoy_zhiwan", "blackshark_joybuds_ble", "saitek_rat9", "driver_queries", "xinput", "airpods_ble", "phone_link"}
DPI_PROVIDERS = {
    "logitech": (0x046D,),
    "pulsar": (0x3554, 0x373B, 0x3770, 0x3710),
    "razer": (0x1532,),
    "mchose": (0x2023,),
    "asus": (0x0B05,),
    "asus_omni": (0x0B05,),
    "wlmouse": (0x36A7,),
    "lamzu": (0x373E,),
    "gwolves": (0x33E4,),
    "valkyrie": (0x374A,),
}
# Architecture v2 (C4): families join only when a reviewed adapter is listed in
# families.dpi.ADAPTERS; with none, the families write path does not exist.
from families import controls as _family_controls, dpi as _family_dpi  # noqa: E402
if _family_dpi.vendor_ids():
    DPI_PROVIDERS["families"] = _family_dpi.vendor_ids()

# set_control: how long the exact unit seen by the last live read may be controlled, s
CONTROL_LEASE_SECONDS = 90
# operation -> (capability flag, live value field) in DeviceStatus.controls. Which provider may
# run which operation is decided in hid_guard.control_ops_for(), next to its frame checks.
CONTROL_FIELDS = {
    "set_polling_rate": ("canSetPollingRate", "currentPollingHz"),
    "set_profile_slot": ("canSwitchProfileSlot", "activeProfileSlot"),
    "set_onboard_mode": ("canSwitchOnboardMode", "onboardMode"),
    "persist_onboard_dpi": ("canPersistOnboardDpi", None),
    "set_key_layout": ("canSwitchKeyLayout", "keyLayoutMode"),
    "set_backlight": ("canSetBacklight", "backlightLevel"),
}
# The only hosts a provider's webDriverUrl may open.
WEB_DRIVER_HOSTS = frozenset({"control.openmouse.app", "launcher.keychron.com"})


def _headset_guidance(lines):
    from providers.mchose_headset import GUIDANCE_SUMMARIES
    if not isinstance(lines, (list, tuple)):
        return None
    for line in lines:
        if isinstance(line, str) and line in GUIDANCE_SUMMARIES:
            return line, GUIDANCE_SUMMARIES[line]
    return None


def _bluetooth_diagnostics(lines):
    from providers.bluetooth import NATIVE_TIMEOUT_DIAGNOSTIC, POWERSHELL_TIMEOUT_DIAGNOSTIC
    if isinstance(lines, (list, tuple)):
        for message in (NATIVE_TIMEOUT_DIAGNOSTIC, POWERSHELL_TIMEOUT_DIAGNOSTIC):
            if message in lines:
                return [message]
    return []


def reader_diagnostics(provider):
    # These new readers emit only bounded, protocol-owned messages (no paths,
    # serials, product strings or raw exception text). Do not expose legacy logs.
    if provider.name not in READER_DIAGNOSTICS:
        return []
    if provider.name == "bluetooth":
        diagnostics = getattr(provider, "diagnostics", None)
        return _bluetooth_diagnostics(diagnostics()) if callable(diagnostics) else []
    lines = provider.reader_diagnostics() if provider.name in ("mchose", "pulsar", "keychron") else provider.diagnostics()
    if provider.name == "mchose_headset":
        guidance = _headset_guidance(lines)
        if guidance:
            return [guidance[0]]
    return filter_provider_diagnostics(provider.name, lines)


def utcnow():
    return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")


def clean_name(value):
    return "".join(c for c in str(value or "Wireless device") if c.isprintable())[:80]


def public_id(key):
    return "device-" + hashlib.sha256(str(key).encode("utf-8")).hexdigest()[:24]


_UNSET = object()


@lru_cache(maxsize=256)
def _secret_redaction(secrets):
    """One case-insensitive longest-first alternation for a group's private strings.

    Replaces the old per-secret re.sub loop: each name now costs a single regex
    pass instead of one per secret, and the placeholder produced by an earlier
    secret is never rescanned (a short secret can no longer corrupt "[redacted]").
    The cache is bounded; secrets are passed as a pre-sorted tuple.

    Falsy entries are dropped before compiling: an empty branch in the
    alternation matches at every position and would replace every character.
    """
    secrets = tuple(secret for secret in secrets if secret)
    if not secrets:
        return None
    return re.compile("|".join(re.escape(secret) for secret in secrets), re.IGNORECASE)


def _redaction_secrets(inventory):
    secrets = set()
    for info in inventory:
        for field in ("serial_number", "path", "physical_id"):
            value = info.get(field)
            if value:
                secrets.add(value.decode("utf-8", "replace") if isinstance(value, bytes) else str(value))
    return tuple(sorted(secrets, key=lambda value: (-len(value), value)))


def suppress_bluetooth_xinput(devices):
    """Prefer Windows Bluetooth percentages over duplicate XInput tiers."""
    count = sum(v.get("provider") == "bluetooth" and v.get("kind") == "gamepad"
                and v.get("online") and v.get("percent") is not None
                and "xbox" in v.get("name", "").casefold() for v in devices.values())
    hidden = set()
    # XInput provides no Bluetooth identity. This is a heuristic: skip the
    # lowest connected wireless slots, one per Bluetooth Xbox gamepad. Only
    # ALKALINE/NIMH tiers have approximate=True; wired/unknown slots are kept.
    for slot in range(4):
        key = public_id(f"xinput:{slot}")
        value = devices.get(key, {})
        if count and value.get("provider") == "xinput" and value.get("online") and value.get("approximate"):
            hidden.add(key)
            count -= 1
    return {key: value for key, value in devices.items() if key not in hidden}


DEDICATED_GAMEPAD_PROVIDERS = frozenset({
    "atk_axe_gamepad",
    "gamesir",
    "flydigi",
    "bigbigwon",
    "betop",
    "betop_t9",
    "leadjoy_zhiwan",
})


def suppress_dedicated_gamepad_xinput(devices):
    """Prefer a dedicated 2.4G gamepad reader over its generic XInput card."""
    count = sum(1 for v in devices.values()
                if v.get("provider") in DEDICATED_GAMEPAD_PROVIDERS
                and v.get("kind") == "gamepad" and v.get("online")
                and v.get("percent") is not None)
    hidden = set()
    for slot in range(4):
        if not count:
            break
        key = public_id(f"xinput:{slot}")
        value = devices.get(key, {})
        if value.get("provider") == "xinput" and value.get("online") and value.get("percent") is None:
            hidden.add(key)
            count -= 1
    return {key: value for key, value in devices.items() if key not in hidden}


# The same device seen twice while it charges: (cable VID, PID) -> (receiver VID, PID).
# Only declared pairs fold. Guessing by vendor merged two different mice of one
# brand (Codex replay, 2026-11-22), so a pair is added only from a user's
# diagnostics showing both cards. The native ATK receiver is paired in C#
# (WirelessLayout.NativeWiredTwins), not here.
CHARGING_TWINS = {
    (0x088D, 0x062E): (0x089D, 0x062F),   # EWEADN mouse: cable / receiver
    (0x3554, 0xF58F): (0x373B, 0x1085),   # ATK VXE R1 SE+: cable / receiver (#1090)
    (0x373B, 0x120A): (0x373B, 0x11D9),   # ATK A9 Air: cable / shared 8K dongle-L (#4816, name-guarded)
    (0x373B, 0x1300): (0x373B, 0x1216),   # ATK A9 Plus NK: wired / NANO receiver (#3391, #4870)
    (0x1D57, 0xFA2A): (0x1D57, 0xFA60),   # Delux M800 mini: cable / receiver (#1340)
    (0x046D, 0xC0A9): (0x046D, 0xC54F),   # Logitech PRO X3 SUPERSTRIKE: cable / receiver (#256)
    (0x046D, 0xC088): (0x046D, 0xC539),   # Logitech G Pro Wireless: cable / shared Lightspeed receiver (#2388, name-guarded)
    (0x391D, 0x1005): (0x391D, 0x1A05),   # VGN Dragonfly 3 Master: cable / receiver (#1403)
    (0x19F5, 0x1037): (0x19F5, 0x2620),   # NuPhy Node 100 LP: cable / receiver (#1489)
    (0x373B, 0x1261): (0x373B, 0x1262),   # ATK N9 V2 Ultimate: cable / receiver (ATK Hub 3.2.31)
    (0x373B, 0x12D3): (0x373B, 0x12D4),   # ATK N9 V2 PRO: cable / receiver (#1814)
    (0x373B, 0x12D5): (0x373B, 0x12D6),   # ATK N9 V2 ULTRA: cable / receiver (ATK Hub 3.2.31)
    (0x3537, 0x10B7): (0x3537, 0x10B9),   # GameSir G7 Pro: cable / 2.4G dongle (#2248)
    (0x3537, 0x10C5): (0x3537, 0x10C6),   # GameSir G7 Pro 8K: cable / 2.4G dongle (#2248)
    (0x3837, 0x402A): (0x3837, 0x1016),   # MCHOSE V7: cable / shared 1K receiver (#2250, name-guarded)
    (0x0B05, 0x1B82): (0x0B05, 0x1B84),   # ROG Pelta: USB-C cable / 2.4G dongle (#2619)
    (0x054C, 0x0FAE): (0x054C, 0x0FAF),   # Sony INZONE Mouse-A: cable / 2.4G dongle (#2240)
    (0xB6A4, 0x4000): (0xB6A4, 0x4001),   # Lingbao M8: cable / 2.4G dongle (#3982)
}

# Pairs whose receiver PID is shared across multiple models must also match exact card names.
_NAME_GUARDED_CHARGING_TWINS = frozenset({
    (0x046D, 0xC088),
    (0x1D57, 0xFA2A),
    (0x373B, 0x120A),
    (0x3837, 0x402A),
})

# Wired/receiver pairs whose wired protocol reports a live battery percent without
# a verified charging flag (#3504). Fold only when the receiver reading is not
# current, preserving charging/chargingKnown strictly without inventing charging.
WIRED_RECEIVER_TWINS = {
    (0x1532, 0x056E): (0x1532, 0x0565),   # Razer BlackShark V2 HyperSpeed: USB / 2.4G (#3504)
    (0x373B, 0x1300): (0x373B, 0x1216),   # ATK A9 Plus NK: wired / NANO receiver fallback when 0x0F charging unknown (#3391, #4870)
}


def fold_wired_receiver_twins(devices):
    """Presentation only: fold a declared cable reading into its inactive receiver card."""
    def model(d):
        vid, pid = d.get("vendorId"), d.get("productId")
        return (vid, pid) if type(vid) is int and type(pid) is int else None

    folded, hidden = {}, set()
    for cable_id, receiver_id in WIRED_RECEIVER_TWINS.items():
        cables = [d for d in devices if model(d) == cable_id]
        if len(cables) != 1:
            continue
        cable = cables[0]
        receivers = [d for d in devices if model(d) == receiver_id]
        if len(receivers) != 1:
            continue
        receiver = receivers[0]
        if (cable.get("kind") != receiver.get("kind") or not cable.get("online")
                or not cable.get("physicalId") or cable.get("physicalId") == receiver.get("physicalId")
                or cable.get("measurementState") != "current"
                or cable.get("percent") is None
                or receiver.get("measurementState") == "current"):
            continue
        merged = dict(receiver)
        merged.update({k: cable.get(k) for k in ("online", "connectionState", "percent", "charging",
                                                "chargingKnown", "fresh", "approximate",
                                                "confirmedAtUtc", "measuredAtUtc", "queriedAtUtc",
                                                "chargingCheckedAtUtc", "measurementState", "sourceQuality")
                       if k in cable})
        merged.pop("externalChargeSpike", None)
        merged["wiredTwinId"] = cable["id"]
        folded[receiver["id"]] = merged
        hidden.add(cable["id"])
    return ([folded.get(d["id"], d) for d in devices if d["id"] not in hidden],
            [{"name": d["name"], "kind": d["kind"]} for d in devices if d["id"] in hidden])


def fold_charging_twins(devices):
    """Presentation only: fold a declared cable/receiver pair into the receiver card.

    Exactly one cable card and one receiver card of the pair must be present
    (a second unit of the same model makes it ambiguous: keep both), on
    different connections, the cable reporting a current charging reading, and
    either the receiver reading stale or both readings within 3 points.
    """
    def model(d):
        vid, pid = d.get("vendorId"), d.get("productId")
        return (vid, pid) if type(vid) is int and type(pid) is int else None

    by_model = {}
    for d in devices:
        key = model(d)
        if key is not None:
            by_model.setdefault(key, []).append(d)
    folded, hidden = {}, set()
    for cable_id, receiver_id in CHARGING_TWINS.items():
        cables = by_model.get(cable_id, ())
        if len(cables) != 1:
            continue
        cable = cables[0]
        # Shared receiver PIDs (e.g. 1D57:FA60, 3837:1016): only pair a receiver already
        # identified with the exact same model name.
        receivers = [d for d in by_model.get(receiver_id, ())
                     if cable_id not in _NAME_GUARDED_CHARGING_TWINS or d.get("name") == cable.get("name")]
        if len(receivers) != 1:
            continue
        receiver = receivers[0]
        if (cable.get("kind") != receiver.get("kind") or not cable.get("online")
                or not cable.get("physicalId") or cable.get("physicalId") == receiver.get("physicalId")
                or cable.get("charging") is not True or cable.get("measurementState") != "current"
                or cable.get("percent") is None):
            continue
        if (receiver.get("measurementState") == "current" and receiver.get("percent") is not None
                and abs(receiver["percent"] - cable["percent"]) > 3):
            continue   # two current, different readings: two devices
        merged = dict(receiver)
        merged.update({k: cable.get(k) for k in ("online", "connectionState", "percent", "charging",
                                                "chargingKnown", "fresh", "approximate",
                                                "confirmedAtUtc", "measuredAtUtc", "queriedAtUtc",
                                                "chargingCheckedAtUtc", "measurementState", "sourceQuality")
                       if k in cable})
        merged.pop("externalChargeSpike", None)
        merged["chargingTwinId"] = cable["id"]
        folded[receiver["id"]] = merged
        hidden.add(cable["id"])
    return ([folded.get(d["id"], d) for d in devices if d["id"] not in hidden],
            [{"name": d["name"], "kind": d["kind"]} for d in devices if d["id"] in hidden])


_BT_DUP_GENERIC_WORDS = frozenset({
    "logi", "logitech", "signature", "mechanical", "wireless", "gaming",
    "keyboard", "mouse", "headset", "bluetooth", "bt", "pro", "device",
})


_BT_TOKEN_RE = re.compile(r"[a-z0-9]+")


@lru_cache(maxsize=512)
def _bt_model_tokens_cached(folded_name):
    tokens = _BT_TOKEN_RE.findall(folded_name)
    specific = frozenset(t for t in tokens if t not in _BT_DUP_GENERIC_WORDS and len(t) >= 2)
    alnum_model = frozenset(t for t in specific if any(c.isdigit() for c in t))
    return specific, alnum_model


def _bt_model_tokens(name):
    return _bt_model_tokens_cached(str(name or "").casefold())


def suppress_bluetooth_hidpp_duplicates(devices):
    """Hide redundant Windows Bluetooth BAS cards when Logitech BT HID++ already reads the same device (#1723)."""
    logi_bt = [
        d for d in devices
        if d.get("provider") == "logitech" and d.get("online")
        and (d.get("transport") == "Bluetooth"
             or (d.get("vendorId") == 0x046D
                 and type(d.get("productId")) is int
                 and 0xB000 <= d["productId"] <= 0xBFFF))
    ]
    if not logi_bt:
        return devices, []
    hidden_ids = set()
    used_keepers = set()
    suppressed = []
    for d in devices:
        if d.get("provider") != "bluetooth" or not d.get("online"):
            continue
        b_kind = d.get("kind")
        b_spec, b_model = _bt_model_tokens(d.get("name"))
        if not b_spec:
            continue
        matched_keeper = None
        for keeper in logi_bt:
            if keeper["id"] in used_keepers:
                continue
            k_kind = keeper.get("kind")
            if b_kind != k_kind and b_kind != "device":
                continue
            k_spec, k_model = _bt_model_tokens(keeper.get("name"))
            if not k_spec:
                continue
            if b_model or k_model:
                if not (b_model and k_model and (b_model & k_model)):
                    continue
            elif not (b_spec == k_spec and len(b_spec) >= 2):
                continue
            b_pct, k_pct = d.get("percent"), keeper.get("percent")
            if type(b_pct) is int and type(k_pct) is int and abs(b_pct - k_pct) > 15:
                continue
            matched_keeper = keeper
            break
        if matched_keeper is not None:
            used_keepers.add(matched_keeper["id"])
            hidden_ids.add(d["id"])
            suppressed.append({
                "id": d["id"],
                "name": d.get("name", ""),
                "provider": d.get("provider", ""),
                "reason": "bluetooth_hidpp_duplicate",
                "keptId": matched_keeper["id"],
            })
    if not hidden_ids:
        return devices, []
    return [d for d in devices if d["id"] not in hidden_ids], suppressed


_PHONE_LINK_GENERIC_BT_NAMES = frozenset({"iphone", "android", "phone", "smartphone"})


def suppress_bluetooth_phone_link_duplicates(devices):
    """Hide redundant Windows Bluetooth phone cards when Phone Link already reads the phone (#2039).

    Windows Phone Link (Link to Windows) pairs a phone over both Classic HFP and BLE RPA,
    often surfacing generic 'iPhone' Bluetooth entries (including a stuck 100% BLE entry)
    alongside the rich Phone Link card. Restrict strictly to Bluetooth `device`/`phone`
    cards matching either:
      1) exact Phone Link name (`len >= 2`, `abs(bt_pct - pl_pct) <= 10`, 1-to-1 per keeper), or
      2) generic phone label (`iphone`/`android`/`phone`/`smartphone`) contained in the Phone Link
         name (allowing `abs(bt_pct - pl_pct) <= 10` or a stuck `100%` BLE companion).
    Never uses arbitrary substring matching and never touches headsets/earbuds/mice/keyboards.
    """
    pl_phones = [
        d for d in devices
        if d.get("provider") == "phone_link"
        and d.get("online")
        and d.get("kind") == "phone"
        and type(d.get("percent")) is int
        and len(str(d.get("name") or "").strip()) >= 2
    ]
    if not pl_phones:
        return devices, []
    keepers = [(keeper, str(keeper.get("name") or "").strip().casefold(), keeper.get("percent"))
               for keeper in pl_phones]
    hidden_ids = set()
    used_exact_keepers = set()
    suppressed = []
    for d in devices:
        if d.get("provider") != "bluetooth" or not d.get("online"):
            continue
        if d.get("kind") not in ("device", "phone", ""):
            continue
        bt_name = str(d.get("name") or "").strip().casefold()
        if len(bt_name) < 2:
            continue
        bt_pct = d.get("percent")
        if type(bt_pct) is not int:
            continue
        is_generic_bt = bt_name in _PHONE_LINK_GENERIC_BT_NAMES
        matched_keeper = None
        for keeper, pl_name, pl_pct in keepers:
            if is_generic_bt:
                if bt_name in pl_name and (abs(bt_pct - pl_pct) <= 10 or bt_pct == 100):
                    matched_keeper = keeper
                    break
            elif bt_name == pl_name and keeper["id"] not in used_exact_keepers:
                if abs(bt_pct - pl_pct) <= 10:
                    matched_keeper = keeper
                    used_exact_keepers.add(keeper["id"])
                    break
        if matched_keeper is not None:
            hidden_ids.add(d["id"])
            suppressed.append({
                "id": d["id"],
                "name": d.get("name", ""),
                "provider": d.get("provider", ""),
                "reason": "bluetooth_phone_link_duplicate",
                "keptId": matched_keeper["id"],
            })
    if not hidden_ids:
        return devices, []
    return [d for d in devices if d["id"] not in hidden_ids], suppressed


_LEGACY_CONNECTION_PROVIDERS = frozenset({
    "cherry", "lingbao", "zhuaudio", "asus_omni", "asus_headset",
    "weikav_nut75", "veekos_shine60", "eweadn_x23", "eweadn_x87", "mchose_g3v2", "asus_azoth",
    "rainyrt", "xiaomi_mouse", "ikbc_1a81",
})
_OLD_CONNECTION_NAME_RE = re.compile(r"dongle|receiver|接收器|wireless mouse|2\.4g")


def suppress_old_connections(devices):
    """Presentation only. Complete-link groups protect current cards and slots."""
    names = {d["id"]: clean_name(d.get("name")).casefold() for d in devices}

    def same(a, b):
        if (a.get("provider") in _LEGACY_CONNECTION_PROVIDERS
                or a.get("provider") != b.get("provider") or a.get("kind") != b.get("kind")
                or not a.get("physicalId") or not b.get("physicalId")
                or a["physicalId"] == b["physicalId"]
                or a.get("percent") is None or b.get("percent") is None
                or abs(a["percent"] - b["percent"]) > 5
                or a.get("measurementState") == b.get("measurementState") == "current"):
            return False
        a_name, b_name = names[a["id"]], names[b["id"]]
        return (a_name == b_name
                or _OLD_CONNECTION_NAME_RE.search(a_name) is not None
                or _OLD_CONNECTION_NAME_RE.search(b_name) is not None)

    def rank(d):
        stamp = valid_time(d.get("confirmedAtUtc"))
        time_value = datetime.fromisoformat(stamp.replace("Z", "+00:00")).timestamp() if stamp else 0
        return (d.get("measurementState") != "current", -time_value, d["id"])

    groups = []
    hidden = set()
    for device in sorted(devices, key=rank):
        group = next((group for group in groups if all(same(device, member) for member in group)), None)
        if group is None:
            groups.append([device])
        else:
            group.append(device)
            hidden.add(device["id"])
    return ([d for d in devices if d["id"] not in hidden],
            [{"name": d["name"], "kind": d["kind"]} for d in devices if d["id"] in hidden][:16])


def inventory_safe_name(name, inventory, redaction=_UNSET):
    # Strip known private strings before clean_name truncates them. A product
    # can echo its serial/path; these are never useful in a public report.
    # _UNSET is the default sentinel: an explicit redaction=None means "already
    # computed: this group has no secrets", so callers that precompute per group
    # (server._accept) do not re-derive the secrets for every status.
    name = str(name or "Wireless device")
    if redaction is _UNSET:
        redaction = _secret_redaction(_redaction_secrets(inventory))
    if redaction is not None:
        name = redaction.sub("[redacted]", name)
    return name


# Exact devices observed in feedback, not whole vendors (ASUS/ITE/ELAN also make peripherals).
UNADAPTED_NOISE_IDS = frozenset({
    (0xFFAA, 0xAAFF),  # Tecent Virtual Hid Device
    (0xDEED, 0xFEED),  # UMDF Virtual vhidev device
    (0xBACD, 0x001F),  # Virtual Multitouch Device
    (0x048D, 0xC100),  # ITE Device(8910), lighting controller
    (0x0B05, 0x19AF),  # AURA LED Controller
    (0x0CF2, 0x7750),  # MS-ARGB
    (0x04F3, 0x319A),  # ELAN built-in I2C touchpad (#4225/#4226)
})
UNADAPTED_NOISE_NAME = re.compile(r"\b(?:virtual|argb|led\s+controller|aura)\b", re.I)
_UNADAPTED_WIRELESS_OR_USB_BUS_RE = re.compile(
    r"(?:^pnp:(?:usb|bthenum|bthledevice)\\|\\\\\?\\hid#(?:vid_|bth|\{00001812)|&vid_|vid&)",
    re.I,
)
_UNADAPTED_I2C_BUS_RE = re.compile(r"(?:^pnp:(?:acpi|hidi2c)\\|[\\#&](?:hidi2c|acpi)[\\#&]|\\hidi2c\b|\bi2c[_ -]?hid\b)", re.I)
_UNADAPTED_I2C_PATH_RE = re.compile(
    r"^\\\\\?\\hid#(?:ven_[0-9a-z]{2,8}&dev_[0-9a-z]{2,8}|[a-z]{3,4}[0-9a-f]{4})(?:&|#)",
    re.I,
)
_UNADAPTED_TOUCHPAD_NAME_RE = re.compile(r"\b(?:touchpad|clickpad|trackpad|hidi2c\s+device)\b", re.I)
_UNADAPTED_PATH_RE = re.compile(r'(?i)(?:[a-z]:\\|\\\\|(?:hid|usb|bthenum|bthledevice)[\\#])[^\s"\']+')
_UNADAPTED_SERIAL_RE = re.compile(r'(?i)(?:\b(?:serial(?:[_ -]?number)?|s/n|sn)|序列号)\s*[:=#：]?\s*[^\s"\']+')
_UNADAPTED_HW_ID_RE = re.compile(r"(?i)\b(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}\b")


def _is_builtin_i2c_touchpad(physical, infos):
    """Filter non-battery built-in HIDI2C/ACPI touchpads from unadapted diagnostics only.

    Requires ACPI/HIDI2C bus or path evidence (not product_string alone) combined with
    touchpad usage (0x000D:0x0005 / 0xFF00:0x00C5) or touchpad/HIDI2C name. Never
    suppresses USB/Bluetooth peripherals (such as 04F3:026F wireless mice).
    """
    phys = str(physical or "")
    if _UNADAPTED_WIRELESS_OR_USB_BUS_RE.search(phys):
        return False
    is_i2c_bus = bool(_UNADAPTED_I2C_BUS_RE.search(phys))
    has_touchpad_usage = False
    has_touchpad_name = False
    for row in infos:
        raw_path = row.get("path")
        path_text = raw_path.decode("utf-8", "replace") if isinstance(raw_path, bytes) else str(raw_path or "")
        if _UNADAPTED_WIRELESS_OR_USB_BUS_RE.search(path_text):
            return False
        prod_text = str(row.get("product_string") or "")
        if (_UNADAPTED_I2C_BUS_RE.search(path_text) or "hidi2c" in path_text.lower()
                or _UNADAPTED_I2C_PATH_RE.search(path_text)):
            is_i2c_bus = True
        if (row.get("usage_page"), row.get("usage")) in ((0x000D, 0x0005), (0xFF00, 0x00C5)):
            has_touchpad_usage = True
        if _UNADAPTED_TOUCHPAD_NAME_RE.search(prod_text):
            has_touchpad_name = True
    return is_i2c_bus and (has_touchpad_usage or has_touchpad_name)


def _valid_hid_row(row):
    return (isinstance(row, dict) and type(row.get("vendor_id")) is int
            and type(row.get("product_id")) is int)


def _checked_inventory(result):
    """Reject a partial topology before it can evict previously known devices."""
    from isolation import IsolationError

    rows = result.get("inventory") if isinstance(result, dict) else None
    if not isinstance(rows, list) or len(rows) > 512 or not all(map(_valid_hid_row, rows)):
        raise IsolationError("invalid_response")
    return [d for d in rows if (d["vendor_id"], d["product_id"]) not in NATIVE]


def unadapted_devices(inventory, previous):
    """Allowlisted model metadata from existing inventory only; never probe HID."""
    from topology import physical_groups
    known = {v["physicalId"] for v in previous.values()
             if isinstance(v, dict) and isinstance(v.get("physicalId"), str)}
    safe_inventory = [d for d in (inventory or ()) if _valid_hid_row(d)]
    out = []
    for physical, infos in physical_groups(safe_inventory).items():
        if public_id(physical) in known or any((d.get("vendor_id"), d.get("product_id")) in NATIVE for d in infos):
            continue
        # Filter only diagnostic rows, leaving discovery and provider routing intact.
        # A lighting function must not hide a different peripheral in the same group.
        if _is_builtin_i2c_touchpad(physical, infos):
            continue
        infos = [d for d in infos
                 if (d["vendor_id"], d["product_id"]) not in UNADAPTED_NOISE_IDS
                 and not UNADAPTED_NOISE_NAME.search(str(d.get("product_string") or ""))]
        if not any((d.get("usage_page") if type(d.get("usage_page")) is int else 0) >= 0xFF00 or
                   (d.get("usage_page"), d.get("usage")) in ((1, 2), (1, 4), (1, 5), (1, 6)) for d in infos):
            continue
        # Product strings are untrusted, too. Remove any private inventory
        # values before truncation, so a shortened serial cannot escape cleanup.
        secrets = {physical, *_redaction_secrets(infos)}
        redaction = _secret_redaction(tuple(sorted(secrets, key=lambda value: (-len(value), value))))
        names = []
        for info in infos:
            name = str(info.get("product_string") or "")
            if redaction is not None:
                name = redaction.sub("[redacted]", name)
            name = _UNADAPTED_PATH_RE.sub("[path]", name)
            name = _UNADAPTED_SERIAL_RE.sub("[serial]", name)
            name = _UNADAPTED_HW_ID_RE.sub("[device]", name)
            name = "".join(c for c in name if c.isprintable()).replace('"', "'").strip()[:48]
            if name:
                names.append(name)
        models = sorted({(d["vendor_id"], d["product_id"]) for d in infos})
        vid, pid = models[0]
        product_name = min(names) if names else ""
        # topology.discover currently supplies usage only, not report lengths.
        pairs = sorted(
            (d.get("usage_page") if type(d.get("usage_page")) is int else 0,
             d.get("usage") if type(d.get("usage")) is int else 0)
            for d in infos
        )
        collections = pairs[:8]
        pair_set = set(pairs)
        kbd_count = pairs.count((1, 6))
        mouse_count = pairs.count((1, 2))
        lower_name = product_name.lower()
        has_kbd_kw = any(tok in lower_name for tok in ("keyboard", "kbd", "keypad", "keychron", "键盘"))
        has_mouse_kw = any(tok in lower_name for tok in ("mouse", "mice", "鼠标"))
        has_mic_kw = any(tok in lower_name for tok in ("microphone", "mic", "麦克风"))
        has_headset_kw = any(tok in lower_name for tok in ("headset", "headphone", "audio", "earphone", "earbud", "耳机", "声卡"))
        if (1, 2) in pair_set and (1, 6) in pair_set:
            if has_kbd_kw and not has_mouse_kw:
                inferred_kind = "keyboard"
            elif has_mouse_kw and not has_kbd_kw:
                inferred_kind = "mouse"
            elif kbd_count > mouse_count or (vid, pid) == (0x05AC, 0x024F):
                inferred_kind = "keyboard"
            else:
                inferred_kind = "mouse"
        elif (1, 2) in pair_set:
            inferred_kind = "mouse"
        elif (1, 6) in pair_set:
            inferred_kind = "keyboard"
        elif (1, 4) in pair_set or (1, 5) in pair_set:
            inferred_kind = "gamepad"
        elif has_mic_kw and (any(page == 0x0C for page, _usage in pair_set) or not has_headset_kw):
            inferred_kind = "mic"
        elif any(page == 0x0C for page, _usage in pair_set) and has_headset_kw:
            inferred_kind = "headset"
        elif has_headset_kw:
            inferred_kind = "headset"
        else:
            inferred_kind = "other"
        out.append({"vendorId": vid, "productId": pid, "product": product_name,
                    "inferredKind": inferred_kind,
                    "collections": [{"usagePage": page, "usage": usage} for page, usage in collections]})
    return sorted(out, key=lambda item: (item["vendorId"], item["productId"], item["product"],
                                        [(c["usagePage"], c["usage"]) for c in item["collections"]]))[:16]


STDIN_LINE_LIMIT = 262144   # UTF-8 bytes per command line; a full 256-entry familyMemory is ~40 KiB


def stdin_lines(stream, limit):
    """Yield command lines; an over-limit line is drained and yielded as None."""
    while True:
        line = stream.readline(limit + 1)
        if not line:
            return
        if not line.endswith("\n") and len(line) > limit:
            while line and not line.endswith("\n"):
                line = stream.readline(65536)    # discard the rest of the oversized line
            yield None
            continue
        if len(line.rstrip("\r\n").encode("utf-8", "replace")) > limit:
            yield None
        else:
            yield line


def valid_public_target(value):
    return value is None or isinstance(value, str) and re.fullmatch(r"device-[a-f0-9]{24}", value) is not None


def physical_topology(paths, physical_id):
    """Resolve a public physical ID before opening only its HID descriptors."""
    from topology import discover, physical_instance
    if paths is None:
        raise ValueError("topology_unavailable")
    selected = []
    for path in paths:
        text = path.decode("utf-8", "replace") if isinstance(path, bytes) else path
        if re.search(r"bthenum|bthledevice|vid&[0-9a-f]{8}", text, re.I):
            continue
        native = re.search(r"vid[_&]([0-9a-f]{4,8}).*?pid[_&]([0-9a-f]{4})", text, re.I)
        if native and (int(native[1][-4:], 16), int(native[2], 16)) in NATIVE:
            continue
        if public_id(physical_instance({"path": text})) == physical_id:
            selected.append(text)
    return discover(selected, NATIVE)


def kind_of(status):
    if status.kind in ("mouse", "headset", "keyboard", "gamepad", "earbuds", "phone"):
        return status.kind
    name = status.name.lower()
    if any(s in name for s in ("keyboard", "blackwidow", "deathstalker", "lofree")):
        return "keyboard"
    if status.source in ("bluetooth", "standard_hid"):
        return "device"
    if status.source in ("razer", "logitech"):
        return "headset" if any(s in name for s in ("headset", "blackshark", "kraken", "barracuda", "g733", "g pro x")) else "mouse"
    return "mouse" if status.source in ("wlmouse", "mchose", "pulsar", "asus", "gwolves", "lamzu", "am_infinity", "nzxt") else "headset"


def valid_time(value, now=None):
    try:
        parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
        if parsed.tzinfo is None:
            return None
        delta = (parsed - (now or datetime.now(timezone.utc))).total_seconds()
        return value if delta <= 5 else None
    except (TypeError, ValueError, AttributeError, OverflowError):
        return None


def normalise_dpi(value, usable=False):
    """DPI evidence is independent of battery evidence and never cache-authorises writes."""
    if not isinstance(value, dict) or value.get("supported") is not True:
        return None
    current = value.get("current")
    if type(current) is not int or not 50 <= current <= 65535:
        current = None
    source = "onboard" if value.get("stageSource") == "onboard" else "quick"
    raw_stages = value.get("stages")
    if isinstance(raw_stages, list):
        valid = [v for v in raw_stages if type(v) is int and 50 <= v <= 65535]
        stages = valid[:8] if source == "onboard" else list(dict.fromkeys(valid))[:8]
    else:
        stages = []
    stamp = valid_time(value.get("checkedAtUtc"))
    recent = bool(stamp and (datetime.now(timezone.utc) - datetime.fromisoformat(stamp.replace("Z", "+00:00"))).total_seconds() <= 90)
    token = value.get("targetToken")
    writable = bool(usable and recent and current is not None and stages and
                    value.get("canSet") is True and isinstance(token, str) and re.fullmatch(r"[a-f0-9]{64}", token))
    can_edit = bool(writable and value.get("canEditValue") is True)
    raw_idx = value.get("activeStageIndex")
    if type(raw_idx) is int and 0 <= raw_idx < len(stages):
        active_idx = raw_idx
    elif current is not None and current in stages:
        active_idx = stages.index(current)
    else:
        active_idx = None
    raw_min = value.get("minDpi")
    raw_max = value.get("maxDpi")
    raw_step = value.get("stepDpi")
    min_dpi = raw_min if type(raw_min) is int and 50 <= raw_min <= 65535 else (100 if can_edit else None)
    max_dpi = raw_max if type(raw_max) is int and (min_dpi or 50) <= raw_max <= 65535 else (20000 if can_edit else None)
    step_dpi = raw_step if type(raw_step) is int and 1 <= raw_step <= 1000 else (50 if can_edit else None)
    return {
        "supported": True,
        "canSet": writable,
        "canEditValue": can_edit,
        "current": current,
        "stages": stages,
        "activeStageIndex": active_idx,
        "minDpi": min_dpi,
        "maxDpi": max_dpi,
        "stepDpi": step_dpi,
        "stageSource": source,
        "checkedAtUtc": stamp,
        "targetToken": token if writable else None,
        "error": clean_name(value.get("error")) if value.get("error") else None,
    }


def _bounded_int(value, low, high):
    return value if type(value) is int and low <= value <= high else None


def _error_code(value, fallback=None):
    """Machine-readable codes only; free text from a reader is never published."""
    if not value:
        return None
    return value if isinstance(value, str) and re.fullmatch(r"[a-z0-9_]{1,48}", value) else fallback


def safe_web_driver_url(value):
    if not isinstance(value, str) or not re.fullmatch(r"https://[!-\[\]-~]{1,200}", value):
        return None
    # Parse authority without urllib (pruned from the packaged Python stdlib zip).
    rest = value[8:]
    authority = re.split(r"[/?#]", rest, maxsplit=1)[0]
    return value if authority in WEB_DRIVER_HOSTS else None


def normalise_controls(value, provider=""):
    """Public projection of DeviceStatus.controls: known keys, checked types, no token.

    The token belongs to a live lease and is added by BatteryEngine._public_controls, so a
    cached copy can never authorise a write.
    """
    if not isinstance(value, dict) or value.get("supported") is not True:
        return None
    from hid_guard import control_ops_for
    raw_rates = value.get("pollingRatesHz")
    rates = sorted({hz for hz in raw_rates if _bounded_int(hz, 1, 8000)})[:16] if isinstance(raw_rates, (list, tuple)) else []
    mode = value.get("onboardMode") if value.get("onboardMode") in ("onboard", "host") else None
    count = _bounded_int(value.get("profileSlotCount"), 1, 16)
    raw_enabled = value.get("enabledProfileSlots")
    enabled = (sorted({n for n in raw_enabled if _bounded_int(n, 1, count or 0)})
               if isinstance(raw_enabled, (list, tuple)) else [])
    layout = value.get("keyLayoutMode") if value.get("keyLayoutMode") in ("win", "mac") else None
    max_level = _bounded_int(value.get("maxBacklightLevel"), 1, 255)
    preflight = value.get("onboardPreflightOk") if isinstance(value.get("onboardPreflightOk"), bool) else None
    url = safe_web_driver_url(value.get("webDriverUrl"))
    # A flag also needs the evidence it acts on, and an operation the provider is registered for.
    evidence = {"canSetPollingRate": rates, "canSwitchOnboardMode": mode, "canSwitchProfileSlot": count,
                "canPersistOnboardDpi": mode, "canSwitchKeyLayout": layout, "canSetBacklight": max_level}
    ops = control_ops_for(provider)
    can = {flag: bool(op in ops and value.get(flag) is True and evidence[flag])
           for op, (flag, _field) in CONTROL_FIELDS.items()}
    return {
        "supported": True,
        "pollingRatesHz": rates or None,
        "currentPollingHz": _bounded_int(value.get("currentPollingHz"), 1, 8000),
        "canSetPollingRate": can["canSetPollingRate"],
        "onboardMode": mode,
        "canSwitchOnboardMode": can["canSwitchOnboardMode"],
        "onboardPreflightOk": preflight,
        "onboardPreflightReason": _error_code(value.get("onboardPreflightReason"), "onboard_unknown"),
        "activeProfileSlot": _bounded_int(value.get("activeProfileSlot"), 1, count or 0),
        "profileSlotCount": count,
        "enabledProfileSlots": enabled or None,
        "canSwitchProfileSlot": can["canSwitchProfileSlot"],
        "canPersistOnboardDpi": can["canPersistOnboardDpi"],
        "keyLayoutMode": layout,
        "canSwitchKeyLayout": can["canSwitchKeyLayout"],
        "backlightLevel": _bounded_int(value.get("backlightLevel"), 0, max_level or 0) if max_level else None,
        "maxBacklightLevel": max_level,
        "canSetBacklight": can["canSetBacklight"],
        "webDriverUrl": url,
        "webDriverLabel": (clean_name(value["webDriverLabel"])[:32]
                           if url and isinstance(value.get("webDriverLabel"), str) and value["webDriverLabel"] else None),
        "targetToken": None,
        "checkedAtUtc": valid_time(value.get("checkedAtUtc")),
        "error": _error_code(value.get("error"), "control_error"),
    }


def control_request_error(controls, op, value):
    """Why this request does not fit the device's published capabilities, or None."""
    if controls.get(CONTROL_FIELDS[op][0]) is not True:
        return "control_unsupported"
    if op == "set_polling_rate":
        valid = type(value) is int and value in controls["pollingRatesHz"]
    elif op == "set_profile_slot":
        valid = _bounded_int(value, 1, controls["profileSlotCount"]) is not None
        if valid and controls["enabledProfileSlots"] and value not in controls["enabledProfileSlots"]:
            return "control_profile_slot_disabled"
    elif op == "set_onboard_mode":
        valid = value in ("onboard", "host")
        if value == "onboard" and controls["onboardMode"] != "onboard" and controls["onboardPreflightOk"] is not True:
            return controls["onboardPreflightReason"] or "onboard_unknown"
    elif op == "persist_onboard_dpi":
        valid = value is None or _bounded_int(value, 50, 65535) is not None
    elif op == "set_key_layout":
        valid = value in ("win", "mac")
    else:
        valid = _bounded_int(value, 0, controls["maxBacklightLevel"]) is not None
    return None if valid else "control_invalid_value"


def normalise_buds(value):
    """Contract B: TWS left/right/case battery split; None for non-TWS devices."""
    if not isinstance(value, dict):
        return None

    def _pct(raw):
        if isinstance(raw, bool) or not isinstance(raw, (int, float)) or not math.isfinite(raw):
            return None
        iv = int(round(raw))
        return iv if 0 <= iv <= 100 else None

    left = _pct(value.get("left"))
    right = _pct(value.get("right"))
    case = _pct(value.get("case"))
    if left is None and right is None and case is None:
        return None
    return {
        "left": left,
        "right": right,
        "case": case,
        "leftCharging": bool(value.get("leftCharging")) if left is not None else False,
        "rightCharging": bool(value.get("rightCharging")) if right is not None else False,
        "caseCharging": bool(value.get("caseCharging")) if case is not None else False,
        "leftInCase": bool(value.get("leftInCase")) if left is not None else False,
        "rightInCase": bool(value.get("rightInCase")) if right is not None else False,
    }


def normalise(status, previous, now, cached=False, device_pack=EMPTY_PACK):
    """Keep measurement evidence: querying history cannot renew sample time."""
    old = previous or {}
    value = status.level
    if isinstance(value, bool) or not isinstance(value, (int, float)) or not math.isfinite(value) or not 0 <= value <= 100:
        value = None
    else:
        value = int(round(value))
    cached = bool(cached or status.cached)
    system = status.source_quality == "system_property" or status.source == "bluetooth"
    online = bool(status.online)
    connection_known = online if status.connection_known is None else bool(status.connection_known)
    # A current explicit state (e.g. plugged-in V9 with a frozen percentage)
    # invalidates history without pretending to have measured a new level.
    # A Buds reply can explicitly mark one component's percentage unknown (FF)
    # while the receiver and the other components still report current values.
    part_unavailable = (
        (status.source == "sony_inzone" and status.unit_id in ("left", "right", "case"))
        or status.source == "phone_link"
    )
    unavailable = (status.level_unavailable and not cached and (status.connection_known is True or part_unavailable)
                   and ((status.source_quality == "device_reply" and not system)
                        or (status.source == "xinput" and system)))
    if unavailable:
        value = None
    acquired = online and value is not None and not cached
    fresh = acquired and not system
    if not acquired and old and not unavailable:
        value = old.get("percent")
    measured = (valid_time(status.measured_at_utc) or now) if fresh else old.get("measuredAtUtc")
    queried = status.queried_at_utc or (now if acquired else old.get("queriedAtUtc"))
    # Legacy confirmedAt is the property query time for Bluetooth, not a
    # fabricated device measurement timestamp. measuredAt remains null there.
    confirmed = measured if fresh else (queried if acquired and system else old.get("confirmedAtUtc"))
    if unavailable:
        measured = confirmed = None
        queried = status.queried_at_utc or now
    charging_known = (status.charging_known if status.charging_known is not None
                      else status.source not in NO_CHARGING_EVIDENCE and isinstance(status.charging, bool))
    charging = bool(status.charging) if (fresh or unavailable and online) and charging_known else None
    quality = "system_property" if system else "device_reply"
    if not unavailable and not acquired:
        quality = "cached"
    from catalog import verification_for
    verification_level, verification_label = verification_for(status.source)
    pack_model = status.model_source == "pack" or status.pack_version is not None
    pack_ops = set()
    if (pack_model and online and not cached and not status.family_probe
            and status.pack_version == device_pack.version and status.physical_id):
        for target, allowed, checker in (
            (status.dpi_target, {"set_dpi"}, _family_dpi.pack_operations),
            (status.control_target, set(CONTROL_FIELDS), _family_controls.pack_operations),
        ):
            if (isinstance(target, dict) and target.get("physical_id") == status.physical_id
                    and status.model_reference == "family:" + str(target.get("family"))):
                pack_ops.update(checker(device_pack, status.source, target) & allowed)
    if pack_model:
        from catalog import load_catalog
        verification_level = status.verification_level or "C"
        verification_label = load_catalog()["levels"].get(verification_level, "")
    controls = normalise_controls(
        getattr(status, "controls", None) if online and not cached else old.get("controls"), status.source)
    if pack_model and controls:
        if not pack_ops.intersection(CONTROL_FIELDS):
            controls = None
        else:
            for op, (flag, _) in CONTROL_FIELDS.items():
                controls[flag] = controls[flag] and op in pack_ops
    raw_buds = getattr(status, "buds", None)
    buds = None if unavailable else (normalise_buds(raw_buds) if acquired else normalise_buds(raw_buds or old.get("buds")))
    transport = (
        "Phone Link" if status.via == "phone_link"
        else "Bluetooth" if status.via == "bluetooth" or system and status.source != "xinput"
        else "USB / 2.4G"
    )
    return {
        "id": public_id(status.key), "legacyId": public_id(status.legacy_key) if status.legacy_key else None,
        "physicalId": public_id(status.physical_id) if status.physical_id else None,
        "unitId": public_id(status.physical_id + ":" + status.unit_id) if status.physical_id and status.unit_id else None,
        "name": clean_name(status.name), "kind": kind_of(status), "percent": value,
        "charging": charging, "chargingKnown": charging is not None,
        "online": online,
        "connectionState": ("sleeping" if system and not online and status.wake_on_input and status.kind in ("mouse", "keyboard")
                            else ("connected" if online else "disconnected") if connection_known else "unconfirmed"),
        "fresh": fresh, "approximate": bool(status.approx), "provider": status.source or "unknown",
        "familyProbe": bool(getattr(status, "family_probe", False)), "canDisable": False,
        **({"unconfirmed": True} if status.unconfirmed or not acquired and old.get("unconfirmed") else {}),
        **({"buds": buds} if buds is not None else {}),
        "transport": transport,
        "confirmedAtUtc": confirmed, "measuredAtUtc": measured if not system else None,
        "queriedAtUtc": queried,
        "connectionCheckedAtUtc": now if connection_known else old.get("connectionCheckedAtUtc"),
        "chargingCheckedAtUtc": now if charging is not None else None,
        "sourceQuality": quality,
        "verificationLevel": verification_level, "verificationLabel": verification_label,
        "measurementState": "current" if acquired else "cached" if value is not None else "unknown",
        "refreshScope": (status.refresh_scope if status.refresh_scope in ("device", "provider")
                         else "provider" if system or status.source in ("logitech", "standard_hid")
                         else "device" if status.physical_id else "provider"),
        **({"modelSource": "pack", "packVersion": status.pack_version,
            "modelReference": status.model_reference} if pack_model else {}),
        **({"packControlOps": sorted(pack_ops)} if pack_ops else {}),
        "dpi": None if pack_model and "set_dpi" not in pack_ops else normalise_dpi(getattr(status, "dpi", None) or old.get("dpi"),
                             usable=bool(getattr(status, "dpi", None)) and online and not cached
                             and status.source in DPI_PROVIDERS and kind_of(status) == "mouse"
                             and (status.source not in ("pulsar", "families") or status.dpi.get("stageSource") == "onboard")),
        # a live reading speaks for itself; only a silent device keeps showing its last controls
        "controls": controls,
    }


def historical(value):
    return dict(value, online=False, fresh=False, charging=None, chargingKnown=False,
                chargingCheckedAtUtc=None, connectionState="unconfirmed",
                sourceQuality="cached", measurementState="cached" if value.get("percent") is not None else "unknown",
                dpi=normalise_dpi(value.get("dpi")))


EXTERNAL_SPIKE_MAX_BASELINE = 85
EXTERNAL_SPIKE_MIN_JUMP = 15
EXTERNAL_SPIKE_TARGET_MIN = 99
EXTERNAL_SPIKE_MAX_WINDOW_SECONDS = 600.0
EXTERNAL_SPIKE_SECONDS_PER_PERCENT = 20.0
EXTERNAL_SPIKE_MIN_SOAK_SECONDS = 900.0
EXTERNAL_SPIKE_SOAK_SECONDS_PER_PERCENT = 45.0


def _parse_iso_utc(stamp):
    if not isinstance(stamp, str) or not stamp:
        return None
    try:
        return datetime.fromisoformat(stamp.replace("Z", "+00:00"))
    except ValueError:
        return None


def _skip_external_charge_spike_guard(entry):
    if not isinstance(entry, dict):
        return False
    return (
        entry.get("provider") in ("bluetooth", "airpods_ble", "blackshark_joybuds_ble")
        and entry.get("kind") in ("headset", "earbuds", "speaker")
    )


def _is_wired_charging_entry(entry, infos=()):
    """True when this reading comes from a direct PC USB cable connection."""
    if not isinstance(entry, dict):
        return False
    if entry.get("chargingSource") in ("wired", "wired_twin") or entry.get("chargingTwinId"):
        return True
    if entry.get("provider") == "vgn_keyboard_wired":
        return True
    name = (entry.get("name") or "").casefold()
    if "(wired)" in name or "有线" in name:
        return True
    models = {(d.get("vendor_id"), d.get("product_id")) for d in (infos or ())
              if isinstance(d, dict) and type(d.get("vendor_id")) is int and type(d.get("product_id")) is int}
    if len(models) == 1 and next(iter(models)) in CHARGING_TWINS:
        return True
    return False


def _sanitize_skip_idle_ids(raw):
    if not isinstance(raw, (list, tuple, set, frozenset)):
        return frozenset()
    out = set()
    for item in raw:
        if len(out) >= MAX_DEVICES:
            break
        if isinstance(item, str) and valid_public_target(item):
            out.add(item)
    return frozenset(out)


class ExternalChargeSpikeGuard:
    """Suppress impossible instant jumps to 99-100% caused by external wall-charger voltage spikes.

    When a wireless mouse/keyboard is plugged into an external power adapter (not PC USB),
    the charger immediately lifts battery terminal voltage to ~4.2V while data stays on 2.4G
    or Bluetooth, causing firmware or voltage-based readers to report a false 100%.
    Direct PC USB wired connections are explicitly excluded.
    """

    def __init__(self):
        self._state = {}

    def observe(self, device_id, entry, now_iso, wired=False):
        if not device_id or not isinstance(entry, dict):
            return entry
        now_dt = _parse_iso_utc(now_iso)
        if now_dt is None:
            return entry
        pct = entry.get("percent")
        online = bool(entry.get("online"))
        disconnected = entry.get("connectionState") == "disconnected"
        current = entry.get("measurementState") == "current" and online and not disconnected and isinstance(pct, int)
        st = self._state.get(device_id)
        if wired:
            if current:
                self._state[device_id] = {"pct": pct, "at": now_dt, "online": True, "spike": None}
            elif st:
                st["spike"] = None
            return entry
        if not online or disconnected:
            if st:
                st["online"] = False
                st["spike"] = None
            return entry
        if not current:
            return entry
        if st and st.get("spike"):
            spike = st["spike"]
            if pct < EXTERNAL_SPIKE_TARGET_MIN:
                self._state[device_id] = {"pct": pct, "at": now_dt, "online": True, "spike": None}
                return entry
            soak = (now_dt - spike["started"]).total_seconds()
            if entry.get("charging") is not True and soak >= spike["required_soak"]:
                self._state[device_id] = {"pct": pct, "at": now_dt, "online": True, "spike": None}
                return entry
            return dict(entry, percent=spike["baseline"], approximate=True, externalChargeSpike=True)
        if st and st.get("online") and st.get("pct") is not None:
            prev_pct = st["pct"]
            prev_dt = st["at"]
            delta = pct - prev_pct
            if prev_pct <= EXTERNAL_SPIKE_MAX_BASELINE and pct >= EXTERNAL_SPIKE_TARGET_MIN and delta >= EXTERNAL_SPIKE_MIN_JUMP:
                elapsed = (now_dt - prev_dt).total_seconds()
                impossible_window = min(EXTERNAL_SPIKE_MAX_WINDOW_SECONDS, delta * EXTERNAL_SPIKE_SECONDS_PER_PERCENT)
                if 0.0 <= elapsed < impossible_window:
                    required_soak = max(EXTERNAL_SPIKE_MIN_SOAK_SECONDS, (100 - prev_pct) * EXTERNAL_SPIKE_SOAK_SECONDS_PER_PERCENT)
                    st["spike"] = {"baseline": prev_pct, "started": now_dt, "required_soak": required_soak}
                    return dict(entry, percent=prev_pct, approximate=True, externalChargeSpike=True)
        if not (entry.get("charging") is True and pct >= EXTERNAL_SPIKE_TARGET_MIN):
            self._state[device_id] = {"pct": pct, "at": now_dt, "online": True, "spike": None}
        return entry


def provider_class(name):
    if name == "standard_hid":
        from standardhid import StandardHidProvider
        return StandardHidProvider
    return getattr(importlib.import_module("providers." + name), dict(PROVIDERS)[name])


def _path_scope(selected):
    return frozenset(
        (d["path"].decode("utf-8", "replace") if isinstance(d["path"], bytes) else d["path"]).lower()
        for d in selected if d.get("path")
    )


@contextmanager
def _scoped_hidlist(selected, allowed_paths):
    """Let provider code see only these collections, whatever it enumerates."""
    from providers import hidlist
    original, paths = hidlist.enumerate, hidlist.interface_paths
    hidlist.enumerate = lambda vid=0: [d for d in selected if not vid or d.get("vendor_id") == vid]
    hidlist.interface_paths = lambda: allowed_paths
    try:
        yield
    finally:
        hidlist.enumerate, hidlist.interface_paths = original, paths


def scoped_poll(provider, inventory, physical_id, device_pack=EMPTY_PACK):
    """Restrict the existing protocol to one physical receiver; retain slots."""
    from hid_guard import guard_hid_context
    provider_name = getattr(provider, "name", "")
    selected = [d for d in inventory if d.get("physical_id") == physical_id
                and (d.get("vendor_id"), d.get("product_id")) not in NATIVE]
    selected = device_pack.select_inventory(provider_name, selected)
    if device_pack.loaded and not selected:
        return []
    allowed_paths = _path_scope(selected)
    with _scoped_hidlist(selected, allowed_paths):
        result = []
        misses = getattr(provider, "_misses", {})
        with guard_hid_context(provider_name, allowed_paths=allowed_paths):
            statuses = provider.poll()
        scope = "provider" if provider_name in ("logitech", "standard_hid") or len(statuses) > 1 else "device"
        for status in statuses:
            result.append(replace(status, key=status.key + ":instance:" + physical_id,
                                  physical_id=physical_id, legacy_key=status.key,
                                  cached=status.cached or bool(misses.get(status.key, 0)), refresh_scope=scope))
        return result


def _pack_command_allowed(pack, name, selected, target, op):
    """Recheck the signed binding in the isolated child before entering the write lane."""
    if not isinstance(target, dict):
        return False
    if "packVersion" in target:
        checker = _family_dpi if op == "set_dpi" else _family_controls
        if op not in checker.pack_operations(pack, name, target):
            return False
        identity = {k: target.get(k) for k in checker.IDENTITY_KEYS}
        return sum(checker.identity(info) == identity for info in selected) == 1
    # A legacy profile or an attempt to strip the binding never inherits a write path.
    return not any((e.provider == name and e.match.matches(info)) for e in pack.entries for info in selected) and not any(
        (info.get("vendor_id"), info.get("product_id")) in ref.pairs
        for ref in pack.family_refs for info in selected)


def dispatch_control(provider, command, device_pack=EMPTY_PACK):
    """Run one set_control operation in the reader child.

    A provider joins by (1) a method `set_control(target, op, value)`, (2) `control_ops` in its
    hid_guard.PROVIDER_WRITE_CAPABILITIES row and (3) a frame check in hid_guard._CONTROL_CHECKS.
    The method writes at most once, reads the value back and returns a dict with `success`,
    `outcomeUnknown`, `error`, `confirmedValue` (what the device reports now) and, when it could
    read them, fresh `controls`, `dpi` and `dpi_target`.
    """
    from hid_guard import ControlValueChanged, control_ops_for, control_write_budget, explicit_user_control_context
    refused = {"success": False, "outcomeUnknown": False, "confirmedValue": None}
    name, op = command.get("provider"), command.get("op")
    handler = getattr(provider, "set_control", None)
    if op not in control_ops_for(name) or not callable(handler):
        return dict(refused, error="control_unsupported")
    selected = [d for d in command.get("inventory", [])
                if d.get("physical_id") == command.get("physicalId")
                and (d.get("vendor_id"), d.get("product_id")) not in NATIVE]
    selected = device_pack.select_inventory(name, selected)
    if not _pack_command_allowed(device_pack, name, selected, command.get("target"), op):
        return dict(refused, error="control_unsupported")
    allowed_paths = _path_scope(selected)
    if not allowed_paths:
        return dict(refused, error="disconnected")
    target = command.get("target")
    expected = command.get("expectedLiveValue")
    if expected is not None:
        if type(expected) is not int or op not in ("set_polling_rate", "set_backlight"):
            return dict(refused, error="control_invalid_value")
        target = dict(target, expectedLiveValue=expected)
    with _scoped_hidlist(selected, allowed_paths), \
            explicit_user_control_context(name, allowed_paths=allowed_paths, expected_backlight=expected,
                                          max_writes_per_scope=control_write_budget(name), control_op=op):
        try:
            return dict(handler(target, op, command.get("value")))
        except ControlValueChanged as changed:
            return dict(refused, error="control_current_changed", confirmedValue=changed.args[0])


def reader_child():
    from isolation import MAX_LINE, wire_encode, wire_decode
    from providers import hidlist
    from topology import discover
    instances = {}
    topology_paths = object()
    topology_at = -1e20
    inventory = []
    device_pack = EMPTY_PACK

    def provider_for(name, physical):
        key = (name, physical)
        if key not in instances:
            if len(instances) >= 128:
                instances.clear()
            instances[key] = (provider_class(name)(device_pack=device_pack) if name in ("razer", "pulsar")
                              else provider_class(name)())
        return instances[key]

    for line in sys.stdin.buffer:
        if len(line) > MAX_LINE:
            break
        sequence = None
        freeze_scope = None
        try:
            command = json.loads(line, object_hook=wire_decode)
            sequence = command.get("sequence")
            action = command.get("action")
            # Architecture v2: the manager owns probe policy and read memory;
            # every command carries them so restarted children stay consistent.
            import families as family_registry
            family_registry.set_probe_enabled(command.get("probeFamilies") is True)
            import vendor_coexist
            vendor_coexist.set_overrides(command.get("vendorAppOverrides"))
            import hid_guard as _guard
            # Defence in depth for the manager's fullscreen short-circuit: a background command that
            # still reaches a child while frozen cannot emit Output/Feature writes. set_dpi /
            # set_control are explicit user actions and keep their own Tier-2 lane.
            freeze_scope = _guard.fullscreen_freeze_context(
                command.get("fullscreenFrozen") is True and action not in ("set_dpi", "set_control"))
            freeze_scope.__enter__()
            document = command.get("devicePack", "")
            if document != device_pack.document:
                candidate_pack = parse_pack(document) if document else EMPTY_PACK
                if document and not candidate_pack.loaded:
                    raise ValueError("invalid child pack")
                device_pack = candidate_pack
                family_registry.set_pack_families(device_pack.families, device_pack.family_refs)
                instances.clear()
            if action == "smoke":
                from catalog import validate_catalog
                validate_catalog()
                imported = 0
                for name, _ in PROVIDERS:
                    provider_class(name)()
                    imported += 1
                provider_class("standard_hid")()
                imported += 1
                response = {"providerCount": len(PROVIDERS) + 1,
                            "importedProviderCount": imported, "devices": []}
            elif action == "topology":
                import topology as _topo
                current = command.get("paths")
                physical = command.get("physicalId")
                stalled_skip = command.get("stalledSkip")
                if isinstance(stalled_skip, list) and stalled_skip:
                    ttls = command.get("stalledSkipTtl")
                    at = command.get("stalledSkipAt")
                    if ttls is None:
                        _topo.mark_stalled_devices(stalled_skip)
                    elif (isinstance(ttls, dict) and type(at) in (int, float)
                          and 0 <= at <= time.monotonic()):
                        # IPC and queue time are part of the parent's cooldown.
                        for tag in stalled_skip:
                            ttl = ttls.get(tag) if isinstance(tag, str) else None
                            if type(ttl) in (int, float) and 0 < ttl <= 300:
                                _topo.mark_stalled_devices([tag], now=at, cooldown=ttl)
                paused = _sanitize_skip_idle_ids(command.get("pausedPhysicalIds"))
                _topo.prune_absent_stalled(current)
                if physical is not None:
                    if not valid_public_target(physical):
                        raise ValueError("invalid physical target")
                    selected = [] if physical in paused else physical_topology(current, physical)
                    present = {d["physical_id"] for d in selected}
                    # A partial discovery cannot replace the full topology cache
                    # or evict another receiver's provider/identity instance.
                    instances = {k: v for k, v in instances.items()
                                 if k[0] in SYSTEM_PROVIDERS or public_id(k[1]) != physical or k[1] in present}
                    response = {"inventory": selected, "stalledDevices": _topo.stalled_device_ids()}
                else:
                    # Retry inaccessible descriptors at a bounded rate. Ordinary
                    # polls share one topology and do not enumerate repeatedly.
                    if (current, paused) != topology_paths or time.monotonic() - topology_at >= 30:
                        inventory = discover(current, NATIVE, full=True, paused_physical_ids=paused)
                        topology_paths, topology_at = (current, paused), time.monotonic()
                    present = {d["physical_id"] for d in inventory}
                    instances = {k: v for k, v in instances.items() if k[1] in present or k[0] in SYSTEM_PROVIDERS}
                    response = {"inventory": inventory, "stalledDevices": _topo.stalled_device_ids()}
            elif action == "query":
                name, physical = command["provider"], command.get("physicalId", "")
                provider = provider_for(name, physical)
                provider._read_dpi_enabled = command.get("readDpi") is not False
                if name == "families":
                    from families.memory import ReadMemory
                    provider.memory = ReadMemory()
                    provider.memory.restore(command.get("familyMemory"))
                    before = provider.memory.snapshot()
                    provider._force_poll = command.get("force") is True
                if name in SYSTEM_PROVIDERS:
                    statuses = provider.poll()
                    misses = getattr(provider, "_misses", {})
                    statuses = [replace(s, cached=s.cached or bool(misses.get(s.key, 0))) for s in statuses]
                else:
                    statuses = scoped_poll(provider, command.get("inventory", []), physical, device_pack)
                candidates = getattr(provider, "candidate_count", None)
                if candidates is None:
                    candidates = recognized_candidate_count(name, command.get("inventory", []), device_pack)
                response = {"statuses": [asdict(s) for s in statuses[:MAX_DEVICES]], "checkedAtUtc": utcnow(),
                            "candidateCount": candidates}
                if name == "razer":
                    response["failureCode"] = provider.failure_code()
                if name in READER_DIAGNOSTICS:
                    response["diagnostics"] = reader_diagnostics(provider)
                if name == "families":
                    # The unit this child was asked to read, plus anything it changed. Never an
                    # untouched copy of another unit: a parallel reader may hold newer evidence.
                    from families import memory_key
                    own = "|" + memory_key(physical) if physical else None
                    response["familyMemory"] = {k: v for k, v in provider.memory.snapshot().items()
                                                if before.get(k) != v or own and k.endswith(own)}
            elif action == "set_dpi":
                # Only the selected physical receiver reaches the provider. The
                # provider revalidates identity/current/stages before one write.
                name = command.get("provider")
                if name not in DPI_PROVIDERS:
                    raise ValueError("invalid dpi provider")
                module = importlib.import_module("providers." + name)
                provider = instances.get((name, command.get("physicalId", "")))
                set_device_dpi = getattr(provider, "set_device_dpi", module.set_device_dpi)
                selected = [d for d in command.get("inventory", [])
                            if d.get("physical_id") == command.get("physicalId")
                            and d.get("vendor_id") in DPI_PROVIDERS[name]]
                selected = device_pack.select_inventory(name, selected)
                if not selected or not _pack_command_allowed(
                        device_pack, name, selected, command.get("target"), "set_dpi"):
                    raise ValueError("invalid control binding")
                from hid_guard import (
                    DEFAULT_USER_CONTROL_WRITE_BUDGET,
                    LOGITECH_USER_CONTROL_WRITE_BUDGET,
                    explicit_user_control_context,
                    guard_hid_context,
                )
                import inspect
                dpi_paths = frozenset(
                    (d["path"].decode("utf-8", "replace") if isinstance(d["path"], bytes) else d["path"]).lower()
                    for d in selected if d.get("path")
                )
                mode = command.get("mode", "stage")
                stage_index = command.get("stageIndex")
                try:
                    params = inspect.signature(set_device_dpi).parameters
                except (ValueError, TypeError):
                    params = {}
                has_var_kw = any(p.kind is inspect.Parameter.VAR_KEYWORD for p in params.values())
                supports_mode = has_var_kw or "mode" in params
                supports_stage_index = has_var_kw or "stage_index" in params
                if mode not in ("stage", "value"):
                    response = {
                        "dpi": None,
                        "success": False,
                        "outcomeUnknown": False,
                        "error": "dpi_invalid_value",
                        "confirmedDpi": None,
                    }
                elif (mode == "value" and not supports_mode) or (
                    stage_index is not None and not supports_stage_index
                ):
                    response = {
                        "dpi": None,
                        "success": False,
                        "outcomeUnknown": False,
                        "error": "dpi_device_readonly",
                        "confirmedDpi": None,
                    }
                else:
                    extra_kwargs = {}
                    if supports_mode:
                        extra_kwargs["mode"] = mode
                    if supports_stage_index:
                        extra_kwargs["stage_index"] = stage_index
                    write_budget = (
                        LOGITECH_USER_CONTROL_WRITE_BUDGET if name == "logitech"
                        else (16 if name in ("pulsar", "families", "valkyrie") else DEFAULT_USER_CONTROL_WRITE_BUDGET)
                    )
                    ctx = (
                        explicit_user_control_context(
                            name,
                            allowed_paths=dpi_paths,
                            max_writes_per_scope=write_budget,
                            allow_profile_edit=name == "logitech" and mode == "value",
                        )
                        if dpi_paths
                        else guard_hid_context(name, allowed_paths=frozenset(), allow_dpi_write=False)
                    )
                    with ctx:
                        response = set_device_dpi(
                            selected,
                            command.get("target"),
                            command.get("dpi"),
                            command.get("expectedDpi"),
                            command.get("targetToken"),
                            **extra_kwargs,
                        )
            elif action == "set_control":
                from hid_guard import control_ops_for
                name = command.get("provider")
                provider = (provider_for(name, command.get("physicalId", ""))
                            if command.get("op") in control_ops_for(name) else None)
                response = dispatch_control(provider, command, device_pack)
            else:
                raise ValueError("invalid action")
            response["sequence"] = sequence
        except Exception:
            response = {"sequence": sequence, "errorCode": "read_failed"}
        finally:
            if freeze_scope is not None:
                freeze_scope.__exit__(None, None, None)
                freeze_scope = None
        print(json.dumps(response, ensure_ascii=True, default=wire_encode), flush=True)


def recognized_candidate_count(name, inventory, device_pack=EMPTY_PACK):
    """Only explicit existing maps are evidence of a supported candidate.

    Unknown PID within a brand is not a broken supported device. This affects
    health text only; the existing provider retains its command-match guards.
    """
    if name in SYSTEM_PROVIDERS or name == "standard_hid":
        return 0
    module = importlib.import_module("providers." + name)
    inventory = device_pack.select_inventory(name, inventory)
    pack_matches = {(d.get("vendor_id"), d.get("product_id"))
                    for d in inventory
                    if any(e.provider == name and e.match.matches(d) for e in device_pack.entries)}
    if name in ("atk_headset", "delux", "vgn_ry_ms", "ajazz_aj179_nlp"):
        return len({p for _v, p in pack_matches}
                   | {d.get("product_id") for d in inventory
                      if d.get("vendor_id") == module.VID and d.get("product_id") in module.PIDS})
    if name == "am_infinity_97":
        return len({p for _v, p in pack_matches}
                   | {d.get("product_id") for d in inventory
                      if d.get("vendor_id") == module.VID and d.get("product_id") in module.PIDS})
    if name == "vgn_keyboard_wired":
        # 320F:5055 is shared (Rainy75, WOB): only ATK HUB's listed product names count.
        return len({p for _v, p in pack_matches}
                   | {d.get("product_id") for d in inventory
                      if d.get("vendor_id") == module.VID and d.get("product_id") in module.PIDS
                      and module.product_allowed(d.get("product_string"))})
    if name == "incott":
        # 093A:522C is a shared PixArt receiver ID: only Incott-identified product names count.
        return len(pack_matches | {(d.get("vendor_id"), d.get("product_id")) for d in inventory
                                   if d.get("vendor_id") == module.VID and d.get("product_id") in module.PIDS
                                   and module.product_allowed(d.get("product_string"))})
    if name in ("ajazz_ak980", "aula_f87v2c", "darmoshark_m3", "aula_keyboard", "misiom_scorpio"):
        return len(pack_matches | {(d.get("vendor_id"), d.get("product_id")) for d in inventory
                                   if module.is_candidate_info(d)})
    if name in ("mchose_glw_keyboard", "weikav_nut75", "mchose_k99v3"):
        return len(pack_matches | {(d.get("vendor_id"), d.get("product_id")) for d in inventory
                                   if d.get("vendor_id") == module.VID and d.get("product_id") in module.PIDS
                                   and d.get("product_string") in module.PRODUCTS})
    if name == "eweadn_x87":
        return len(pack_matches | {(d.get("vendor_id"), d.get("product_id")) for d in inventory
                                   if d.get("vendor_id") == module.VID and d.get("product_id") in module.PIDS
                                   and d.get("product_string") == module.PRODUCT})
    if name == "veekos_shine60":
        return len(pack_matches | {(d.get("vendor_id"), d.get("product_id")) for d in inventory
                                   if d.get("vendor_id") == module.VID and d.get("product_id") in module.PIDS
                                   and isinstance(d.get("product_string"), str) and bool(d.get("product_string").strip())})
    if name == "leobog_gm3":
        return len(pack_matches | {(d.get("vendor_id"), d.get("product_id")) for d in inventory
                                   if d.get("vendor_id") == module.VID and d.get("product_id") in module.PIDS
                                   and module._product_allowed(d)})
    if name == "mchose_qhw_keyboard":
        allowed = getattr(module.MchoseQhwKeyboardProvider, "products", None) or {module.MchoseQhwKeyboardProvider.product}
        return len(pack_matches | {(d.get("vendor_id"), d.get("product_id")) for d in inventory
                                   if d.get("vendor_id") == module.VID and d.get("product_id") in module.PIDS
                                   and d.get("product_string") in allowed})
    if name in ("sony_gamepad", "atk_axe_gamepad", "vgn_v4_keyboard", "akko_yzw", "leadjoy_zhiwan", "driver_queries"):
        return len(pack_matches | {(d.get("vendor_id"), d.get("product_id")) for d in inventory
                                   if module.matches_collection(d)})
    if name in ("moondrop", "valkyrie", "asus_omni", "sony_inzone", "ikf_headset", "pmo_keyboard", "darkrim_headset", "barracuda_x", "asus_headset",
                "eweadn_x23", "eweadn_x98_8k", "mchose_g3v2", "asus_azoth", "rainyrt",
                "inphic", "xiaomi_mouse", "lunafury", "rapoo_vt9", "hyperx_flight_s", "hecate_g5max", "langtu_m8led",
                "cherry_mw5500", "vgn_kc2", "atk_hechi", "atk_hfd_keyboard", "atk_n9_serial",
                "vaxee", "nuphy_io", "atk_holtek", "nintendo_switch",
                "dareu_hs", "dareu_headset", "eightbitdo",
                "aula_sc580se", "gamesir", "zowie", "hyperx_flight2", "sony_inzone_h9", "atk_nearlink", "razer_kraken_v3pro", "betop_t9",
                "machenike_iton", "vgn_siren_v2", "sony_inzone_mouse", "ikbc_1a81", "blackshark_joybuds_ble", "saitek_rat9"):
        return len(pack_matches | {(d.get("vendor_id"), d.get("product_id")) for d in inventory
                                   if d.get("vendor_id") == module.VID and d.get("product_id") in module.PIDS})
    if name == "bigbigwon":
        return len(pack_matches | {(d.get("vendor_id"), d.get("product_id")) for d in inventory
                                   if (d.get("vendor_id"), d.get("product_id")) in module.IDENTITIES})
    if name == "vgn_f1_compx":
        return len(pack_matches | {(d.get("vendor_id"), d.get("product_id")) for d in inventory
                                   if module.is_candidate_info(d)})
    if name == "mchose_by_keyboard":
        return len(pack_matches | {
            (d.get("vendor_id"), d.get("product_id")) for d in inventory
            if (d.get("vendor_id"), d.get("product_id")) in module.PIDS
            and ((d.get("vendor_id"), d.get("product_id")) != (0x05AC, 0x024F)
                 or d.get("product_string") in module.RECEIVER_NAMES)
        })
    if name in ("mchose_headset", "vgn_beiying", "betop", "hyperx_stinger_core", "hyperx_cloud_flight", "aula_sc360se", "logitech_f2", "edifier_audio"):
        return len({(d.get("vendor_id"), d.get("product_id")) for d in inventory
                    if (d.get("vendor_id"), d.get("product_id")) in module.PIDS})
    pids = set()
    nano_candidates = set()
    if name == "pulsar":
        nano_candidates = {(d.get("vendor_id"), d.get("product_id")) for d in inventory
                           if d.get("product_id") in module.NANO_PIDS.get(d.get("vendor_id"), {})}
    v3_candidates = ({(d.get("vendor_id"), d.get("product_id")) for d in inventory
                      if d.get("vendor_id") == module.V3_VID and d.get("product_id") in module.V3_PIDS}
                     | {(d.get("vendor_id"), d.get("product_id")) for d in inventory
                        if d.get("vendor_id") == module.MEASURED_VID and d.get("product_id") in module.LEGACY_5253_PIDS}
                     | {(d.get("vendor_id"), d.get("product_id")) for d in inventory
                        if d.get("vendor_id") == 0x3837 and d.get("product_id") in module.LEGACY_3837_PIDS}
                     | {(d.get("vendor_id"), d.get("product_id")) for d in inventory
                        if d.get("vendor_id") == module.A5_VID and d.get("product_id") in module.A5_PIDS}
                     | {(d.get("vendor_id"), d.get("product_id")) for d in inventory
                        if (d.get("vendor_id"), d.get("product_id")) == (module.G7_VID, module.G7_PID)}
                     | ({(module.A5V2_VID, module.A5V2_PID)}
                        if any(d.get("vendor_id") == module.A5V2_VID
                               and d.get("product_id") == module.A5V2_PID
                               and str(d.get("product_string") or "").strip().casefold()
                               in module.A5V2_PRODUCT_NAMES
                               for d in inventory)
                        else set())
                     | ({(module.A5V2_41E4_VID, module.A5V2_41E4_PID)}
                        if any(d.get("vendor_id") == module.A5V2_41E4_VID
                               and d.get("product_id") == module.A5V2_41E4_PID
                               and str(d.get("product_string") or "").strip() == module.A5V2_NAME
                               for d in inventory)
                        else set())
                     | ({(module.K7_ULTRA_VID, module.K7_ULTRA_PID)}
                        if any(d.get("vendor_id") == module.K7_ULTRA_VID
                               and d.get("product_id") == module.K7_ULTRA_PID
                               for d in inventory)
                        else set())
                     | ({(module.A5_ULTRA_VID, module.A5_ULTRA_PID)}
                        if any(d.get("vendor_id") == module.A5_ULTRA_VID
                               and d.get("product_id") == module.A5_ULTRA_PID
                               and str(d.get("product_string") or "").strip().casefold()
                               in module.A5_ULTRA_PRODUCT_NAMES
                               for d in inventory)
                        else set())
                     if name == "mchose" else set())
    for field in ("PIDS", "KEYBOARD_PIDS", "KNOWN", "DONGLES", "RECEIVERS", "HEADSETS", "WIRED", "BRAGI_PIDS", "MOUSE_MODELS", "MODELS", "CLASSIC_MODELS"):
        value = getattr(module, field, ())
        if name == "pulsar" and field == "PIDS":
            for entry in inventory:
                pids.update(value.get(entry.get("vendor_id"), {}))
        elif isinstance(value, (dict, set, frozenset, tuple, list)):
            pids.update(k for k in value if type(k) is int)
    for field in ("PID", "RECEIVER", "DONGLE"):
        value = getattr(module, field, None)
        if type(value) is int:
            pids.add(value)
    pids.update(e.match.product_id for e in device_pack.entries if e.provider == name)
    return len(nano_candidates | v3_candidates | {(d.get("vendor_id"), d.get("product_id"))
                                  for d in inventory if d.get("product_id") in pids})


class BatteryEngine:
    def __init__(self, providers=None, include_native=False, package_smoke=False, process_factory=None,
                 device_pack=None, probe_families=True):
        from providers import hidlist
        from isolation import ReaderProcess
        self._hidlist = hidlist
        self._direct = providers is not None
        self.providers = providers if providers is not None else [name for name, _ in PROVIDERS] + ["standard_hid"]
        self.package_smoke = package_smoke
        self.imported_provider_count = 0
        self.device_pack = device_pack or EMPTY_PACK
        # Whole-vendor probe families are on unless the user switched them off.
        # The manager never reads devices; each child command carries the flag
        # (see _reader_command), so this process-wide switch stays untouched here.
        self.probe_families = bool(probe_families)
        self.read_dpi = True
        self.family_memory = {}
        self._family_user_disabled = {}   # memory key -> user's choice; outranks child snapshots
        self._family_units = {}   # public device id -> (family id, memory unit)
        if self._direct and self.device_pack.loaded:
            for provider in self.providers:
                if provider.name in ("razer", "pulsar"):
                    provider.configure_pack(self.device_pack)
        self.previous = {}
        self.unadapted = []
        self._inventory_groups = {}
        self.by_provider = {}
        self.health = {}
        self.last_poll = {}
        self.failures = {}
        self.retry_after = {}
        self.idle_misses = {}
        self.idle_until = {}
        self.physical_by_id = {}
        self.dpi_targets = {}
        self._control_targets = {}   # public device id -> {target, token, expires}
        self.provider_by_id = {}
        self._bt_mac_by_id = {}
        self._stalled_topology = {}
        self._charge_spike_guard = ExternalChargeSpikeGuard()
        self.errors = []
        self._affinity = {}
        self._deferred = set()
        self._ambiguous_providers = set()
        self._bluetooth_empty_polls = 0
        self.paused_physical_ids = frozenset()
        # Fullscreen freeze (host `set_fullscreen_freeze`, generation-ordered). A frozen poll or
        # hotplug never reaches a child; reader_child also honours a per-command flag.
        from hid_guard import FullscreenFreezeGate
        self.fullscreen = FullscreenFreezeGate()
        # #3416 per-device user override for reading next to vendor software: {public id: bool}
        self.vendor_app_overrides = {}
        self._bluetooth_epoch = self._bluetooth_query_epoch = 0
        self._bluetooth_paths = None
        self._bluetooth_slot = None
        self._bluetooth_repoll = False        # a hotplug cancelled an in-flight Bluetooth query
        self._settle_repoll_at = None         # monotonic time of the #4244 PMIC settle re-poll
        self._bt_watcher = None               # optional long-lived Bluetooth watcher (#3959)
        self._bt_watch_lock = threading.Lock()
        self._bt_watch_feed = None            # (statuses, diagnostics, monotonic time, sequence)
        self._bt_watch_consumed = 0
        self._wakeup = threading.Event()
        self.children = [(process_factory or ReaderProcess)(), (process_factory or ReaderProcess)()]
        self._event_wakeup = all(hasattr(child, "attach_wakeup") for child in self.children)
        if self._event_wakeup:
            for child in self.children:
                child.attach_wakeup(self._wakeup)
        self.native_mouse = None
        if self._direct and not include_native:
            original = hidlist.enumerate
            hidlist.enumerate = lambda vid=0: [d for d in original(vid) if (d.get("vendor_id"), d.get("product_id")) not in NATIVE]

    def close(self):
        self._bluetooth_slot = None
        for child in self.children:
            child.close()

    # --- Bluetooth watcher (#3959) ---------------------------------------------------------
    # The watcher is a system-property reader (one PowerShell process, no HID access), so it
    # runs in the manager. Its event-driven snapshots replace the once-a-minute child query
    # while it is healthy; once it fails or goes silent the child query takes over again.
    def start_bluetooth_watcher(self, watcher_factory=None):
        if (self._bt_watcher is not None or self._direct or self.package_smoke
                or "bluetooth" not in self.providers or (watcher_factory is None and sys.platform != "win32")):
            return False
        try:
            if watcher_factory is None:
                from providers.bluetooth import BluetoothProvider, BluetoothWatcher
                provider = BluetoothProvider()
                watcher = BluetoothWatcher(provider, lambda statuses: self._on_bluetooth_watch(statuses, provider))
            else:
                watcher = watcher_factory(self._on_bluetooth_watch)
            self._bt_watcher = watcher.start()
            return True
        except Exception:
            self._bt_watcher = None
            return False

    def stop_bluetooth_watcher(self):
        watcher, self._bt_watcher = self._bt_watcher, None
        if watcher is not None:
            try:
                watcher.stop()
            except Exception as exc:
                self._bt_watch_stop_error = type(exc).__name__

    def _on_bluetooth_watch(self, statuses, provider=None):
        diagnostics = ()
        if provider is not None:
            try:
                diagnostics = tuple(provider.diagnostics())
            except Exception:
                diagnostics = ()
        with self._bt_watch_lock:
            seq = (self._bt_watch_feed[3] if self._bt_watch_feed else 0) + 1
            self._bt_watch_feed = (list(statuses or [])[:MAX_DEVICES], diagnostics, time.monotonic(), seq)
        self._wakeup.set()

    def _bluetooth_watcher_fresh(self):
        watcher = self._bt_watcher
        if watcher is None:
            return False
        try:
            if not watcher.running():
                return False
        except Exception:
            return False
        with self._bt_watch_lock:
            feed = self._bt_watch_feed
        return feed is not None and time.monotonic() - feed[2] < BLUETOOTH_WATCHER_FRESH_SECONDS

    def _consume_bluetooth_watch(self):
        """Accept a new watcher snapshot; True while the watcher is a healthy source."""
        if not self._bluetooth_watcher_fresh():
            return False
        with self._bt_watch_lock:
            feed = self._bt_watch_feed
            new = feed is not None and feed[3] != self._bt_watch_consumed
            if new:
                self._bt_watch_consumed = feed[3]
        if new:
            statuses, diagnostics = feed[0], feed[1]
            self._accept("bluetooth", "bluetooth", statuses, utcnow(), candidate_count=len(statuses),
                         diagnostics=diagnostics)
        return True

    def _provider_vids(self, name):
        vids = PROVIDER_VIDS.get(name, ())
        if name == "families" and self.device_pack.families:
            # Loader-2 pack families may add vendors; builtin vids stay included.
            vids = tuple(set(vids).union(*(f.vendor_ids for f in self.device_pack.families)))
        return vids

    def _reader_command(self, command, request_frozen=None, manual=False):
        # Carry the immutable startup snapshot, including after child restarts.
        command = dict(command, devicePack=self.device_pack.document) if self.device_pack.loaded else dict(command)
        # Fullscreen freeze travels with every background reader command, so a child that still
        # receives one while frozen cannot emit device I/O. Explicit user actions (set_dpi /
        # set_control and their helper topology) and manual reads are never frozen.
        explicit = manual is True or command.get("action") in ("set_dpi", "set_control")
        command["fullscreenFrozen"] = False if explicit else bool(self.io_frozen(request_frozen))
        command["probeFamilies"] = self.probe_families
        command["readDpi"] = self.read_dpi
        if self.vendor_app_overrides:
            command["vendorAppOverrides"] = dict(self.vendor_app_overrides)
        if command.get("action") == "topology" and self.paused_physical_ids:
            command["pausedPhysicalIds"] = sorted(self.paused_physical_ids)
        if command.get("provider") == "families":
            command["familyMemory"] = self._memory_for(command.get("physicalId"))
        return command

    FAMILY_MEMORY_LIMIT = 256   # keeps the snapshot line far below the host's 512 KiB frame cap

    def _memory_for(self, physical):
        if not physical:
            return dict(self.family_memory)
        from families import memory_key
        suffix = "|" + memory_key(physical)
        return {k: v for k, v in self.family_memory.items() if k.endswith(suffix)}

    def _merge_family_memory(self, snapshot, physical=None):
        if not isinstance(snapshot, dict) or len(snapshot) > 4 * self.FAMILY_MEMORY_LIMIT:
            return
        from families.memory import ReadMemory
        checked = ReadMemory()
        checked.restore(snapshot)               # drops malformed entries
        merged = checked.snapshot()
        if physical:
            from families import memory_key
            suffix = "|" + memory_key(physical)
            merged = {k: v for k, v in merged.items() if k.endswith(suffix)}
        for key, value in merged.items():
            if key not in self.family_memory and len(self.family_memory) >= self.FAMILY_MEMORY_LIMIT:
                continue
            if key in self._family_user_disabled:
                value["disabled"] = self._family_user_disabled[key]
            self.family_memory[key] = value

    def family_memory_command(self, op, device_id=None, memory_key=None, snapshot=None):
        """Host API for read memory.
        get      -> current snapshot (persist it as family-memory.json)
        set      -> replace the snapshot at startup (malformed entries are dropped)
        disable  -> stop reading one family device by its public deviceId; the reply
                    carries memoryKey, which the host keeps to undo it later
        enable   -> resume a device by memoryKey (a disabled device has no card)"""
        result = {}
        if op == "set":
            if not isinstance(snapshot, dict) or len(snapshot) > 4 * self.FAMILY_MEMORY_LIMIT:
                return {"ok": False, "error": "invalid_snapshot"}   # keep the memory we already hold
            self.family_memory, self._family_user_disabled = {}, {}
            self._merge_family_memory(snapshot)
            self._family_user_disabled = {k: True for k, v in self.family_memory.items() if v.get("disabled")}
            for unit_key in self._family_user_disabled:
                family_id, _, device_key = unit_key.partition("|")
                if family_id and device_key:
                    self._forget_family_unit((family_id, device_key))
        elif op in ("disable", "enable"):
            if op == "disable":
                unit = self._family_units.get(device_id)
            else:
                family_id, _, device_key = str(memory_key or "").partition("|")
                unit = (family_id, device_key) if family_id and device_key.startswith("unit-") else None
            if unit is None:
                return {"ok": False, "error": "unknown_device"}
            from families.memory import ReadMemory
            memory = ReadMemory()
            memory.restore(self.family_memory)
            memory.disable(unit[0], unit[1], op == "disable")
            self.family_memory = memory.snapshot()
            result["memoryKey"] = unit[0] + "|" + unit[1]
            self._family_user_disabled[result["memoryKey"]] = op == "disable"
            if op == "disable":
                self._forget_family_unit(unit)
        elif op != "get":
            return {"ok": False, "error": "invalid_op"}
        result.update(ok=True, familyMemory=dict(self.family_memory), probeFamilies=self.probe_families)
        return result

    def _family_stopped(self, status):
        source = getattr(status, "model_source", "") or ""
        if not source.startswith("family:") or not status.physical_id:
            return False
        from families import memory_key
        unit_key = source[len("family:"):] + "|" + memory_key(status.physical_id)
        return (self._family_user_disabled.get(unit_key) is True
                or (self.family_memory.get(unit_key) or {}).get("disabled") is True)

    def _forget_family_unit(self, unit):
        """Drop every trace of a stopped family device so no zombie card survives."""
        ids = {key for key, value in self._family_units.items() if value == tuple(unit)}
        for group in self.by_provider.values():
            for key in ids:
                group.pop(key, None)
        for table in (self.previous, self.dpi_targets, self._control_targets, self.physical_by_id, self.provider_by_id):
            for key in ids:
                table.pop(key, None)

    def _snapshot(self, request_id=0, generation=0, complete=True, unadapted_inventory=None):
        live = {}
        legacy_counts = Counter(v.get("legacyId") for group in self.by_provider.values() for v in group.values() if v.get("legacyId"))
        dedicated = {v.get("unitId") for group in self.by_provider.values() for v in group.values()
                     if v.get("provider") != "standard_hid" and v.get("unitId") and v.get("measurementState") == "current"}
        for group in self.by_provider.values():
            for key, value in group.items():
                if value.get("provider") == "standard_hid" and value.get("unitId") in dedicated:
                    continue
                value = dict(value)
                if legacy_counts.get(value.get("legacyId"), 0) > 1:
                    value["legacyId"] = None
                live[key] = value
        now = datetime.now(timezone.utc)
        for key, value in self.previous.items():
            if key in live:
                continue
            if value.get("provider") == "standard_hid" and value.get("unitId") in dedicated:
                continue
            if (value.get("provider") == "sony_gamepad"
                    and not self.health.get("topology", {}).get("errorCode")
                    and self.physical_by_id.get(key)
                    and self.physical_by_id.get(key) not in self._inventory_groups):
                continue
            stamp = value.get("confirmedAtUtc")
            if valid_time(stamp, now):
                age = (now - datetime.fromisoformat(stamp.replace("Z", "+00:00"))).total_seconds()
                if 0 <= age < MAX_RETAIN_SECONDS:
                    live[key] = historical(value)
        for key, value in list(live.items()):
            if value.get("dpi"):
                live[key] = value = dict(value, dpi=normalise_dpi(value["dpi"], usable=value["dpi"].get("canSet") is True))
            stamp = value.get("confirmedAtUtc")
            valid = valid_time(stamp, now)
            if (value.get("measurementState") == "cached" and value.get("connectionState") != "sleeping"
                    and (not valid or
                    (now - datetime.fromisoformat(valid.replace("Z", "+00:00"))).total_seconds() >= MAX_RETAIN_SECONDS)):
                # A paired Bluetooth mouse/keyboard asleep keeps the level Windows still holds.
                live[key] = dict(value, percent=None, measurementState="unknown", fresh=False,
                                 charging=None, chargingKnown=False, chargingCheckedAtUtc=None)
        self.previous = dict(list(live.items())[:MAX_DEVICES])
        self.provider_by_id = {key: value for key, value in self.provider_by_id.items() if key in self.previous}
        self.physical_by_id = {key: value for key, value in self.physical_by_id.items() if key in self.previous}
        self.dpi_targets = {key: value for key, value in self.dpi_targets.items() if key in self.previous}
        self._control_targets = {key: value for key, value in self._control_targets.items() if key in self.previous}
        self._bt_mac_by_id = {key: value for key, value in self._bt_mac_by_id.items() if key in self.previous}
        # Presentation only, after history is merged: no cached duplicate, and
        # retain refresh routing if the Bluetooth counterpart later disappears.
        visible = suppress_bluetooth_xinput(self.previous)
        visible = suppress_dedicated_gamepad_xinput(visible)
        devices = sorted(visible.values(), key=lambda d: ({"mouse": 0, "keyboard": 1, "headset": 2}.get(d["kind"], 3), d["name"], d["id"]))
        # Metadata is derived only from the already discovered inventory, and
        # added to outgoing copies. Ambiguous models have no public VID:PID.
        public_devices = []
        for device in devices:
            device = dict(device)
            infos = self._inventory_groups.get(self.physical_by_id.get(device["id"]), [])
            models = {(d.get("vendor_id"), d.get("product_id")) for d in infos}
            if len(models) == 1:
                vid, pid = next(iter(models))
                if all(type(v) is int and 0 <= v <= 65535 for v in (vid, pid)):
                    device.update(vendorId=vid, productId=pid)
            device["controls"] = self._public_controls(device)
            if device["controls"] is None and "vendorId" in device and "productId" in device:
                import catalog as _catalog
                portal = _catalog.web_driver_for(device["vendorId"], device["productId"])
                if portal is not None:
                    device["controls"] = normalise_controls(
                        {"supported": True, "webDriverUrl": portal[0], "webDriverLabel": portal[1]},
                        provider="",
                    )
            public_devices.append(device)
        public_devices, twins = fold_charging_twins(public_devices)
        public_devices, wired_twins = fold_wired_receiver_twins(public_devices)
        public_devices, bt_dups = suppress_bluetooth_hidpp_duplicates(public_devices)
        public_devices, pl_dups = suppress_bluetooth_phone_link_duplicates(public_devices)
        devices, suppressed = suppress_old_connections(public_devices)
        suppressed = (suppressed + twins + wired_twins + bt_dups + pl_dups)[:16]
        health = [dict(value, physicalId=public_id(key.split("|", 1)[1]) if "|" in key else
                       key[len("topology:"):] if key.startswith("topology:device-")
                       and valid_public_target(key[len("topology:"):]) else None)
                  for key, value in self.health.items()]
        # Always place active, device-level and faulted readers ahead of idle
        # no_devices placeholders so high provider counts never crowd out real
        # diagnostics at the IPC slice boundary.
        health.sort(key=lambda item: 1 if item.get("state") == "no_devices" else 0)
        health = health[:160]
        errors = [h["provider"] + ": " + h["errorCode"] for h in health if h.get("errorCode")]
        # The existing UI renders errorCode in reader health. Project the safe
        # diagnostic only onto outgoing copies, after collecting real errors;
        # reader state, retries and the errors list must not treat it as failure.
        for item in health:
            summary = item.pop("diagnosticSummary", "")
            if item["provider"] in PROJECTED_DIAGNOSTIC_PROVIDERS and summary and not item.get("errorCode"):
                item["errorCode"] = summary
        if complete and unadapted_inventory is not None:
            self.unadapted = unadapted_devices(unadapted_inventory, self.previous)
        return {"schema": 2, "requestId": request_id, "generation": generation, "complete": complete,
                "ready": True, "devicePack": self.device_pack.diagnostic(),
                "devices": devices, "nativeMousePresent": self.native_mouse,
                "unadapted": self.unadapted,
                "suppressed": suppressed,
                "providerCount": len(self.providers), "errors": (list(self.errors) + errors)[:32],
                "importedProviderCount": self.imported_provider_count,
                "health": health, "checkedAtUtc": utcnow(), "packageSmoke": self.package_smoke,
                "probeFamilies": self.probe_families,
                "familyMemory": dict(self.family_memory) if complete else None}

    def _control_lease(self, device_id):
        lease = self._control_targets.get(device_id)
        if lease is not None and time.monotonic() >= lease["expires"]:
            del self._control_targets[device_id]
            return None
        return lease

    def _grant_control(self, device_id, target, held=None):
        """Lease the exact unit just read. The same unit keeps its token from poll to poll, so a
        card the user is looking at stays usable; another unit always gets another token."""
        token = held["token"] if held is not None and held["target"] == target else secrets.token_hex(32)
        self._control_targets[device_id] = {"target": dict(target), "token": token,
                                            "expires": time.monotonic() + CONTROL_LEASE_SECONDS}

    def _public_controls(self, device):
        """Outgoing copy: the token of a live lease, or a card with every control switched off."""
        controls = device.get("controls")
        if not controls:
            return None
        lease = self._control_lease(device["id"]) if device.get("online") else None
        if lease is not None:
            return dict(controls, targetToken=lease["token"])
        return dict(controls, targetToken=None, **{flag: False for flag, _field in CONTROL_FIELDS.values()})

    def _drop_device_controls(self):
        """The user switched device control off: forget every target and stop showing it."""
        self.dpi_targets.clear()
        self._control_targets.clear()
        for group in (self.previous, *self.by_provider.values()):
            for item in group.values():
                item["dpi"] = item["controls"] = None

    def _accept(self, reader_key, name, statuses, now, physical="", candidate_count=0, diagnostics=(), failure_code=""):
        group = {}
        held = {}
        infos_for_group = ()
        redaction = _UNSET
        for key in self.by_provider.get(reader_key, {}):
            self.dpi_targets.pop(key, None)
            held[key] = self._control_lease(key)
            self._control_targets.pop(key, None)
        for status in statuses:
            # Accept only allowlisted gamepad readers and read-only system readers;
            # the reporting provider and source must agree.
            if status.kind == "gamepad" and (name not in GAMEPAD_PROVIDERS or status.source != name):
                continue
            if name == "families" and self._family_stopped(status):
                continue   # the user stopped this device; a poll already in flight must not revive it
            if redaction is _UNSET:
                infos_for_group = self._inventory_groups.get(physical, ())
                redaction = _secret_redaction(_redaction_secrets(infos_for_group))
            status = replace(status, name=inventory_safe_name(status.name, infos_for_group, redaction))
            key = public_id(status.key)
            if name in self._ambiguous_providers:
                status = replace(status, legacy_key="")
            previous = self.previous.get(key)
            if previous is None and status.legacy_key:
                previous = self.previous.get(public_id(status.legacy_key))
            group[key] = normalise(status, previous, now, device_pack=self.device_pack)
            if not _skip_external_charge_spike_guard(group[key]):
                group[key] = self._charge_spike_guard.observe(
                    key, group[key], now, wired=_is_wired_charging_entry(group[key], infos_for_group)
                )
            control_target = getattr(status, "control_target", None)
            if not self.read_dpi:
                group[key]["controls"] = None
            elif (group[key]["controls"] and status.online and not status.cached and physical and not self._direct
                    and isinstance(control_target, dict)
                    and any(group[key]["controls"][flag] for flag, _field in CONTROL_FIELDS.values())):
                self._grant_control(key, control_target, held.get(key))
            if not self.read_dpi:
                group[key]["dpi"] = None
            elif group[key].get("dpi", {}) and group[key]["dpi"].get("canSet") and isinstance(getattr(status, "dpi_target", None), dict):
                self.dpi_targets[key] = dict(status.dpi_target)
            self.provider_by_id[key] = name
            if name == "bluetooth" and isinstance(status.key, str) and status.key.startswith("bt:"):
                self._bt_mac_by_id[key] = status.key[3:].upper()
            source = getattr(status, "model_source", "") or ""
            if name == "families" and source.startswith("family:") and status.physical_id:
                from families import memory_key
                self._family_units[key] = (source[len("family:"):], memory_key(status.physical_id))
                group[key]["canDisable"] = True
            self.physical_by_id[key] = physical
        self.by_provider[reader_key] = group
        if name == "bluetooth":
            self._bluetooth_empty_polls = (0 if any(v["percent"] is not None for v in group.values())
                                           else min(BLUETOOTH_EMPTY_POLL_THRESHOLD, self._bluetooth_empty_polls + 1))
        self.last_poll[reader_key] = time.monotonic()
        self.failures.pop(reader_key, None)
        self.retry_after.pop(reader_key, None)
        self._idle_backoff(reader_key, name, physical, candidate_count, statuses)
        # Passive readers can return history without a new notification.
        # Keep the card, but expose the same idle health as a first silent poll.
        measured = bool(group) and (name not in ("rapoo", "rapoo_mt560", "rapoo_vt9", "fa6x_passive", "rainyrt", "inphic", "eweadn_x23", "dareu_headset", "incott", "hyperx_flight2") or any(
            s.online and not s.cached and s.level is not None for s in statuses))
        self.health[reader_key] = {"provider": name, "readerId": public_id(reader_key),
                                   "state": "ok" if measured else "unavailable" if physical and candidate_count > 0 else "unsupported" if physical else "no_devices", "deviceCount": len(group),
                                   "reason": "" if measured else "no_measurement" if candidate_count > 0 else "no_declared_battery" if name == "standard_hid" else "no_matched_model" if physical else "no_device",
                                   "scope": "device" if physical else "provider", "checkedAtUtc": now}
        if name in READER_DIAGNOSTICS or name == "razer":
            if name == "bluetooth":
                diagnostics = _bluetooth_diagnostics(diagnostics)
            apply_reader_diagnostics(
                self.health[reader_key],
                name,
                measured,
                diagnostics if name in READER_DIAGNOSTICS else None,
                statuses,
                failure_code=failure_code,
            )
            if name == "mchose_headset" and diagnostics:
                guidance = _headset_guidance(diagnostics)
                if guidance:
                    message, summary = guidance
                    self.health[reader_key]["diagnostics"] = [message]
                    if not measured:
                        self.health[reader_key]["diagnosticSummary"] = summary

    def _idle_backoff(self, reader_key, name, physical, candidate_count, statuses):
        measured = any(s.online and not s.cached and s.level is not None for s in statuses)
        if measured or not physical or candidate_count <= 0 or name in IDLE_BACKOFF_EXEMPT:
            self.idle_misses.pop(reader_key, None)
            self.idle_until.pop(reader_key, None)
            return
        misses = self.idle_misses.get(reader_key, 0) + 1
        self.idle_misses[reader_key] = misses
        if misses >= IDLE_BACKOFF_AFTER:
            step = IDLE_BACKOFF_SECONDS[min(misses - IDLE_BACKOFF_AFTER, len(IDLE_BACKOFF_SECONDS) - 1)]
            self.idle_until[reader_key] = time.monotonic() + step

    def _failure(self, reader_key, name, code):
        for key, value in self.by_provider.get(reader_key, {}).items():
            self.by_provider[reader_key][key] = historical(value)
            self.dpi_targets.pop(key, None)
            self._control_targets.pop(key, None)
        count = self.failures.get(reader_key, 0) + 1
        self.failures[reader_key] = count
        wait = min(300, 5 * (2 ** min(count - 1, 6)))
        self.retry_after[reader_key] = time.monotonic() + wait
        self.health[reader_key] = {"provider": name, "readerId": public_id(reader_key), "state": "timeout" if code == "timeout" else "error",
                                  "deviceCount": len(self.by_provider.get(reader_key, {})), "errorCode": code,
                                  "scope": "provider", "checkedAtUtc": utcnow(),
                                  "nextRetryAtUtc": (datetime.now(timezone.utc) + timedelta(seconds=wait)).isoformat().replace("+00:00", "Z")}

    def _evidence_update(self, device_id, **evidence):
        """Change only control evidence; a control read never renews battery time."""
        for group in (self.previous, *self.by_provider.values()):
            if device_id in group:
                group[device_id] = dict(group[device_id], **evidence)

    def _dpi_update(self, device_id, dpi):
        self._evidence_update(device_id, dpi=dpi)

    def _wait_for_readers(self, next_deadline):
        if not self._event_wakeup or time.sleep is not _REAL_SLEEP:
            time.sleep(0.01)
            return
        remaining = next_deadline - time.monotonic()
        if remaining <= 0:
            return
        self._wakeup.wait(min(1.0, remaining))

    def _next_reader_deadline(self, round_deadline, slots):
        earliest = round_deadline
        for slot in slots:
            getter = getattr(self.children[slot], "pending_deadline", None)
            if getter is None:
                continue
            child_deadline = getter()
            if isinstance(child_deadline, (int, float)) and child_deadline < earliest:
                earliest = child_deadline
        return earliest

    def _single_reader(self, slot, command, budget, request_frozen=None, manual=False):
        from isolation import IsolationError
        child = self.children[slot]
        deadline = time.monotonic() + budget
        try:
            child.start(self._reader_command(command, request_frozen, manual), budget)
            while True:
                if self._event_wakeup:
                    self._wakeup.clear()
                result = child.result()
                if result is not None:
                    if not isinstance(result, dict):
                        raise IsolationError("invalid_response")
                    return result
                if time.monotonic() >= deadline:
                    raise IsolationError("timeout")
                self._wait_for_readers(self._next_reader_deadline(deadline, (slot,)))
        except Exception:
            child.close()
            raise

    def _invalidate_bluetooth(self):
        self._bluetooth_epoch += 1
        if self._bluetooth_slot is not None:
            self.children[self._bluetooth_slot].close()
            self._bluetooth_slot = None

    def _collect_bluetooth(self):
        """Harvest a bounded query without waiting or changing its evidence."""
        from isolation import IsolationError
        from providers.base import DeviceStatus
        if self._bluetooth_slot is None:
            return False
        try:
            if self._bluetooth_query_epoch != self._bluetooth_epoch:
                self._invalidate_bluetooth()
                return False
            result = self.children[self._bluetooth_slot].result()
            if result is None:
                return False
            self._bluetooth_slot = None
            raw = result.get("statuses", [])
            if not isinstance(raw, list) or len(raw) > MAX_DEVICES:
                raise IsolationError("invalid_response")
            statuses = [DeviceStatus(**value) for value in raw]
            self._accept("bluetooth", "bluetooth", statuses,
                         valid_time(result.get("checkedAtUtc")) or utcnow(),
                         candidate_count=max(0, min(512, int(result.get("candidateCount", 0)))),
                         diagnostics=result.get("diagnostics", ()))
        except (IsolationError, TypeError, ValueError, AttributeError, OverflowError) as error:
            self._bluetooth_slot = None
            self._failure("bluetooth", "bluetooth", error.code if isinstance(error, IsolationError) else "invalid_response")
        return True

    def set_dpi(self, device_id, value, target_token, expected_dpi, request_id=0, generation=0,
                mode="stage", stage_index=None):
        """One identity-bound provider write with readback, never a retry."""
        self._collect_bluetooth()
        mode = "stage" if mode is None else mode
        result = {"deviceId": device_id, "targetToken": target_token,
                  "mode": mode, "stageIndex": stage_index,
                  "requestedDpi": value, "confirmedDpi": None, "success": False,
                  "outcomeUnknown": False, "error": "invalid_target", "checkedAtUtc": utcnow()}

        def finish(error=None, unknown=False):
            if error:
                result.update(error=error, outcomeUnknown=unknown)
            if not result["success"]:
                old = self.previous.get(device_id, {}).get("dpi") if isinstance(device_id, str) else None
                if old:
                    keep_usable = (result["error"] == "dpi_out_of_range"
                                   or (result["error"] == "dpi_device_readonly" and mode == "value")) and old.get("error") is None
                    if keep_usable:
                        stale = dict(old)
                        if result["error"] == "dpi_device_readonly":
                            stale["canEditValue"] = False
                    else:
                        stale = dict(old, canSet=False, canEditValue=False, targetToken=None, error=result["error"])
                    if result["outcomeUnknown"]:
                        stale.update(current=None, checkedAtUtc=None)
                    self._dpi_update(device_id, stale)
                if result["error"] not in ("dpi_out_of_range", "dpi_device_readonly"):
                    self.dpi_targets.pop(device_id, None)
            snapshot = self._snapshot(request_id, generation)
            snapshot["dpiResult"] = result
            return snapshot

        if (not isinstance(device_id, str) or not re.fullmatch(r"device-[a-f0-9]{24}", device_id)
                or mode not in ("stage", "value")
                or (stage_index is not None and (type(stage_index) is not int or not 0 <= stage_index < 8))
                or type(value) is not int or type(expected_dpi) is not int
                or not 50 <= expected_dpi <= 65535
                or not isinstance(target_token, str) or not re.fullmatch(r"[a-f0-9]{64}", target_token)):
            return finish("invalid_request")
        if mode == "stage" and not 50 <= value <= 65535:
            return finish("invalid_request")
        live = self._snapshot(request_id, generation)
        device = next((d for d in live["devices"] if d["id"] == device_id), {})
        dpi = device.get("dpi") or {}
        target = self.dpi_targets.get(device_id)
        physical = self.physical_by_id.get(device_id)
        provider = self.provider_by_id.get(device_id)
        if (self._direct or self.package_smoke or not self.read_dpi or provider not in DPI_PROVIDERS
                or device.get("modelSource") == "pack" and (
                    mode != "stage" or "set_dpi" not in _family_dpi.pack_operations(self.device_pack, provider, target))
                or provider in ("pulsar", "families") and dpi.get("stageSource") != "onboard"
                or not physical or not target or not device.get("online")
                or dpi.get("canSet") is not True or dpi.get("targetToken") != target_token):
            return finish("stale_target")
        if public_id(physical) in self.paused_physical_ids:
            return finish("device_paused")
        if dpi.get("current") != expected_dpi:
            return finish("current_changed")
        if stage_index is not None and stage_index >= len(dpi.get("stages", [])):
            return finish("dpi_invalid_value")
        dispatch_value = value
        step_adjusted = False
        if mode == "value":
            if dpi.get("canEditValue") is not True:
                return finish("dpi_device_readonly")
            from hid_guard import DPI_DEFAULT_STEP, DPI_MAX_SAFE, DPI_MIN_SAFE, validate_dpi_value
            min_dpi = dpi.get("minDpi") if type(dpi.get("minDpi")) is int else DPI_MIN_SAFE
            max_dpi = dpi.get("maxDpi") if type(dpi.get("maxDpi")) is int else DPI_MAX_SAFE
            step_dpi = dpi.get("stepDpi") if type(dpi.get("stepDpi")) is int else DPI_DEFAULT_STEP
            aligned, step_adjusted, val_err = validate_dpi_value(
                value, min_dpi=min_dpi, max_dpi=max_dpi, step_dpi=step_dpi
            )
            if aligned is None:
                return finish(val_err or "dpi_out_of_range")
            dispatch_value = aligned
        else:
            stages = dpi.get("stages", [])
            if stage_index is not None:
                if stage_index >= len(stages) or stages[stage_index] != value:
                    return finish("unsupported_dpi")
            elif value not in stages:
                return finish("unsupported_dpi")
        reader_key = provider + "|" + physical
        slot = self._affinity.get(reader_key, 0)
        if slot == self._bluetooth_slot:
            # Reclaim only an unfinished read, before any DPI command. This
            # cancellation is not a provider failure or a completed poll.
            self.children[slot].close()
            self._bluetooth_slot = None
        try:
            paths = self._hidlist.interface_paths()
            topology = self._single_reader(slot, {"action": "topology", "paths": sorted(paths) if paths is not None else None}, 6,
                                           manual=True)
            inventory = topology.get("inventory", [])
            if not isinstance(inventory, list) or len(inventory) > 512:
                return finish("invalid_topology")
            selected = [d for d in inventory if d.get("physical_id") == physical
                        and d.get("vendor_id") in DPI_PROVIDERS[provider]]
            selected = self.device_pack.select_inventory(provider, selected)
            if not selected:
                return finish("disconnected")
        except Exception:
            return finish("topology_unavailable")
        try:
            response = self._single_reader(slot, {"action": "set_dpi", "provider": provider,
                    "physicalId": physical, "inventory": selected, "target": dict(target),
                    "dpi": dispatch_value, "expectedDpi": expected_dpi, "targetToken": target_token,
                    "mode": mode, "stageIndex": stage_index}, 12)
            updated = normalise_dpi(response.get("dpi"), usable=True)
            confirmed = response.get("confirmedDpi")
            provider_adjusted = response.get("error") == "dpi_step_adjusted"
            if mode == "value":
                token_ok = bool(updated and updated.get("targetToken"))
                value_ok = (type(confirmed) is int and updated is not None
                            and (confirmed == dispatch_value or provider_adjusted)
                            and (updated.get("current") == confirmed if stage_index is None
                                 else stage_index < len(updated["stages"])
                                 and updated["stages"][stage_index] == confirmed))
            else:
                token_ok = updated is not None and updated.get("targetToken") == target_token
                value_ok = (updated is not None and updated.get("current") == dispatch_value
                            and confirmed == dispatch_value and (stage_index is None or
                            (response["dpi"].get("activeStageIndex") == stage_index
                             and stage_index < len(updated["stages"]) and updated["stages"][stage_index] == confirmed)))
            success = (response.get("success") is True and response.get("outcomeUnknown") is not True
                       and token_ok and value_ok)
            if updated:
                self._dpi_update(device_id, updated)
            if success and isinstance(response.get("target"), dict):
                self.dpi_targets[device_id] = dict(response["target"])
            err_out = ("dpi_step_adjusted" if (success and (step_adjusted or provider_adjusted))
                       else None if success
                       else clean_name(response.get("error") or "readback_failed"))
            result.update(success=success, confirmedDpi=confirmed if type(confirmed) is int else None,
                          outcomeUnknown=response.get("outcomeUnknown") is True,
                          error=err_out,
                          checkedAtUtc=utcnow())
            return finish()
        except Exception:
            # A pipe/driver timeout after dispatch cannot prove whether the one
            # command reached the mouse. Kill the child, drop capability, and
            # require a fresh read before another user-initiated command.
            return finish("outcome_unknown", unknown=True)

    def set_control(self, device_id, target_token, op, value, request_id=0, generation=0, expected_live_value=None):
        """One leased, provider-registered control with read-back, never a retry."""
        self._collect_bluetooth()
        known = value is None or type(value) is int or isinstance(value, str) and len(value) <= 16
        result = {"deviceId": device_id if isinstance(device_id, str) else None,
                  "targetToken": target_token if isinstance(target_token, str) else None,
                  "op": op if isinstance(op, str) else None, "requestedValue": value if known else None,
                  "confirmedValue": None, "success": False, "outcomeUnknown": False, "error": None,
                  "checkedAtUtc": utcnow()}

        def finish(error=None, unknown=False):
            if error:
                result.update(error=error, outcomeUnknown=unknown)
            snapshot = self._snapshot(request_id, generation)
            snapshot["controlResult"] = result
            return snapshot

        if (not isinstance(device_id, str) or not re.fullmatch(r"device-[a-f0-9]{24}", device_id)
                or not isinstance(target_token, str) or not re.fullmatch(r"[a-f0-9]{64}", target_token)
                or not isinstance(op, str) or not known):
            return finish("invalid_request")
        if op not in CONTROL_FIELDS:
            return finish("control_unknown_op")
        if not self.read_dpi:
            return finish("device_control_disabled")
        live = self._snapshot(request_id, generation)
        device = next((d for d in live["devices"] if d["id"] == device_id), {})
        lease = self._control_lease(device_id)
        physical = self.physical_by_id.get(device_id)
        provider = self.provider_by_id.get(device_id)
        controls = device.get("controls")
        if (self._direct or self.package_smoke or not physical or not controls or not device.get("online")
                or lease is None or device.get("modelSource") == "pack" and (
                    op not in _family_dpi.pack_operations(self.device_pack, provider, lease["target"]))
                or not secrets.compare_digest(lease["token"], target_token)):
            return finish("stale_target")
        from hid_guard import control_ops_for
        if public_id(physical) in self.paused_physical_ids:
            return finish("device_paused")
        if op not in control_ops_for(provider):
            return finish("control_unsupported")
        if expected_live_value is not None and (
                type(expected_live_value) is not int or op not in ("set_polling_rate", "set_backlight")
                or controls.get(CONTROL_FIELDS[op][1]) != expected_live_value):
            return finish("control_current_changed")
        problem = control_request_error(controls, op, value)
        if problem:
            return finish(problem)
        slot = self._affinity.get(provider + "|" + physical, 0)
        if slot == self._bluetooth_slot:
            # Reclaim only an unfinished read, before any control command.
            self.children[slot].close()
            self._bluetooth_slot = None
        try:
            paths = self._hidlist.interface_paths()
            topology = self._single_reader(slot, {"action": "topology", "paths": sorted(paths) if paths is not None else None}, 6,
                                           manual=True)
            selected = [d for d in _checked_inventory(topology) if d.get("physical_id") == physical
                        and d.get("vendor_id") in self._provider_vids(provider)]
            selected = self.device_pack.select_inventory(provider, selected)
        except Exception:
            return finish("topology_unavailable")
        if not selected:
            self._control_targets.pop(device_id, None)
            return finish("disconnected")
        try:
            control_timeout = 25 if op == "persist_onboard_dpi" else 12
            response = self._single_reader(slot, {"action": "set_control", "provider": provider,
                    "physicalId": physical, "inventory": selected, "target": lease["target"],
                    "op": op, "value": value, "expectedLiveValue": expected_live_value}, control_timeout)
        except Exception:
            # A timeout after dispatch cannot prove whether the command reached the device.
            response = {"outcomeUnknown": True, "error": "outcome_unknown"}
        confirmed = response.get("confirmedValue")
        confirmed = confirmed if type(confirmed) is int or isinstance(confirmed, str) and len(confirmed) <= 16 else None
        unknown = response.get("outcomeUnknown") is True
        # The device's own answer decides, not the provider's claim.
        matches = type(confirmed) is int if value is None else type(confirmed) is type(value) and confirmed == value
        success = response.get("success") is True and not unknown and matches
        result.update(success=success, outcomeUnknown=unknown, confirmedValue=None if unknown else confirmed,
                      error=None if success else _error_code(response.get("error")) or "control_readback_mismatch",
                      checkedAtUtc=utcnow())
        self._control_evidence(device_id, provider, op, response, result, lease)
        return finish()

    def _control_evidence(self, device_id, provider, op, response, result, lease):
        old = self.previous.get(device_id, {})
        controls = normalise_controls(response.get("controls"), provider)
        if controls is None and result["success"]:
            field = CONTROL_FIELDS[op][1]          # a provider without a refresh: only the confirmed value moved
            controls = dict(old.get("controls") or {}, **({field: result["confirmedValue"]} if field else {}))
        if controls:
            self._grant_control(device_id, lease["target"], lease)
        else:
            # Nothing fresh: show no live value that may have changed, and require a new read.
            self._control_targets.pop(device_id, None)
            controls = dict(old.get("controls") or {}, error=result["error"])
            if result["outcomeUnknown"]:
                controls.update({field: None for _flag, field in CONTROL_FIELDS.values() if field})
        self._evidence_update(device_id, controls=controls)
        # Mode, slot and stored DPI change what the DPI card shows.
        dpi = normalise_dpi(response.get("dpi"), usable=provider in DPI_PROVIDERS)
        if dpi is not None:
            self._dpi_update(device_id, dpi)
            self.dpi_targets.pop(device_id, None)
            if dpi["canSet"] and isinstance(response.get("dpi_target"), dict):
                self.dpi_targets[device_id] = dict(response["dpi_target"])
        elif old.get("dpi") and op in ("set_profile_slot", "set_onboard_mode", "persist_onboard_dpi") \
                and (result["success"] or result["outcomeUnknown"]):
            self._dpi_update(device_id, dict(old["dpi"], current=None, activeStageIndex=None, canSet=False,
                                             canEditValue=False, targetToken=None))
            self.dpi_targets.pop(device_id, None)

    def set_fullscreen_freeze(self, frozen, generation):
        """Host transition; a stale or repeated generation is ignored. Never does I/O."""
        changed = self.fullscreen.apply(frozen, generation)
        if changed and frozen is True:
            self._wakeup.set()
        return changed

    def io_frozen(self, request_frozen=None, manual=False):
        """Effective freeze for one request: a manual read always runs; otherwise either a
        per-request True flag or a live standing freeze pauses background I/O (a stale
        per-request False sent before a freeze transition never overrides live freeze state)."""
        if manual is True:
            return False
        return bool(request_frozen is True or self.fullscreen.frozen)

    def _fullscreen_deferred(self, request_id, generation, hotplug=False):
        # Cached state only: no topology, child query, Bluetooth start or health change, so a
        # long fullscreen session neither touches devices nor ages readers into errors.
        snap = self._snapshot(request_id, generation)
        snap["fullscreenDeferred"] = True
        if hotplug:
            snap["hotplug"] = {"removed": 0, "added": 0, "bluetoothRemoved": 0}
        return snap

    def poll(self, force=False, device_id=None, request_id=0, generation=0, progress=None, park_empty_readers=False,
             physical_id=None, wait_bluetooth=False, read_dpi=None, skip_idle_physical_ids=None, manual=False,
             fullscreen_frozen=None):
        if read_dpi is not None:
            self.read_dpi = bool(read_dpi)
        if not self.read_dpi:
            self._drop_device_controls()
        self._collect_bluetooth()
        if self.io_frozen(fullscreen_frozen, manual):
            return self._fullscreen_deferred(request_id, generation)
        if (not valid_public_target(device_id) or not valid_public_target(physical_id)
                or device_id is not None and physical_id is not None
                or physical_id is not None and (self._direct or self.package_smoke)):
            self._failure("selection", "selection", "unknown_target")
            return self._snapshot(request_id, generation)
        if self._direct:
            deferred = False
            for provider in self.providers:
                if device_id and self.provider_by_id.get(device_id) != provider.name:
                    continue
                if self.io_frozen(fullscreen_frozen, manual):
                    # Fullscreen started mid-poll: stop before this provider touches a device.
                    deferred = True
                    break
                key = provider.name
                try:
                    original = self._hidlist.enumerate
                    if self.device_pack.loaded:
                        self._hidlist.enumerate = lambda vid=0: self.device_pack.select_inventory(provider.name, original(vid))
                    try:
                        provider._read_dpi_enabled = self.read_dpi
                        if provider.name == "families":
                            provider._force_poll = bool(force)
                        statuses = provider.poll()
                    finally:
                        self._hidlist.enumerate = original
                    misses = getattr(provider, "_misses", {})
                    self._accept(key, provider.name, [replace(s, cached=s.cached or bool(misses.get(s.key, 0))) for s in statuses], utcnow(),
                                 diagnostics=reader_diagnostics(provider),
                                 failure_code=provider.failure_code() if provider.name == "razer" else "")
                except Exception:
                    self._failure(key, provider.name, "read_failed")
                if progress:
                    progress(self._snapshot(request_id, generation, False))
            snap = self._snapshot(request_id, generation)
            if deferred:
                snap["fullscreenDeferred"] = True
            return snap
        try:
            result = self._isolated_poll(force, device_id, request_id, generation, progress, physical_id, wait_bluetooth,
                                         skip_idle_physical_ids=skip_idle_physical_ids, manual=manual,
                                         fullscreen_frozen=fullscreen_frozen)
            # Closed-panel, native-only PCs do not need two idle Python readers.
            # Never discard protocol grace/cached state or a known candidate
            # waiting for a usable reply. Foreground polls retain discovery
            # caches, and package smoke keeps children for lifecycle checks.
            if (park_empty_readers and device_id is None and physical_id is None and not self.package_smoke
                    and self._bluetooth_slot is None
                    and not self._deferred
                    and not any(self.by_provider.values()) and self.health
                    and not result.get("errors")
                    and all(h.get("state") in ("no_devices", "unsupported") for h in self.health.values())):
                self.close()
            return result
        except Exception:
            self._failure("manager", "manager", "read_failed")
            self.close()
            return self._snapshot(request_id, generation)

    def _prune_stalled_topology(self, paths):
        if paths is None or not self._stalled_topology:
            return
        lower_paths = {p.lower() for p in paths if isinstance(p, str)}
        for tag in list(self._stalled_topology):
            if tag.startswith("path:"):
                if tag[5:] not in lower_paths:
                    self._stalled_topology.pop(tag, None)
            else:
                vid_s, _, pid_s = tag.partition(":")
                token = f"vid_{vid_s.lower()}&pid_{pid_s.lower()}"
                if not any(token in p for p in lower_paths):
                    self._stalled_topology.pop(tag, None)

    def _add_stalled_skip(self, command):
        now = time.monotonic()
        for tag, end in list(self._stalled_topology.items()):
            if end <= now:
                del self._stalled_topology[tag]
        if self._stalled_topology:
            command["stalledSkip"] = sorted(self._stalled_topology)
            command["stalledSkipAt"] = now
            command["stalledSkipTtl"] = {
                tag: min(300.0, end - now) for tag, end in self._stalled_topology.items()
            }

    def _record_stalled_topology(self, stalled, paths, skipped=()):
        if not isinstance(stalled, list) or not stalled:
            return
        now_mono = time.monotonic()
        until = now_mono + 300.0
        skipped_set = set(skipped) if skipped else set()
        lower_paths = {p.lower() for p in paths if isinstance(p, str)} if paths is not None else None
        for tag in stalled:
            if not isinstance(tag, str):
                continue
            if tag.startswith("path:") and 6 <= len(tag) <= 520:
                norm = tag[5:].strip().lower()
                if not norm:
                    continue
                key = "path:" + norm
                if key in skipped_set or self._stalled_topology.get(key, 0.0) > now_mono:
                    continue
                if lower_paths is None or norm in lower_paths:
                    self._stalled_topology[key] = until
            elif re.fullmatch(r"[0-9A-F]{4}:[0-9A-F]{4}", tag):
                if tag in skipped_set or self._stalled_topology.get(tag, 0.0) > now_mono:
                    continue
                vid_s, _, pid_s = tag.partition(":")
                token = f"vid_{vid_s.lower()}&pid_{pid_s.lower()}"
                if lower_paths is None or any(token in p for p in lower_paths):
                    self._stalled_topology[tag] = until

    def _isolated_poll(self, force, device_id, request_id, generation, progress, physical_id=None, wait_bluetooth=False,
                       skip_idle_physical_ids=None, manual=False, fullscreen_frozen=None):
        from isolation import IsolationError
        from providers.base import DeviceStatus
        from topology import physical_groups
        if self.io_frozen(fullscreen_frozen, manual):
            # Re-checked before topology: nothing is enumerated or dispatched.
            return self._fullscreen_deferred(request_id, generation)
        settle_at = getattr(self, "_settle_repoll_at", None)
        settle = (device_id is None and physical_id is None and settle_at is not None
                  and time.monotonic() >= settle_at)
        if settle:
            # PMIC settle round (#4244): every remaining physical is read again so a
            # charging flag that flipped after attach/detach is not left stale.
            self._settle_repoll_at = None
        skip_idle_set = frozenset() if (force or settle or device_id is not None or physical_id is not None) else _sanitize_skip_idle_ids(skip_idle_physical_ids)
        if device_id and device_id not in self.provider_by_id:
            self._failure("selection", "selection", "unknown_target")
            return self._snapshot(request_id, generation)
        if physical_id is None:
            self.health.pop("selection", None)
            self.health.pop("manager", None)
        started = time.perf_counter()
        paths = frozenset() if self.package_smoke else self._hidlist.interface_paths()
        topology_seconds = time.perf_counter() - started
        queue_seconds = isolated_seconds = 0.0
        queued_at, running_since = {}, {}
        if self._bluetooth_slot is not None:
            running_since[self._bluetooth_slot] = ("query", started)
        if paths != self._bluetooth_paths:
            self._bluetooth_paths = paths
            self._bluetooth_empty_polls = 0
            self._prune_stalled_topology(paths)
        if physical_id is None:
            self.native_mouse = False if self.package_smoke else None if paths is None else any("vid_373b&pid_1278" in p for p in paths)
        deadline = time.monotonic() + MAX_ROUND_SECONDS
        target_name = self.provider_by_id.get(device_id) if device_id else None
        target_physical = self.physical_by_id.get(device_id) if device_id else None
        bt_health_state = (self.health.get("bluetooth") or {}).get("state")
        force_wait_bt = (
            bool(force)
            and physical_id is None
            and (
                target_name == "bluetooth"
                # Wait only to recover a failed reader (#3959). A healthy card must not
                # wait: opening the panel also forces a round, and a slow Bluetooth query
                # would block DPI and then age a good reading into history on timeout.
                or device_id is None and bt_health_state in ("error", "timeout", "backoff")
                # An explicit user refresh (not a panel-open round) always waits for a fresh
                # Bluetooth answer, even when the reader is healthy (#3959).
                or device_id is None and manual
            )
        )
        wait_bluetooth = wait_bluetooth or target_name == "bluetooth" or force_wait_bt
        # A healthy watcher already delivers event-driven snapshots; only an explicit refresh,
        # a targeted Bluetooth read or a recovery forces a child query on top of it.
        bluetooth_from_watcher = (physical_id is None and not force_wait_bt and target_name != "bluetooth"
                                  and (not device_id) and self._consume_bluetooth_watch())
        if bluetooth_from_watcher:
            wait_bluetooth = False
        if self._bluetooth_repoll and physical_id is None and (not device_id or target_name == "bluetooth"):
            self._bluetooth_repoll = False
            self.last_poll.pop("bluetooth", None)
            self.retry_after.pop("bluetooth", None)
        pending, active = [], {}
        priority = set(self._deferred)
        partial_count = 0
        full_round = device_id is None and physical_id is None
        full_inventory = None

        def task_key(item):
            action, name, physical, command, _budget = item
            if action == "topology" and command.get("physicalId") is not None:
                return "topology:" + command["physicalId"]
            return name + ("|" + physical if physical else "")

        def enqueue(item):
            queued_at[task_key(item)] = time.perf_counter()
            pending.append(item)

        def finish_slot(slot):
            nonlocal topology_seconds, isolated_seconds
            stage, since = running_since.pop(slot)
            elapsed = time.perf_counter() - since
            if stage == "topology":
                topology_seconds += elapsed
            else:
                isolated_seconds += elapsed

        freeze_deferred = False

        def halt_for_freeze():
            # Fullscreen started mid-poll: drop the remaining queue without dispatching it and
            # without aging any reader (no failure, back-off or "deferred" health is recorded).
            # Readers already running finish under the flag they were started with.
            nonlocal freeze_deferred, wait_bluetooth
            if not freeze_deferred and self.io_frozen(fullscreen_frozen, manual):
                freeze_deferred = True
            if freeze_deferred:
                for item in pending:
                    queued_at.pop(task_key(item), None)
                pending.clear()
                wait_bluetooth = False
            return freeze_deferred

        def defer(item):
            nonlocal queue_seconds
            reader_key = task_key(item)
            queue_seconds += time.perf_counter() - queued_at.pop(reader_key)
            self._deferred.add(reader_key)
            self.health[reader_key] = {"provider": item[1], "readerId": public_id(reader_key),
                                      "state": "deferred", "deviceCount": len(self.by_provider.get(reader_key, {})),
                                      "reason": "round_budget", "scope": "device" if item[2] else "provider",
                                      "checkedAtUtc": utcnow()}

        if self.package_smoke:
            self.imported_provider_count = 0
            enqueue(("smoke", "package", "", {"action": "smoke"}, 5))
        else:
            if not device_id or target_name not in SYSTEM_PROVIDERS:
                command = {"action": "topology", "paths": sorted(paths) if paths is not None else None}
                self._add_stalled_skip(command)
                if physical_id is not None:
                    command["physicalId"] = physical_id
                enqueue(("topology", "topology", "", command, 6))
            if "xinput" in self.providers and physical_id is None and (not device_id or target_name == "xinput"):
                enqueue(("query", "xinput", "", {"action": "query", "provider": "xinput"}, 5))
            if "airpods_ble" in self.providers and physical_id is None and (not device_id or target_name == "airpods_ble"):
                enqueue(("query", "airpods_ble", "", {"action": "query", "provider": "airpods_ble"}, 8))
            if "phone_link" in self.providers and physical_id is None and (not device_id or target_name == "phone_link"):
                enqueue(("query", "phone_link", "", {"action": "query", "provider": "phone_link"}, 4))
            if (self._bluetooth_slot is None and physical_id is None and not bluetooth_from_watcher
                    and (not device_id or target_name == "bluetooth")):
                if force:
                    self.retry_after.pop("bluetooth", None)
                enqueue(("query", "bluetooth", "", {"action": "query", "provider": "bluetooth"}, 14))
        while pending or active or wait_bluetooth and self._bluetooth_slot is not None:
            if self._event_wakeup:
                self._wakeup.clear()
            # Choose tasks before slots so affinity cannot let a new query
            # overtake an eligible query deferred from the previous round.
            for item in sorted(pending, key=lambda item: (item[0] == "query", task_key(item) not in priority)):
                if halt_for_freeze():
                    break
                action, name, physical, command, budget = item
                reader_key = task_key(item)
                minimum = 30 if name == "standard_hid" else 0
                if name == "bluetooth":
                    minimum = (BLUETOOTH_EMPTY_POLL_SECONDS if self._bluetooth_empty_polls >= BLUETOOTH_EMPTY_POLL_THRESHOLD
                               else BLUETOOTH_POLL_SECONDS)
                elif name == "airpods_ble":
                    minimum = AIRPODS_BLE_POLL_SECONDS
                elif name == "phone_link":
                    minimum = PHONE_LINK_POLL_SECONDS
                if action == "query" and physical and public_id(physical) in self.paused_physical_ids:
                    pending.remove(item)
                    continue
                if action == "query" and not force:
                    if (device_id is None and physical_id is None and physical
                            and public_id(physical) in skip_idle_set):
                        # Respect idle wireless keyboard sleep timer: do not send active HID queries
                        # while the keyboard has had no recent keystrokes. Retain existing card state.
                        pending.remove(item)
                        continue
                    if (device_id is None and physical_id is None and not settle
                            and time.monotonic() < self.idle_until.get(reader_key, 0)):
                        # Idle back-off keeps the last health; it is not a failure.
                        pending.remove(item)
                        continue
                    if time.monotonic() < self.retry_after.get(reader_key, 0):
                        self.health[reader_key] = dict(self.health.get(reader_key, {}), provider=name, state="backoff")
                        pending.remove(item)
                        continue
                    if time.monotonic() - self.last_poll.get(reader_key, -1e20) < minimum:
                        pending.remove(item)
                        continue
                if action == "query" and deadline - time.monotonic() < budget:
                    pending.remove(item)
                    defer(item)
                    continue
                for slot, child in enumerate(self.children):
                    if slot in active or slot == self._bluetooth_slot:
                        continue
                    if reader_key in self._affinity and self._affinity[reader_key] != slot:
                        continue
                    if name == "bluetooth":
                        if slot != self._affinity.get(reader_key, 1):
                            continue
                        if any(other[0] != "query" for other in pending) or any(other[0] != "query" for other in active.values()):
                            continue
                        # Foreground HID work takes priority. A background round
                        # can promote Bluetooth deferred by an earlier budget.
                        if (force or reader_key not in priority) and (active or any(other[1] != "bluetooth" for other in pending)):
                            continue
                    if physical and any(v[2] == physical for v in active.values()):
                        continue
                    if halt_for_freeze():
                        # Re-checked right before child.start / Bluetooth launch or promotion.
                        break
                    pending.remove(item)
                    if action == "query" and deadline - time.monotonic() < budget:
                        defer(item)
                        break
                    dispatch = time.perf_counter()
                    queue_seconds += dispatch - queued_at.pop(reader_key)
                    running_since[slot] = (action, dispatch)
                    self._deferred.discard(reader_key)
                    try:
                        child.start(self._reader_command(command, fullscreen_frozen, manual),
                                    budget if action == "query" else min(budget, max(0.01, deadline - time.monotonic())))
                        self._affinity[reader_key] = slot
                        if name == "bluetooth":
                            self._bluetooth_query_epoch = self._bluetooth_epoch
                            self._bluetooth_slot = slot
                        else:
                            active[slot] = item
                    except IsolationError as error:
                        finish_slot(slot)
                        self._failure(reader_key, name, error.code)
                    break
            bluetooth_slot = self._bluetooth_slot
            collected = self._collect_bluetooth()
            if collected and bluetooth_slot in running_since:
                finish_slot(bluetooth_slot)
            if collected and progress and partial_count < MAX_PARTIALS:
                partial_count += 1
                progress(self._snapshot(request_id, generation, False))
            for slot in list(active):
                item = active[slot]
                action, name, physical, command, budget = item
                reader_key = task_key(item)
                try:
                    result = self.children[slot].result()
                    if result is None:
                        continue
                    finish_slot(slot)
                    active.pop(slot)
                    if action == "topology":
                        inventory = _checked_inventory(result)
                        stalled = result.get("stalledDevices") or []
                        self._record_stalled_topology(stalled, paths, skipped=command.get("stalledSkip") or ())
                        if full_round:
                            full_inventory = inventory
                        groups = dict(list(physical_groups(inventory).items())[:MAX_DEVICES])
                        if self.paused_physical_ids:
                            groups.update({p: rows for p, rows in self._inventory_groups.items()
                                           if public_id(p) in self.paused_physical_ids})
                        if physical_id is not None:
                            groups = {key: infos for key, infos in groups.items() if public_id(key) == physical_id}
                        if full_round:
                            if set(groups) != set(self._inventory_groups):
                                # A plugged or removed receiver resumes idle readers at once.
                                self.idle_misses.clear()
                                self.idle_until.clear()
                            self._inventory_groups = dict(groups)
                        else:
                            if physical_id is not None:
                                self._inventory_groups = {key: infos for key, infos in self._inventory_groups.items()
                                                          if public_id(key) != physical_id}
                            self._inventory_groups.update(groups)
                        # A successful new topology supersedes its own previous
                        # failure. Do not clear independent reader faults.
                        self.health.pop(reader_key, None)
                        self.failures.pop(reader_key, None)
                        self.retry_after.pop(reader_key, None)
                        if physical_id is not None:
                            self._affinity.pop(reader_key, None)
                        elif full_round:
                            # A complete successful discovery also supersedes
                            # earlier failures of our partial topology requests.
                            for state in (self.health, self.failures, self.retry_after, self._affinity):
                                for key in list(state):
                                    if key.startswith("topology:device-"):
                                        state.pop(key, None)
                        live_readers = set(SYSTEM_PROVIDERS)
                        for provider_name in self.providers:
                            if provider_name in SYSTEM_PROVIDERS or (target_name and provider_name != target_name):
                                continue
                            matches = []
                            for group_id, infos in groups.items():
                                if target_physical and group_id != target_physical:
                                    continue
                                infos = self.device_pack.select_inventory(provider_name, infos)
                                if not infos:
                                    continue
                                vids = {d.get("vendor_id") for d in infos}
                                if provider_name != "standard_hid" and not vids.intersection(self._provider_vids(provider_name)):
                                    continue
                                if (provider_name in CANDIDATE_GATED_PROVIDERS
                                        and not recognized_candidate_count(provider_name, infos, self.device_pack)):
                                    continue
                                matches.append((group_id, infos))
                            if not matches and full_round:
                                self.health[provider_name] = {"provider": provider_name, "readerId": public_id(provider_name), "state": "no_devices", "deviceCount": 0, "scope": "provider"}
                            elif matches and physical_id is None:
                                self.health.pop(provider_name, None)
                            for group_id, infos in matches:
                                key = provider_name + "|" + group_id
                                live_readers.add(key)
                                if len(pending) + len(active) + int(self._bluetooth_slot is not None) >= MAX_READER_TASKS:
                                    self._failure(key, provider_name, "capacity_limit")
                                    continue
                                seconds = 10 if provider_name == "lofree" else 12 if provider_name == "logitech" else 5 if provider_name == "standard_hid" else 7
                                query_cmd = {"action": "query", "provider": provider_name, "physicalId": group_id, "inventory": infos}
                                if force and provider_name == "families":
                                    query_cmd["force"] = True
                                enqueue(("query", provider_name, group_id, query_cmd, seconds))
                            if len(matches) > 1 and physical_id is None:
                                self._ambiguous_providers.add(provider_name)
                            elif full_round:
                                self._ambiguous_providers.discard(provider_name)
                        # Reconcile physical readers even if their first query
                        # failed and never produced a by_provider entry. A
                        # targeted round only supersedes its selected reader;
                        # independent manager/provider faults retain ownership.
                        states = (self.by_provider, self.health, self.last_poll,
                                  self._affinity, self.retry_after, self.failures)
                        if physical_id is not None:
                            removed = {key for state in states for key in state
                                       if "|" in key and public_id(key.split("|", 1)[1]) == physical_id
                                       and key not in live_readers}
                        elif target_name:
                            removed = ({target_name + "|" + target_physical} - live_readers
                                       if target_physical else set())
                        else:
                            removed = {key for state in states for key in state
                                       if "|" in key and key not in live_readers}
                        for key in removed:
                            for device_key in self.by_provider.get(key, {}):
                                self.dpi_targets.pop(device_key, None)
                                self._control_targets.pop(device_key, None)
                        for state in states:
                            for key in removed:
                                state.pop(key, None)
                        self._deferred.difference_update(removed)
                    elif action == "smoke":
                        count = result.get("importedProviderCount")
                        if (type(count) is not int or count != len(self.providers)
                                or result.get("providerCount") != count):
                            raise IsolationError("invalid_response")
                        self.imported_provider_count = count
                        self.health["package"] = {"provider": "package", "state": "ok", "scope": "provider", "deviceCount": 0}
                    else:
                        raw = result.get("statuses", [])
                        if not isinstance(raw, list) or len(raw) > MAX_DEVICES:
                            raise IsolationError("invalid_response")
                        statuses = [DeviceStatus(**value) for value in raw]
                        if physical_id is not None:
                            # One receiver cannot establish a unique global
                            # legacy identity or authorise a cache migration.
                            statuses = [replace(status, legacy_key="") for status in statuses]
                        if name == "families":
                            self._merge_family_memory(result.get("familyMemory"), physical)
                        self._accept(reader_key, name, statuses, valid_time(result.get("checkedAtUtc")) or utcnow(), physical,
                                     candidate_count=max(0, min(512, int(result.get("candidateCount", 0)))),
                                     diagnostics=result.get("diagnostics", ()),
                                     failure_code=result.get("failureCode", ""))
                except (IsolationError, TypeError, ValueError, AttributeError, OverflowError) as error:
                    if slot in running_since:
                        finish_slot(slot)
                    active.pop(slot, None)
                    code = error.code if isinstance(error, IsolationError) else "invalid_response"
                    self._failure(reader_key, name, code)
                    if physical_id is not None and action == "topology":
                        self._affinity.pop(reader_key, None)
                if progress and partial_count < MAX_PARTIALS:
                    partial_count += 1
                    progress(self._snapshot(request_id, generation, False))
            if time.monotonic() >= deadline:
                for slot, item in active.items():
                    self.children[slot].close()
                    self._failure(task_key(item), item[1], "timeout")
                if self._bluetooth_slot is not None:
                    self.children[self._bluetooth_slot].close()
                    self._bluetooth_slot = None
                    self._failure("bluetooth", "bluetooth", "timeout")
                for item in pending:
                    if item[0] == "query":
                        defer(item)
                    else:
                        self._failure(task_key(item), item[1], "round_budget")
                break
            if pending or active or wait_bluetooth and self._bluetooth_slot is not None:
                watched = list(active)
                if self._bluetooth_slot is not None and self._bluetooth_slot not in watched:
                    watched.append(self._bluetooth_slot)
                self._wait_for_readers(self._next_reader_deadline(deadline, watched))
        # Slot/queue durations are cumulative across concurrent readers. Detached
        # Bluetooth contributes only the portion of its query observed in this round.
        for slot in list(running_since):
            finish_slot(slot)
        merge_started = time.perf_counter()
        result = self._snapshot(request_id, generation, unadapted_inventory=full_inventory)
        if freeze_deferred:
            result["fullscreenDeferred"] = True
        finished = time.perf_counter()
        result["pollTiming"] = {
            "force": bool(force),
            "topology_ms": round(topology_seconds * 1000),
            "queue_wait_ms": round(queue_seconds * 1000),
            "isolated_ms": round(isolated_seconds * 1000),
            "merge_ms": round((finished - merge_started) * 1000),
            "total_ms": round((finished - started) * 1000),
        }
        return result

    def _fast_bt_pnp_state(self):
        """Query cfgmgr32-only Bluetooth PnP presence (~3 ms, zero WinRT/PowerShell)."""
        from providers.bluetooth import fast_pnp_connection_state
        return fast_pnp_connection_state()

    def _evict_device_ids(self, device_ids):
        if not device_ids:
            return
        for group in self.by_provider.values():
            for key in device_ids:
                group.pop(key, None)
        for table in (self.previous, self.dpi_targets, self._control_targets, self.physical_by_id,
                      self.provider_by_id, self._bt_mac_by_id, self._family_units):
            for key in device_ids:
                table.pop(key, None)

    def _start_bluetooth_repoll(self, request_frozen=None):
        """Re-run a Bluetooth query that a hotplug cancelled, detached like a round's query."""
        from isolation import IsolationError
        if not self._bluetooth_repoll or self._bluetooth_slot is not None or "bluetooth" not in self.providers:
            return False
        if self.io_frozen(request_frozen):
            return False   # fullscreen began during the sync: keep the repoll pending, launch nothing
        if self._consume_bluetooth_watch():
            self._bluetooth_repoll = False
            return True
        slot = self._affinity.get("bluetooth", 1)
        if not 0 <= slot < len(self.children):
            slot = len(self.children) - 1
        try:
            self.children[slot].start(self._reader_command({"action": "query", "provider": "bluetooth"}, request_frozen), 14)
        except (IsolationError, AttributeError, TypeError):
            return False
        self._bluetooth_repoll = False
        self._affinity["bluetooth"] = slot
        self._bluetooth_query_epoch = self._bluetooth_epoch
        self._bluetooth_slot = slot
        return True

    def hotplug_sync(self, request_id=0, generation=0, progress=None, read_dpi=None, check_bluetooth=True,
                     fullscreen_frozen=None):
        """Fast incremental hotplug sync: evict removed physicals & query only newly added ones.

        - Unplugged USB cables/receivers are removed immediately from live and cached state
          (never touching still-plugged receivers, even when their wireless mouse is asleep).
        - Bluetooth devices missing from cfgmgr32 PnP (or non-headsets explicitly disconnected)
          are evicted in ~3 ms without launching WinRT/PowerShell; audio headsets with a transient
          K_CONN=False keep their card and clear last_poll so WinRT verifies promptly.
        - Newly plugged USB physicals are queried incrementally without re-polling unchanged devices.
        """
        from isolation import IsolationError
        from providers.base import DeviceStatus
        from topology import physical_groups
        if read_dpi is not None:
            self.read_dpi = bool(read_dpi)
        if not self.read_dpi:
            self._drop_device_controls()
        if self.io_frozen(fullscreen_frozen):
            return self._fullscreen_deferred(request_id, generation, hotplug=True)
        if check_bluetooth and self._bluetooth_slot is not None:
            # Device change invalidates the old search even if no MAC was known yet.
            self._invalidate_bluetooth()
            # ...and the cancelled search is re-run straight after this sync (#3959).
            self._bluetooth_repoll = True
            self.last_poll.pop("bluetooth", None)
            self.retry_after.pop("bluetooth", None)
        else:
            self._collect_bluetooth()
        if self._direct or self.package_smoke:
            snap = self._snapshot(request_id, generation)
            snap["hotplug"] = {"removed": 0, "added": 0, "bluetoothRemoved": 0}
            return snap
        paths = self._hidlist.interface_paths()
        if paths is None:
            # HID enumeration failed: never treat missing paths as mass unplug.
            snap = self._snapshot(request_id, generation)
            snap["hotplug"] = {"removed": 0, "added": 0, "bluetoothRemoved": 0}
            return snap
        if paths != self._bluetooth_paths:
            self._bluetooth_paths = paths
            self._bluetooth_empty_polls = 0
            self._prune_stalled_topology(paths)
        self.native_mouse = any("vid_373b&pid_1278" in p for p in paths)
        free_slots = [idx for idx in range(len(self.children)) if idx != self._bluetooth_slot]
        if not free_slots:
            snap = self._snapshot(request_id, generation)
            snap["hotplug"] = {"removed": 0, "added": 0, "bluetoothRemoved": 0}
            return snap
        slot = free_slots[0]
        try:
            topo_cmd = {"action": "topology", "paths": sorted(paths) if paths is not None else None}
            self._add_stalled_skip(topo_cmd)
            topology = self._single_reader(slot, topo_cmd, 6, request_frozen=fullscreen_frozen)
            inventory = _checked_inventory(topology)
            stalled = topology.get("stalledDevices") or []
            self._record_stalled_topology(stalled, paths, skipped=topo_cmd.get("stalledSkip") or ())
        except Exception:
            self._failure("topology", "topology", "read_failed")
            snap = self._snapshot(request_id, generation)
            snap["hotplug"] = {"removed": 0, "added": 0, "bluetoothRemoved": 0}
            return snap
        groups = dict(list(physical_groups(inventory).items())[:MAX_DEVICES])
        prev_physicals = set(self._inventory_groups) | {
            phys for dev_id, phys in self.physical_by_id.items()
            if phys and self.provider_by_id.get(dev_id) not in SYSTEM_PROVIDERS
        }
        groups.update({p: rows for p, rows in self._inventory_groups.items()
                       if public_id(p) in self.paused_physical_ids})
        present_physicals = set(groups)
        removed_physicals = prev_physicals - present_physicals
        added_physicals = present_physicals - prev_physicals
        from topology import collection_fingerprint
        hotplug_frozen = False
        changed = {key for key in present_physicals.intersection(self._inventory_groups)
                   if collection_fingerprint(groups[key]) != collection_fingerprint(self._inventory_groups[key])}
        for device_id, physical in self.physical_by_id.items():
            if physical in changed:
                self.dpi_targets.pop(device_id, None)
                self._control_targets.pop(device_id, None)
                self._evidence_update(device_id, dpi=None, controls=None)
        added_physicals.update(changed)
        added_physicals = {p for p in added_physicals if public_id(p) not in self.paused_physical_ids}
        self._inventory_groups = dict(groups)
        if removed_physicals or added_physicals:
            self.idle_misses.clear()
            self.idle_until.clear()
        self.health.pop("topology", None)
        self.failures.pop("topology", None)
        self.retry_after.pop("topology", None)

        # 1. Immediately evict unplugged USB/HID physicals (live + cached history).
        states = (self.by_provider, self.health, self.last_poll, self._affinity,
                  self.retry_after, self.failures, self.idle_misses, self.idle_until)
        removed_usb_ids = set()
        removed_readers = set()
        if removed_physicals:
            for state in states:
                for key in list(state):
                    if "|" in key and key.split("|", 1)[1] in removed_physicals:
                        removed_readers.add(key)
            for key in removed_readers:
                removed_usb_ids.update(self.by_provider.get(key, {}).keys())
            for dev_id, phys in list(self.physical_by_id.items()):
                if phys in removed_physicals and self.provider_by_id.get(dev_id) not in SYSTEM_PROVIDERS:
                    removed_usb_ids.add(dev_id)
            self._evict_device_ids(removed_usb_ids)
            for state in states:
                for key in removed_readers:
                    state.pop(key, None)
            self._deferred.difference_update(removed_readers)
            # Recompute _ambiguous_providers so removing the second receiver of a
            # brand restores unambiguous routing for the remaining unit.
            remaining_counts = Counter(k.split("|", 1)[0] for k in self.by_provider if "|" in k)
            for prov in list(self._ambiguous_providers):
                if remaining_counts.get(prov, 0) <= 1:
                    self._ambiguous_providers.discard(prov)

        # 2. Fast Bluetooth PnP disconnect check (~3 ms cfgmgr32, zero PowerShell).
        bt_removed_ids = set()
        bt_sleeping_ids = set()
        if check_bluetooth:
            tracked_bt = {
                dev_id for dev_id in (set(self.by_provider.get("bluetooth", {})) | set(self.previous))
                if self.provider_by_id.get(dev_id) == "bluetooth" or dev_id in self._bt_mac_by_id
            }
            if tracked_bt:
                bt_state = self._fast_bt_pnp_state()
                if isinstance(bt_state, dict):
                    present_macs = bt_state.get("present_macs", set())
                    status_ok_macs = bt_state.get("status_ok_macs", set())
                    conn = bt_state.get("conn", {})
                    for dev_id in tracked_bt:
                        mac = self._bt_mac_by_id.get(dev_id)
                        if not mac:
                            continue
                        entry = self.by_provider.get("bluetooth", {}).get(dev_id) or self.previous.get(dev_id) or {}
                        if mac in present_macs and conn.get(mac) is False and entry.get("kind") in ("mouse", "keyboard"):
                            # Still paired, link dropped: a BLE mouse/keyboard asleep (#3959).
                            # Keep the card greyed as sleeping instead of deleting it.
                            bt_sleeping_ids.add(dev_id)
                        elif mac not in present_macs or (
                            conn.get(mac) is False
                            and (entry.get("kind") != "headset" or mac not in status_ok_macs)
                        ):
                            bt_removed_ids.add(dev_id)
                        elif conn.get(mac) is False:
                            # Protect audio headsets against transient K_CONN flicker:
                            # clear poll cooldown so WinRT verifies promptly on next poll.
                            self.last_poll.pop("bluetooth", None)
                    for dev_id in bt_sleeping_ids:
                        for table in (self.by_provider.get("bluetooth", {}), self.previous):
                            if dev_id in table:
                                table[dev_id] = dict(historical(table[dev_id]), connectionState="sleeping")
                    if bt_sleeping_ids:
                        self.last_poll.pop("bluetooth", None)
                    if bt_removed_ids:
                        self._invalidate_bluetooth()
                        self._evict_device_ids(bt_removed_ids)
                        # Clear Bluetooth cooldown so a reconnected device is picked up
                        # on the next poll instead of waiting out the 60-300s interval.
                        self.last_poll.pop("bluetooth", None)

        partial_count = 0
        if (removed_usb_ids or bt_removed_ids or bt_sleeping_ids) and progress and partial_count < MAX_PARTIALS:
            partial_count += 1
            progress(self._snapshot(request_id, generation, False))

        # 3. Incrementally query ONLY newly arrived USB/HID physicals.
        if added_physicals:
            deadline = time.monotonic() + MAX_ROUND_SECONDS
            pending, active = [], {}
            added_groups = {g: groups[g] for g in added_physicals}
            for provider_name in self.providers:
                if provider_name in SYSTEM_PROVIDERS:
                    continue
                matches = []
                for group_id, infos in added_groups.items():
                    infos = self.device_pack.select_inventory(provider_name, infos)
                    if not infos:
                        continue
                    vids = {d.get("vendor_id") for d in infos}
                    if provider_name != "standard_hid" and not vids.intersection(self._provider_vids(provider_name)):
                        continue
                    if (provider_name in CANDIDATE_GATED_PROVIDERS
                            and not recognized_candidate_count(provider_name, infos, self.device_pack)):
                        continue
                    matches.append((group_id, infos))
                if matches:
                    self.health.pop(provider_name, None)
                    if len(matches) > 1 or any(k.startswith(provider_name + "|") for k in self.by_provider):
                        self._ambiguous_providers.add(provider_name)
                for group_id, infos in matches:
                    key = provider_name + "|" + group_id
                    if len(pending) + len(active) + int(self._bluetooth_slot is not None) >= MAX_READER_TASKS:
                        self._failure(key, provider_name, "capacity_limit")
                        continue
                    seconds = 10 if provider_name == "lofree" else 12 if provider_name == "logitech" else 5 if provider_name == "standard_hid" else 7
                    query_cmd = {"action": "query", "provider": provider_name, "physicalId": group_id, "inventory": infos}
                    pending.append(("query", provider_name, group_id, query_cmd, seconds))
            while pending or active:
                if self._event_wakeup:
                    self._wakeup.clear()
                if pending and self.io_frozen(fullscreen_frozen):
                    # Fullscreen began mid-sync: queue new physicals for the next round, start nothing.
                    hotplug_frozen = True
                    for item in pending:
                        self._deferred.add(item[1] + "|" + item[2])
                    pending.clear()
                    continue
                dispatchable_slots = [idx for idx in range(len(self.children)) if idx != self._bluetooth_slot]
                if not dispatchable_slots and not active:
                    for item in pending:
                        self._deferred.add(item[1] + "|" + item[2])
                    pending.clear()
                    break
                for item in list(pending):
                    _action, name, physical, command, budget = item
                    reader_key = name + "|" + physical
                    if deadline - time.monotonic() < budget:
                        pending.remove(item)
                        self._deferred.add(reader_key)
                        continue
                    for child_slot in dispatchable_slots:
                        if child_slot in active:
                            continue
                        if physical and any(v[2] == physical for v in active.values()):
                            continue
                        pending.remove(item)
                        self._deferred.discard(reader_key)
                        try:
                            self.children[child_slot].start(self._reader_command(command, fullscreen_frozen), budget)
                            self._affinity[reader_key] = child_slot
                            active[child_slot] = item
                        except IsolationError as error:
                            self._failure(reader_key, name, error.code)
                        break
                for child_slot in list(active):
                    item = active[child_slot]
                    _action, name, physical, _command, _budget = item
                    reader_key = name + "|" + physical
                    try:
                        result = self.children[child_slot].result()
                        if result is None:
                            continue
                        active.pop(child_slot)
                        raw = result.get("statuses", [])
                        if not isinstance(raw, list) or len(raw) > MAX_DEVICES:
                            raise IsolationError("invalid_response")
                        statuses = [DeviceStatus(**value) for value in raw]
                        if name == "families":
                            self._merge_family_memory(result.get("familyMemory"), physical)
                        self._accept(reader_key, name, statuses, valid_time(result.get("checkedAtUtc")) or utcnow(), physical,
                                     candidate_count=max(0, min(512, int(result.get("candidateCount", 0)))),
                                     diagnostics=result.get("diagnostics", ()),
                                     failure_code=result.get("failureCode", ""))
                    except (IsolationError, TypeError, ValueError, AttributeError, OverflowError) as error:
                        active.pop(child_slot, None)
                        code = error.code if isinstance(error, IsolationError) else "invalid_response"
                        self._failure(reader_key, name, code)
                    if progress and partial_count < MAX_PARTIALS:
                        partial_count += 1
                        progress(self._snapshot(request_id, generation, False))
                if time.monotonic() >= deadline:
                    for child_slot, item in active.items():
                        self.children[child_slot].close()
                        self._failure(item[1] + "|" + item[2], item[1], "timeout")
                    for item in pending:
                        self._deferred.add(item[1] + "|" + item[2])
                    break
                if pending or active:
                    self._wait_for_readers(self._next_reader_deadline(deadline, list(active)))
        self._start_bluetooth_repoll(fullscreen_frozen)
        settle = bool(removed_physicals or added_physicals or bt_removed_ids or bt_sleeping_ids)
        if settle:
            # Attach/detach (including a charging cable on a mouse whose receiver
            # stays plugged): the still-present devices' charging flag lags the
            # PMIC, so schedule one settle re-poll of everything that remains.
            self._settle_repoll_at = time.monotonic() + PMIC_SETTLE_SECONDS
            for reader_key in list(self.idle_until):
                self.idle_until.pop(reader_key, None)
        snap = self._snapshot(request_id, generation, unadapted_inventory=inventory)
        snap["hotplug"] = {
            "removed": len(removed_usb_ids),
            "added": len(added_physicals),
            "bluetoothRemoved": len(bt_removed_ids),
        }
        if settle:
            snap["settleRepollMs"] = int(PMIC_SETTLE_SECONDS * 1000)
        if hotplug_frozen:
            snap["fullscreenDeferred"] = True
        return snap


_STDIN_EOF = object()


class StdinCommandPump:
    """Dedicated stdin reader thread so one-way freeze transitions take effect immediately
    while a poll is executing. All other commands preserve strict FIFO order."""

    def __init__(self, stream, limit, on_freeze=None):
        self._stream = stream
        self._limit = limit
        self._on_freeze = on_freeze
        self._queue = queue.Queue()
        self._thread = threading.Thread(target=self._run, name="stdin-command-pump", daemon=True)

    def start(self):
        self._thread.start()
        return self

    def _run(self):
        try:
            for line in stdin_lines(self._stream, self._limit):
                if line is not None and self._on_freeze is not None:
                    try:
                        parsed = json.loads(line.lstrip("\ufeff"))
                    except ValueError:
                        parsed = None
                    if isinstance(parsed, dict):
                        cmd_name = parsed.get("command")
                        if cmd_name == "set_fullscreen_freeze":
                            try:
                                self._on_freeze(parsed.get("frozen"), parsed.get("generation"))
                            except Exception:
                                self._queue.put(line)
                            continue
                        manual_cmd = parsed.get("manualRead") is True or parsed.get("manualRefresh") is True
                        raw_f = parsed.get("fullscreenFrozen")
                        raw_fg = parsed.get("freezeGeneration")
                        if (not manual_cmd and type(raw_f) is bool and type(raw_fg) is int and raw_fg >= 0):
                            try:
                                self._on_freeze(raw_f, raw_fg)
                            except Exception:
                                self._queue.put(line)
                                continue
                self._queue.put(line)
        finally:
            self._queue.put(_STDIN_EOF)

    def __iter__(self):
        while True:
            item = self._queue.get()
            if item is _STDIN_EOF:
                return
            yield item

    def close(self, timeout=1.0):
        if self._thread.is_alive():
            self._thread.join(timeout=timeout)


def main():
    logging.getLogger("halo_battery").addHandler(logging.NullHandler())
    logging.getLogger("halo_battery").propagate = False
    # Pipe commands are UTF-8 regardless of the launching Windows console's
    # legacy code page. utf-8-sig also accepts a host's optional initial BOM.
    if hasattr(sys.stdin, "reconfigure"):
        sys.stdin.reconfigure(encoding="utf-8-sig")
    parser = argparse.ArgumentParser(description="Private battery reader")
    parser.add_argument("--device-pack")
    parser.add_argument("--reader-child", action="store_true")
    parser.add_argument("--package-smoke", action="store_true")
    parser.add_argument("--once", action="store_true")
    parser.add_argument("--bluetooth-watch", choices=("on", "off"), default="on",
                        help="event-driven Bluetooth watcher; falls back to polling when it fails")
    parser.add_argument("--probe-families", choices=("on", "off"), default="on",
                        help="whole-vendor family probing (default on; the user can switch it off)")
    args = parser.parse_args()
    if args.reader_child:
        reader_child()
        return
    engine = BatteryEngine(package_smoke=args.package_smoke, device_pack=load_pack(args.device_pack),
                           probe_families=args.probe_families == "on")
    try:
        if args.once:
            print(json.dumps(engine.poll(wait_bluetooth=True), ensure_ascii=True), flush=True)
            return
        if args.bluetooth_watch == "on" and callable(getattr(engine, "start_bluetooth_watcher", None)):
            engine.start_bluetooth_watcher()
        on_freeze = engine.set_fullscreen_freeze if callable(getattr(engine, "set_fullscreen_freeze", None)) else None
        pump = StdinCommandPump(sys.stdin, STDIN_LINE_LIMIT, on_freeze=on_freeze).start()
        try:
            for line in pump:
                if line is None:
                    # Too large to parse; answer and keep serving instead of exiting.
                    print(json.dumps({"reply": "family_memory", "requestId": 0, "ok": False,
                                      "error": "payload_too_large"}, ensure_ascii=True), flush=True)
                    continue
                try:
                    # Some Windows .NET hosts prefix redirected UTF-8 stdin with
                    # a BOM. It is stream metadata, not part of the JSON command.
                    command = json.loads(line.lstrip("\ufeff"))
                    if command.get("command") == "exit":
                        break
                    action = command.get("command")
                    if action == "set_fullscreen_freeze":
                        # One-way notification: the host never reads a reply, so nothing is printed
                        # (a stray line would be parsed as the next poll's snapshot). Invalid or stale
                        # transitions are ignored by the generation gate.
                        if callable(getattr(engine, "set_fullscreen_freeze", None)):
                            engine.set_fullscreen_freeze(command.get("frozen"), command.get("generation"))
                        continue
                    if action == "family_memory":
                        # Host API for probe read memory (C1). Replies carry "reply" so
                        # the host never mistakes them for a battery snapshot.
                        request_id = command.get("requestId", 0)
                        if type(request_id) is not int or request_id < 0 or not valid_public_target(command.get("deviceId")):
                            continue
                        result = engine.family_memory_command(command.get("op"), command.get("deviceId"),
                                                              command.get("memoryKey"), command.get("familyMemory"))
                        result.update(reply="family_memory", requestId=request_id)
                        echo = command.get("generation")
                        if type(echo) is int and echo >= 0:
                            result["generation"] = echo
                        print(json.dumps(result, ensure_ascii=True), flush=True)
                        continue
                    if action not in ("poll", "set_dpi", "set_control", "ready", "hotplug_sync"):
                        continue
                    request_id, generation = command.get("requestId", 0), command.get("generation", 0)
                    if type(request_id) is not int or type(generation) is not int or min(request_id, generation) < 0:
                        continue
                    target = command.get("deviceId")
                    physical = command.get("physicalId")
                    if (not valid_public_target(target) or not valid_public_target(physical)
                            or target is not None and physical is not None
                            or action == "hotplug_sync" and (target is not None or physical is not None)
                            or "physicalId" in command and (physical is None or "deviceId" in command or action != "poll")):
                        continue
                    emit = lambda result: print(json.dumps(result, ensure_ascii=True), flush=True)
                    # Per-request fullscreen state; an explicit manual read is never frozen.
                    raw_frozen = command.get("fullscreenFrozen")
                    raw_freeze_gen = command.get("freezeGeneration")
                    request_frozen = raw_frozen if isinstance(raw_frozen, bool) else None
                    manual_read = command.get("manualRead") is True or command.get("manualRefresh") is True
                    if (not manual_read and type(raw_frozen) is bool and type(raw_freeze_gen) is int
                            and raw_freeze_gen >= 0 and callable(getattr(engine, "set_fullscreen_freeze", None))):
                        engine.set_fullscreen_freeze(raw_frozen, raw_freeze_gen)
                    engine.paused_physical_ids = _sanitize_skip_idle_ids(command.get("pausedPhysicalIds"))
                    if "allowReadWithVendorApp" in command and hasattr(engine, "vendor_app_overrides"):
                        from vendor_coexist import sanitize_overrides
                        engine.vendor_app_overrides = sanitize_overrides(command.get("allowReadWithVendorApp"))
                    if action == "ready":
                        # Explicit startup probe; does not enumerate/open hardware.
                        result = engine._snapshot(request_id, generation)
                    elif action == "set_dpi":
                        result = engine.set_dpi(target, command.get("dpi"), command.get("targetToken"),
                                                command.get("expectedDpi"), request_id, generation,
                                                mode=command.get("mode", "stage"),
                                                stage_index=command.get("stageIndex"))
                    elif action == "set_control":
                        result = engine.set_control(target, command.get("targetToken"), command.get("op"),
                                                    command.get("value"), request_id, generation, command.get("expectedLiveValue"))
                    elif action == "hotplug_sync":
                        raw_read_dpi = command.get("readDpi")
                        raw_check_bt = command.get("checkBluetooth")
                        hotplug_kwargs = {}
                        if request_frozen is not None or manual_read:
                            hotplug_kwargs["fullscreen_frozen"] = False if manual_read else request_frozen
                        result = engine.hotplug_sync(request_id=request_id, generation=generation, progress=emit,
                                                     read_dpi=raw_read_dpi if isinstance(raw_read_dpi, bool) else None,
                                                     check_bluetooth=raw_check_bt if isinstance(raw_check_bt, bool) else True,
                                                     **hotplug_kwargs)
                    else:
                        raw_read_dpi = command.get("readDpi")
                        result = engine.poll(force=command.get("force") is True, device_id=target,
                                             request_id=request_id, generation=generation, progress=emit,
                                             park_empty_readers=command.get("parkEmptyReaders") is True, physical_id=physical,
                                             wait_bluetooth=command.get("parkEmptyReaders") is True,
                                             read_dpi=raw_read_dpi if isinstance(raw_read_dpi, bool) else None,
                                             skip_idle_physical_ids=command.get("skipIdlePhysicalIds"),
                                             manual=command.get("manualRefresh") is True,
                                             **({"fullscreen_frozen": False if manual_read else request_frozen}
                                                if request_frozen is not None or manual_read else {}))
                    emit(result)
                except Exception:
                    print(json.dumps({"schema": 2, "requestId": 0, "generation": 0, "complete": True,
                                      "ready": True, "devicePack": engine.device_pack.diagnostic(),
                                      "error": "Battery query did not complete", "devices": [],
                                      "errors": ["manager: invalid_request"]}), flush=True)
        finally:
            pump.close()
    finally:
        if callable(getattr(engine, "stop_bluetooth_watcher", None)):
            engine.stop_bluetooth_watcher()
        engine.close()


if __name__ == "__main__":
    main()

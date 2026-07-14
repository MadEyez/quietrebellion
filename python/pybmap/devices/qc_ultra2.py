"""Bose QC Ultra 2 device configuration.

Codename "wolverine", Qualcomm QCC-384 platform.
Firmware tested: 8.2.20+g34cf029.

This module is a pure configuration — no logic, just data. All parsing
and building is handled by shared functions in devices.parsers. If a
future device needs different payload layouts, it overrides the parser
key in its feature dict.

Auth notes:
    - GET (op 1) works on all blocks without auth.
    - SETGET (op 2) works on Settings [1.x] and AudioModes [31.x] without auth.
    - START (op 5) works on AudioModes [31.x] without auth.
    - SET (op 0) requires cloud-mediated ECDH auth on all blocks.
    - Preset modes (0-3) reject SETGET with Runtime error (firmware lock).
"""

from . import parsers

RFCOMM_CHANNEL = 2

# ── Device Identity ──────────────────────────────────────────────────────────

DEVICE_INFO = {
    "name": "Bose QC Ultra Headphones 2",
    "codename": "wolverine",
    "platform": "OTG-QCC-384",
    "product_id": 0x4082,
    "variant": 0x01,
}

# ── Feature Map ──────────────────────────────────────────────────────────────
# Each feature maps to its (fblock, func) address and the parser/builder
# functions to use. Connection.py looks up features by key name.
#
# Keys:
#   addr:    (fblock_id, function_id)
#   parser:  function(payload) -> parsed value
#   builder: function(**kwargs) -> payload bytes (for write operations)

FEATURES = {
    # ── Identity (fblock 0) ───────────────────────────────────────────────────
    # fblock 2: Battery
    "battery": {
        "addr": (2, 2),
        "parser": parsers.parse_battery,
    },
    "charging": {
        "addr": (2, 5),
        "parser": parsers.parse_bool,   # 0=not charging, 1=charging
    },
    "firmware": {
        "addr": (0, 5),
        "parser": parsers.parse_firmware,
    },
    "product_name": {
        "addr": (1, 2),
        "parser": parsers.parse_product_name,
    },
    "serial_number": {
        "addr": (0, 7),
        "parser": parsers.parse_firmware,   # raw ASCII string
    },
    "model_name": {
        "addr": (0, 15),
        "parser": parsers.parse_firmware,   # "Bose QC Ultra 2 HP"
    },
    "bt_address": {
        "addr": (0, 6),
        "parser": parsers.parse_mac,        # own BT MAC as "XX:XX:XX:XX:XX:XX"
    },
    # ── Settings (fblock 1) ───────────────────────────────────────────────────
    "voice_prompts": {
        "addr": (1, 3),
        "parser": parsers.parse_voice_prompts,
        "builder": parsers.build_voice_prompts,
    },
    "cnc": {
        "addr": (1, 5),
        "parser": parsers.parse_cnc,
    },
    "eq": {
        "addr": (1, 7),
        "parser": parsers.parse_eq,
        "builder": parsers.build_eq_band,
    },
    "buttons": {
        "addr": (1, 9),
        "parser": parsers.parse_buttons,
        "builder": parsers.build_buttons,
    },
    "multipoint": {
        "addr": (1, 10),
        "parser": parsers.parse_multipoint,
        "builder": parsers.build_toggle,
    },
    "sidetone": {
        "addr": (1, 11),
        "parser": parsers.parse_sidetone,
        "builder": parsers.build_sidetone,
    },
    "auto_pause": {
        "addr": (1, 24),
        "parser": parsers.parse_bool,
        "builder": parsers.build_toggle,
    },
    "auto_answer": {
        "addr": (1, 27),
        "parser": parsers.parse_bool,
        "builder": parsers.build_toggle,
    },
    # ── Device Management (fblock 4) ─────────────────────────────────────────
    "pairing": {
        "addr": (4, 8),
    },
    "routing": {
        "addr": (4, 12),
        "builder": parsers.build_routing,
    },
    "connected_host": {
        "addr": (4, 9),
        "parser": parsers.parse_mac,        # MAC of currently connected BT host
    },
    # ── Audio Management (fblock 5) ───────────────────────────────────────────
    "source": {
        "addr": (5, 1),
        "parser": parsers.parse_source,
    },
    "volume": {
        "addr": (5, 5),
        "parser": parsers.parse_volume,     # (current_step, max_steps)
        "builder": parsers.build_volume,
        # ponytail: GET/SETGET both return InvalidData when no A2DP source is active.
        # No auth needed (auth error=0x05, we get InvalidData=0x06).
        # Use only while audio is streaming. Confirmed 2026-07-14.
    },
    # [5.7]  6 bytes: [00 00 02 08 00 gain_byte]
    #   gain_byte changes ~2 units per volume step (signed, decreases as vol steps increase).
    #   Tracks the current DSP attenuation. Read-only.
    # [5.13] 10 bytes: [00 gain_byte 00 00 02 08 00 00 02 08]
    #   gain_byte (byte 1) mirrors [5.7] gain but inverted direction.
    #   SETGET works without auth (echo-back returns STATUS), minimal payload rejected.
    #   Format not fully understood — do not write unless you know what you're doing.
    # [5.17] 98 bytes: Audio DSP filter coefficient matrix (Q31 int32 little-endian).
    #   SETGET requires auth (ERROR 05). Read-only without cloud ECDH.
    # ── Power (fblock 7) ──────────────────────────────────────────────────────
    "power": {
        "addr": (7, 4),
    },
    # [7.1] 2 bytes big-endian: value 0x0873 = 2163 — CONSTANT across all SoC levels.
    # Confirmed readings: 90% → 2163, 80% → 2163, and lower SoC → still 2163.
    # All three dynamic hypotheses (mWh, mAh/3, half-voltage) are ruled out:
    #   the value never changes, so it is NOT tracking real-time battery state.
    # Most likely a fixed hardware descriptor: rated capacity or nominal voltage
    # in a device-specific encoding. Do not use for SoC estimation.
    # Real-time SoC: use [2.2] (parse_battery → 0–100 %).
    # ── AudioModes (fblock 31) ────────────────────────────────────────────────
    "get_all_modes": {
        "addr": (31, 1),
    },
    "current_mode": {
        "addr": (31, 3),
    },
    # (31,4) default_mode removed in firmware 8.x, returns ERROR on GET
    "mode_config": {
        "addr": (31, 6),
        "parser": parsers.parse_mode_config_48,
        "builder": parsers.build_mode_config_40,
    },
    "favorites": {
        "addr": (31, 8),
        "parser": parsers.parse_favorites,
        "builder": parsers.build_favorites,
    },
    "audio_settings": {
        "addr": (31, 10),
        "parser": parsers.parse_audio_settings,
        "builder": parsers.build_audio_settings,
    },
    # Discovered via scan — read-only, no parser yet
    "audio_modes_version": {
        "addr": (31, 0),
    },
    "audio_modes_caps": {
        "addr": (31, 2),
    },
    "audio_modes_features": {
        "addr": (31, 11),
    },
}

# ── Other fblocks (not yet in FEATURES, documented here) ─────────────────────
#
# fblock 3 (unknown, likely calibration/diagnostics):
#   [3.0] "1.2.0"  [3.1] 01  [3.4] 00*5+"0.0.0"  [3.6] 0001  [3.7/15/16] flags
#   All give ERROR 04 (FuncNotSupp) above func 16. Purpose unclear.
#
# fblock 8 (partial, Debug/Factory):
#   [8.7] = RFCOMM connection counter (increments per connect: 3→4→...)
#   [8.8] = 9-byte status, changes with connection
#   Most funcs give ERROR 18 (unknown, probably InsecureTransport or Factory)
#
# [0.12] = 16-byte session token: stable within a connection, changes per connect.
#   Likely a device-side nonce for ECDH auth or a state fingerprint.

# ── Mode Configuration ───────────────────────────────────────────────────────

PRESET_MODES = {
    "quiet":     {"idx": 0, "description": "Quiet — full ANC"},
    "aware":     {"idx": 1, "description": "Aware — transparency"},
    "immersion": {"idx": 2, "description": "Immersion — spatial audio, head tracking"},
    "cinema":    {"idx": 3, "description": "Cinema — spatial audio, fixed stage"},
}

MODE_BY_IDX = {m["idx"]: name for name, m in PRESET_MODES.items()}

EDITABLE_SLOTS = list(range(4, 11))

# ── ModeConfig STATUS Field Offsets ──────────────────────────────────────────
# These are used by connection.py to read specific fields from raw STATUS
# payloads when modifying a profile in-place (without a full re-parse).

STATUS_OFFSETS = {
    "prompt_b1": 1,
    "prompt_b2": 2,
    "editable": 3,
    "configured": 4,
    "cnc_level": 42,
    "auto_cnc": 43,
    "spatial": 44,
    "wind_block": 45,
    "anc_toggle": 47,
}

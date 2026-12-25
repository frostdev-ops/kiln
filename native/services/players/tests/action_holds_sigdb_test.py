#!/usr/bin/env python3
"""Validate the action-hold site contracts using the read-only verified game executables."""
import hashlib
import json
from pathlib import Path
import struct
import sys

ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image

BS = {
    "server": {
        "d6037fd60049a7f4a596f8d5015441e27ffa8d607893ed57231d8cb1c08a3605": (
            (0xd983d, 0xcf253, 0xc93a5, 0xcdbe7, 0xcdf6b), (0x2156a0, 0x215690),
            ((0xc5f60, 0xc68dd), (0xc7e31, 0xc8842), (0xc6a80, 0xc7cc2), (0xc8970, 0xc906b)),
            ((0xc67ba,), (0xc87a5,), (0xc73c2, 0xc7942, 0xc7b5a), (0xc8f47,)),
            0x22c1a0,
            (0xd9b80, 0xccca0, 0xccdab, 0xccd9b, 0xcc320, 0xcc721, 0xb9990, 0xcc2c9, 0x48590, 0x377c0),
        ),
        "41bef0566eefafc2c40e44d40d3c95249c718958f11a4677980a063e9fa35ea3": (
            (0xd982d, 0xcf243, 0xc9395, 0xcdbd7, 0xcdf5b), (0x215690, 0x215680),
            ((0xc5f50, 0xc68cd), (0xc7e21, 0xc8832), (0xc6a70, 0xc7cb2), (0xc8960, 0xc905b)),
            ((0xc67aa,), (0xc8795,), (0xc73b2, 0xc7932, 0xc7b4a), (0xc8f37,)),
            0x22c190,
            (0xd9b70, 0xccc90, 0xccd9b, 0xccd8b, 0xcc310, 0xcc711, 0xb9980, 0xcc2b9, 0x48590, 0x377c0),
        ),
        "8fbc801bcbe6645cf0a37f8f98a7d9352e475506bb7118640f55e9037814a427": (
            (0xd987d, 0xcf293, 0xc93e5, 0xcdc27, 0xcdfab), (0x2156e0, 0x2156d0),
            ((0xc5fa0, 0xc691d), (0xc7e71, 0xc8882), (0xc6ac0, 0xc7d02), (0xc89b0, 0xc90ab)),
            ((0xc67fa,), (0xc87e5,), (0xc7402, 0xc7982, 0xc7b9a), (0xc8f87,)),
            0x22c1e0,
            (0xd9bc0, 0xccce0, 0xccdeb, 0xccddb, 0xcc360, 0xcc761, 0xb99d0, 0xcc309, 0x485e0, 0x37810),
        ),
    },
    "client": {
        "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": (
            (0x2eecbd, 0x2e46d3, 0x2de825, 0x2e3067, 0x2e33eb), (0x47f8a0, 0x47f890),
            ((0x2db3e0, 0x2dbd5d), (0x2dd2b1, 0x2ddcc2), (0x2dbf00, 0x2dd142), (0x2dddf0, 0x2de4eb)),
            ((0x2dbc3a,), (0x2ddc25,), (0x2dc842, 0x2dcdc2, 0x2dcfda), (0x2de3c7,)),
            0x496ce0,
            (0x2ef000, 0x2e2120, 0x2e222b, 0x2e221b, 0x2e17a0, 0x2e1ba1, 0x2cf860, 0x2e1749, 0x22cba0, 0x21be60),
        ),
        "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": (
            (0x2eeedd, 0x2e48f3, 0x2dea45, 0x2e3287, 0x2e360b), (0x480080, 0x480070),
            ((0x2db600, 0x2dbf7d), (0x2dd4d1, 0x2ddee2), (0x2dc120, 0x2dd362), (0x2de010, 0x2de70b)),
            ((0x2dbe5a,), (0x2dde45,), (0x2dca62, 0x2dcfe2, 0x2dd1fa), (0x2de5e7,)),
            0x4974c0,
            (0x2ef220, 0x2e2340, 0x2e244b, 0x2e243b, 0x2e19c0, 0x2e1dc1, 0x2cfa80, 0x2e1969, 0x22cd20, 0x21bfe0),
        ),
        "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": (
            (0x2eeedd, 0x2e48f3, 0x2dea45, 0x2e3287, 0x2e360b), (0x480080, 0x480070),
            ((0x2db600, 0x2dbf7d), (0x2dd4d1, 0x2ddee2), (0x2dc120, 0x2dd362), (0x2de010, 0x2de70b)),
            ((0x2dbe5a,), (0x2dde45,), (0x2dca62, 0x2dcfe2, 0x2dd1fa), (0x2de5e7,)),
            0x4974c0,
            (0x2ef220, 0x2e2340, 0x2e244b, 0x2e243b, 0x2e19c0, 0x2e1dc1, 0x2cfa80, 0x2e1969, 0x22cd20, 0x21bfe0),
        ),
    },
}

BUILD_EFFECTS = (
    ("PlaceBlueprint",), ("PlaceProp",), ("DismantleBlock", "DismantleBlock2", "PickUpProp"), ("Undo",),
)
BUILD_ITERATE = (
    "41 b8 28 01 00 00 48 8d 55 90 49 8b cf",
    "41 b8 88 01 00 00 48 8d 55 90 49 8b cf",
    "41 b8 88 01 00 00 48 8d 95 c0 01 00 00 49 8b cd",
    "41 b8 58 01 00 00 48 8d 95 90 00 00 00 48 8b ce",
)


def match(img, find, rva, constants, captures):
    tokens = find["pattern"].split()
    pattern = []
    offsets = []
    for token in tokens:
        if token.startswith("{"):
            name, encoding = token[1:-1].split(":")
            offsets.append((name, encoding, len(pattern)))
            pattern.extend(["??"] * (4 if encoding in ("rel32", "d32") else 1))
        else:
            pattern.append(token)
    hits = img.find(" ".join(pattern))
    assert len(hits) == 1, (rva, len(hits), pattern)
    start = hits[0]
    if rva is not None:
        assert start == rva - find.get("offset", 0), (hex(start), hex(rva - find.get("offset", 0)))
    for name, encoding, offset in offsets:
        at = start + offset
        if encoding == "rel32":
            target = at + 4 + struct.unpack_from("<i", img.img, at)[0]
            if name in captures:
                assert target == captures[name], (name, hex(target), hex(captures[name]))
            else:
                captures[name] = target
        elif encoding == "d32":
            assert struct.unpack_from("<i", img.img, at)[0] == constants[name], (name, struct.unpack_from("<i", img.img, at)[0], constants[name])
        else:
            assert encoding == "d8" and struct.unpack_from("<b", img.img, at)[0] == constants[name]
    return start + find.get("offset", 0)


def test(side, exe):
    digest = hashlib.sha256(exe.read_bytes()).hexdigest()
    assert digest in BS[side], (side, digest)
    expected, (frame_writer, action_query), building, build_effect_calls, undo_rva, ext = BS[side][digest]
    img = Image(exe)
    frame, move, hint, glider, dodge = expected
    (ranged, consumable, consumable_skip, weapon, special, special_skip, block_query, action_cut,
     actor_input_write, cancel_action) = ext
    spec = json.loads((ROOT / "sigdb/symbols/server.d/player-holds.json").read_text())
    symbols = spec["symbols"]
    measured = spec["features"]["players.action_hold_input"]["qualification"]["builds"]
    const = next(record["constants"] for record in measured if record["exe_sha256"] == digest)
    for name, rva in zip(("Frame", "Movement", "GliderHint", "GliderDeployQuery", "DodgeQuery"), expected):
        for find in symbols["playerHolds/" + name]["find"]:
            match(img, find, rva, const, {})
    for kind, (entry, advance) in zip(("Blueprint", "Prop", "Dismantle", "Undo"), building):
        before = "playerHolds/Build" + kind
        after = before + "Next"
        anchor, address = (before, entry) if before in symbols else (after, advance)
        match(img, symbols[anchor]["find"][0], address, const, {before: entry, after: advance})
    assert const["playerHolds/context.job"] == spec["constants"]["playerHolds/context.job"]["value"] == 0
    assert const["playerHolds/job.slice_storage"] == spec["constants"]["playerHolds/job.slice_storage"]["value"] == 0

    # 1.0 extended gates (Attack, Cast, Block, UseItem, Cut)
    match(img, symbols["playerHolds/RangedUpdate"]["find"][0], ranged, const, {})
    match(img, symbols["playerHolds/ConsumableStart"]["find"][0], consumable, const, {"playerHolds/ConsumableSkip": consumable_skip})
    match(img, symbols["playerHolds/WeaponStart"]["find"][0], weapon, const, {})
    assert weapon + 16 == consumable_skip, (hex(weapon + 16), hex(consumable_skip))
    match(img, symbols["playerHolds/SpecialAbility"]["find"][0], special, const, {"playerHolds/SpecialAbilitySkip": special_skip})
    match(img, symbols["playerHolds/BlockQuery"]["find"][0], block_query, const, {})
    match(img, symbols["playerHolds/ActionCut"]["find"][0], action_cut, const, {})
    match(img, symbols["@playerHolds/ActionCut.ctx"]["find"][0], None, const, {})
    actor_caps = {}
    match(img, symbols["@playerHolds/ActionCut.actor"]["find"][0], None, const, actor_caps)
    match(img, symbols["@playerHolds/ActionCut.cancel"]["find"][0], None, const, {
        "playerHolds/ActorInputWrite": actor_input_write,
        "playerHolds/CancelAction": cancel_action,
    })
    match(img, symbols["@playerHolds/ActionCut.items"]["find"][0], None, const, {})

    # Verify non-RIP-relative hook instructions and exact helper semantics
    assert img.img[ranged:ranged + 5] == bytes.fromhex("44 88 74 24 20")          # mov [rsp+0x20], r14b
    assert img.img[consumable:consumable + 7] == bytes.fromhex("4d 8b c6 48 8d 55 f0")
    assert img.img[weapon:weapon + 7] == bytes.fromhex("4d 8b c6 48 8d 55 f0")
    assert img.img[special:special + 7] == bytes.fromhex("48 8b 8d e8 02 00 00")
    assert img.img[action_cut:action_cut + 7] == bytes.fromhex("4c 8b c6 48 8d 55 f0")
    assert img.img[block_query] == 0xe8 and block_query + 5 + struct.unpack_from("<i", img.img, block_query + 1)[0] == action_query
    # CancelAction writes ExternalAbortAndOverride (0x0018) to ActorInput+0x20
    assert bytes.fromhex("66 c7 43 20 18 00") in img.img[cancel_action:cancel_action + 0x40]
    # ActorSlotGet returns [rbx] after lazy-loading if [rbx+0x28] != 0
    actor_get = actor_caps["playerHolds/ActorSlotGet"]
    assert img.img[actor_get + 9:actor_get + 19] == bytes.fromhex("48 8b 49 28 48 85 c9 74 22 0f")

    build = json.loads((ROOT / f"sigdb/builds/{side}/{digest}.json").read_text())
    for (entry, advance), call_sites, effects in zip(building, build_effect_calls, BUILD_EFFECTS):
        for call, effect in zip(call_sites, effects):
            assert entry < call < advance and img.img[call] == 0xe8
            dst = call + 5 + struct.unpack_from("<i", img.img, call + 1)[0]
            target = undo_rva if effect == "Undo" else int(build["symbols"]["gameplay/" + effect], 16)
            assert dst == target, (side, effect, hex(call), hex(dst), hex(target))
    iterator = int(build["symbols"]["world/IterNext"], 16)
    for (entry, advance), setup in zip(building, BUILD_ITERATE):
        # Stock row advances initialize R8 (slice size), RDX (slice), and RCX (context) before the call.
        prefix = bytes.fromhex(setup)
        call = advance + len(prefix)
        assert img.img[advance:call + 1] == prefix + b"\xe8"
        assert call + 5 + struct.unpack_from("<i", img.img, call + 1)[0] == iterator
        # Dismantle and undo initialize their callback RCX again after the iterator and before the next row.
        back = call + 5
        if setup in BUILD_ITERATE[2:]:
            assert img.img[back:back + 3] == bytes.fromhex("48 8d 0d")
            back += 7
        assert img.img[back:back + 4] == bytes.fromhex("84 c0 0f 85")
        assert back + 8 + struct.unpack_from("<i", img.img, back + 4)[0] == entry
    # The iterator reads [ctx+0] into r8. In its write iterator setup it follows [ctx+0] then [job+0].
    assert img.img[iterator + 6:iterator + 9] == bytes.fromhex("4c 8b 01")
    assert bytes.fromhex("49 8b 09 48 8b 11 48 81 c2") in img.img[iterator:iterator + 0x240]
    assert img.img[frame - 5] == 0xe8 and frame + struct.unpack_from("<i", img.img, frame - 4)[0] == frame_writer
    # r15=the ServerConsumedPlayerInput argument; r12 derives each raw bit. The consumer iterates exactly
    # to Count=57. It writes logicalStates before returning to the matched call above.
    writer = img.img[frame_writer:frame_writer + 0x280]
    assert bytes.fromhex("4c 8b f9") in writer
    assert bytes.fromhex("4c 23 a0 b0 03 00 00") in writer
    assert bytes.fromhex("48 83 fd 39") in writer
    assert img.img[move:move + 4] == bytes.fromhex("41 0f 14 c7")
    assert img.img[hint:hint + 5] == bytes.fromhex("48 8b 54 24 78")
    # The activation branch queries the already-derived logical states before marking the actor or starting its
    # sequence. The helper thunk jumps to a predicate that checks the logical and consumed masks, not the raw input.
    assert img.img[glider] == 0xe8 and glider + 5 + struct.unpack_from("<i", img.img, glider + 1)[0] == action_query
    # The common Evade branch uses the same derived-input predicate as Glider and jumps past all variants.
    assert img.img[dodge] == 0xe8 and dodge + 5 + struct.unpack_from("<i", img.img, dodge + 1)[0] == action_query
    assert img.img[dodge + 5:dodge + 13] == bytes.fromhex("84 c0 0f 84 db 09 00 00")
    assert img.img[action_query] == 0xe9
    query = action_query + 5 + struct.unpack_from("<i", img.img, action_query + 1)[0]
    predicate = bytes.fromhex(
        "4c 8b c1 b8 01 00 00 00 0f b6 ca 48 d3 e0 49 85 40 08 74 08 49 85 00 75 03"
    )
    assert img.img[query:query + len(predicate)] == predicate

    types = {t["name"]: t for t in json.loads((ROOT / f"sigdb/types/{side}/{digest}.json").read_text())["types"]}
    def field(t, name):
        return next(f["offset"] for f in types[t]["fields"] if f["name"] == name)
    assert field("PlayerInput", "fromClient") + field("ClientPlayerInputData", "digitalInput") == 0x3b8
    assert field("BaseServerConsumedPlayerInput", "inputConsumer") + field("ServerInputConsumer", "logicalStates") == 8
    assert field("ServerCursor", "currentBuildingItemInstance") + field("ItemInstanceInfo", "itemId") == 0x30
    assert field("ServerCursor", "selectedObjectDismantleMethod") == 0x68
    assert next(e["value"] for e in types["DismantleMethod"]["values"] if e["name"] == "None") == 0
    assert const["playerHolds/frame.cursor_slot"] == 0x17
    enum = {e["name"]: e["value"] for e in types["PlayerInputType"]["values"]}
    assert {n: enum[n] for n in ("Jump", "DiveAscend", "DiveDescend", "Glider", "Sprint", "Walk", "Sneak", "Evade", "Block", "Count")} == {
        "Jump": 32, "DiveAscend": 35, "DiveDescend": 36, "Glider": 37, "Sprint": 54, "Walk": 55, "Sneak": 56,
        "Evade": 31, "Block": 30, "Count": 57,
    }
    assert {n: enum[n] for n in (
        "MainhandAction", "MainhandAction_Tap", "MainhandAction_Hold", "MainhandAction_Release", "SecondaryBuildingAction",
        "ContextualAction", "ContextualAction_Tap", "ContextualAction_Hold", "BuildingUndo",
    )} == {
        "MainhandAction": 0, "MainhandAction_Tap": 1, "MainhandAction_Hold": 2, "MainhandAction_Release": 3,
        "SecondaryBuildingAction": 4, "ContextualAction": 5, "ContextualAction_Tap": 6, "ContextualAction_Hold": 7,
        "BuildingUndo": 41,
    }
    # 1.0 extended reflected types
    assert field("BaseActor", "currentAction") == 0
    assert field("ActionSequence", "playbackContext") + field("ActionSequencePlaybackContext", "state") == 0x1b1
    assert field("ActionSequence", "triggerContext") + field("ActionSequenceTriggerContext", "triggerType") == 0x18
    assert field("ActionSequence", "triggerContext") + field("ActionSequenceTriggerContext", "usedItem") + field("ItemInstanceInfo", "itemId") == 0x38
    assert field("WeaponParameters", "weaponType") == 0
    wt = {e["name"]: e["value"] for e in types["WeaponType"]["values"]}
    assert wt == {"Bow": 0, "Staff": 1, "Wand": 2}
    st = {e["name"]: e["value"] for e in types["State"]["values"]}
    assert st == {"Holster": 0, "Aim": 1, "AimAndCharge": 2, "Fire": 3, "FireEaseOut": 4}
    tr = {e["name"]: e["value"] for e in types["ActionSequenceTrigger"]["values"]}
    assert {n: tr[n] for n in ("Primary", "Primary_Tap", "Primary_Hold", "Heavy", "Secondary", "Tool", "Evade", "Block", "Parry", "Glider", "SpecialAbility", "HitReaction", "Death", "Respawn")} == {
        "Primary": 1, "Primary_Tap": 2, "Primary_Hold": 3, "Heavy": 4, "Secondary": 5, "Tool": 6,
        "Evade": 7, "Block": 8, "Parry": 9, "Glider": 11, "SpecialAbility": 15,
        "HitReaction": 20, "Death": 25, "Respawn": 21,
    }
    eq = {e["name"]: e["value"] for e in types["EquipmentSlotType"]["values"]}
    assert {n: eq[n] for n in ("Invalid", "MeleeWeapon", "Tool", "BuildTool", "MidRangeWeapon", "RangeWeapon", "Spell", "Consumable")} == {
        "Invalid": 0, "MeleeWeapon": 1, "Tool": 2, "BuildTool": 3, "MidRangeWeapon": 4, "RangeWeapon": 5, "Spell": 7, "Consumable": 36,
    }
    print(f"{side}: exact digest, input/action/combat/cut gates, reflected layouts, and four construction loops matched")


if __name__ == "__main__":
    if len(sys.argv) != 3:
        sys.exit("usage: action_holds_sigdb_test.py <server exe> <client exe>")
    for side, path in zip(BS, sys.argv[1:]):
        test(side, Path(path))

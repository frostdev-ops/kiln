#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Read-only sigdb check for fishing.catch_count (server & client exes).

Verifies that sigdb/symbols/server.d/fishing.json (inherited by client) resolves
fishing/WaitForLootFish, fishing/WaitForLootFishAddItemCall, fishing/WaitForLootFishCleanup,
and every layout constant uniquely on each supplied server and client executable, and that
damaging any required symbol turns fishing.catch_count off cleanly (fail-closed). The fields that tell a fish from a boot
(fishing_fields.h, read by name from the game's reflection) must be there too, with the sizes the code asks for.

--measured DIR takes every game build in DIR (server-*/enshrouded_server.exe and client-*/enshrouded.exe).

Static input files only; never launches or modifies an executable.
"""
import argparse
from concurrent.futures import ProcessPoolExecutor
import copy
from pathlib import Path
import sys

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
sys.path.insert(0, str(ROOT / "tools/kfc"))
from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402
import sides  # noqa: E402
from kfc.refl import TypeDb, extract  # noqa: E402

FEATURE = "fishing.catch_count"
REQUIRED_SYMBOLS = (
    "fishing/WaitForLootFish",
    "fishing/WaitForLootFishAddItemCall",
    "fishing/WaitForLootFishCommit",
    "fishing/WaitForLootFishCleanup",
)
REQUIRED_CONSTANTS = (
    "fishing/iter.server",
    "fishing/iter.network",
    "fishing/iter.items",
    "fishing/network.item",
    "fishing/ctx.transition",
    "fishing/additem.count_sp",
    "fishing/additem.item_sp",
    "fishing/additem.err_sp",
    "fishing/additem.rem_sp",
)

# fishing_fields.h: (struct, its own field, bytes)
SETUP = "keen::fishing::FishableItemSetup"
FIELDS = (
    ("keen::ItemInfo", "fishableItemSetup", None),
    ("keen::ItemInfo", "debugName", 8),
    (SETUP, "isSet", 1),
    (SETUP, "minigameEntity", 16),
    ("keen::ecs::ServerFishing", "selectedSpawnTable", 16),
)


def check_fields(side: str, path: Path) -> str:
    db = TypeDb(extract(str(path)))
    found = []
    for struct, name, size in FIELDS:
        t = db.resolve(db.get(struct))
        f = next((f for f in t["fields"] if f["name"] == name), None) if t else None
        assert f, (side, path.parent.name, struct, name, "missing")
        ft = db.resolve(db.get(f["type"]))
        want = size if size is not None else db.get(SETUP)["size"]
        assert ft and ft["size"] == want, (side, path.parent.name, struct, name, ft and ft["size"], want)
        found.append(f"{name}={f['offset']:#x}")
    return " ".join(found)


def resolve_feature(image: Image, doc: dict):
    symbols, constants, _ = Resolver(image, doc).run()
    assert FEATURE in doc["features"], f"missing feature {FEATURE}"
    feat = doc["features"][FEATURE]
    missing = [n for n in feat["symbols"] if not symbols.get(n, {}).get("ok")]
    missing += [n for n in feat["constants"] if not constants.get(n, {}).get("ok")]
    return symbols, constants, missing


def check_exe(side: str, path: Path) -> str:
    doc = sides.merged(ROOT / f"sigdb/symbols/{side}.json")
    sub = {"format": 1, "side": side, "symbols": {}, "constants": {}, "features": {FEATURE: doc["features"][FEATURE]}}
    for k in (
        "fishing/WaitForLootFish",
        "@fishing/WaitForLootFish.reads",
        "fishing/WaitForLootFishAddItemCall",
        "fishing/WaitForLootFishCommit",
        "fishing/WaitForLootFishCleanup",
    ):
        assert k in doc["symbols"], f"{side}: missing symbol def {k}"
        sub["symbols"][k] = doc["symbols"][k]
    for k in REQUIRED_CONSTANTS:
        assert k in doc["constants"], f"{side}: missing constant def {k}"
        sub["constants"][k] = doc["constants"][k]

    image = Image(path)
    symbols, constants, missing = resolve_feature(image, sub)
    assert not missing, (
        side,
        path.parent.name,
        missing,
        {n: constants.get(n, symbols.get(n)) for n in missing},
    )

    c = {k: constants[k]["value"] for k in REQUIRED_CONSTANTS}
    s = {k: symbols[k]["rva"] for k in REQUIRED_SYMBOLS}

    # Layout and instruction-anchor invariants checked by fishing_layout_ok().
    add_rva = s["fishing/WaitForLootFishAddItemCall"]
    commit_rva = s["fishing/WaitForLootFishCommit"]
    clean_rva = s["fishing/WaitForLootFishCleanup"]
    fn_rva = s["fishing/WaitForLootFish"]
    assert fn_rva < add_rva < commit_rva < clean_rva < fn_rva + 600, (side, s)
    assert commit_rva - add_rva >= 14, (side, "Commit must lie past any 14-byte mid-hook trampoline")
    assert clean_rva - add_rva >= 14, (side, "Cleanup must lie past any 14-byte mid-hook trampoline")
    assert image.img[add_rva:add_rva + 1] == b"\xe8", (side, "AddItemCall must land on CALL rel32 (0xE8)")
    assert image.img[commit_rva:commit_rva + 4] == b"\x48\x8d\x4d\x60", (side, "Commit must land on lea rcx, [rbp+0x60]")
    assert image.img[clean_rva:clean_rva + 4] == b"\x48\x8d\x4d\x60", (side, "Cleanup must land on lea rcx, [rbp+0x60]")
    assert c["fishing/additem.count_sp"] == c["fishing/additem.item_sp"] + 8, (side, c)
    assert c["fishing/additem.rem_sp"] == c["fishing/additem.err_sp"] + 8, (side, c)
    assert c["fishing/iter.network"] > 0 and c["fishing/iter.server"] > 0 and c["fishing/iter.items"] > 0, (side, c)

    # Fail-closed checks: damaging any anchor turns fishing.catch_count off.
    for victim in (
        "fishing/WaitForLootFish",
        "@fishing/WaitForLootFish.reads",
        "fishing/WaitForLootFishAddItemCall",
        "fishing/WaitForLootFishCommit",
        "fishing/WaitForLootFishCleanup",
    ):
        cut = copy.deepcopy(sub)
        cut["symbols"][victim] = {"find": [{"pattern": "CC CC CC CC CC CC CC CC CC CC CC CC CC CC CC CC"}]}
        _, _, cmissing = resolve_feature(image, cut)
        assert cmissing, (side, path.parent.name, victim, "feature stayed on when victim failed")

    return (
        f"ok  {side:6s} {path.parent.name}: fn={fn_rva:#x} add_call={add_rva:#x} commit={commit_rva:#x} cleanup={clean_rva:#x} "
        f"count_sp={c['fishing/additem.count_sp']:#x} err_sp={c['fishing/additem.err_sp']:#x} "
        f"rem_sp={c['fishing/additem.rem_sp']:#x} iter_net={c['fishing/iter.network']:#x} "
        f"iter_srv={c['fishing/iter.server']:#x} {check_fields(side, path)}"
    )


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__)
    ap.add_argument("--server", type=Path, action="append", default=[])
    ap.add_argument("--client", type=Path, action="append", default=[])
    ap.add_argument("--measured", type=Path, metavar="DIR")
    args = ap.parse_args()
    if args.measured:
        args.server += sorted(args.measured.glob("server-*/enshrouded_server.exe"))
        args.client += sorted(args.measured.glob("client-*/enshrouded.exe"))
        if not args.server or not args.client:
            ap.error(f"--measured: no server and client builds in {args.measured}")
    if not args.server and not args.client:
        print("SKIP fishing.catch_count sigdb check: supply --server and/or --client static exe copies")
        return 0
    exes = [("server", p) for p in args.server] + [("client", p) for p in args.client]
    with ProcessPoolExecutor(max_workers=4) as pool:
        for line in pool.map(check_exe, *zip(*exes)):
            print(line, flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

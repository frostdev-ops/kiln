#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Static sigdb verification for kiln.ui.native (sigdb/symbols/client.d/ui-native-pass.json) on read-only
client exes; nothing is launched and no file is modified.

    python3 -I native/services/ui/tests/native_pass_sigdb_test.py [client.exe ...]
"""
import copy
import hashlib
import json
import os
import sys
from pathlib import Path

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))
from peimg import Image  # noqa: E402
from sides import compose  # noqa: E402
from sigdb_check import Resolver  # noqa: E402

KNOWN = {
    "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77": 26430625,
    "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c": 27054636,
    "20f1d447dffba3f027295ce8923296305b3ca7cd3db7e582c6030b958c306e9d": 27063612,
    "12360f808cd3116e4169269e7f8ffd012cdb37ed38956c8dbfebf3bc0bb4bc33": 27093864,
    "598f0973a2bc5752f0e9ce1f70a5fccbe1387f9b9a0a19100b8aa80dabdf21d6": 27234833,
    "189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478": 27410447,
}
checks = 0


def check(ok: bool, msg: str) -> None:
    global checks
    checks += 1
    if not ok:
        print(f"FAIL native_pass_sigdb: {msg}", file=sys.stderr)
        sys.exit(1)
    print(f"PASS {msg}")


def check_shape(doc: dict) -> None:
    check("ui.native_pass" in doc.get("features", {}), "ui-native-pass.json defines feature ui.native_pass")
    check("ui.native_pass.option" in doc.get("features", {}), "ui-native-pass.json defines feature ui.native_pass.option")
    feat = doc["features"]["ui.native_pass"]
    for c in ("ui/hint.entry", "ui/hint.list", "ui/hint.count", "ui/ctx.draw_key", "ui/dl.draw_key"):
        check(c in feat["constants"], f"ui.native_pass declares constant {c}")


def run_exe(exe: str) -> None:
    raw = Path(exe).read_bytes()
    sha = hashlib.sha256(raw).hexdigest()
    build = KNOWN.get(sha, 0)
    label = f"client {build}" if build else f"client {sha[:8]}"
    image = Image(exe)
    parts = {name: doc for name, doc, _ in compose("client")}
    doc = {"symbols": {}, "constants": {}, "features": {}}
    for d in parts.values():
        for k in ("symbols", "constants", "features"):
            doc[k].update(copy.deepcopy(d.get(k, {})))
    found, consts, feats = Resolver(image, copy.deepcopy(doc)).run()

    ok_pass = bool(feats.get("ui.native_pass"))
    ok_opt = bool(feats.get("ui.native_pass.option"))
    h_list = consts.get("ui/hint.list", {}).get("value")
    h_count = consts.get("ui/hint.count", {}).get("value")
    h_entry = consts.get("ui/hint.entry", {}).get("value")
    h_max = consts.get("ui/hint.max", {}).get("value", 16)
    opt_rva = found.get("ui/SettingOptionBool", {}).get("rva")
    invariant = (
        h_list is not None
        and h_count is not None
        and h_entry is not None
        and h_count == h_list + h_max * h_entry
    )
    print(
        f"INFO {label} ({sha[:8]}): ui.native_pass={ok_pass} option={ok_opt} "
        f"hint(list={hex(h_list) if h_list is not None else None}, "
        f"count={hex(h_count) if h_count is not None else None}, "
        f"entry={hex(h_entry) if h_entry is not None else None}, invariant={invariant}) "
        f"SettingOptionBool={hex(opt_rva) if opt_rva is not None else None}"
    )
    if ok_pass:
        check(invariant, f"{label}: ui/hint.count == ui/hint.list + {h_max} * ui/hint.entry")
    if build == 27410447:
        check(ok_pass, f"{label}: ui.native_pass resolves on newest client 27410447")
        check(invariant, f"{label}: hint list invariant holds on 27410447")
        check(ok_opt and opt_rva is not None, f"{label}: ui/SettingOptionBool resolves on 27410447")


def main() -> int:
    doc = json.loads((ROOT / "sigdb/symbols/client.d/ui-native-pass.json").read_text())
    check_shape(doc)
    exes = list(sys.argv[1:])
    if not exes:
        for p in os.environ.get("KILN_CLIENT_EXES", "").split(":"):
            if p and Path(p).is_file() and p not in exes:
                exes.append(p)
        for var in ("KILN_CLIENT_EXE", "KILN_CLIENT_NEW_EXE"):
            val = os.environ.get(var)
            if val and Path(val).is_file() and val not in exes:
                exes.append(val)
        exe_dir = os.environ.get("KILN_CLIENT_EXE_DIR")
        if exe_dir:
            base = Path(exe_dir)
            for build in sorted(KNOWN.values()):
                p = base / f"client-{build}" / "enshrouded.exe"
                if p.is_file() and str(p) not in exes:
                    exes.append(str(p))
    if not exes:
        print(f"PASS native_pass_sigdb: {checks} shape checks passed (no client exe supplied)")
        return 0
    for exe in exes:
        run_exe(exe)
    print(f"PASS native_pass_sigdb: {checks} checks passed across {len(exes)} client exe(s)")
    return 0


if __name__ == "__main__":
    sys.exit(main())

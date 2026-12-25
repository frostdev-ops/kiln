#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""kiln.nightlight's places and offsets (sigdb/symbols/client.d/night-light.json) on every supplied, read-only client image.

The service writes into blocks of the game's render functions, so a wrong place or offset would crash a player's game while it
draws. This test proves from each build's code what the five mid links rely on:

  1. every definition resolves once and both features are on; the qualification lists this build with this build's values;
  2. each of the three functions the levers follow has exactly one direct caller;
  3. the light link sits on the world path only (light mode 1): the mode test jumps to it, every other path jumps past it, no
     branch lands inside its bytes, and nothing later in the function stores to the five places again;
  4. the sky link: after the three stores of the sky colour, with rdx still the factors block and nothing storing there later;
  5. the histogram link: only on the new-histogram path (the flag test jumps past it), before anything reads a bin;
  6. the exposure link: after the last stores of main, second and inverse, on the way to the only ret, rdi still the object;
  7. the fog link: the store of the fog's own light is straight code from where both paths of the update join, and nothing in
     the update stores there afterwards;
  8. the captured offsets agree with each other (the fog's three floats, the eye's bins) and fit their blocks;
  9. Kiln's default exposure limit (night.h) is what the game's own curve gives where the game stops its second exposure;
 10. a lost probe turns off only the feature that lists it.

A hook takes up to 14 bytes (an absolute jump when no trampoline is near): no branch may land inside them at any site, and they
end inside the function.

Usage: nightlight_sigdb_test.py [--client=<enshrouded.exe> ...]: the given exes, else every archived static copy
(client-*/enshrouded.exe). Reads the files only; launches nothing.
"""

import argparse
import copy
import hashlib
import json
import re
import struct
import sys
from pathlib import Path

from capstone import CS_AC_WRITE, CS_ARCH_X86, CS_GRP_CALL, CS_GRP_JUMP, CS_GRP_RET, CS_MODE_64, Cs
from capstone.x86 import X86_OP_IMM, X86_OP_MEM

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(ROOT / "tools/sigport"))

from peimg import Image  # noqa: E402
from sigdb_check import Resolver  # noqa: E402
import sides  # noqa: E402

DOC = ROOT / "sigdb/symbols/client.d/night-light.json"
NIGHT_H = ROOT / "native/services/nightlight/night.h"
ARCHIVE = Path("/mnt/Dongus/kiln-wave/sfi/out/binaries")  # the archived static copies (runners get them synced)
LEVERS, FOG = "render.night_light", "render.night_fog_glow"
N = "night/client."
LINK_BYTES = 14  # the most a kiln.hooks mid link replaces


class Exe:
    def __init__(self, path):
        self.path = path
        self.im = Image(path)
        self.img = self.im.img
        self.dis = Cs(CS_ARCH_X86, CS_MODE_64)
        self.dis.detail = True
        va, size = self.im.sections[".pdata"]
        self.pdata = sorted(e for e in struct.iter_unpack("<III", self.img[va:va + size // 12 * 12]) if e[0])
        self.roots = {}
        for c in self.pdata:
            self.roots.setdefault(self.root(c), []).append((c[0], c[1]))

    def root(self, entry):
        b, _e, u = entry
        for _ in range(16):
            flags, count = self.img[u] >> 3, self.img[u + 2]
            if not flags & 4:
                return b
            b, _e, u = struct.unpack_from("<III", self.img, u + 4 + ((count + 1) & ~1) * 2)
        return b

    def code(self, start):
        """The function's instructions in address order, all its parts."""
        parts = sorted(self.roots[start])
        assert parts[0][0] == start, (hex(start), parts)
        out = []
        for b, e in parts:
            got = list(self.dis.disasm(self.img[b:e], b))
            out += got
        return out

    def callers(self, target):
        lo, text, found = self.im.text_va, self.im.text, []
        i = text.find(b"\xe8")
        while i >= 0:
            if i + 5 <= len(text) and lo + i + 5 + struct.unpack_from("<i", text, i + 1)[0] == target:
                found.append(lo + i)
            i = text.find(b"\xe8", i + 1)
        return found


def branch(i):
    """The target of a direct jump, else None."""
    if i.group(CS_GRP_JUMP) and i.operands and i.operands[0].type == X86_OP_IMM:
        return i.operands[0].imm
    return None


def stores(i, base, lo, hi):
    """i writes memory [base + d] with lo <= d < hi."""
    for op in i.operands:
        if op.type == X86_OP_MEM and op.access & CS_AC_WRITE and op.mem.base and i.reg_name(op.mem.base) == base \
                and op.mem.index == 0 and lo <= op.mem.disp < hi:
            return True
    return False


def touches(i, base, lo, hi):
    """i has a memory operand [base + d ...] with lo <= d < hi, read or written."""
    return any(op.type == X86_OP_MEM and op.mem.base and i.reg_name(op.mem.base) == base and lo <= op.mem.disp < hi
               for op in i.operands) and i.mnemonic != "lea"


def sets_register(i, name):
    subs = {"rdi": ("rdi", "edi", "di", "dil"), "rdx": ("rdx", "edx", "dx", "dl", "dh"), "r14": ("r14", "r14d", "r14w", "r14b")}
    return any(i.reg_name(r) in subs[name] for r in i.regs_access()[1])


def index_at(code, rva):
    for k, i in enumerate(code):
        if i.address == rva:
            return k
    raise AssertionError(f"no instruction at {rva:#x}")


def lands_inside(code, site):
    """Branches into the bytes a hook may replace (their first byte excluded: that is the site itself), and whether those bytes
    leave the function's straight code: a ret or the end of a part before the last of them."""
    k, end = index_at(code, site), site
    while end < site + LINK_BYTES:
        assert k < len(code) and code[k].address == end and not code[k].group(CS_GRP_RET), f"{site:#x}: the hook's bytes leave the code"
        end += code[k].size
        k += 1
    return [i for i in code if (t := branch(i)) is not None and site < t < end]


def check_light(x, s, c):
    start, site = s[N + "SunMoonLight"], s[N + "LightDone"]
    code = x.code(start)
    k = index_at(code, site)
    assert not lands_inside(code, site), "light: a branch lands inside the site"
    # the mode test: mov ecx, [setup+0x1c] / sub ecx, 1 / je world / sub ecx, 1 / jne past (mode 2 jumps past at its end)
    at = next(n for n, i in enumerate(code) if i.mnemonic == "sub" and i.op_str == "ecx, 1" and code[n + 1].mnemonic == "je"
              and code[n - 1].mnemonic == "mov" and code[n - 1].op_str.endswith("[r8 + 0x1c]"))
    world = branch(code[at + 1])
    w = index_at(code, world)
    assert world <= site and code[at + 1].address < world, (hex(world), hex(site))
    others = code[at + 2:w]  # every other mode's code
    exits = {branch(i) for i in others if branch(i) is not None and not world > branch(i) >= code[at + 2].address}
    assert exits and all(t >= site + LINK_BYTES for t in exits), ("light: another mode reaches the site", [hex(t) for t in exits])
    assert not (others[-1].mnemonic not in ("jmp", "ret", "int3")), "light: another mode falls into the world path"
    assert not any(branch(i) is not None and world <= branch(i) <= site for i in code[:at] ), "light: a second way in"
    five = [(c["night/light.active"], 12), (c["night/light.clouds"], 12), (c["night/light.moon"], 12),
            (c["night/light.sun_fade"], 4), (c["night/light.moon_fade"], 4)]
    for off, size in five:
        assert off % 4 == 0 and off + size <= 0x90, (hex(off), size)
        written = [i for i in code[w:k] if stores(i, "rdi", off, off + size)]
        assert written, f"light: nothing on the world path stores {off:#x} before the site"
        later = [i for i in code[k:] if stores(i, "rdi", off, off + size)]
        assert not later, ("light: stored again after the site", hex(off), [hex(i.address) for i in later])
    assert [i.op_str for i in code[:k] if sets_register(i, "rdi")] == ["rdi, rcx"], "light: rdi is not the block"


def check_sky(x, s, c):
    start, site = s[N + "LightFactors"], s[N + "SkyLightDone"]
    code = x.code(start)
    k = index_at(code, site)
    sky = c["night/factors.sky"]
    assert sky % 4 == 0 and sky + 12 <= 0x44, hex(sky)
    assert not lands_inside(code, site) and not any(branch(i) == site for i in code), "sky: a branch to the site"
    assert [n.mnemonic for n in code[k - 3:k]] == ["movss"] * 3 and all(stores(i, "rdx", sky, sky + 12) for i in code[k - 3:k])
    assert not any(stores(i, "rdx", sky, sky + 12) for i in code[k:]), "sky: stored again after the site"
    assert [i.op_str for i in code[:k] if sets_register(i, "rdx")] == ["rdx, rcx"], "sky: rdx is not the block"
    assert not any(i.group(CS_GRP_CALL) or i.group(CS_GRP_RET) for i in code[:k]), "sky: a call or a ret before the site"


def check_eye(x, s, c):
    start, hist, done = s[N + "EyeExposure"], s[N + "EyeHistogram"], s[N + "EyeDone"]
    code = x.code(start)
    bins, average = c["night/eye.bins"], c["night/eye.average"]
    main, second, inverse = c["night/eye.main"], c["night/eye.second"], c["night/eye.inverse"]
    automatic = c["night/eye.automatic"]
    assert c["night/eye.bins_first"] == bins + 4, (hex(bins), hex(c["night/eye.bins_first"]))
    assert len({average, main, second, inverse, automatic}) == 5
    assert all(v % 4 == 0 for v in (bins, average, main, second, inverse))
    h, d = index_at(code, hist), index_at(code, done)
    assert not lands_inside(code, hist) and not lands_inside(code, done), "eye: a branch lands inside a site"
    # the histogram: a "no new histogram" jump goes past the link, and nothing before it looks into a bin
    skips = [i for i in code[:h] if i.mnemonic == "je" and branch(i) >= hist + LINK_BYTES]
    assert skips, "eye: the histogram link is not behind the new-histogram test"
    flag = next(i for i in code[:h] if i.mnemonic == "cmp" and i.op_str.startswith("byte ptr [rcx + "))
    assert flag.operands[1].imm == 0
    assert not any(touches(i, "rdi", bins, bins + 1024) for i in code[:h]), "eye: a bin is read before the link"
    assert not any(i.group(CS_GRP_CALL) for i in code[:h]), "eye: a call before the histogram link"
    assert not any(branch(i) is not None and hist <= branch(i) < hist + LINK_BYTES for i in code), "eye: a branch to the histogram link"
    # the exposure: the last stores, then the link, then the function's only ret
    rets = [n for n, i in enumerate(code) if i.group(CS_GRP_RET)]
    assert len(rets) == 1 and rets[0] > d, ("eye: the rets", rets, d)
    assert not any(branch(i) is not None and done < branch(i) <= code[rets[0]].address for i in code), "eye: the link can be passed"
    for off in (main, second, inverse):
        assert any(stores(i, "rdi", off, off + 4) for i in code[:d]), f"eye: {off:#x} is not stored before the link"
        assert not any(stores(i, "rdi", off, off + 4) for i in code[d:]), f"eye: {off:#x} is stored after the link"
    assert any(stores(i, "rdi", average, average + 4) for i in code[:d])
    assert sum(stores(i, "rdi", automatic, automatic + 1) for i in code) == 2
    assert [i.op_str for i in code[:d] if sets_register(i, "rdi")] == ["rdi, rcx"], "eye: rdi is not the object"


def check_limit(x, s):
    """The curve from the average brightness (log2) to the exposure, and the average the second exposure stops at."""
    used = []
    for i in x.code(s[N + "EyeExposure"]):
        for op in i.operands:
            if op.type == X86_OP_MEM and op.mem.base and i.reg_name(op.mem.base) == "rip" and i.mnemonic in ("movss", "mulss"):
                used.append(struct.unpack_from("<f", x.img, i.address + i.size + op.mem.disp)[0])
    curve = [-9.0, 4.0, -12.0, -7.0, -5.2, 0.1104167, 1.8958334, -0.25, 0.5232323, 0.250808, 0.12, -3.0, 0.18]
    at = next(k for k, v in enumerate(used) if v == -9.0)
    got = used[at:at + len(curve)]
    assert all(abs(a - b) < 1e-5 for a, b in zip(got, curve, strict=True)), ("eye: the curve's numbers", got)
    floor = -7.0
    limit = 0.18 / 2 ** (floor - (0.1104167 * floor - 1.8958334))
    ours = float(re.search(r"kDefaultEyeLimit = ([0-9.]+)f;", NIGHT_H.read_text())[1])
    assert abs(limit - ours) < 1e-4, ("night.h's default limit", ours, limit)


def check_fog(x, s, c, cached):
    start, site = s["fog/client.FogUpdate"], s[N + "FogGlowStored"]
    code = x.code(start)
    glow = c["night/fog.glow"]
    assert c["night/fog.glow_z"] == glow + 8 and glow % 4 == 0 and glow < 0x2000, (hex(glow), hex(c["night/fog.glow_z"]))
    k, j = index_at(code, site), index_at(code, cached)
    assert j < k, "fog: the store is not behind the join of the two paths"
    tail = code[j:k]
    assert not any(i.group(CS_GRP_JUMP) or i.group(CS_GRP_CALL) or i.group(CS_GRP_RET) for i in tail), "fog: the tail branches"
    assert not any(branch(i) is not None and cached < branch(i) < site + LINK_BYTES for i in code), "fog: a branch into the tail"
    assert any(stores(i, "r14", glow, glow + 8) for i in tail) and any(stores(i, "r14", glow + 8, glow + 12) for i in tail)
    later = [i for i in code[k:] if stores(i, "r14", glow, glow + 12)]
    assert not later, ("fog: stored again after the site", [hex(i.address) for i in later])
    assert [i.op_str for i in code[:k] if sets_register(i, "r14")] == ["r14, rcx"], "fog: r14 is not the fog object"


def check_client(path, doc, merged):
    x = Exe(path)
    r = Resolver(x.im, merged)
    syms, consts, feats = r.run()
    for name in doc["symbols"]:
        assert syms[name]["ok"], (path.parent.name, name, syms[name].get("error"))
    assert feats[LEVERS] and feats[FOG], (path.parent.name, feats[LEVERS], feats[FOG])
    s = {n: v["rva"] for n, v in syms.items() if v.get("ok") and "rva" in v}
    c = {n: v["value"] for n, v in consts.items() if v.get("ok")}
    for name in ("SunMoonLight", "LightFactors", "EyeExposure"):
        callers = x.callers(s[N + name])
        assert len(callers) == 1, (name, [hex(a) for a in callers])
    check_light(x, s, c)
    check_sky(x, s, c)
    check_eye(x, s, c)
    check_limit(x, s)
    check_fog(x, s, c, s["fog/client.FogCached"])
    for probe in [n for n in doc["symbols"] if n.startswith("@")]:
        cut = copy.deepcopy(merged)
        del cut["symbols"][probe]
        _, _, without = Resolver(x.im, cut).run()
        lists = {f for f in (LEVERS, FOG) if probe in doc["features"][f]["symbols"]}
        assert {f for f in (LEVERS, FOG) if not without[f]} == lists, (probe, lists)
    sha = hashlib.sha256(Path(path).read_bytes()).hexdigest()
    listed = 0
    for f in (LEVERS, FOG):
        for b in doc["features"][f]["qualification"]["builds"]:
            if b["exe_sha256"] == sha:
                listed += 1
                assert b["constants"] == {n: c[n] for n in doc["features"][f]["constants"]}, (f, b["constants"])
    print(f"{path.parent.name}: light {s[N + 'LightDone']:#x}, sky {s[N + 'SkyLightDone']:#x}, eye "
          f"{s[N + 'EyeHistogram']:#x}/{s[N + 'EyeDone']:#x}, fog {s[N + 'FogGlowStored']:#x}: "
          f"{'qualified' if listed == 2 else 'not in the qualification'}")
    return sha, listed == 2


def composed(doc):
    """The night light's definitions with the live-fog ones its fog link is scoped by: a resolve of the whole client database
    takes half a minute a build, and this test resolves once more per probe."""
    merged = sides.merged(ROOT / "sigdb/symbols/client.json")
    symbols = dict(doc["symbols"])
    for name in ("fog/client.FogUpdate", "@fog/client.FogGeneration"):  # the second captures where the tail begins
        symbols[name] = merged["symbols"][name]
    assert all(merged["symbols"][n] == d for n, d in doc["symbols"].items()), "another file defines one of these names"
    return {"format": 1, "symbols": symbols, "constants": doc.get("constants", {}), "features": doc["features"]}


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--client", type=Path, action="append", default=[])
    a = ap.parse_args()
    clients = a.client or sorted(ARCHIVE.glob("client-*/enshrouded.exe"))
    if not clients:
        print(f"SKIP night light sites: no client exe given and none archived under {ARCHIVE}")
        return
    doc = json.loads(DOC.read_text())
    merged = composed(doc)
    qualified = {sha for sha, q in (check_client(p, doc, merged) for p in clients) if q}
    for f in (LEVERS, FOG):
        for b in doc["features"][f]["qualification"]["builds"]:
            assert a.client or b["exe_sha256"] in qualified, f"{f}: qualified build {b['exe_sha256'][:8]} was not checked"
    print(f"nightlight_sigdb_test: {len(clients)} client(s): all checks passed")


if __name__ == "__main__":
    main()

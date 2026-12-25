#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""33.33's changed copies of the game's data on a dedicated lab server with one lab bot (no game client): villager
states, the game's animation graphs with states added, data rules that hold references, buff copies, resource patches,
Kiln's own whole copies of resources, prompts and the template read.

    tools/run lab <worktree> --name copies --build --no-start --mod mods/tests/labbot-test \\
        --mod mods/tests/copies-lab-test --timeout 3600 --out <dir> -- python3 -I mods/tests/copies-lab-test/drive.py --timing 3

(--kiln-out <dir> in place of --build to run it on built files.) The mod beside this file answers /cl; packs/ holds the
data mods, which this driver installs and, where a file has to be made from the game's data, writes on the lab's machine.
Prints PASS/FAIL/SKIP/INFO/ERROR lines, a table and "RESULT passed" (exit 0), "RESULT failed" (1) or
"RESULT incomplete" (3: a question couldn't be asked). One point never stops the others.
--only villager,rules runs some points. --plant "leave nograph nopoints range keepaggro wrongclip oneidle stillclip" makes the lab mod do the wrong
thing, --fault "rules buffs patch own join sync cook" makes a data mod or a question wrong: each must turn a check red.
"""
import argparse
import hashlib
import itertools
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import time
import uuid
import zlib
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(ROOT / "tools/labbot"))
sys.path.insert(0, str(ROOT / "tools/kfc"))
import labbot  # noqa: E402

FIRST = ["villager", "graph", "points", "prompts", "aggro", "buffs", "patch", "rules", "sync", "join"]
SECOND = ["again", "own"]
ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
ap.add_argument("--only", default=",".join(FIRST + SECOND))
ap.add_argument("--plant", default="")
ap.add_argument("--fault", default="")
ap.add_argument("--timing", type=int, default=0, help="server starts with and without the test mods, each")
ap.add_argument("--stage-kout", action="store_true", help="copy the built files to <out>/kout first")
a = ap.parse_args()
only = [p for p in a.only.split(",") if p]
faults = set(a.fault.split())

lab, name = Path(os.environ["KILN_LAB_DIR"]), os.environ["KILN_LAB_NAME"]
out = Path(os.environ.get("KILN_LAB_OUT", "."))
port = int(os.environ["KILN_LAB_PORT"])
klog, slog = lab / "kiln/logs/kiln.log", lab / "logs/enshrouded_server.log"
mods = lab / "kiln/mods"
tally = {p: {"PASS": 0, "FAIL": 0, "SKIP": 0, "ERROR": 0} for p in ["setup", *FIRST, *SECOND, "timing", "log"]}
point, bot, starts, hashes = "setup", None, 0, {}
serial = itertools.count(1)

# the game's (ids read from the lab's data)
TOWNFOLK = "8f86c68d-363a-4c6f-91c9-91c35056bbeb"
DROPS, SWORD, MODEL = "00645e44-6e5d-49f7-a153-2632a611d1f9", "001be31d-2ef3-4281-be85-66c8db2b5e35", "9c38c7f0-fd0a-41a6-b91e-9a16287b8f59"
SKILLTREE = "108ac23f-a77d-4f18-bfac-acc397edaaf0"
WORKSHOP_A, WORKSHOP_B = "91bf1e57-6f70-475e-bc89-b7d602499f7b", "63dc5f14-aa2c-4e1e-b6d7-17e2b15d879a"
MATERIAL = "7ebbe006-d9e6-41d4-bf0d-fdbc56ff3db5"
WRONG, DEAD = "11111111-2222-3333-4444-555555555555", "dead0000-0000-4000-8000-00000000beef"
NOITEM = "22222222-3333-4444-5555-666666666666"  # an item reference a server can check: no item has it
ITEM, PERK = "4fbf9866-7d39-4473-b3f1-b9d03a55ca83", "08d96828-e115-44a2-8997-8d34bc1a39f7"
SEQUENCE = "c0b1e500-0000-4000-8000-0000000000d1"
game_values = {}  # what the lab's own data says, read before the first start


class Broken(Exception):
    """The lab couldn't ask the question."""


def say(*what):
    print(time.strftime("%H:%M:%S"), *what, flush=True)


def mark(verdict, what):
    if verdict in tally[point]:
        tally[point][verdict] += 1
    say(verdict, f"[{point}]", what)


def check(ok, what):
    mark("PASS" if ok else "FAIL", what)


def fnv(text):
    """The 32-bit id the game keeps beside a GUID: FNV-1a over its 16 bytes."""
    h = 2166136261
    for b in uuid.UUID(text).bytes_le:
        h = ((h ^ b) * 16777619) & 0xffffffff
    return h


def ctl(op):
    tool = os.environ.get("KILN_LAB_CTL")
    cmd = [tool, op] if tool else [str(ROOT / "tools/lab/lab.sh"), op, name]
    return subprocess.run(cmd, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, text=True)


def alive():
    return bool(re.search(r"\d+", ctl("pid").stdout))


def lines(path=klog):
    return path.read_bytes().decode("utf-8", "replace").replace("\r", "").splitlines() if path.exists() else []


def tail(text):
    return re.sub(r"^\[[IWE] [\d:.]+\] ", "", text)


def logged(pattern, since=0):
    return [ln for ln in lines()[since:] if re.search(pattern, ln)]


def logged_in(path, pattern):
    return [ln for ln in lines(path) if re.search(pattern, ln)]


def autopsy():
    d = out / f"dead-start{starts}"
    d.mkdir(parents=True, exist_ok=True)
    for f in (lab / "kiln/state/exit-code.txt", lab.parent / f"{name}.wine.log", klog, slog):
        if f.exists():
            shutil.copy(f, d / f.name)
    code = lab / "kiln/state/exit-code.txt"
    code = code.read_text().strip() if code.exists() else "unknown"
    # a stop asked from outside the driver (a Ctrl_C that the server obeyed) is not a death
    if code == "0" and logged_in(slog, r"Trigger gameflow shutdown, exit: Ctrl_C"):
        say("STOPPED", f"the server was stopped from outside this driver (Ctrl_C, exit 0; start {starts}): no crash; logs in {d.name}")
    else:
        say("DEAD", f"the server ended by itself (start {starts}, exit code {code}); logs in {d.name}")


# ---- preparing ----

def stage_kout():
    """The built files another lab can run with --kiln-out, without the test mods."""
    built, dst = Path(os.environ["KILN_OUT"]), out / "kout"
    wanted = ["cmake/bin/dinput8.dll", "cmake/bin/kiln-core.dll", "cmake/bin/kiln-core.pdb", "cmake/bin/kiln-native-hello.dll",
              "cmake/bin/services/*.dll", "cmake/bin/plugins/*.dll", "cmake/bin/emf-lua/lua.dll", "cmake/bin/emf-lua/mod.json"]
    for pattern in wanted:
        for f in built.glob(pattern):
            to = dst / f.relative_to(built)
            to.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(f, to)
    shutil.copytree(built / "host", dst / "host", dirs_exist_ok=True)
    shutil.copytree(built / "mods", dst / "mods", dirs_exist_ok=True,
                    ignore=shutil.ignore_patterns("labbot-test", "copies-lab-*", "template-read-test"))
    head = subprocess.run(["git", "-C", str(ROOT), "rev-parse", "HEAD"], capture_output=True, text=True).stdout.strip()
    (dst / "COMMIT").write_text(head + "\n")
    say("INFO [setup] built files staged:", sum(f.stat().st_size for f in dst.rglob("*") if f.is_file()) >> 20, "MB at", head[:10])


def read_game():
    """The lab's own data: what the checks compare against, and the files a data mod must ship whole."""
    from kfc.archive import Kfc
    from kfc.blob import Decoder
    from kfc.blobwrite import Encoder
    from kfc.refl import TypeDb
    types = TypeDb.from_exe(lab / "enshrouded_server.exe")
    archive = Kfc(lab)
    decoder, encoder = Decoder(types, max_array=1 << 26), Encoder(types)

    def find(type_name, guid):
        ty = types.get(type_name)
        for key in archive.resources_of_type(ty["hash"]):
            if str(key.guid) == guid or str(key.guid).startswith(guid):
                return key, ty
        raise Broken(f"the game has no {type_name} {guid}")

    def value(type_name, guid):
        key, ty = find(type_name, guid)
        return decoder.decode(ty, archive.read(key)), ty

    drops, _ = value("keen::ecs::DefaultInventoryResource", DROPS)
    game_values["drops"] = [s["itemRef"] for s in drops["rootGroup"]["stacks"]]

    def entries(folder, type_name, guid, mode, data, file):
        (folder / "assets/data").mkdir(parents=True, exist_ok=True)
        (folder / "assets/data" / file).write_bytes(data)
        (folder / "assets/assets.json").write_text(json.dumps({"format": 1, "entries": [
            {"kind": "resource", "guid": guid, "type": type_name, "part": 0, "file": "data/" + file, "mode": mode}]}))

    key, _ = find("keen::actor::ActorSequenceResource", "7294de78")
    made = {"sequence": (("keen::actor::ActorSequenceResource", SEQUENCE, "new", archive.read(key), "seq.bin"))}

    def set_named(node, field, new):
        hit = 0
        if isinstance(node, dict):
            if field in node:
                node[field] = new
                hit += 1
            hit += sum(set_named(v, field, new) for v in node.values())
        elif isinstance(node, list):
            hit += sum(set_named(v, field, new) for v in node)
        return hit

    for label, distance in (("own-a", 8 if "own" in faults else 7), ("own-c", 9)):
        town, ty = value("keen::ecs::TemplateResource", TOWNFOLK)
        if set_named(town, "distanceInMeter", distance) != 1:
            raise Broken("the villager template has not exactly one distanceInMeter")
        made[label] = ("keen::ecs::TemplateResource", TOWNFOLK, "override", encoder.encode(ty, town), "town.bin")
    tree, ty = value("keen::SkillTreeResource", SKILLTREE)
    tree["nodes"][0]["uiPosition"]["x"] += 1
    made["tree-a"] = ("keen::SkillTreeResource", SKILLTREE, "override", encoder.encode(ty, tree), "tree.bin")
    return made, entries


def install(pack):
    dst = mods / f"copies-lab-{pack}"
    shutil.rmtree(dst, ignore_errors=True)
    shutil.copytree(HERE / "packs" / pack, dst)
    return dst


def manifest(folder, what, boot=False):
    folder.mkdir(parents=True, exist_ok=True)
    (folder / "kiln.mod.json").write_text(json.dumps(dict({"id": folder.name, "name": "lab: " + what, "version": "1.0.0",
                                                           "apiVersion": "0.2", "side": "server"}, **({"boot": True} if boot else {}))))


def edit(path, old, new):
    text = path.read_text()
    if old not in text:
        raise Broken(f"the fault can't be planted: {path.name} has no {old}")
    path.write_text(text.replace(old, new, 1))


def kiln(*args):
    r = subprocess.run(["cargo", "run", "-q", "-p", "kiln-cli", "--", *args], cwd=ROOT, stdin=subprocess.DEVNULL,
                       capture_output=True, text=True, errors="replace", env=dict(os.environ, KILN_REPO=str(ROOT)))
    return r.returncode, (r.stdout + r.stderr).strip().splitlines()


def prepare():
    if not (mods / "copies-lab-test/kiln.mod.json").is_file():
        raise Broken("the lab mod isn't in kiln/mods")
    for pack in ("village", "rules-a", "rules-b", "rules-wrong", "buffs", "patch"):
        install(pack)
    if "buffs" in faults:
        edit(mods / "copies-lab-buffs/content/buffs.json", "-0.2", "-0.25")
    if "patch" in faults:
        edit(mods / "copies-lab-patch/blocks/patches.json", ITEM, "item:Material_T1_Twigs")
    if "rules" in faults:
        edit(mods / "copies-lab-rules-b/content/rules.json", WORKSHOP_B, WORKSHOP_A)
        edit(mods / "copies-lab-rules-wrong/content/rules.json", NOITEM, ITEM)  # an item that is there: no warning
    made, entries = read_game()
    entries(mods / "copies-lab-patch", *made["sequence"])
    later = lab / "packs-later"
    shutil.rmtree(later, ignore_errors=True)
    for label, what in (("own-a", "a villager template whole"), ("own-c", "the same template again"), ("tree-a", "the skill tree whole")):
        manifest(later / f"copies-lab-{label}", what)
        entries(later / f"copies-lab-{label}", *made[label])
    for pack in ("own-b", "tree-b"):
        shutil.copytree(HERE / "packs" / pack, later / f"copies-lab-{pack}")
    say("INFO [setup] the game's drop table:", game_values["drops"])

    began = time.time()
    for folder in (mods / "copies-lab-test", mods / "copies-lab-village"):
        code, said = kiln("cook", str(folder), "--game", str(lab))
        for ln in said[-25:]:
            say("INFO [setup] cook", folder.name + ":", ln)
        if code:
            raise Broken(f"the cook of {folder.name} failed ({code})")
        code, said = kiln("cook", str(folder), "--check")
        check(code == 0, f"after its cook {folder.name} needs none (kiln cook --check: {code} {said[-1:] or ''})")
    say(f"INFO [setup] cooked in {time.time() - began:.0f} s (with the build of kiln-cli)")


def snapshot():
    """What the cooks and the starts wrote for the test mods: path -> (bytes' hash, written at)."""
    found = {}
    for top in [*mods.glob("copies-lab-*/assets"), lab / "kiln/data", lab / "kiln/state/cook-receipts"]:
        for f in top.rglob("*") if top.is_dir() else []:
            if f.is_file() and f.name != "plant":
                found[str(f.relative_to(lab))] = (hashlib.sha256(f.read_bytes()).hexdigest()[:12], f.stat().st_mtime_ns)
    return found


# ---- the server and the bot ----

def graph_hashes():
    """The server's animation graphs as its log names them: a game on the wire has to send the same to be let in."""
    found = {}
    for key, pattern in (("kiln.playeranim", r"merged into the player's graph: .*hash ([0-9a-f]{16})"),
                         ("kiln.playeranim.villager", r"playeranim: villager graph: .*hash ([0-9a-f]{16})")):
        for ln in lines():
            if m := re.search(pattern, ln):
                found[key] = m[1]
    return found


def connect(label, **more):
    return labbot.Lab(port, name=label, props=dict(hashes, **more.pop("props", {})), **more)


def join():
    global bot
    end = time.time() + 150
    while True:
        try:
            bot = connect("labbot").spawn("Cl Alder")
            break
        except (labbot.LabBotError, OSError) as e:
            if time.time() > end:
                raise Broken(f"no lab bot: {e}") from None
            time.sleep(3)
    bot.ready()
    before = tally[point]["ERROR"]
    cl("ground", 150)
    if tally[point]["ERROR"] > before:
        raise Broken("no ground to stand the lab on: nothing after it would mean anything")


def start(with_bot=True):
    global starts, bot
    starts += 1
    bot = None
    klog.unlink(missing_ok=True)
    began = time.time()
    if ctl("start").returncode:
        raise Broken("the server didn't start")
    took = time.time() - began
    say("INFO [setup]", f"start {starts}: {took:.1f} s until the world loads")
    hashes.clear()
    hashes.update(graph_hashes())
    if with_bot:
        say("INFO [setup] the server's graph hashes:", hashes)
        for ln in logged(r"copies-lab: BOOT"):
            say("INFO [setup]", tail(ln))
        join()
    return took


def stop():
    global bot
    bot = None
    ctl("stop")
    for f, keep in ((klog, f"kiln-start{starts}.log"), (slog, f"server-start{starts}.log")):
        if f.exists():
            shutil.copy(f, out / keep)


def cl(line, seconds=150):
    """One /cl command as the bot: waits for its END line, marks what it said, returns (its values, its lines' texts)."""
    since, word = len(lines()), line.split()[0]
    if bot is None:  # a start without a bot: the mod reads what is asked from its data folder
        data = lab / "kiln/data/copies-lab-test"
        (data / "ask.tmp").write_text(line + "\n")
        (data / "ask.tmp").rename(data / "ask")
    else:
        answer = bot.command("cl " + line)
        if answer.get("denied") or answer.get("error") or not answer.get("found", True):
            raise Broken(f"cl {line}: {answer}")
    end, shown, values = time.time() + seconds, 0, {}
    while time.time() < end:
        got = [m for m in (re.search(r"copies-lab: (PASS|FAIL|INFO|SKIP|ERROR|END) (\S+) ?(.*)", ln) for ln in lines()[since:])
               if m and m[2] == word]
        for m in got[shown:]:
            if v := re.match(r"value (\S+) = (.*)", m[3]):
                values[v[1]] = v[2]
            if m[1] != "END":
                mark(m[1], m[3])
        shown = len(got)
        if got and got[-1][1] == "END":
            return values, [m[3] for m in got]
        time.sleep(0.5)
        if not alive():
            autopsy()
            raise Broken("the server ended")
    raise Broken(f"cl {line} did not finish in {seconds} s")


def control(line):
    """A line for kiln/control; its result."""
    folder = lab / "kiln/control"
    folder.mkdir(parents=True, exist_ok=True)
    n = f"copies{next(serial)}"
    (folder / f"{n}.tmp").write_text(line + "\n")
    (folder / f"{n}.tmp").rename(folder / f"{n}.cmd")
    result, end = folder / f"{n}.result.json", time.time() + 60
    while time.time() < end:
        if result.exists() and result.stat().st_size:
            time.sleep(0.3)
            text = result.read_text(errors="replace")
            say("INFO", f"[{point}] control {line}: {' '.join(text.split())[:300]}")
            return text
        time.sleep(0.2)
    raise Broken(f"no answer to the control line {line}")


def guid(value):
    m = re.search(r"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", value or "")
    return m[0].lower() if m else None


def number(value):
    m = re.fullmatch(r'"?(-?\d+(?:\.\d+)?(?:[eE]-?\d+)?)"?', (value or "").strip())
    return float(m[1]) if m else None


def val(values, key):
    """A value line's value: the "value" of an entry's JSON, or the text itself."""
    text = values.get(key) or ""
    if text.startswith("{"):
        try:
            return str(json.loads(text).get("value"))
        except ValueError:
            pass
    return text


def near(value, want):
    return number(value) is not None and abs(number(value) - want) < 1e-4


# ---- the points ----

def villager():
    cl("villager", 1500)
    for ln in logged(r"playeranim: villager graph"):
        mark("INFO", tail(ln))
    merged = logged(r"villager graph: mod copies-lab-village replaces the villagers' graph \(402df515\): Kiln's moves are in that copy already")
    check(len(merged) == 1, f"kiln.log says the replacing mod's copy has Kiln's moves already: {len(merged)} line(s)")


def graph():
    cl("graph", 600)
    for ln in logged(r"dead0000-0000-4000-8000-00000000beef"):
        mark("INFO", tail(ln))
    named = [ln for ln in logged(r"dead0000-0000-4000-8000-00000000beef") if ln.startswith("[W")]
    check(len(named) == 1 and "copies-lab-test" in named[0],
          f"the rule naming a graph nothing has is said once, with its mod: {len(named)} warning(s)")


def points():
    cl("points", 200)
    bad = logged(r"creature visuals: the points of the animation graph")
    check(not bad, f"kiln.log has no \"the points of the animation graph ... cannot be read\": {len(bad)} line(s) {bad[:1]}")


def prompts():
    since = len(lines())
    values, _ = cl("prompts", 200)
    got = {}
    for what in ("plain", "near", "far", "far-again"):
        d, n, lit = (values.get(f"press.{what}") or "-1 -1 False").split()
        got[what] = (float(d), int(n), lit == "True")
    # the server measures from the entity's position to the player and takes up to RangeMeters + 2 = 6 m (Offers.cs PressReach)
    check(all(g[2] for g in got.values()), f"the prompt was lit at each press: {[g[2] for g in got.values()]}")
    check(got["plain"][1] == 1 and 0 < got["plain"][0] < 4.0, f"range 4: a press from {got['plain'][0]} m is taken (handled {got['plain'][1]})")
    check(got["near"][1] == 2 and 5.2 < got["near"][0] < 6.0, f"range 4: a press from {got['near'][0]} m is taken (handled {got['near'][1]})")
    check(got["far"][1] == 2 and got["far"][0] > 6.2, f"range 4: a press from {got['far'][0]} m is refused (handled {got['far'][1]})")
    check(got["far-again"][1] == 2, f"pressing again there is refused too (handled {got['far-again'][1]})")
    said = logged(r"turned down a press from", since)
    check(len(said) == 1, f"kiln.log says the refusal once over both presses: {len(said)} line(s) {[tail(s) for s in said][:2]}")


def aggro():
    cl("aggro", 150)


def station_values(values, key):
    return guid(val(values, f"{key}.workshop")), number(val(values, f"{key}.workshopId"))


def rules():
    b = WORKSHOP_B
    conflicts = [ln for ln in logged(r"conflict: ") if "rules-a" in ln and "rules-b" in ln]
    for ln in conflicts:
        mark("INFO", tail(ln))
    check(any(re.search(r"wins: copies-lab-rules-b\b", ln) for ln in conflicts), f"two mods on the bench's workshop: a conflict line names both, the later wins ({len(conflicts)})")
    # a server's data has no workshop resources at all, so Kiln says it can't check the GUID, as a note
    notes = logged(r"gamedata: copies-lab-rules-wrong/.*" + WRONG)
    for ln in notes:
        mark("INFO", tail(ln))
    check(len(notes) == 1 and "is not checked" in notes[0], f"a workshop GUID nothing has is named once in kiln.log, with its mod: {len(notes)} line(s)")
    # an item reference is one the server can check: a warning with mod, file and rule
    warned = [ln for ln in logged(NOITEM) if ln[:2] in ("[W", "[E")]
    for ln in warned:
        mark("INFO", tail(ln)[:300])
    named = len(warned) == 1 and all(s in warned[0] for s in ("copies-lab-rules-wrong/content/rules.json", "T3_Oven_Factory", "itemRef", "keen::ItemInfo"))
    check(named, f"an item GUID nothing has is warned of once, with mod, file and rule: {len(warned)} warning(s)")

    values, _ = cl("rules")
    check(station_values(values, "bench") == (b, fnv(b)), f"the bench's workshop is the later mod's, with its id: {station_values(values, 'bench')} (want {b[:8]}, {fnv(b)})")
    mat = (guid(val(values, "bench.materialOverride")), number(val(values, "bench.materialFeedbackId")))
    check(mat == (MATERIAL, fnv(MATERIAL)), f"the collider's material and its id follow the rule: {mat} (want {MATERIAL[:8]}, {fnv(MATERIAL)})")
    check(station_values(values, "oven") == (WRONG, fnv(WRONG)), f"a workshop the data has no resource of is written as named: {station_values(values, 'oven')}")
    check(guid(val(values, "oven.itemRef")) == NOITEM, f"and the item reference nothing has is written as named: {val(values, 'oven.itemRef')}")
    values, _ = cl("station")
    check(station_values(values, "spawned") == (b, fnv(b)), f"a bench spawned now has it in its Crafting component: {station_values(values, 'spawned')}")

    for gone, left in (("rules-b", WORKSHOP_A), ("rules-a", None)):
        control(f"unload copies-lab-{gone}")
        time.sleep(4)
        values, _ = cl("rules")
        now = station_values(values, "bench")
        if left:
            check(now == (left, fnv(left)), f"the later mod unloaded: the other's workshop: {now} (want {left[:8]}, {fnv(left)})")
        else:
            check(now[0] is not None and now[0] not in (WORKSHOP_A, WORKSHOP_B) and now[0].startswith("05063373") and now[1] == fnv(now[0]),
                  f"both unloaded: the game's workshop and id: {now}")
            mat = (guid(val(values, "bench.materialOverride")), number(val(values, "bench.materialFeedbackId")))
            check(mat[0] != MATERIAL and mat[1] != fnv(MATERIAL), f"both unloaded: the game's material: {mat}")
    for back in ("rules-a", "rules-b"):
        control(f"load copies-lab-{back}")
        time.sleep(3)
    values, _ = cl("rules")
    check(station_values(values, "bench") == (b, fnv(b)), f"both loaded again: the later mod's again: {station_values(values, 'bench')}")


def buff_values(label):
    values, texts = cl("buffs")
    for key, want in (("buff.a", -0.2), ("buff.b", -0.8), ("buff.base", -0.6), ("buff.c", -0.5), ("buff.base.original", -0.5)):
        check(near(val(values, key), want), f"{label}: {key} reads {val(values, key)} (want {want})")


def buffs():
    buff_values("first start")
    since = len(lines())
    cl("applybuffs")
    for ln in logged(r"gamedata: buff |getBuffType\(|these lists are still"):
        mark("INFO", tail(ln)[:300])
    made = logged(r"gamedata: buff CL_Buff_[ABC].*record \d+ of Kiln's buff collection")
    check(len(made) >= 3, f"each clone is a record of Kiln's buff collection: {len(made)} line(s)")
    wrong = logged(r"NOT the clone's record|these lists are still its base's")
    check(not wrong, f"no clone is looked up as another or keeps its base's lists: {[tail(w)[:200] for w in wrong[:2]]}")
    control("unload copies-lab-buffs")
    time.sleep(4)
    control("load copies-lab-buffs")
    time.sleep(4)
    buff_values("the mod stopped and started")


def patch():
    values, _ = cl("patch")
    drops = game_values["drops"]
    for i, how in ((0, "by GUID"), (1, "by item:<name>")):
        ref, item = guid(val(values, f"drop{i}.itemRef")), number(val(values, f"drop{i}.item"))
        check(ref == ITEM and item == fnv(ITEM), f"drop row {i}, written {how}: {ref} with id {item} (want {ITEM[:8]}, {fnv(ITEM)}; the game has {drops[i][:8]})")
    row = guid(val(values, "drop2.itemRef"))
    check(row == TOWNFOLK, f"a template named where an item belongs is written as named (the docs: looks wrong, written, one warning): {row} (the game has {drops[2][:8]})")
    seq = (guid(val(values, "sword.sequence")), number(val(values, "sword.sequenceId")))
    check(seq == (SEQUENCE, fnv(SEQUENCE)), f"the sword's sequence is the mod's own resource, with its id: {seq} (want ..d1, {fnv(SEQUENCE)})")
    perk = (guid(val(values, "sword.perk")), number(val(values, "sword.perkId")))
    check(perk == (PERK, fnv(PERK)), f"the sword's perk and its id: {perk} (want {PERK[:8]}, {fnv(PERK)})")
    skipped = [ln for ln in logged(MODEL + r"|workbench-sword") if ln[:2] in ("[W", "[E")]
    check(not skipped, f"the docs' personal patch of a model a server has not: nothing warned ({val(values, 'model.material')}) {[tail(s)[:200] for s in skipped[:2]]}")
    for ln in logged(r"copies-lab-patch|not a keen::ItemInfo|workbench-sword"):
        mark("INFO", tail(ln)[:300])
    wrong = [ln for ln in logged(r"is a keen::ecs::TemplateResource, not a keen::ItemInfo") if ln[:2] in ("[W", "[E")]
    check(len(wrong) == 1, f"the wrong type is said once: {len(wrong)} warning(s)")
    own = [ln for ln in logged(SEQUENCE) if ln[:2] in ("[W", "[E")]
    check(not own, f"no warning about the mod's own resource: {[tail(o)[:200] for o in own[:2]]}")


def content_state():
    """The content the server sends a joining game: the newest complete state's document."""
    peer = connect("copies-content", channels=[("kiln:content", "1")])
    states, end = {}, time.time() + 15
    while time.time() < end:
        peer.peer.pump(0.2)
        for _, body in peer.drain("kiln:content", 0):
            fmt, state, generation, raw, fields, part, parts, codec = struct.unpack_from("<HIQIIHHB", body)
            at, size, shift = struct.calcsize("<HIQIIHHB"), 0, 0
            while True:
                byte = body[at]
                at += 1
                size |= (byte & 0x7f) << shift
                shift += 7
                if not byte & 0x80:
                    break
            states.setdefault((generation, state, codec, raw, parts), {})[part] = body[at:at + size]
        done = [k for k, v in states.items() if len(v) == k[4]]
        if done and time.time() > end - 9:
            break
    peer.close()
    done = [k for k, v in states.items() if len(v) == k[4]]
    if not done:
        raise Broken(f"no complete content state in 15 s ({ {k: len(v) for k, v in states.items()} })")
    key = max(done)
    data = b"".join(states[key][i] for i in range(key[4]))
    if key[2] == 1:
        data = zlib.decompress(data, -15)
    say("INFO", f"[{point}] content state: {key[4]} part(s), {len(data)} B (the header says {key[3]})")
    return json.loads(data)


def sync():
    doc = content_state()
    mark("INFO", f"its sections: {sorted(doc)}")
    (out / "content-state.json").write_text(json.dumps(doc, indent=1))
    apart = json.dumps(doc.pop("@unchecked", {})).lower()
    rest = json.dumps(doc).lower()
    want = WORKSHOP_A if "sync" in faults else WORKSHOP_B
    check(want in apart, f"the workshop reference a server can't confirm is sent apart, under @unchecked ({want[:8]} there: {want in apart})")
    check(want not in rest, f"and not where a 33.31 client reads it: {want not in rest}")
    mark("INFO", "a 33.31 client being let in and leaving those out is not asked: the lab has no old client")


def refused(label, **props):
    try:
        connect(label, props=props).close()
        return None
    except labbot.LabBotError as e:
        return str(e)


def join_check():
    if "kiln.playeranim.villager" not in hashes:
        raise Broken(f"the log names no villager graph hash: {hashes}")
    why = refused("copies-join-ok")
    check(why is None, f"a game with the server's villager graph is let in: {why}")
    zeros = hashes["kiln.playeranim.villager"] if "join" in faults else "0" * 16
    why = refused("copies-join-zero", **{"kiln.playeranim.villager": zeros})
    check(why is not None and "villager animations" in why, f"one with the game's own villager graph is refused with a text: {why}")


def first_start():
    global point
    start()
    for p in [p for p in FIRST if p in only]:
        point = p
        say("==", p)
        try:
            {"villager": villager, "graph": graph, "points": points, "prompts": prompts, "aggro": aggro, "buffs": buffs,
             "patch": patch, "rules": rules, "sync": sync, "join": join_check}[p]()
        except (Broken, labbot.LabBotError, OSError, KeyError, ValueError) as e:
            mark("ERROR", f"{type(e).__name__}: {e}")
            if not alive():
                autopsy()
                stop()
                start()
    point = "log"
    log_report()
    stop()


def log_report():
    """Every warning and error of the start, one line a kind with how often."""
    kinds = {}
    for ln in lines():
        if ln[:2] in ("[W", "[E"):
            kind = re.sub(r"0x[0-9a-fA-F]+|\d+(\.\d+)?", "#", tail(ln))[:160]
            kinds.setdefault(ln[1] + " " + kind, [0, tail(ln)])[0] += 1
    say("INFO", f"[log] start {starts}: {sum(k[0] for k in kinds.values())} warning and error line(s), {len(kinds)} kind(s)")
    for key, (count, first) in kinds.items():
        say("LOG", f"start {starts} {key[0]} x{count}: {first[:420]}")


def again(before):
    after = snapshot()
    mine = [k for k in before if re.search(r"/assets/cooked/|cook-receipts|kiln/data/copies-lab", k)]
    changed = [k for k in mine if k in after and after[k] != before[k]]
    new = [k for k in after if k not in before and re.search(r"/assets/cooked/|cook-receipts|kiln/data/copies-lab", k)]
    gone = [k for k in mine if k not in after]
    check(bool(mine) and not changed and not new and not gone,
          f"two starts, nothing of the test mods' files made again: {len(mine)} file(s), changed {changed[:4]}, new {new[:4]}, gone {gone[:4]}")
    other = [k for k in after if before.get(k, ("",))[0] != after[k][0] and k not in changed + new]
    mark("INFO", f"other files under kiln/data with new bytes: {other[:12]}")
    code, said = kiln("cook", str(mods / "copies-lab-test"), "--check")
    check(code == 0, f"the cook still finds nothing to do after two starts: {code} {said[-1:] or ''}")


def replaced(since=0):
    return [ln for ln in logged(r"two mods replace the whole resource", since)]


def own():
    """Start 2: one data mod replaces the villager template whole and another patches it, one replaces the skill tree whole
    and another adds a node."""
    values, _ = cl("own")
    check(near(val(values, "town.distance"), 7), f"one mod's whole villager template and another's patch: the replaced value is there: {val(values, 'town.distance')}")
    check(near(val(values, "town.checkRange"), 60), f"and the patch too: {val(values, 'town.checkRange')} (the game has 50)")
    check(values.get("conflicts") == "0" and not replaced(), f"Registry Conflicts lists nothing: {values.get('conflicts')}, {len(replaced())} line(s)")
    node = values.get("node", "(none)")
    check(re.search(r"\bin-tree index \d+", node) is not None, f"the mod's skill node is in: {node}")
    check(values.get("tree.holdsNode") == "True", f"one mod replaces the tree whole, another adds a node: the served tree holds it ({values.get('tree.holdsNode')}, {values.get('tree.bytes')} B)")


def third():
    """Start 3: a third mod replaces the villager template too. A data mod's assets.json is read when the server starts."""
    global point
    shutil.copytree(lab / "packs-later/copies-lab-own-c", mods / "copies-lab-own-c", dirs_exist_ok=True)
    start(with_bot=False)
    point = "own"
    said = [ln for ln in replaced() if TOWNFOLK in ln]
    for ln in said:
        mark("INFO", tail(ln)[:300])
    check(len(said) == 1 and "copies-lab-own-c" in said[0] and "copies-lab-own-a" in said[0],
          f"two mods replace the same template: one line naming both ({len(said)})")
    values, _ = cl("own")
    check(near(val(values, "town.distance"), 9), f"the later mod's whole copy is served: {val(values, 'town.distance')}")
    check(near(val(values, "town.checkRange"), 60), f"and the patch still: {val(values, 'town.checkRange')}")
    check(values.get("tree.holdsNode") == "True", f"in the next world the node is in the served tree again ({values.get('tree.holdsNode')})")
    # for the record, not judged: a data mod's files while the server runs (not 33.33's code)
    control("unload copies-lab-own-c")
    time.sleep(5)
    values, _ = cl("own")
    mark("INFO", f"after kiln/control unload of the data mod whose copy is served, town.distance reads {val(values, 'town.distance')} (its own 9, the other mod's 7)")
    # a dedicated server can't ask this one: its one world loads its skill tree before any mod's OnLoad, so no code mod's copy
    # can lie under Kiln's nodes, and a data mod's assets stay until the server stops
    mark("ERROR", "not asked: the replacing mod reloaded, 'without the changes of ... until the next world is loaded' (a dedicated server has no next world and no way to take that copy back)")
    log_report()
    stop()
    shutil.rmtree(mods / "copies-lab-own-c")


def second_start(before):
    global point
    later = lab / "packs-later"
    for pack in ("own-a", "own-b", "tree-a", "tree-b"):
        shutil.copytree(later / f"copies-lab-{pack}", mods / f"copies-lab-{pack}", dirs_exist_ok=True)
    point = "again"
    start(with_bot=False)  # a mod's skill node: a client without Kiln, the lab bot too, is refused
    for ln in logged(r"game tree: clients without Kiln are refused"):
        say("INFO [again]", tail(ln))
    try:
        if "again" in only:
            say("== again")
            buff_values("after the world was loaded again")
        if "own" in only:
            point = "own"
            say("== own")
            own()
    except (Broken, labbot.LabBotError, OSError, KeyError, ValueError) as e:
        mark("ERROR", f"{type(e).__name__}: {e}")
        if not alive():
            autopsy()
    point = "log"
    log_report()
    stop()
    if "own" in only:
        point = "own"
        try:
            third()
        except (Broken, labbot.LabBotError, OSError, KeyError, ValueError) as e:
            mark("ERROR", f"{type(e).__name__}: {e}")
            if not alive():
                autopsy()
            stop()
    if "again" in only:
        point = "again"
        if "cook" in faults:
            cooked = next((mods / "copies-lab-test/assets/cooked").glob("*.bin"))
            os.utime(cooked)
        try:
            again(before)
        except (Broken, OSError) as e:
            mark("ERROR", str(e))


def timing():
    global point
    point = "timing"
    took = {"with": [], "without": []}
    for _ in range(a.timing):
        took["with"].append(start(with_bot=False))
        stop()
    off = lab / "mods-off"
    off.mkdir(exist_ok=True)
    for folder in mods.glob("copies-lab-*"):
        shutil.move(str(folder), str(off / folder.name))
    try:
        for _ in range(a.timing):
            took["without"].append(start(with_bot=False))
            stop()
    finally:
        for folder in off.iterdir():
            shutil.move(str(folder), str(mods / folder.name))
    for key, values in took.items():
        mark("INFO", f"seconds until the world loads {key} the test mods: {', '.join(f'{v:.1f}' for v in values)}")


def main():
    out.mkdir(parents=True, exist_ok=True)
    if a.stage_kout:
        stage_kout()
    broke = False
    try:
        data = lab / "kiln/data/copies-lab-test"
        data.mkdir(parents=True, exist_ok=True)
        (data / "plant").write_text(a.plant)
        prepare()
        first_start()
        before = snapshot()
        mark_setup = [k for k in before if re.search(r"/assets/cooked/|kiln/data/copies-lab", k)]
        say("INFO [setup]", f"{len(mark_setup)} cooked and data file(s) of the test mods after the first start")
        if any(p in only for p in SECOND):
            second_start(before)
        if a.timing:
            timing()
    except Exception as e:  # anything here: the rest could not be asked
        broke = True
        say("ERROR", f"[{point}]", f"{type(e).__name__}: {e}")
        if not alive() and starts:
            autopsy()
    finally:
        try:
            stop()
        except Exception as e:
            say("ERROR", f"stop: {e}")
    say("== table")
    for p, t in tally.items():
        if any(t.values()):
            say(f"  {p:9} pass {t['PASS']:3}  fail {t['FAIL']:3}  skip {t['SKIP']:2}  error {t['ERROR']:2}")
        elif p in only:
            say(f"  {p:9} not asked")
    failed = sum(t["FAIL"] for t in tally.values())
    errors = sum(t["ERROR"] for t in tally.values()) + broke
    silent = [p for p in only if p in tally and not tally[p]["PASS"] and not tally[p]["FAIL"]]
    verdict = "failed" if failed else "incomplete" if errors or silent else "passed"
    say("RESULT", verdict, f"({failed} failed, {errors} error(s){', nothing asked in ' + ','.join(silent) if silent else ''})")
    return {"passed": 0, "failed": 1, "incomplete": 3}[verdict]


sys.exit(main())

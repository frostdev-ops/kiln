#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Large world saves and the game's retries of a failed one, on a dedicated lab server with one lab bot (no game client).

    tools/run lab <worktree> --name bigsave --build --mod mods/tests/labbot-test --mod mods/tests/bigsave-test \\
        --timeout 2400 --out <dir> -- python3 -I mods/tests/bigsave-test/drive.py

A lab with a new world (no --save). It starts the server four times, so not on win1 (a driver can't restart one there).
  1  places up to --most altars on --grid X Z places (zones 160 m wide), digs in each, reads the terrain, saves, stops.
  2  asks for a world save as soon as the world is loaded, before any player is there, and is killed when it's written:
     the save with the least terrain loaded is what start 3 loads.
  3  the terrain at every altar must be what start 1 read, dug and untouched. Then two rounds of a world save whose first
     three tries fail while a stack moves from a chest into the bot's extra storage; killed when the last one is written.
  4  every stack must be in exactly one place, and the world's mod data must name the second round. Then a world save that
     can never be written: the server must end by itself after six tries and leave the world file as it was.
Prints PASS/FAIL/INFO lines and "RESULT passed" (exit 0), "RESULT failed" (1) or "RESULT incomplete" (3: the lab didn't get
as far as asking the question). Each start's kiln.log goes to the output folder.
"""
import argparse
import hashlib
import json
import os
import re
import shutil
import signal
import struct
import subprocess
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "tools/labbot"))
import labbot  # noqa: E402

ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
ap.add_argument("--at", type=float, nargs=2, default=(3000, 1000), help="the first altar's x z")
ap.add_argument("--grid", type=int, nargs=2, default=(6, 4), help="places tried along x and z")
ap.add_argument("--most", type=int, default=12, help="altars at most")
ap.add_argument("--step", type=float, default=200, help="metres between altars (a zone is 160 m wide)")
ap.add_argument("--need", type=int, default=8, help="altars needed to ask the question")
a = ap.parse_args()

lab, name = Path(os.environ["KILN_LAB_DIR"]), os.environ["KILN_LAB_NAME"]
out = Path(os.environ.get("KILN_LAB_OUT", "."))
klog, data, world = lab / "kiln/logs/kiln.log", lab / "kiln/data/bigsave-test", lab / "savegame/world0.ksd"
results = {"PASS": 0, "FAIL": 0}
bot = None


class Incomplete(Exception):
    """The lab didn't get as far as asking the question."""


def say(*what):
    print(time.strftime("%H:%M:%S"), *what, flush=True)


def check(ok, what):
    results["PASS" if ok else "FAIL"] += 1
    say("PASS" if ok else "FAIL", what)
    return ok


def ctl(op):
    tool = os.environ.get("KILN_LAB_CTL")
    cmd = [tool, op] if tool else [str(ROOT / "tools/lab/lab.sh"), op, name]
    return subprocess.run(cmd, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, text=True)


def pid():
    m = re.search(r"\d+", ctl("pid").stdout)
    return int(m[0]) if m else None


def lines():
    return klog.read_bytes().decode("utf-8", "replace").replace("\r", "").splitlines() if klog.exists() else []


def said(pattern, since=0):
    return [m for m in (re.search(pattern, ln) for ln in lines()[since:]) if m]


def wait(pattern, seconds, since=0):
    end = time.time() + seconds
    while time.time() < end:
        if found := said(pattern, since):
            return found[0]
        time.sleep(0.2)
    raise Incomplete(f"kiln.log never said /{pattern}/ in {seconds} s")


def revision():
    head = world.read_bytes()[:0x24]
    return struct.unpack_from("<I", head, 0x1C)[0] if head[:4] == b"SV2C" else None


def ended(number, kill=False):
    """Ends the server (kill: as a crash would, so what is on disk stays what the last world save wrote) and keeps its log."""
    global bot
    bot = None
    if kill and (p := pid()):
        os.kill(p, signal.SIGKILL)
        time.sleep(1)
    ctl("stop")  # also the Wine processes a killed server leaves
    if klog.exists():
        shutil.move(klog, out / f"kiln-start{number}.log")


def start(number, player=True):
    global bot
    say(f"== start {number}")
    if ctl("start").returncode:
        raise Incomplete("the server didn't start")
    if player:
        join()


def join():
    global bot
    end = time.time() + 120
    while True:
        try:
            bot = labbot.Lab(int(os.environ["KILN_LAB_PORT"])).spawn("Bigsave Alder")
            break
        except (labbot.LabBotError, OSError) as e:
            if time.time() > end:
                raise Incomplete(f"no lab bot: {e}")
            time.sleep(1)
    bot.ready()


def bs(line, seconds=90, must=True):
    """One /bs command as the bot: what its DONE line says; None (or Incomplete with must) for a FAIL line."""
    since, what = len(lines()), line.split()[0]
    answer = bot.command("bs " + line)
    if answer.get("denied") or not answer.get("found", True) or answer.get("error"):
        raise Incomplete(f"bs {line}: {json.dumps(answer)}")
    m = wait(rf"bigsave-test: (DONE|FAIL) {what} ?(.*)", seconds, since)
    say(f"bs {line}:", m[1], m[2])
    if m[1] == "FAIL" and must:
        raise Incomplete(f"bs {line}: {m[2]}")
    return m[2] if m[1] == "DONE" else None


def go(x, z):
    """The bot onto the ground there; False where there is none."""
    told = bs(f"ground {x} {z}", must=False)
    if told:
        bot.move_to(x, float(told.split("=")[1]) + 1, z)
    return bool(told)


def cells(which, zone):
    return json.loads((data / f"cells-{which}-{zone}.json").read_text())


NOT_LOADED = r"terrain is not loaded: (\d+) tile\(s\) asked for"


def first():
    zones = []
    for i in range(a.grid[0]):
        for k in range(a.grid[1]):
            if len(zones) == a.most:
                break
            x, z = a.at[0] + i * a.step, a.at[1] + k * a.step
            if not go(x, z) or (told := bs(f"altar {x} {z}", must=False)) is None:
                continue  # no ground, too steep, or the game refuses it there: the next place
            n = int(re.search(r"zone (\d+)", told)[1])
            bs(f"edit {n}")
            bs(f"read before {n}")
            zones.append((n, x, z))
    if len(zones) < a.need:
        raise Incomplete(f"{len(zones)} altars, {a.need} needed")
    say("INFO", bs("zones"))
    say("INFO", "the save in the running world:", bs("save"))
    return zones


def second():
    m = wait(r"bigsave-test: (DONE|FAIL) start-save (.*)", 180)
    rev = revision()
    ended(2, kill=True)
    check(m[1] == "DONE", f"a world save right after the load works ({m[2]}; revision {rev} on disk)")


def third(zones):
    wrong = 0
    for n, x, z in zones:
        go(x, z)
        bs(f"read after {n}")
        old, new = cells("before", n), cells("after", n)
        for column in old:
            if old[column] != new.get(column):
                wrong += 1
                say("INFO", f"zone {n}, {column}: {old[column]} before, {new.get(column)} after")
    check(wrong == 0, f"the terrain at {len(zones)} altars is what it was: {wrong} of {sum(len(cells('before', n)) for n, _, _ in zones)} columns differ")
    m = re.match(r"(\d+)", bs("zones"))
    check(int(m[1]) >= len(zones), f"every altar still has its zone ({m[1]})")
    for _ in range(12):  # what the first saves left whole for terrain that wasn't loaded: the next ones go on with it
        since = len(lines())
        bs("save")
        if not said(NOT_LOADED, since):
            break
    check(not said(NOT_LOADED, since), "no world save leaves an altar's terrain whole any more")

    go(*zones[0][1:])
    bs("chest")
    bs("save")
    bs("ready")
    for item in ("Material_T1_Wood_Logs", "Material_T1_Charcoal"):
        told = bs(f"round 3 {item}", seconds=240)
        check(re.search(rf"{item} Done, [3-5] tries failed, then written", told), "three tries fail, a stack moves, a later try is written")
    rev = revision()
    ended(3, kill=True)
    say("INFO", f"killed with revision {rev} on disk")


def fourth(zones):
    go(*zones[0][1:])
    bs("save")  # a lab bot's extra storage is there from the first world save after it joined
    bs("ready")
    told = bs("count")
    check("chest logs 0 charcoal 0, storage logs 20 charcoal 10, round 2" in told,
          "both stacks are in the extra storage and nowhere else, and the world's mod data is of the same save")
    before = hashlib.sha256(world.read_bytes()).hexdigest()
    since = len(lines())
    try:
        bot.command("bs forever")
    except labbot.LabBotError:
        pass  # the server may be gone before it answers
    end = time.time() + 60  # the game closes the world; on a dedicated server the process itself stays, without a world
    while not (closed := said(r"saves: server world closed \(the game is closing it\)", since)) and pid() and time.time() < end:
        time.sleep(1)
    time.sleep(5)
    failed = len(said(r"world write #\d+ FAILED", since))
    check(bool(closed) and failed == 6, f"a world save that never works closes the world after six tries (closed: {bool(closed)}, tries: {failed})")
    say("INFO", f"the server's process is {'still there' if pid() else 'gone'} after that")
    check(hashlib.sha256(world.read_bytes()).hexdigest() == before, "the world file is still the last good save")


def logs(zones):
    """What may never be in any start's log, and what must be in start 3's."""
    everything = {n: (out / f"kiln-start{n}.log").read_text(errors="replace") for n in range(1, 5)}
    for n, text in everything.items():
        for bad in ("persistence degraded", "frozen batch incomplete"):
            check(bad not in text, f"start {n}: no \"{bad}\"")
        asked = [int(t) for t in re.findall(NOT_LOADED, text)]
        check(all(t <= 32 for t in asked), f"start {n}: no save asks for more than 32 missing tiles (asked: {asked})")
        slow = [int(ms) for ms in re.findall(r"voxel save: pass finished in (\d+) ms", text)]
        say("INFO", f"start {n}: passes over the enlarged zones took {slow} ms")
        for ln in text.splitlines():
            if "saves: this world " in ln:  # how full the game's buffer is, from 70 % on
                say("INFO", f"start {n}:", ln)
    enlarged = [int(n) for n in re.findall(r"voxel save: pass finished in \d+ ms \((\d+) enlarged", everything[2])]
    check(max(enlarged, default=0) >= len(zones), f"start 2: Kiln went over every enlarged zone at the save right after the load ({enlarged} of {len(zones)})")
    check("so it has all 5 retries again" in everything[3], "start 3: the game has its five retries again after a save that worked")


def main():
    out.mkdir(parents=True, exist_ok=True)
    if world.exists() and (data / "plan.json").exists():
        raise Incomplete("this lab ran before: use a new one")
    say("== start 1")  # tools/run lab started it
    join()
    zones = first()
    ended(1)
    (data / "save").touch()
    start(2, player=False)
    second()
    (data / "save").unlink()
    start(3)
    third(zones)
    start(4)
    fourth(zones)
    ended(4)
    logs(zones)


try:
    main()
    answer, code = ("failed", 1) if results["FAIL"] else ("passed", 0)
except Incomplete as e:
    say("INFO", e)
    answer, code = ("failed", 1) if results["FAIL"] else ("incomplete", 3)
    if klog.exists():
        shutil.copy(klog, out / "kiln-last.log")
say("RESULT", answer, f"{results['PASS']} PASS, {results['FAIL']} FAIL")
sys.exit(code)

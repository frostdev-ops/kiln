#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""What a creature mod's riding needs of 33.31, on a dedicated lab server with one lab bot (no game client).

    tools/run lab <worktree> --name riders --build --no-start --mod mods/tests/labbot-test --mod mods/tests/riders-lab-test \\
        --timeout 1500 --out <dir> -- python3 -I mods/tests/riders-lab-test/drive.py

  trees    trees and rocks felled by a creature, by nobody and by the bot, with and without drops; 100 in one step
  bush     readings only: the bushes gathered by hand, what they carry before and after a blow and without one
  flight   a flying creature held at a place, following a moving one, PositionAhead, released in flight
  blows    blockable hits of a damage kind on the guarding bot and on a creature
  attacks  creatures attack the bot: blows still land under a handler that does nothing, how often one blow lands,
           EntityHurtEvent.IsRepeat
  ball     the game's Ball Lightning on a creature, without and with a hit handler: how often each tick lands
           (--ball once, the default, is what a player must get; --ball twice is what 33.30 and before do)
  seats    the rider's size after getting off, the mount's death, unloading the mod, and a server stop and rejoin
  strike   RideSeat.GroundBlows, as far as a lab bot can strike
  models   a creature's chosen model: accepted by the server and sent to a player's game
Only when asked with --only: damage (each blow with its striker, level, program and part, without and with a handler in
turn), swings (the bot swings at a creature without a handler, with one that does nothing, and
without again; on 12-24 no swing of a lab bot hit, so it asks nothing). And what cut a lab server's end on 12-24: kills (n creatures and the world's, killed
in one step), killspread (the same, a few steps apart), bushes (the nine bushes alone; --bushes noitems|itemsfirst), tpl
(40 ripe bushes' templates read directly), pub (the same bushes asked through Harvesting.TargetOf only), sweep
(--sweep "fresh <age> <n> mix;land <places>" --repeat <r>: public harvest calls only, a fresh server start for each).
Whenever the server process is gone, what it left (exit code, Wine's output, crash reports, dumps, the machine's memory)
is copied to <out>/dead-start<n>/ before anything starts again; <out>/memory.log has its memory once a second.
Prints PASS/FAIL/SKIP/INFO/ERROR lines, a table, and "RESULT passed" (exit 0), "RESULT failed" (1) or "RESULT incomplete"
(3: a question couldn't be asked because the lab broke). One point never stops the others.
--only trees,flight runs some points; --plant "word ..." makes the lab mod do the wrong thing on purpose (the words are in
RidersLabTestMod.cs), to see that the checks fail.
"""
import argparse
import itertools
import os
import re
import shutil
import struct
import subprocess
import sys
import threading
import time
import uuid
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "tools/labbot"))
import labbot  # noqa: E402

POINTS = ["trees", "bush", "flight", "blows", "attacks", "ball", "seats", "strike", "models"]
EXTRA = ["damage", "swings", "kills", "killspread", "bushes", "tpl", "pub", "sweep", "refell"]  # only when asked
ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
ap.add_argument("--plant", default="", help="words the lab mod does the wrong thing on")
ap.add_argument("--only", default=",".join(POINTS), help="points to run")
ap.add_argument("--bushes", choices=["full", "noitems", "itemsfirst"], default="full", help="what the bushes point reads")
ap.add_argument("--no-rides", action="store_true", help="seats: only the size checks, without the four rides first")
ap.add_argument("--sweep", default="fresh 0 200 mix", help="for the sweep point: /rl commands, ; between, each on a fresh start")
ap.add_argument("--repeat", type=int, default=1, help="how often the sweep's list is run")
ap.add_argument("--kills", default="24 5", help="creatures spawned, and rounds, for kills and killspread")
ap.add_argument("--ball", choices=["once", "twice"], default="once", help="how often a Ball Lightning tick must land with a handler")
a = ap.parse_args()

lab, name = Path(os.environ["KILN_LAB_DIR"]), os.environ["KILN_LAB_NAME"]
out = Path(os.environ.get("KILN_LAB_OUT", "."))
port = int(os.environ["KILN_LAB_PORT"])
klog, slog = lab / "kiln/logs/kiln.log", lab / "logs/enshrouded_server.log"
data = lab / "kiln/data/riders-lab-test"
tally = {p: {"PASS": 0, "FAIL": 0, "SKIP": 0, "ERROR": 0} for p in ["setup", *POINTS, *EXTRA]}
point, bot = "setup", None
serial = itertools.count(1)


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


def ctl(op):
    tool = os.environ.get("KILN_LAB_CTL")
    cmd = [tool, op] if tool else [str(ROOT / "tools/lab/lab.sh"), op, name]
    return subprocess.run(cmd, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, text=True)


def pid():
    m = re.search(r"\d+", ctl("pid").stdout)
    return int(m[0]) if m else None


def server_process():
    """The game server's process id, found the way the lab finds it (its Wine prefix)."""
    want = f"WINEPREFIX={lab.parent / (name + '.pfx')}".encode()
    for entry in Path("/proc").iterdir():
        try:
            if entry.name.isdigit() and (entry / "comm").read_text().strip() == "enshrouded_serv" \
                    and want in (entry / "environ").read_bytes().split(b"\0"):
                return entry
        except OSError:
            pass
    return None


def memory():
    """One line a second: the machine's free memory and the server's own."""
    process = None
    with open(out / "memory.log", "a") as f:
        while True:
            try:
                if process is None or not process.exists():
                    process = server_process()
                free = re.search(r"MemAvailable:\s+(\d+)", Path("/proc/meminfo").read_text())[1]
                used = re.search(r"VmRSS:\s+(\d+)", (process / "status").read_text())[1] if process else "-"
                f.write(f"{time.strftime('%H:%M:%S')} start {starts} available {free} kB, server {used} kB\n")
                f.flush()
            except (OSError, TypeError):
                process = None
            time.sleep(1)


def autopsy():
    """The server process is gone without being asked: keep what it left before anything is started over it."""
    d = out / f"dead-start{starts}"
    if d.exists():
        return
    d.mkdir(parents=True)
    code = lab / "kiln/state/exit-code.txt"
    for _ in range(30):  # Wine's wrapper writes it after the process has gone
        if code.exists():
            break
        time.sleep(0.5)
    say("DEAD", f"exit code {code.read_text().strip() if code.exists() else 'not written'} (start {starts})")
    for f in (code, lab.parent / f"{name}.wine.log", klog, slog, lab / "kiln/logs/proxy.log"):
        if f.exists():
            shutil.copy(f, d / f.name)
    if (lab / "kiln/crash-reports").is_dir():
        shutil.copytree(lab / "kiln/crash-reports", d / "crash-reports")
        say("DEAD", "crash reports:", " ".join(p.name for p in (d / "crash-reports").iterdir()))
    for root in (lab, lab.parent / f"{name}.pfx", Path("/tmp/dumps")):
        for f in root.rglob("*") if root.is_dir() else []:
            try:
                if f.suffix.lower() in (".dmp", ".mdmp") and f.is_file() and f.stat().st_size < 60_000_000:
                    shutil.copy(f, d / f.name)
                    say("DEAD", f"dump: {f} ({f.stat().st_size} B)")
            except OSError:
                pass
    (d / "meminfo.txt").write_text(Path("/proc/meminfo").read_text())
    for cmd, file in ((["dmesg"], "dmesg.txt"), (["journalctl", "-k", "--since", "-30min", "--no-pager"], "journal.txt")):
        r = subprocess.run(cmd, stdin=subprocess.DEVNULL, capture_output=True, text=True, errors="replace")
        (d / file).write_text("\n".join((r.stdout + r.stderr).splitlines()[-300:]) + "\n")


def lines(path=klog):
    return path.read_bytes().decode("utf-8", "replace").replace("\r", "").splitlines() if path.exists() else []


def rl(line, seconds=120):
    """One /rl command as the bot: waits for its END line, marks what it said and returns the lines' texts."""
    since, word = len(lines()), line.split()[0]
    answer = bot.command("rl " + line)
    if answer.get("denied") or answer.get("error") or not answer.get("found", True):
        raise Broken(f"rl {line}: {answer}")
    end, shown = time.time() + seconds, 0
    while time.time() < end:
        got = [m for m in (re.search(r"riders-lab-test: (PASS|FAIL|INFO|SKIP|ERROR|END) (\S+) ?(.*)", ln) for ln in lines()[since:])
               if m and m[2] == word]
        for m in got[shown:]:
            if m[1] != "END":
                mark(m[1], m[3])
        shown = len(got)
        if got and got[-1][1] == "END":
            return [m[3] for m in got]
        time.sleep(0.5)
        if pid() is None:
            autopsy()
            raise Broken("the server ended")
    raise Broken(f"rl {line} did not finish in {seconds} s")


def said(texts, pattern):
    for t in texts:
        if m := re.match(pattern, t):
            return m
    raise Broken(f"the mod never said /{pattern}/")


def join():
    global bot
    end = time.time() + 150
    while True:
        try:
            bot = labbot.Lab(port).spawn("Rl Alder")
            break
        except (labbot.LabBotError, OSError) as e:
            if time.time() > end:
                raise Broken(f"no lab bot: {e}") from None
            time.sleep(2)
    bot.ready()
    before = tally[point]["ERROR"]
    rl("ground", 120)
    if tally[point]["ERROR"] > before:
        raise Broken("no ground to stand the lab on: nothing after it would mean anything")


starts = 0


def start():
    global starts
    starts += 1
    if ctl("start").returncode:
        raise Broken("the server didn't start")
    join()


def stop():
    global bot
    bot = None
    ctl("stop")
    if klog.exists():
        shutil.copy(klog, out / f"kiln-start{starts}.log")
    if slog.exists():
        shutil.copy(slog, out / f"server-start{starts}.log")


def control(line):
    """A line for kiln/control; its result file's text."""
    folder = lab / "kiln/control"
    folder.mkdir(parents=True, exist_ok=True)
    n = f"riders{next(serial)}"
    (folder / f"{n}.tmp").write_text(line + "\n")
    (folder / f"{n}.tmp").rename(folder / f"{n}.cmd")
    result, end = folder / f"{n}.result.json", time.time() + 30
    while time.time() < end:
        if result.exists() and result.stat().st_size:
            time.sleep(0.2)
            return result.read_text(errors="replace")
        time.sleep(0.2)
    raise Broken(f"no answer to the control line {line}")


def mod_folder():
    for f in (lab / "kiln/mods").glob("*/kiln.mod.json"):
        if '"riders-lab-test"' in f.read_text(errors="replace"):
            return f.parent.name
    raise Broken("the lab mod isn't in kiln/mods")


# ---- the points ----

def trees():
    before = sum("Too many Hit Candidates" in ln for ln in lines(slog) + lines())
    rl("trees", 300)
    if not slog.exists():
        raise Broken("no server log to read")
    dropped = sum("Too many Hit Candidates" in ln for ln in lines(slog) + lines()) - before
    check(dropped == 0, f"the server's and Kiln's logs say \"Too many Hit Candidates\" {dropped} time(s)")


def bush():
    rl("bush", 200)


def bushes():
    rl(f"bushes {a.bushes}", 200)


def tpl():
    rl("tpl 40", 200)


def pub():
    rl("pub 40", 200)


def sweep():
    """Each command on a server started fresh for it: did the server end, and after how many public calls."""
    todo = [c.strip() for c in a.sweep.split(";") if c.strip()]
    ended = {c: [0, 0] for c in todo}
    for n, c in enumerate(todo * a.repeat):
        if n or bot is None or pid() is None:
            stop()
            start()
        since, died = len(lines()), False
        try:
            rl(c, 600)
        except Broken:
            if pid() is not None:
                raise
            autopsy()
            died = True
        calls = sum("riders-lab-test: CALL " in ln for ln in lines()[since:])
        ended[c][0] += died
        ended[c][1] += 1
        say("SWEEP", f"'{c}' (start {starts}): {'THE SERVER ENDED' if died else 'ran through'}, {calls} public calls made")
    for c, (e, n) in ended.items():
        check(e == 0, f"'{c}': the server ended in {e} of {n} starts")


def kills():
    rl(f"kills {a.kills} once", 400)


def refell():
    rl("refell", 500)


def killspread():
    rl(f"kills {a.kills} spread", 500)


def flight():
    rl("flight", 200)


def blows():
    for attempt in range(3):
        m = said(rl("arm", 90), r"attacker (\S+) (\S+) (\S+)")
        bot.look(at=(float(m[1]), float(m[2]) + 1, float(m[3])))
        time.sleep(1)
        if not any("arm again" in t for t in rl("blows", 200)):
            return
    raise Broken("the bot died three times between being armed and being struck")


def attacks():
    rl("attacks", 240)


def damage():
    rl("damage", 200)


def swings():
    rl("swings", 240)


def ball():
    rl(f"ball {a.ball}", 150)


def size():
    return float(said(rl("scale", 30), r"size (\S+)")[1])


def stay():
    """A ride that stays; the two lines after it mean nothing without one."""
    texts = rl("seat 1.6 stay", 90)
    if not any(t.startswith("on a mount of size") for t in texts):
        raise Broken("no ride to leave: the size after unloading or restarting would prove nothing")


def seats():
    if not a.no_rides:
        rl("rides", 420)
    for way, factor in (("end", 1.6), ("end", 0.6), ("die", 1.6), ("own", 1.6)):
        rl(f"seat {factor} {way}", 90)

    folder = mod_folder()
    stay()
    since = len(lines())
    answer = control("unload riders-lab-test")
    time.sleep(4)
    answer += control(f"load {folder}")
    time.sleep(3)
    after = size()
    check(abs(after - 1) < 0.01, f"mount size 1.6, the mod unloaded mid-ride: rider size {after:g} (was 1 before the ride)")
    for ln in lines()[since:]:
        if "kiln rides:" in ln or "control:" in ln:
            mark("INFO", ln.split("] ", 2)[-1])
    if '"ok":false' in answer.replace(" ", ""):
        mark("INFO", answer.replace("\n", " "))

    stay()
    stop()
    start()
    after = size()
    check(abs(after - 1) < 0.01, f"mount size 1.6, the server stopped mid-ride and started again: the rider joins with size {after:g}")
    for ln in (out / f"kiln-start{starts - 1}.log").read_text(errors="replace").splitlines():
        if "kiln rides:" in ln:
            mark("INFO", "at the stop: " + ln.split("] ", 2)[-1])


def strike():
    rl("strike", 200)


def rows(body):
    """A kiln:models frame: (format, flags, [(entity, template, model)])."""
    fmt, flags, count = struct.unpack_from("<BBH", body)
    at, got = 4, []
    for _ in range(count):
        entity = struct.unpack_from("<I", body, at)[0]
        template, model = uuid.UUID(bytes_le=body[at + 4:at + 20]), uuid.UUID(bytes_le=body[at + 20:at + 36])
        got.append((entity, template, model))
        at += 37 + body[at + 36]
    return fmt, flags, got


def models():
    def peer(label):
        p = labbot.Lab(port, name=label, channels=[("kiln:models", "1")])
        p.stand_in(bot)
        return p

    there = peer("bot-game")
    time.sleep(1)
    there.drain("kiln:models")
    m = said(rl("model set", 60), r"model (\d+) (\S+)")
    entity, model = int(m[1]), uuid.UUID(m[2])

    def carries(messages, kind):
        return any(k == kind and any(r[0] == entity and r[2] == model for r in rows(body)[2]) for k, body in messages)

    time.sleep(2)
    got = there.drain("kiln:models")
    check(carries(got, 2), f"a player's game that was there is sent the model (Set, creature {entity}): messages {[k for k, _ in got]}")
    there.call("standin", id=bot.id, end=True)  # one peer at a time stands in for a player
    there.close()
    late = peer("bot-late")
    time.sleep(2)
    got = late.drain("kiln:models")
    check(carries(got, 1), f"a player's game that comes afterwards is sent it in the snapshot: messages {[k for k, _ in got]}")
    late.call("standin", id=bot.id, end=True)
    late.close()
    there = peer("bot-game2")
    time.sleep(1)
    there.drain("kiln:models")
    rl("model reset", 60)
    time.sleep(2)
    got = there.drain("kiln:models")
    cleared = any(k == 3 and entity in struct.unpack_from(f"<{struct.unpack_from('<H', body, 2)[0]}I", body, 4) for k, body in got)
    check(cleared, f"taking it back is sent too (Clear, creature {entity}): messages {[k for k, _ in got]}")


def main():
    out.mkdir(parents=True, exist_ok=True)
    data.mkdir(parents=True, exist_ok=True)
    (data / "plant").write_text(a.plant)
    # lets a lab bot (no client) take a seat: kiln.world reads this file as it starts
    marker = lab / "kiln/data/kiln.world"
    marker.mkdir(parents=True, exist_ok=True)
    (marker / "rider-mortal-admission-lab").touch()
    global point
    start()
    threading.Thread(target=memory, daemon=True).start()
    for p in [p for p in a.only.split(",") if p in POINTS + EXTRA]:  # in the order asked for
        point = p
        say("==", p)
        try:
            if bot is None or pid() is None:
                stop()
                start()
            globals()[p]()
        except Exception as e:  # one point never stops the others
            if pid() is None:  # a server that ends by itself is a failure of the server, not of the question
                autopsy()
                code = out / f"dead-start{starts}/exit-code.txt"
                mark("FAIL", f"the server process ended by itself (exit code {code.read_text().strip() if code.exists() else '?'})")
            else:
                mark("ERROR", f"{type(e).__name__}: {e}")
            try:
                stop()
                start()
            except Exception as again:
                mark("ERROR", f"and the server can't be started again: {again}")
                break
    point = "setup"
    stop()


try:
    main()
except Exception as e:
    mark("ERROR", f"{type(e).__name__}: {e}")
    if klog.exists():
        shutil.copy(klog, out / "kiln-last.log")

say("point     PASS FAIL SKIP ERROR")
for p, t in tally.items():
    if any(t.values()) or p in a.only.split(","):
        say(f"{p:<9} {t['PASS']:>4} {t['FAIL']:>4} {t['SKIP']:>4} {t['ERROR']:>5}")
total = {k: sum(t[k] for t in tally.values()) for k in ("PASS", "FAIL", "SKIP", "ERROR")}
asked = all(tally[p]["PASS"] + tally[p]["FAIL"] + tally[p]["SKIP"] for p in POINTS + EXTRA if p in a.only.split(",") and p != "bush")
answer, code = ("failed", 1) if total["FAIL"] else ("incomplete", 3) if total["ERROR"] or not asked else ("passed", 0)
say("RESULT", answer, f"{total['PASS']} PASS, {total['FAIL']} FAIL, {total['SKIP']} not asked, {total['ERROR']} broken")
sys.exit(code)

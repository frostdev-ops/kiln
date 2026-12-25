#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Are a player's extra-storage items ever lost or doubled? A dedicated lab server, one lab bot, no game client.

    tools/run lab <worktree> --name lsv --no-start --kiln-out <dir> --mod mods/tests/labbot-test \\
        --mod mods/tests/saves-lab-test --timeout 3300 --out <dir> -- python3 -I mods/tests/saves-lab-test/drive.py

<dir> is a build of the commit under test, with mods/_packs/ holding the released server packs (kiln-server-*.zip) and
their lab-bot service (kiln-labbot-3331.dll, kiln-labbot-3332.dll). The driver starts and stops the server itself, swaps
the save folder (two servers: two worlds) and the Kiln files (versions in turns) in between, and plays the player's own
game on the wire: it keeps the character's copy, answers the server's hello with it, applies and acknowledges updates,
and can lose them.

Every stack is another item, so "item: count" says where each one is. A stack counts in the storage, set aside on this
server (the parked lists of its saved document), in the backpack or on the ground; none may be in two places or nowhere.

A release while leaving or stopping is judged by what was saved, not by the live backpack: the witness in the
character's document is the hash of the inventory that was captured, so stacks gone from the set-aside list under an
unchanged witness are lost.

Points: two (a lost last update, two servers), more (a second one: more than 64 stacks set aside), release (full
backpack, then room), leave (release while leaving), stop (release at a server stop), hard (hard stops mid-way), turns
(an older release and this build in turns, --turns-old 3331 or 3332), rejoin (leave a running server and come back in
another player slot), hosted (not asked: no hosted world on a dedicated server). --only picks some; --old-a 3332 runs
world A of "two" on that release's files (the old behaviour: must fail).

A lab fault to know about: a lab bot's player handle is its slot plus a fixed generation (native/services/labbot/bot.h),
so a bot that comes back into the same slot of a running server looks to Kiln like the visit that just ended. Its extra
storage then stays empty and every save logs "refused freeze". Restart the server between the two visits, or move the
bot to another slot as "rejoin" does, until the generation counts up per join.
Prints PASS/FAIL/INFO lines and "RESULT passed" (exit 0), "RESULT failed" (1) or "RESULT incomplete" (3).
"""
import argparse
import base64
import json
import os
import re
import shutil
import signal
import socket
import struct
import subprocess
import sys
import time
import traceback
import zipfile
from collections import Counter
from pathlib import Path

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "tools/labbot"))
import labbot  # noqa: E402

ALL = ["two", "more", "release", "leave", "stop", "hard", "turns", "rejoin", "hosted"]
ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
ap.add_argument("--only", default=",".join(ALL), help="points to ask, of: " + ", ".join(ALL))
ap.add_argument("--old-a", default="head", choices=["head", "3331", "3332"], help="the files world A runs on in 'two'")
ap.add_argument("--turns-old", default="3331", choices=["3331", "3332"], help="the older release in 'turns'")
a = ap.parse_args()
ONLY = a.only.split(",")

lab, name = Path(os.environ["KILN_LAB_DIR"]), os.environ["KILN_LAB_NAME"]
port = int(os.environ["KILN_LAB_PORT"])
out = Path(os.environ.get("KILN_LAB_OUT", "."))
packs = Path(os.environ["KILN_OUT"]) / "mods/_packs"
klog = lab / "kiln/logs/kiln.log"
MODS = ("labbot-test", "saves-lab-test")
BAG, POUCH = "saves-lab-test:bag", "saves-lab-test:pouch"
CHANNEL = "kiln:character"
HELLO, OFFER, RESULT, UPDATE, ACK = range(5)  # message ids: CharacterSync's registration order


class Incomplete(Exception):
    """The lab didn't get as far as asking the question."""


def say(*what):
    print(time.strftime("%H:%M:%S"), *what, flush=True)


# ---------------------------------------------------------------------------------------------------- verdicts
points = {}  # point -> Counter of PASS/FAIL/INFO/ERROR
current = "setup"


def mark(verdict, what):
    points.setdefault(current, Counter())[verdict] += 1
    say(f"{verdict} [{current}] {what}")


def check(ok, what):
    mark("PASS" if ok else "FAIL", what)
    return ok


def info(what):
    mark("INFO", what)


def brief(holding):
    return f"{len(holding)} stack(s), {sum(holding.values())} item(s)"


def differ(found, expected):
    lost = {i: n for i, n in (Counter(expected) - Counter(found)).items()}
    extra = {i: n for i, n in (Counter(found) - Counter(expected)).items()}
    return f"missing {lost}, not expected {extra}" if lost or extra else ""


def same(found, expected, what):
    d = differ(found, expected)
    return check(not d, f"{what}: {brief(found)}" + (f", expected {brief(expected)}: {d}" if d else ""))


# ---------------------------------------------------------------------------------------------------- the server
log_issues = Counter()
server = {"version": "head", "world": None, "running": False, "starts": 0, "control": None, "ids": {}}
PARTS = ["dinput8.dll", "kiln/host", "kiln/services", "kiln/plugins", "kiln/sigdb", "kiln/regmap", "kiln/dotnet",
         "kiln/locales", "kiln/mods", "kiln/assets", "kiln/compat-rules.json", "kiln/kiln-core.dll", "kiln/kiln-core.pdb"]


def copy_parts(src, dst):
    for part in PARTS:
        s, d = src / part, dst / part
        if d.is_dir():
            shutil.rmtree(d)
        elif d.exists():
            d.unlink()
        if s.is_dir():
            shutil.copytree(s, d)
        elif s.exists():
            d.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(s, d)


def version_files(version):
    """The Kiln files of a version, made once: this build's as the lab deployed them, or a release's server pack with
    its lab-bot service and this lab's two test mods."""
    dst = lab / "versions" / version
    if dst.exists():
        return dst
    if version == "head":
        copy_parts(lab, dst)
        return dst
    pack = packs / f"kiln-server-0.2.0-dev.33.{version[2:]}.zip"
    with zipfile.ZipFile(pack) as z:
        z.extractall(dst)
    shutil.copy2(packs / f"kiln-labbot-{version}.dll", dst / "kiln/services/kiln-labbot.dll")
    for m in MODS:
        shutil.copytree(version_files("head") / "kiln/mods" / m, dst / "kiln/mods" / m, dirs_exist_ok=True)
    return dst


def use(version, world):
    if version != server["version"]:
        version_files("head")
        copy_parts(version_files(version), lab)
        server["version"] = version
    if world != server["world"]:
        kept = lab / "worlds-kept"
        kept.mkdir(exist_ok=True)
        save = lab / "savegame"
        if server["world"] is not None and save.exists():
            save.rename(kept / server["world"])
        elif save.exists():
            shutil.rmtree(save)  # the lab's own, before anything was asked
        if (kept / world).exists():
            (kept / world).rename(save)
        else:
            save.mkdir()
        server["world"] = world


def ctl(op):
    tool = os.environ.get("KILN_LAB_CTL")
    cmd = [tool, op] if tool else [str(ROOT / "tools/lab/lab.sh"), op, name]
    return subprocess.run(cmd, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)


def lines():
    return klog.read_bytes().decode("utf-8", "replace").replace("\r", "").splitlines() if klog.exists() else []


def start(version, world):
    if server["running"]:
        stop()
    use(version, world)
    server["starts"] += 1
    say(f"start {server['starts']}: world {world} on {version} files")
    r = ctl("start")
    end = time.time() + 900  # a shared box: the lab tool starts no server while less than its minimum of memory is free
    while r.returncode and "insufficient RAM" in r.stdout and time.time() < end:
        say("waiting for memory on the box:", r.stdout.strip().splitlines()[-1][-110:])
        time.sleep(30)
        r = ctl("start")
    if r.returncode:
        raise Incomplete(f"the server did not start: {r.stdout.strip()[-500:]}")
    server["running"] = True
    end = time.time() + 240
    while time.time() < end:
        try:
            server["control"] = labbot.Lab(port, name="lab-control")
            return
        except (labbot.LabBotError, OSError):
            time.sleep(3)
    raise Incomplete(f"the server did not open its lab port: {r.stdout[-500:]}")


def stop(kill=False):
    if not server["running"]:
        return
    for p in players:
        p.gone()
    if server["control"]:
        server["control"].close()
        server["control"] = None
    if kill:
        m = re.search(r"\d+", ctl("pid").stdout)  # the lab's own server process, by its pid from the lab tool
        if not m:
            raise Incomplete("no server pid to stop hard")
        os.kill(int(m[0]), signal.SIGKILL)
    ctl("stop")
    server["running"] = False
    text = lines()
    for line in text:
        if line.startswith(("[W ", "[E ")):
            log_issues[line[1] + " " + re.sub(r"\d+", "#", line.split("] ", 1)[-1])[:220]] += 1
    if klog.exists():
        shutil.move(klog, out / f"kiln-{server['starts']:02}-{server['world']}-{server['version']}{'-killed' if kill else ''}.log")


# ---------------------------------------------------------------------------------------------------- the saved world
def backpacks(text):
    """[(save reason, world save, [[item, count]] or None)] of the test mod's BACKPACK lines."""
    found = (re.search(r"saves-lab-test: BACKPACK (\w+) (\d+) (\S+)", line) for line in text)
    return [(m[1], int(m[2]), json.loads(m[3])) for m in found if m]


def among(stacks, wanted):
    """What of `wanted` (by item) a backpack read holds."""
    return holding([("", i, n) for i, n in stacks or [] if i in wanted])


def records(bags):
    """[(key, item, count)] of a document's storages or parked lists, from the game's own record bytes."""
    found = []
    for key, bag in (bags or {}).items():
        for r in bag.get("records", []):
            b = base64.b64decode(r["b64"])
            found.append((key, struct.unpack_from("<I", b, 1)[0], struct.unpack_from("<H", b, 5)[0]))
    return found


def holding(recs):
    c = Counter()
    for _, item, count in recs:
        c[item] += count
    return dict(c)


def twice(recs):
    return [i for i, n in Counter(item for _, item, _ in recs).items() if n > 1]


def server_document(world, character, revision=None):
    """This world's saved storage document of the character: the newest committed generation on disk (or the one of that
    world save), or None."""
    root = lab / "kiln/data/worlds" / server["ids"][world]
    found = []
    for f in (root / "manifests").glob("*.json"):
        if (m := re.fullmatch(r"(\d+)-(\d+)\.json", f.name)) and (revision is None or int(m[1]) == revision):
            found.append((int(m[1]), int(m[2]), f))
    if not found:
        return None
    manifest = json.loads(max(found)[2].read_bytes())
    for scope, entry in manifest["bundles"].items():
        if scope.startswith("player-storage/") and scope.endswith("." + character.replace("-", "")):
            sha = entry["sha256"]
            return json.loads((root / "blobs" / sha[:2] / f"{sha}.json").read_bytes())["keys"]["storage"]
    return None


def set_aside(current, key):
    return holding([r for r in records(current["parked"]) if r[0] == key])


def unbacked(before, after, key):
    """What the server saved against what the character file got, between two saved captures. The witness is the hash of
    the captured inventory (the character the player's game is sent). Stacks gone from the set-aside list while the
    captured inventory is the same are lost; the list unchanged while the inventory changed would be doubled."""
    moved = Counter(set_aside(before, key)) - Counter(set_aside(after, key))
    if moved and before["witness"] == after["witness"]:
        return f"{sum(moved.values())} item(s) left the set-aside list and the captured inventory did not change (lost)"
    if not moved and before["witness"] != after["witness"]:
        return "the captured inventory changed and the set-aside list did not (doubled)"
    return ""


# ---------------------------------------------------------------------------------------------------- the player
players = []
tokens = [0]


class Player:
    """A lab bot and, on the wire, that player's own game: the character's copy of their storage."""

    def __init__(self, bot_name):
        self.name, self.revision, self.mods = bot_name, 0, {}
        self.bot = self.game = None
        self.character = None
        self.drop = False
        self.dropped, self.results, self.hellos = [], [], 0
        players.append(self)

    def gone(self):
        if self.game:
            self.game.close()
        self.bot = self.game = None
        self.drop = False

    def join(self):
        end = time.time() + 150
        while True:
            try:
                self.bot = server["control"].spawn(self.name, timeout=90)
                break
            except labbot.LabBotError as e:
                if time.time() > end:
                    raise Incomplete(f"{self.name} could not join: {e}")
                time.sleep(3)
        self.bot.ready()
        self.game = labbot.Lab(port, name="bot-game", channels=[(CHANNEL, "1")])
        self.game.peer.s.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 4 << 20)
        self.game.stand_in(self.bot)
        self.results, self.hellos, self.kept_alive, self.drop = [], 0, time.time(), False
        end = time.time() + 20
        while not self.hellos:
            if time.time() > end:
                raise Incomplete("the server never said hello to the player's game")
            self.pump(0.2)
        self.pump(1)
        return self

    def pump(self, seconds=0.0):
        end = time.time() + seconds
        while True:
            if self.game:
                for msg, body in self.game.drain(CHANNEL):
                    self.on(msg, json.loads(body.rstrip(b"\0")))
                if time.time() - self.kept_alive > 5:
                    self.kept_alive = time.time()
                    try:
                        self.game.call("status", timeout=2)
                    except (labbot.LabBotError, OSError):
                        pass
            if time.time() >= end:
                return
            time.sleep(0.05)

    def on(self, msg, m):
        if msg == HELLO:
            self.hellos += 1
            self.character = m["Character"]
            self.game.send(CHANNEL, OFFER, json.dumps({"Character": self.character, "Revision": self.revision, "Mods": self.mods}).encode())
        elif msg == RESULT:
            self.results.append(m["Reason"])
        elif msg == UPDATE:
            if self.drop:
                self.dropped.append(m["Revision"])
                return
            for mod, keys in m["Changes"].items():
                held = self.mods.setdefault(mod, {})
                for key, value in keys.items():
                    if value is None:
                        held.pop(key, None)
                    else:
                        held[key] = value
                if not held:
                    del self.mods[mod]
            self.revision = m["Revision"]
            self.game.send(CHANNEL, ACK, json.dumps({"Character": m["Character"], "Revision": self.revision}).encode())
            (out / f"copy-{self.name}.json").write_text(json.dumps({"revision": self.revision, "mods": self.mods}))

    def copy(self):
        """What the player's own copy holds in the extra storage."""
        doc = self.mods.get("kiln-items", {}).get("storage")
        return holding(records(doc["current"]["storages"])) if doc else {}

    def copy_revision(self):
        doc = self.mods.get("kiln-items", {}).get("storage")
        return doc["revision"] if doc else 0

    def wait(self, pattern, since, timeout=60):
        rx = re.compile(pattern)
        end = time.time() + timeout
        while time.time() < end:
            for line in lines()[since:]:
                if m := rx.search(line):
                    return m
            self.pump(0.2)
        return None

    def sl(self, what, *args, timeout=60, wait=True):
        tokens[0] += 1
        token, since = f"t{tokens[0]}", len(lines())
        rep = self.bot.command(" ".join(["sl", token, what, *args]))
        if not rep.get("found") or rep.get("denied") or rep.get("error"):
            raise Incomplete(f"sl {what}: {rep}")
        if not wait:
            return token, since
        m = self.wait(rf"saves-lab-test: {token} (OK|FAIL) (.*)", since, timeout)
        if not m:
            raise Incomplete(f"sl {what}: no answer in {timeout} s")
        if m[1] == "FAIL":
            raise Incomplete(f"sl {what}: {m[2]}")
        return json.loads(m[2])

    def state(self):
        """The backpack and the extra storage, once two readings a second apart agree: a lab box steps the game about 20
        times a second, and a count caught in the middle of a move is no loss. A count that stays off is."""
        last = self.read_state()
        for _ in range(15):
            self.pump(1.0)
            now = self.read_state()
            if now == last:
                return now
            last = now
        info(f"the count never stayed the same for a second: {brief(last['storage'])} in storage, {brief(last['backpack'])} in the backpack")
        return last

    def read_state(self):
        s = self.sl("state")
        as_holding = lambda stacks: holding([("", i, n) for i, n in stacks or []])
        return {
            "backpack": as_holding(s["backpack"]),
            "ready": s["bag"]["ready"] and s["pouch"]["ready"],
            "storage": as_holding((s["bag"]["stacks"] or []) + (s["pouch"]["stacks"] or [])),
            "storage_stacks": len(s["bag"]["stacks"] or []) + len(s["pouch"]["stacks"] or []),
            "keys": s["keys"],
        }

    def ready(self):
        """Until the extra storage takes items (a new character's: from a world save on)."""
        for _ in range(12):
            if self.state()["ready"]:
                return self
            self.save()
        raise Incomplete(f"the extra storage never got ready: {self.state()['keys']}")

    def save(self):
        since = len(lines())
        revision = self.sl("save")
        m = self.wait(rf"saves-lab-test: SAVED \w+ True {revision} (\S+)", since)
        if not m:
            raise Incomplete(f"save {revision} was not reported written")
        server["ids"][server["world"]] = m[1]
        manifests = lab / "kiln/data/worlds" / m[1] / "manifests"
        end = time.time() + 15
        while not list(manifests.glob(f"{revision:010}-*.json")):  # Kiln pads the revision to ten digits
            if time.time() > end:
                raise Incomplete(f"the mod data of save {revision} was never confirmed")
            self.pump(0.2)
        self.pump(1.5)
        return revision

    def put(self, storage, items):
        for at in range(0, len(items), 16):
            self.sl("put", storage, ",".join(f"{i}:{n}" for i, n in list(items.items())[at:at + 16]))

    def take(self, storage, items):
        self.sl("take", storage, ",".join(f"{i}:{n}" for i, n in items.items()))

    def held(self, save=True):
        """What this server has set aside: its saved document's parked lists, [(key, item, count)]."""
        if save:
            self.save()
        doc = server_document(server["world"], self.character)
        if doc is None:
            raise Incomplete("no saved storage document of the character in this world")
        if doc["quarantine"]:
            check(False, f"nothing is in quarantine: {len(doc['quarantine'])} record(s): {[q.get('reason') for q in doc['quarantine']][:3]}")
        return records(doc["current"]["parked"])

    def leave(self):
        self.pump(1)
        self.bot.leave()
        self.pump(2)
        self.gone()

    def notices(self):
        return [r for r in self.results if r.startswith("player-storage:")]


def pool():
    """The items of this run, handed out once each: every stack another item."""
    handed = {}

    def take(player, n, what):
        if not handed:
            handed["ids"] = player.sl("items", "600")
            say(f"{len(handed['ids'])} items to hand out")
        if len(handed["ids"]) < n:
            raise Incomplete(f"only {len(handed['ids'])} items left, {n} needed for {what}")
        ids, handed["ids"] = handed["ids"][:n], handed["ids"][n:]
        return {i: 1 + k % 4 for k, i in enumerate(ids)}

    return take


items = pool()


def newer_than(player, revision, churn):
    """More changes on this server until the player's copy has a higher number than the other server's document: a lab
    bot always brings the same backpack, so both copies match it, and the number decides."""
    for _ in range(20):
        if player.copy_revision() > revision:
            return
        player.put("bag", churn)
        player.save()
        player.take("bag", churn)
        player.save()
    raise Incomplete(f"the copy's number {player.copy_revision()} did not pass {revision}")


# ---------------------------------------------------------------------------------------------------- the points
ledger = {}  # what the character has and what world A holds, from point to point


def minus(holding_, items_):
    return {i: n for i, n in holding_.items() if i not in items_}


def two_worlds(one, other):
    """Two save folders must be two worlds to Kiln, or "two servers" share one store and nothing is asked."""
    ids = server["ids"][one], server["ids"][other]
    if not check(ids[0] != ids[1], f"{one} and {other} are two worlds to Kiln: {ids[0][:8]} and {ids[1][:8]}"):
        raise Incomplete("the two servers share one world id")


def two():
    """A's last update is lost, A is killed, the player plays on B and comes back to A."""
    p = ledger.setdefault("p", Player("StorageTester"))
    start(a.old_a, "A")
    p.join().ready()
    base = p.state()["backpack"]
    ledger["base"] = base
    s0 = items(p, 6, "S0")
    x = items(p, 40, "X")
    y = items(p, 3, "Y")
    ledger["churn"] = items(p, 1, "churn")
    p.put("bag", dict(list(s0.items())[:4]))
    p.put("pouch", dict(list(s0.items())[4:]))
    p.save()
    same(p.copy(), s0, "A: the player's copy has what was put in")
    p.drop = True
    p.put("bag", x)
    p.save()
    same(p.state()["storage"], {**s0, **x}, "A: the storage before the hard stop")
    check(p.copy() == s0 and p.dropped, f"the last update was lost: the copy still holds {brief(p.copy())}")
    a_revision = server_document("A", p.character)["revision"]
    stop(kill=True)

    start("head", "B")
    p.join().ready()
    same(p.state()["storage"], s0, "B: the player brought what their copy had")
    used = dict([list(s0.items())[1]])
    p.take("bag", used)
    p.put("bag", y)
    p.save()
    two_worlds("A", "B")
    newer_than(p, a_revision, ledger["churn"])
    expected = {**minus(s0, used), **y}
    same(p.copy(), expected, "B: the player's copy")
    same(holding(p.held()), {}, "B: nothing set aside")
    p.leave()

    start(a.old_a, "A")
    p.join().ready()
    st = p.state()
    same(st["storage"], expected, "back on A: the storage is the player's (the stack used on B stays gone)")
    held = p.held()
    same(holding(held), x, "back on A: set aside is what only A had")
    check(not twice(held + [("", i, 1) for i in st["storage"]]), f"back on A: no stack in two places: {twice(held + [('', i, 1) for i in st['storage']])}")
    same(st["backpack"], base, "back on A: the backpack is the bot's own")
    check(any("is held" in n for n in p.notices()) == bool(held), f"back on A: the player is told: {p.notices() or 'no notice'}")
    ledger.update(carry=expected, held=x, s0=s0)
    self_test(p, expected, holding(held))  # what is set aside now: nothing on a release that does not set aside


def self_test(p, expected, held):
    """The counting itself can fail: a stack taken away and a copy of a set-aside one, on purpose."""
    one = dict([list(expected.items())[0]])
    p.take("bag", one)
    d = differ(p.state()["storage"], expected)
    check(bool(d), f"planted loss: the count sees it ({d})")
    p.put("bag", one)
    if held:
        copy = dict([list(held.items())[0]])
        p.put("bag", copy)
        d = twice(p.held() + [("", i, 1) for i in p.state()["storage"]])
        check(d == list(copy), f"planted double: the count sees it (in two places: {d})")
        p.take("bag", copy)
    p.save()
    same(p.state()["storage"], expected, "after the planted faults: the storage as before")


def more():
    """A second lost update before anyone released the first: more than 64 stacks of one storage set aside."""
    p = ledger["p"]
    z = items(p, 40, "Z")
    y2 = items(p, 1, "Y2")
    expected = ledger["carry"]
    p.drop = True
    p.put("bag", z)
    p.save()
    a_revision = server_document("A", p.character)["revision"]
    p.leave()
    stop()
    start("head", "B")
    p.join().ready()
    same(p.state()["storage"], expected, "B: the player brought what their copy had")
    p.put("bag", y2)
    p.save()
    newer_than(p, a_revision, ledger["churn"])
    expected = {**expected, **y2}
    p.leave()
    start("head", "A")
    p.join().ready()
    same(p.state()["storage"], expected, "back on A: the storage is the player's")
    held = p.held()
    everything = {**ledger["held"], **z}
    same(holding(held), everything, "back on A: set aside is what only A had, both times")
    sizes = Counter(k for k, _, _ in held)
    check(set(sizes) == {BAG, BAG + ".held2"} and max(sizes.values()) <= 64, f"lists of at most 64: {dict(sizes)}")
    check(not twice(held + [("", i, 1) for i in expected]), "back on A: no stack in two places")
    ledger.update(carry=expected, held=everything)


def on_a():
    """A live session on world A with stacks set aside, for the release points (after "two"/"more")."""
    p = ledger.get("p")
    if not p or not ledger.get("held"):
        raise Incomplete("needs the stacks the point 'two' sets aside")
    if not server["running"] or server["world"] != "A" or server["version"] != "head":
        start("head", "A")
    if not p.bot:
        p.join().ready()
    return p


def ground(p):
    at = p.bot.position()
    return len(server["control"].call("near", x=at[0], y=at[1], z=at[2], radius=30, component="PickupItem")["entities"])


def released_by(p, key):
    """One /playerstorage release from the server console: the result it logs, and what it put into the backpack."""
    before = p.state()["backpack"]
    since = len(lines())
    asked = p.sl("admin", "playerstorage", "release", p.name, key)
    m = p.wait(rf"release of {re.escape(key)} for {p.name}: (.*)", since)
    after = p.state()["backpack"]
    return (m[1] if m else asked["error"]), {i: n for i, n in (Counter(after) - Counter(before)).items()}


def release():
    p = on_a()
    base = ledger["base"]
    held = dict(ledger["held"])
    keys = Counter(k for k, _, _ in p.held())
    refused = p.bot.command(f"playerstorage release {p.name} {BAG}")
    check(bool(refused.get("denied") or "may not" in str(refused.get("error"))), f"a player who is no admin is refused: {refused.get('error')}")
    listing = p.sl("admin", "playerstorage", "list", p.name)
    check(listing["ok"] and all(f"{k}:" in " ".join(listing["output"]) for k in keys), f"/playerstorage list names every held list: {listing['output'] or listing['error']}")
    filler = ledger.setdefault("filler", items(p, 80, "filler"))
    filled = p.sl("fill", ",".join(map(str, filler)))
    given = {i: n for i, n in filled["given"]}
    check(filled["stopped"] != "ran out of items", f"the backpack is full after {len(given)} filler stack(s) ({filled['stopped']})")
    lying, pack = ground(p), p.state()["backpack"]
    since = len(lines())
    asked = p.sl("admin", "playerstorage", "release", p.name, BAG)
    m = p.wait(rf"release of {re.escape(BAG)} for {p.name}: (.*)", since)
    check(asked["ok"] and bool(m), f"full backpack: /playerstorage release answers: {m[1] if m else asked['error'] or 'nothing in kiln.log'}")
    same(p.state()["backpack"], pack, "full backpack: nothing went in, nothing was dropped from it")
    same(holding(p.held()), held, "full backpack: every stack still set aside")
    check(ground(p) == lying, "full backpack: nothing on the ground")

    some = dict(list(given.items())[:10])
    p.sl("drop", ",".join(f"{i}:{n}" for i, n in some.items()))
    given = minus(given, some)
    rounds = 0
    while any(k == BAG for k, _, _ in p.held(save=False)) and rounds < 8:
        rounds += 1
        status, got = released_by(p, BAG)
        check(bool(got) and all(held.get(i) == n for i, n in got.items()), f"release {rounds} with room: {status}, {brief(got)} of the set-aside stacks into the backpack")
        left = holding(p.held())
        same({**left, **got}, held, f"release {rounds}: in the backpack or still set aside, each once")
        check(not set(left) & set(got), f"release {rounds}: none in both")
        if not got:
            break
        p.sl("drop", ",".join(f"{i}:{n}" for i, n in got.items()))  # the player used them
        ledger.setdefault("used", {}).update(got)
        held = left
        if rounds == 1 and given:
            p.sl("drop", ",".join(f"{i}:{n}" for i, n in given.items()))
            given = {}
        p.save()
    check(not any(k == BAG for k, _, _ in p.held()), f"{BAG} is empty after {rounds} release(s)")
    same(p.state()["backpack"], base, "after the releases: the backpack is the bot's own")
    same(p.state()["storage"], ledger["carry"], "after the releases: the storage is unchanged")
    check(ground(p) == lying, "after the releases: nothing on the ground")
    ledger["held"] = held


def leave_save(p, since):
    saved = p.wait(r"saves-lab-test: SAVED (PlayerLeft|Unknown) True (\d+)", since)
    if not saved:
        raise Incomplete("no world save of the player leaving was reported")
    return saved[1], int(saved[2])


def captured(p, revision, what):
    """The character's storage document of one world save, which has to hold a capture of that very save."""
    current = server_document("A", p.character, revision)["current"]
    check(current["worldRev"] == revision, f"{what}: the character was captured with save {revision} (its document says {current['worldRev']})")
    return current


def leave():
    p = on_a()
    key = BAG + ".held2"
    held = holding([r for r in p.held() if r[0] == key])
    if not held:
        raise Incomplete(f"nothing under {key} to release")
    # control: leaving alone changes nothing in the captured inventory
    before = captured(p, p.save(), "control")
    since = len(lines())
    p.leave()
    reason, revision = leave_save(p, since)
    control = captured(p, revision, f"control leave ({reason})")
    check(control["witness"] == before["witness"] and set_aside(control, key) == held, "control: a leave without a release keeps the captured inventory and the list")
    planted = json.loads(json.dumps(control))
    planted["parked"][key]["records"].pop()
    check("lost" in unbacked(before, planted, key), f"planted loss in the document: the judge sees it ({unbacked(before, planted, key)})")
    check("doubled" in unbacked(before, {**control, "witness": "planted"}, key), "planted change of the inventory alone: the judge sees it")
    p.gone()
    stop()  # a bot back in the same slot on a running server is not read as a new visit (see "rejoin")
    start("head", "A")
    p.join().ready()
    # room for half: the other half stays for the stop point
    filler = ledger["filler"] if "filler" in ledger else items(p, 80, "filler")
    filled = p.sl("fill", ",".join(map(str, filler)))
    given = {i: n for i, n in filled["given"]}
    free = dict(list(given.items())[:len(held) // 2])
    p.sl("drop", ",".join(f"{i}:{n}" for i, n in free.items()))
    before = captured(p, p.save(), "before the release")
    since = len(lines())
    token, _ = p.sl("release", key, f"cmd={p.name}", f"leave={p.bot.id}", wait=False)
    reason, revision = leave_save(p, since)
    done = p.wait(rf"saves-lab-test: {token} (OK|FAIL) (.*)", since, 20)
    result = p.wait(rf"release of {re.escape(key)} for {p.name}: (.*)", since, 20)
    p.pump(4)
    info(f"/playerstorage release asked in the tick the player leaves: {done[2][:120] if done else 'nothing'}; then: {result[1][:120] if result else 'no result logged'}")
    info(f"the save when the bot left is reported with the reason {reason}")
    after = captured(p, revision, "release while leaving")
    left = set_aside(after, key)
    out_of_list = {i: n for i, n in held.items() if i not in left}
    fault = unbacked(before, after, key)
    check(not fault and all(n <= held.get(i, 0) for i, n in left.items()),
          f"release while leaving: the save of the leave ({revision}) has {brief(left)} set aside and {brief(out_of_list)} released into the captured inventory"
          f" (witness {before['witness'][-6:]} -> {after['witness'][-6:]}){': ' + fault if fault else ''}")
    latest = server_document("A", p.character)["current"]
    info(f"newest document after the leave: world save {latest['worldRev']}, {brief(set_aside(latest, key))} set aside")
    p.gone()
    stop()
    start("head", "A")
    p.join().ready()
    again = holding([r for r in p.held() if r[0] == key])
    backpack = p.state()["backpack"]
    check(set(left) <= set(again), f"after the next join: what the leave's save had set aside is there ({len(left)} -> {len(again)})")
    check(all(held.get(i) == n for i, n in again.items()) and not set(again) & set(backpack), "after the next join: nothing twice or changed")
    if back := set(again) - set(left):
        info(f"after the next join {len(back)} released stack(s) are set aside again: the bot came back without them (its backpack starts anew), so Kiln takes the save that matches its character")
    ledger["held2"] = again


def stop_release():
    p = on_a()
    key = BAG + ".held2"
    held = holding([r for r in p.held() if r[0] == key])
    if not held:
        raise Incomplete(f"nothing under {key} to release")
    p.sl("arm", key)
    since = len(lines())
    bot = p.bot
    p.drop = False
    for other in players:
        other.pump(0.5)
    stop_and_read = out / f"kiln-{server['starts']:02}-{server['world']}-{server['version']}.log"
    stop()
    text = stop_and_read.read_text(errors="replace").replace("\r", "").splitlines()
    called = [l for l in text if "ARMED-RELEASE calls" in l]
    done = [l for l in text if "ARMED-RELEASE done" in l]
    check(bool(called), "the server stop reached the armed release")
    info(f"release at the shutdown save: {done[-1].split('saves-lab-test: ')[1][:200] if done else 'never ran (no step left)'}")
    released = {}
    if done:
        m = re.search(r"ARMED-RELEASE done \S+ \S+ (.*)$", done[-1])
        stacks = json.loads(m[1]) if m else []
        released = holding([("", i, n) for i, n in stacks or [] if i in held])
    doc = server_document("A", p.character)
    parked = holding([r for r in records(doc["current"]["parked"]) if r[0] == key])
    check(set(held) <= set(parked) | set(released), f"release at a stop: {brief(parked)} saved as set aside, {brief(released)} released; none of {brief(held)} lost")
    if set(parked) & set(released):
        info(f"{brief({i: parked[i] for i in set(parked) & set(released)})} are in the last save as set aside and were also put into the backpack after it: whether the character file has them is not seen here")
    start("head", "A")
    p.join().ready()
    again = holding([r for r in p.held() if r[0] == key])
    after_restart(again, parked, held, released)
    # and the command with the server stopped right behind it
    held = again
    if not held:
        raise Incomplete(f"nothing under {key} left to release at the second stop")
    before = captured(p, p.save(), "before the release at the stop")
    since = len(lines())
    p.sl("release", key, f"cmd={p.name}")
    stop_and_read = out / f"kiln-{server['starts']:02}-{server['world']}-{server['version']}.log"
    stop()
    text = stop_and_read.read_text(errors="replace").replace("\r", "").splitlines()
    result = [l for l in text if f"release of {key} for {p.name}:" in l]
    info(f"release, then the stop at once: {result[-1].split(': ', 2)[-1][:120] if result else 'no result logged'}")
    after = server_document("A", p.character)["current"]
    parked = set_aside(after, key)
    fault = unbacked(before, after, key)
    check(not fault and all(n <= held.get(i, 0) for i, n in parked.items()),
          f"stop right after a release: the newest saved capture (world save {after['worldRev']}) has {brief(parked)} of {brief(held)} set aside"
          f" (witness {before['witness'][-6:]} -> {after['witness'][-6:]}){': ' + fault if fault else ''}")
    start("head", "A")
    p.join().ready()
    again = holding([r for r in p.held() if r[0] == key])
    check(all(held.get(i) == n for i, n in again.items()), f"after that restart: {brief(again)} set aside, nothing twice or changed")
    if len(again) > len(parked):
        info(f"after that restart {len(set(again) - set(parked))} released stack(s) are set aside again: the bot came back without them")


def after_restart(again, parked, held, released):
    check(all(again.get(i) == n for i, n in parked.items()) and all(held.get(i) == n for i, n in again.items()),
          f"after the restart: what the last save had set aside is there ({brief(parked)} -> {brief(again)}), nothing else or changed")
    if back := set(again) - set(parked):
        info(f"after the restart {len(back)} released stack(s) are set aside again: the bot came back without them, so Kiln takes the save that matches its character")
    check(not set(parked) - set(again), "after the restart: nothing of it gone")


def hard():
    """Hard stops in the middle: at a save, at a release with its save, after a lost update (point "two")."""
    p = on_a()
    key = BAG + ".held2"
    expected = p.state()["storage"]
    held_all = holding(p.held())
    for delay in (0.0, 0.15):
        w = items(p, 5, "W")
        p.put("bag", w)
        p.sl("save", wait=False)
        time.sleep(delay)
        stop(kill=True)
        start("head", "A")
        p.join().ready()
        st = p.state()["storage"]
        with_w = {**expected, **w}
        check(st in (with_w, expected), f"hard stop {delay:.2f} s into a save: the storage is whole, {'with' if st == with_w else 'without'} the new stacks"
              + ("" if st in (with_w, expected) else f": {differ(st, with_w)}"))
        expected = st
        same(holding(p.held()), held_all, "hard stop into a save: set aside unchanged")
    held = holding([r for r in p.held() if r[0] == key])
    if held:
        before = captured(p, p.save(), "before the release and the hard stop")
        since = len(lines())
        token, _ = p.sl("release", key, "save", wait=False)
        p.wait(rf"saves-lab-test: {token} (OK|FAIL)|saves-lab-test: BACKPACK Request", since, 20)
        time.sleep(0.1)
        seen = backpacks(lines()[since:])
        stop(kill=True)
        in_pack = among(seen[-1][2], held) if seen else {}
        after = server_document("A", p.character)["current"]
        fault = unbacked(before, after, key)
        check(not fault, f"hard stop at a release: the newest saved capture on disk (world save {after['worldRev']}) is whole{': ' + fault if fault else ''}")
        start("head", "A")
        p.join().ready()
        again = holding([r for r in p.held() if r[0] == key])
        check(set(held) <= set(again) | set(in_pack), f"hard stop at a release and its save: after the restart {brief(again)} set aside, the save before the stop saw {brief(in_pack)} in the backpack; none of {brief(held)} lost")
        check(all(held.get(i) == n for i, n in again.items()), "after the restart: nothing there twice or changed")
    else:
        info("no stack left under .held2: hard stop at a release not asked")
    st = p.state()
    same(st["storage"], expected, "after the hard stops: the storage")
    check(not twice(p.held() + [("", i, 1) for i in st["storage"]]), "after the hard stops: no stack in two places")


def turns():
    """One character on an older release's server (world C) and this build's (world D) in turns, and C updated and set back."""
    old = a.turns_old
    rel = f"33.{old[2:]}"
    p = Player("TurnsTester")
    carry = {}

    def visit(version, world, put=None, use_up=None, what=""):
        nonlocal carry
        start(version, world)
        p.join().ready()
        where = f"turns {what}: {world} on {version}"
        same(p.state()["storage"], carry, f"{where}: the storage on arrival")
        same(holding(p.held()), {}, f"{where}: nothing set aside")
        if put:
            p.put("bag", put)
            carry = {**carry, **put}
        if use_up:
            p.take("bag", use_up)
            carry = minus(carry, use_up)
        p.save()
        others = [server_document(w, p.character)["revision"] for w in ("C", "D") if w != world and w in server["ids"]]
        newer_than(p, max(others, default=0), churn)
        same(p.copy(), carry, f"{where}: the player's copy when leaving")
        p.leave()

    start(old, "C")
    p.join().ready()
    t0 = items(p, 10, "T0")
    t1 = items(p, 3, "T1")
    t2 = items(p, 3, "T2")
    t3 = items(p, 3, "T3")
    t4 = items(p, 5, "T4")
    churn = items(p, 1, "turns churn")
    p.put("bag", t0)
    carry = dict(t0)
    p.save()
    p.leave()
    used = dict(list(t0.items())[:2])
    visit("head", "D", put=t1, use_up=used, what="1")
    two_worlds("C", "D")
    visit(old, "C", put=t2, what="2")
    visit("head", "D", put=t3, what="3")
    visit("head", "C", what="4 (C updated)")
    visit(old, "C", what=f"5 (C set back to {rel})")
    visit("head", "D", what="6")
    # an update lost on the {rel} server, then C updated: the old server never noted what it sent
    start(old, "C")
    p.join().ready()
    p.drop = True
    p.put("bag", t4)
    p.save()
    p.leave()
    start("head", "D")
    p.join().ready()
    same(p.state()["storage"], carry, f"turns 7: D: the copy without what {rel} never sent")
    p.save()
    others = [server_document("C", p.character)["revision"]]
    newer_than(p, max(others), churn)
    p.leave()
    start("head", "C")
    since = len(lines())
    p.join().ready()
    same(p.state()["storage"], carry, "turns 7: C updated: the storage is the player's")
    held = holding(p.held())
    unknown = [l for l in lines()[since:] if "is not known, and they are not held" in l]
    if held == t4:
        check(True, f"turns 7: what only the {rel} server had is set aside: {brief(held)}")
    elif not held and unknown:
        info(f"turns 7: what only the {rel} server had is not set aside; kiln.log says it is not known: {unknown[-1].split('] ', 2)[-1][:200]}")
    else:
        check(False, f"turns 7: what only the {rel} server had: set aside {brief(held)}, {differ(held, t4)}; kiln.log {'says not known' if unknown else 'says nothing'}")
    p.leave()


def slot_of(name):
    found = [int(m[1]) for line in lines() if (m := re.search(rf"players: joined slot (\d+) entity \d+ '{re.escape(name)}'", line))]
    if not found:
        raise Incomplete(f"no join of {name} in kiln.log")
    return found[-1]


def rejoin():
    """The same player leaves a running server and comes back into another player slot, at once and after a while.

    The other slot is the point: a lab bot's handle is its slot plus a fixed generation (native/services/labbot/bot.h),
    so a bot back in the same slot looks to Kiln like the visit that just ended. A real login counts the generation up.
    """
    for world, wait in (("G", 3), ("H", 30)):
        where = f"rejoin after {wait} s"
        try:
            rejoin_one(world, wait, where)
        except Incomplete as e:
            check(False, f"{where}: {e}")
            stop()


def rejoin_one(world, wait, where):
    start("head", world)
    one = Player(f"FillerOne{world}")
    one.join()  # holds the highest slot, so the tester gets the next one down
    p = Player(f"Rejoiner{world}")
    p.join().ready()
    first = items(p, 5, f"rejoin first {world}")
    p.put("bag", first)
    p.save()
    same(p.state()["storage"], first, f"{where}: first visit: the storage holds what was put in")
    slot_before = slot_of(p.name)
    since = len(lines())
    p.leave()
    if not p.wait(r"saves-lab-test: SAVED (PlayerLeft|Unknown) True", since):
        raise Incomplete("no world save of the player leaving was reported")
    two = Player(f"FillerTwo{world}")
    two.join()  # takes the slot the tester had
    end = time.time() + wait
    while time.time() < end:
        one.pump(0.5)
        two.pump(0.5)
        server["control"].call("status")
    since = len(lines())
    p.join().ready()
    slot_after = slot_of(p.name)
    if not check(slot_after != slot_before, f"{where}: the tester is in another slot: {slot_before} then {slot_after}"):
        raise Incomplete("the second visit took the same slot, so nothing is asked")
    same(p.state()["storage"], first, f"{where}: the storage on arrival is all there")
    held = holding(p.held())
    same(held, {}, f"{where}: nothing set aside")
    # change it after the return: three more in, one out into the backpack
    more_ = items(p, 3, f"rejoin second {world}")
    p.put("bag", more_)
    out_one = dict([list(first.items())[0]])
    p.take("bag", out_one)
    expected = {**minus(first, out_one), **more_}
    revision = p.save()
    doc = server_document(world, p.character, revision)["current"]
    check(doc["worldRev"] == revision, f"{where}: save {revision} captured the character (its document says {doc['worldRev']})")
    same(holding(records(doc["storages"])), expected, f"{where}: what save {revision} holds")
    same(p.copy(), expected, f"{where}: the player's copy after that save")
    masks = [int(m[1], 16) for line in lines()[since:] if (m := re.search(r"refused freeze for slot mask (0x[0-9a-f]+)", line))]
    check(not any(mask >> slot_after & 1 for mask in masks), f"{where}: no save refused the tester's slot {slot_after}")
    if masks:
        info(f"{where}: saves refused other slots: {sorted({hex(m) for m in masks})} (slot {slot_before} now holds FillerTwo under the tester's old handle: the lab bot's fault)")
    stop()
    start("head", world)
    p.join().ready()
    same(p.state()["storage"], expected, f"{where}: after a server restart everything is there once")
    same(holding(p.held()), {}, f"{where}: after the restart nothing is set aside")
    check(not set(out_one) & set(p.state()["storage"]), f"{where}: the stack taken out is not back in the storage")
    stop()


def hosted():
    info("not asked: the notice to a hosting player and a hosted world closed right after its last save need a hosted world (a game client); a dedicated server has no local player")


RUN = {"two": two, "more": more, "release": release, "leave": leave, "stop": stop_release, "hard": hard, "turns": turns, "rejoin": rejoin, "hosted": hosted}

try:
    for point in ALL:
        if point not in ONLY:
            continue
        current = point
        say(f"==== {point}: {RUN[point].__doc__ or ''}")
        try:
            RUN[point]()
        except Exception as e:  # one point never stops the others
            mark("ERROR", f"{type(e).__name__}: {e}")
            traceback.print_exc()
            try:
                stop()
            except Exception:
                traceback.print_exc()
finally:
    stop()
    # the lab's own world files, real saves the game's server wrote, for checks on save folders
    kept = [p for p in (lab / "worlds-kept").glob("*")] + ([lab / "savegame"] if server["world"] else [])
    for folder in kept:
        world = folder.name if folder.name != "savegame" else server["world"]
        shutil.copytree(folder, out / "lab-world-saves" / world, dirs_exist_ok=True)

say("---- log: warnings and errors over all starts (numbers as #)")
for line, n in sorted(log_issues.items(), key=lambda kv: (kv[0][0] != "E", -kv[1])):
    say(f"{n:4} {line}")
say("---- points")
for point in ALL:
    c = points.get(point)
    asked = point in ONLY and c and any(c[k] for k in ("PASS", "FAIL", "ERROR"))
    say(f"{point:8} " + (", ".join(f"{k} {v}" for k, v in sorted(c.items())) if asked else "not asked"))
failed = any(c["FAIL"] for c in points.values())
incomplete = any(c["ERROR"] for c in points.values()) or not points
print("RESULT " + ("failed" if failed else "incomplete" if incomplete else "passed"), flush=True)
sys.exit(1 if failed else 3 if incomplete else 0)
